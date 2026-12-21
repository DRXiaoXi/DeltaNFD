#![windows_subsystem = "windows"]

mod clock_startup_gpu;
mod power_pagefile;
mod shader_cleanup;
mod tweaks_bx_defender;
mod win_util;

use clock_startup_gpu::{
    change_clock_environment, change_display_interrupt, change_startup_item,
    configure_pendulum_global, list_display_interrupts, list_startup_items, nv_container_change,
    nv_container_reconcile, nv_container_recover, nv_container_status, read_clock_environment,
    reconcile_display_interrupts, restore_all_display_interrupts, restore_all_startup_items,
    restore_clock_environment_all, run_timer_recovery,
};
use delta_v1_backend_sdk::{
    run_backend_host, system_module_spec, BackendCommandContext, BackendHostOptions,
    BackendResult, BackendResultItem, CapabilityVersions, OperationResult,
};
use power_pagefile::{
    apply_low_memory, ensure_no_power_save_name, get_hetero_policies, get_pagefile_info,
    get_power_schemes, has_intel_pcore_backup, has_pagefile_backup, import_no_power_save_scheme,
    is_hibernate_enabled, prefer_intel_pcores, restore_intel_pcores, restore_pagefile_auto,
    restore_pagefile_original, set_custom_pagefile, set_hetero_policy_values, set_hibernate,
    set_power_scheme, ULTIMATE_TEMPLATE_GUID,
};
use serde_json::{json, Value};
use shader_cleanup::{
    apply_process_maintenance, change_game_recording, clean_system_shader_caches, clear_pso_cache,
    count_game_recording_records, diagnose_shader, get_game_recording_status, get_shader_status,
    resolve_game_roots, restore_all_game_recordings, run_cleanup, run_shader_recovery_clean,
    scan_background_processes, scan_cleanup, selection_allows_shared_cleanup, start_manual_asd,
};
use std::sync::atomic::{AtomicBool, Ordering};
use tweaks_bx_defender::{
    apply_advanced_group, apply_bx_gear, apply_bx_item, apply_bx_service_group, apply_system_tweak,
    defender_add_session_exclusions, defender_post_apply, defender_preflight,
    defender_protection_state, expand_service_patterns, find_bx_item, find_bx_service_group,
    get_advanced_groups, get_backed_up_tweaks, get_bx_backup_status, get_bx_gear_info,
    get_system_tweak_statuses, get_vbs_runtime_summary, has_advanced_group_backup,
    has_any_advanced_group_backup, has_defender_in_memory_report, has_defender_pending_session,
    parse_tweak_name, read_bx_item_state, restore_all_advanced_groups, restore_all_bx_backups,
};
use win_util::{is_elevated, purge_standby_list, query_memory, query_service, NOT_ELEVATED_MSG};

static OWNS_DEFENDER_CLEANUP: AtomicBool = AtomicBool::new(false);
static AWAITING_FIRST_BATCH_WRITE: AtomicBool = AtomicBool::new(false);

fn wrap_op(cmd: &str, op: OperationResult) -> BackendResult {
    op.into_backend_result(cmd)
}

fn is_valid_64_hex(s: &str) -> bool {
    s.len() == 64 && s.chars().all(|c| c.is_ascii_hexdigit())
}

fn build_system_reconcile_snapshot() -> Value {
    let backups = get_backed_up_tweaks();
    let statuses = get_system_tweak_statuses();
    let groups = get_advanced_groups();
    let pf = get_pagefile_info();
    let has_pf_bak = has_pagefile_backup();
    let startup = list_startup_items();
    let startup_baks = startup
        .get("items")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter(|i| i.get("hasBackup").and_then(Value::as_bool).unwrap_or(false))
                .count()
        })
        .unwrap_or(0);
    let clock = read_clock_environment();
    let clock_baks = usize::from(
        clock
            .get("sourceBackup")
            .and_then(Value::as_bool)
            .unwrap_or(false),
    ) + usize::from(
        clock
            .get("hpetBackup")
            .and_then(Value::as_bool)
            .unwrap_or(false),
    );
    let applied_adv = groups
        .iter()
        .filter(|g| g.get("isApplied").and_then(Value::as_bool).unwrap_or(false))
        .count();
    let mut adv_bak_count = 0usize;

    let mut items = Vec::new();
    for s in &statuses {
        let id = s.get("tweak").and_then(Value::as_str).unwrap_or("");
        let opt = s.get("isOptimized").and_then(Value::as_bool).unwrap_or(false);
        let detail = s.get("detail").and_then(Value::as_str).unwrap_or("");
        items.push(json!({
            "id": id,
            "kind": "tweak",
            "state": if opt { "已优化" } else { "默认" },
            "hasBackup": backups.iter().any(|b| b.eq_ignore_ascii_case(id)),
            "detail": detail
        }));
    }
    for g in &groups {
        let gid = g.get("id").and_then(Value::as_str).unwrap_or("");
        let has_bak = has_advanced_group_backup(gid);
        if has_bak {
            adv_bak_count += 1;
        }
        items.push(json!({
            "id": gid,
            "kind": "advanced",
            "state": if g.get("isApplied").and_then(Value::as_bool).unwrap_or(false) { "已应用" } else { "默认" },
            "hasBackup": has_bak,
            "detail": g.get("detail").and_then(Value::as_str).unwrap_or("")
        }));
    }
    let adv_available_count = applied_adv.max(adv_bak_count);
    let adv_available = adv_available_count > 0 || has_any_advanced_group_backup();
    items.push(json!({
        "id": "pagefile",
        "kind": "pagefile",
        "state": pf.summary,
        "hasBackup": has_pf_bak,
        "detail": ""
    }));
    let mut notes = Vec::new();
    let mut complete = true;
    if !startup.get("complete").and_then(Value::as_bool).unwrap_or(true) {
        complete = false;
        notes.push("部分自启动备份或当前登记无法核对".to_string());
    }
    if !clock
        .get("recordsReadable")
        .and_then(Value::as_bool)
        .unwrap_or(true)
        || (clock.get("sourceBackup").and_then(Value::as_bool).unwrap_or(false)
            && !clock
                .get("canRestoreSource")
                .and_then(Value::as_bool)
                .unwrap_or(true))
        || (clock.get("hpetBackup").and_then(Value::as_bool).unwrap_or(false)
            && !clock
                .get("canRestoreHpet")
                .and_then(Value::as_bool)
                .unwrap_or(true))
    {
        complete = false;
        if let Some(m) = clock.get("message").and_then(Value::as_str) {
            if !m.trim().is_empty() {
                notes.push(m.to_string());
            }
        }
    }
    let rec_count = count_game_recording_records();
    if rec_count > 0 {
        let rec_snap = get_game_recording_status(None);
        let rec_read_failed = rec_snap
            .get("recoveryReadFailed")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let rec_complete = rec_snap
            .get("complete")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let rec_needs_review = rec_snap
            .get("items")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter().any(|i| {
                    i.get("hasRecord").and_then(Value::as_bool).unwrap_or(false)
                        && i.get("needsReview").and_then(Value::as_bool).unwrap_or(false)
                })
            })
            .unwrap_or(false);
        if rec_read_failed || !rec_complete || rec_needs_review {
            complete = false;
            if let Some(m) = rec_snap.get("message").and_then(Value::as_str) {
                if !m.trim().is_empty() {
                    notes.push(m.to_string());
                }
            }
        }
    }
    let prefix = if notes.is_empty() {
        String::new()
    } else {
        format!("{}；", notes.join("；"))
    };
    let summary = format!(
        "{prefix}深度优化备份 {} 项；高级优化已应用 {} 组；虚拟内存原配置备份 {}；自启动原始备份 {} 项。",
        backups.len(),
        applied_adv,
        if has_pf_bak { "有" } else { "无" },
        startup_baks
    );
    let has_pcore_bak = has_intel_pcore_backup();
    let defender_pending = has_defender_pending_session()
        || (OWNS_DEFENDER_CLEANUP.load(Ordering::Acquire) && has_defender_in_memory_report());
    json!({
        "module": "system",
        "summary": summary,
        "complete": complete,
        "items": items,
        "recoveryScopes": [
            { "id": "clock-environment", "description": "按原始备份恢复平台计时源与 HPET 设备（动态节拍保持原样）", "available": clock_baks > 0, "reason": "", "affectedCount": clock_baks, "fingerprint": Value::Null },
            { "id": "startup", "description": "按原始备份恢复本工具停用的自启动登记", "available": startup_baks > 0, "reason": "", "affectedCount": startup_baks, "fingerprint": Value::Null },
            { "id": "game-recording", "description": "按原件备份恢复游戏录制组件（仅恢复本工具确认归属的文件）", "available": rec_count > 0, "reason": if rec_count == 0 { "没有游戏录制组件恢复记录。" } else { "" }, "affectedCount": rec_count, "fingerprint": Value::Null },
            { "id": "intel-pcore", "description": "按备份还原 P 核优先前的三项策略（保留交流/电池差异）", "available": has_pcore_bak, "reason": if !has_pcore_bak { "没有 Intel P 核策略原值备份。" } else { "" }, "affectedCount": i32::from(has_pcore_bak), "fingerprint": Value::Null },
            { "id": "defender", "description": "清理本程序的 Defender 临时排除项并恢复会话防护", "available": defender_pending, "reason": "", "affectedCount": i32::from(defender_pending), "fingerprint": Value::Null },
            { "id": "tweaks", "description": "按备份还原系统深度优化", "available": !backups.is_empty(), "reason": if backups.is_empty() { "没有可恢复的深度优化备份。" } else { "" }, "affectedCount": backups.len(), "fingerprint": Value::Null },
            { "id": "advanced", "description": "按备份还原高级（高危）优化", "available": adv_available, "reason": if !adv_available { "没有已应用的高级优化。" } else { "" }, "affectedCount": adv_available_count.max(usize::from(adv_available)), "fingerprint": Value::Null },
            { "id": "pagefile", "description": "按备份还原虚拟内存原配置", "available": has_pf_bak, "reason": if !has_pf_bak { "没有虚拟内存原配置备份。" } else { "" }, "affectedCount": i32::from(has_pf_bak), "fingerprint": Value::Null }
        ]
    })
}

fn dispatch(ctx: &BackendCommandContext) -> BackendResult {
    let cmd = ctx.command.as_str();
    match cmd {
        // ---- Cleanup ----
        "system.cleanup.scan" => {
            ctx.report_progress("正在扫描可清理项…", Some(20), "cleanup-scan");
            let targets = scan_cleanup();
            BackendResult::ok(
                cmd,
                format!("发现 {} 个清理目标。", targets.len()),
                Some(Value::Array(targets)),
                false,
            )
        }
        "system.cleanup.run" => {
            let dto = run_cleanup(ctx);
            let mb = dto.get("freedMb").and_then(Value::as_f64).unwrap_or(0.0);
            BackendResult::ok(cmd, format!("清理完成：释放 {mb:.1} MB。"), Some(dto), false)
        }
        "system.cleanup.shader-cache" => {
            let sel = ctx.args.get("selection");
            if sel.is_some_and(|v| !v.is_null())
                && !selection_allows_shared_cleanup(sel, resolve_game_roots(None).len())
            {
                return BackendResult::failed(
                    cmd,
                    "系统缓存无法按单个游戏安装隔离，请选择全部目录并确认共享清理。",
                );
            }
            let report = clean_system_shader_caches(ctx);
            let msg = report
                .get("message")
                .and_then(Value::as_str)
                .unwrap_or("着色器缓存清理完成。")
                .to_string();
            let cancelled = report.get("cancelled").and_then(Value::as_bool).unwrap_or(false);
            let game_started = report.get("gameStarted").and_then(Value::as_bool).unwrap_or(false);
            let failed_items = report.get("failedItems").and_then(Value::as_i64).unwrap_or(0);
            let deleted_files = report.get("deletedFiles").and_then(Value::as_i64).unwrap_or(0);
            let partial = report.get("partial").and_then(Value::as_bool).unwrap_or(false);
            let items: Vec<BackendResultItem> = report
                .get("skipped")
                .and_then(Value::as_array)
                .map(|arr| {
                    arr.iter()
                        .enumerate()
                        .filter_map(|(idx, v)| {
                            let detail = v.as_str()?.to_string();
                            let status = if detail.contains("链接") {
                                "skipped"
                            } else {
                                "failed"
                            };
                            Some(BackendResultItem {
                                id: format!("skip-{idx}"),
                                status: status.to_string(),
                                message: detail,
                            })
                        })
                        .collect()
                })
                .unwrap_or_default();
            if cancelled {
                BackendResult::cancelled(cmd, msg, items)
            } else if game_started {
                if deleted_files > 0 {
                    BackendResult::partial(cmd, msg, items, Some(report), false, false)
                } else {
                    let mut r = BackendResult::failed(cmd, msg);
                    r.data = Some(report);
                    r
                }
            } else if failed_items > 0 && deleted_files == 0 {
                let mut r = BackendResult::failed(cmd, msg);
                r.data = Some(report);
                r
            } else if partial {
                BackendResult::partial(cmd, msg, items, Some(report), false, false)
            } else {
                BackendResult::ok(cmd, msg, Some(report), false)
            }
        }

        // ---- System Tweaks & Advanced ----
        "system.tweaks.status" => {
            BackendResult::ok(cmd, "", Some(Value::Array(get_system_tweak_statuses())), false)
        }
        "system.tweaks.backups" => BackendResult::ok(
            cmd,
            "",
            Some(serde_json::to_value(get_backed_up_tweaks()).unwrap_or_default()),
            false,
        ),
        "system.tweaks.hyperv" => {
            let vbs = win_util::reg_read_dword(
                windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE,
                r"SYSTEM\CurrentControlSet\Control\DeviceGuard",
                "EnableVirtualizationBasedSecurity",
            );
            BackendResult::ok(cmd, "", Some(json!({ "disabled": vbs == Some(0) })), false)
        }
        "system.tweaks.vbs" => BackendResult::ok(
            cmd,
            "",
            Some(Value::String(get_vbs_runtime_summary())),
            false,
        ),
        "system.tweaks.apply" => match parse_tweak_name(ctx.args.get("tweak")) {
            Some(t) => {
                AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
                wrap_op(cmd, apply_system_tweak(t, false))
            }
            None => BackendResult::failed(cmd, "优化项缺失或无效，未执行。"),
        },
        "system.tweaks.restore" => match parse_tweak_name(ctx.args.get("tweak")) {
            Some(t) => {
                AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
                wrap_op(cmd, apply_system_tweak(t, true))
            }
            None => BackendResult::failed(cmd, "优化项缺失或无效，未执行。"),
        },
        "system.advanced.status" => {
            BackendResult::ok(cmd, "", Some(Value::Array(get_advanced_groups())), false)
        }
        "system.advanced.apply" => {
            let id = ctx.arg_str("groupId");
            if id.is_empty() {
                BackendResult::failed(cmd, "分组 ID 缺失，未执行。")
            } else {
                wrap_op(cmd, apply_advanced_group(id, false))
            }
        }
        "system.advanced.restore" => {
            let id = ctx.arg_str("groupId");
            if id.is_empty() {
                BackendResult::failed(cmd, "分组 ID 缺失，未执行。")
            } else {
                wrap_op(cmd, apply_advanced_group(id, true))
            }
        }

        // ---- Power ----
        "system.power.schemes" => {
            let schemes = get_power_schemes();
            BackendResult::ok(
                cmd,
                format!("读取到 {} 个电源计划。", schemes.len()),
                Some(serde_json::to_value(schemes).unwrap_or_default()),
                false,
            )
        }
        "system.power.set-scheme" => wrap_op(cmd, set_power_scheme(ctx.arg_str("schemeGuid"))),
        "system.power.import-nopowersave" => {
            let imp = import_no_power_save_scheme();
            if imp.success {
                let _ = ensure_no_power_save_name();
            }
            wrap_op(cmd, imp)
        }
        "system.power.ensure-name" => wrap_op(cmd, ensure_no_power_save_name()),
        "system.power.hibernate.get" => {
            let enabled = is_hibernate_enabled();
            BackendResult::ok(
                cmd,
                if enabled { "休眠已启用。" } else { "休眠已关闭。" },
                Some(json!({ "enabled": enabled })),
                false,
            )
        }
        "system.power.hibernate.set" => {
            let enable = ctx.args.get("enable").and_then(Value::as_bool).unwrap_or(false);
            wrap_op(cmd, set_hibernate(enable))
        }
        "system.power.hetero.list" => {
            let list = get_hetero_policies();
            BackendResult::ok(
                cmd,
                format!("读取到 {} 项异构策略。", list.len()),
                Some(serde_json::to_value(list).unwrap_or_default()),
                false,
            )
        }
        "system.power.hetero.set" => {
            let guid = ctx.arg_str("settingGuid");
            if guid.is_empty() {
                return BackendResult::failed(cmd, "缺少 settingGuid。");
            }
            let ac = match parse_i32_strict(ctx.args.get("acValue"), "acValue") {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            let dc = match parse_i32_strict(ctx.args.get("dcValue"), "dcValue") {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            wrap_op(cmd, set_hetero_policy_values(guid, ac, dc))
        }
        "system.power.intel-pcores.apply" => wrap_op(cmd, prefer_intel_pcores()),

        // ---- Clock Environment / Pendulum / Timer / Display Interrupt / LowMem / Startup ----
        "system.pendulum.global.configure" => wrap_op(cmd, configure_pendulum_global(&ctx.args)),
        "system.pendulum.driver.prepare" => BackendResult::failed(
            cmd,
            "Win10 已改用玩家自备 DPC EXE；旧测试签名/证书自动准备入口已停用，原备份保留。",
        ),
        "system.timer.recover" => wrap_op(cmd, run_timer_recovery(&ctx.args)),
        "system.clock-environment.read" => {
            BackendResult::ok(cmd, "", Some(read_clock_environment()), false)
        }
        "system.clock-environment.change" => wrap_op(cmd, change_clock_environment(&ctx.args)),
        "system.display-interrupt.list" => {
            BackendResult::ok(cmd, "", Some(list_display_interrupts()), false)
        }
        "system.display-interrupt.change" => wrap_op(cmd, change_display_interrupt(&ctx.args)),
        "system.low-memory.apply" => wrap_op(cmd, apply_low_memory(&ctx.args)),
        "system.startup.list" => BackendResult::ok(cmd, "", Some(list_startup_items()), false),
        "system.startup.change" => wrap_op(cmd, change_startup_item(&ctx.args)),
        "system.startup.restore-all" => wrap_op(cmd, restore_all_startup_items()),

        // ---- Shader & Game Recording ----
        "system.shader.status" => {
            let st = get_shader_status(ctx.args.get("selection"));
            let advice = st
                .get("driverAdvice")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            BackendResult::ok(cmd, advice, Some(st), false)
        }
        "system.shader.diagnose" => {
            let diag = diagnose_shader(ctx.args.get("selection"));
            let summary = diag
                .get("summary")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            BackendResult::ok(cmd, summary, Some(diag), false)
        }
        "system.shader.clear-cache" => wrap_op(cmd, clear_pso_cache(ctx, ctx.args.get("selection"))),
        "system.shader.manual-asd.start" => match start_manual_asd(ctx, &ctx.args) {
            Ok(session) => {
                let msg = session
                    .get("message")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                BackendResult::ok(cmd, msg, Some(session), false)
            }
            Err(e) => BackendResult::failed(cmd, e),
        },
        "system.shader.recovery-clean" => {
            let nv = ctx
                .args
                .get("nvidiaCache")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let game = ctx
                .args
                .get("gameCache")
                .and_then(Value::as_bool)
                .unwrap_or(true);
            let sel = ctx.args.get("selection");
            if nv {
                let allow_shared = sel
                    .and_then(|s| s.get("allInstallations"))
                    .and_then(Value::as_bool)
                    .unwrap_or(false)
                    && sel
                        .and_then(|s| s.get("sharedCleanupConfirmed"))
                        .and_then(Value::as_bool)
                        .unwrap_or(false);
                if sel.is_some_and(|v| !v.is_null()) && !allow_shared {
                    return BackendResult::failed(
                        cmd,
                        "系统/驱动缓存由所有游戏共享，请选择全部目录并确认共享清理。",
                    );
                }
            }
            wrap_op(cmd, run_shader_recovery_clean(ctx, game, nv, sel))
        }
        "system.game-recording.status" => {
            BackendResult::ok(cmd, "", Some(get_game_recording_status(ctx.args.get("selection"))), false)
        }
        "system.game-recording.change" => wrap_op(cmd, change_game_recording(&ctx.args)),

        // ---- Pagefile ----
        "system.pagefile.status" => {
            let info = get_pagefile_info();
            let summary = info.summary.clone();
            BackendResult::ok(
                cmd,
                summary,
                Some(json!({
                    "info": info,
                    "hasOriginalBackup": has_pagefile_backup()
                })),
                false,
            )
        }
        "system.pagefile.set" => {
            let drv_str = ctx.arg_str("driveLetter");
            let Some(ch) = drv_str.chars().next() else {
                return BackendResult::failed(cmd, "driveLetter 必须是单个盘符。");
            };
            if drv_str.chars().count() != 1 {
                return BackendResult::failed(cmd, "driveLetter 必须是单个盘符。");
            }
            let min_mb = match parse_i32_strict(ctx.args.get("minMb"), "minMb") {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            let max_mb = match parse_i32_strict(ctx.args.get("maxMb"), "maxMb") {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            wrap_op(cmd, set_custom_pagefile(min_mb, max_mb, ch))
        }
        "system.pagefile.restore-auto" => wrap_op(cmd, restore_pagefile_auto()),
        "system.pagefile.restore-original" => wrap_op(cmd, restore_pagefile_original()),

        // ---- NVIDIA 3 Containers ----
        "system.nv-display-container.status" => {
            let st = nv_container_status("NVDisplay.ContainerLocalSystem", "NVIDIA 显示容器服务");
            let d = st.get("detail").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, d, Some(st), false)
        }
        "system.nv-display-container.change" => wrap_op(
            cmd,
            nv_container_change("NVDisplay.ContainerLocalSystem", "NVIDIA 显示容器服务", &ctx.args),
        ),
        "system.nv-display-container.reconcile" => {
            let m = ctx.arg_str("module");
            let module = if m.is_empty() { "gpu" } else { m };
            if module != "gpu" && module != "system" {
                return BackendResult::failed(cmd, "无效的显示容器核对模块。");
            }
            let snap = nv_container_reconcile(
                module,
                "nv-display-container",
                "NVDisplay.ContainerLocalSystem",
                "NVIDIA 显示容器服务",
            );
            let sum = snap.get("summary").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, sum, Some(snap), false)
        }
        "system.nv-display-container.recover" => {
            let module = ctx.arg_str("module");
            let fp = ctx.arg_str("fingerprint");
            if (module != "gpu" && module != "system") || !is_valid_64_hex(fp) {
                return BackendResult::failed(cmd, "显示容器恢复范围或确认指纹无效。");
            }
            let out = nv_container_recover(
                module,
                "nv-display-container",
                "NVDisplay.ContainerLocalSystem",
                "NVIDIA 显示容器服务",
                fp,
            );
            let msg = out.get("message").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, msg, Some(out), false)
        }
        "system.nv-telemetry-container.status" => {
            let st = nv_container_status("NvTelemetryContainer", "NVIDIA 遥测容器服务");
            let d = st.get("detail").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, d, Some(st), false)
        }
        "system.nv-telemetry-container.change" => wrap_op(
            cmd,
            nv_container_change("NvTelemetryContainer", "NVIDIA 遥测容器服务", &ctx.args),
        ),
        "system.nv-telemetry-container.reconcile" => {
            let snap = nv_container_reconcile(
                "system",
                "nv-telemetry-container",
                "NvTelemetryContainer",
                "NVIDIA 遥测容器服务",
            );
            let sum = snap.get("summary").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, sum, Some(snap), false)
        }
        "system.nv-telemetry-container.recover" => {
            let module = ctx.arg_str("module");
            let fp = ctx.arg_str("fingerprint");
            if module != "system" || !is_valid_64_hex(fp) {
                return BackendResult::failed(cmd, "遥测服务恢复范围或确认指纹无效。");
            }
            let out = nv_container_recover(
                "system",
                "nv-telemetry-container",
                "NvTelemetryContainer",
                "NVIDIA 遥测容器服务",
                fp,
            );
            let msg = out.get("message").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, msg, Some(out), false)
        }
        "system.nv-local-system-container.status" => {
            let st = nv_container_status("NvContainerLocalSystem", "NVIDIA 共用容器服务");
            let d = st.get("detail").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, d, Some(st), false)
        }
        "system.nv-local-system-container.change" => wrap_op(
            cmd,
            nv_container_change("NvContainerLocalSystem", "NVIDIA 共用容器服务", &ctx.args),
        ),
        "system.nv-local-system-container.reconcile" => {
            let snap = nv_container_reconcile(
                "system",
                "nv-local-system-container",
                "NvContainerLocalSystem",
                "NVIDIA 共用容器服务",
            );
            let sum = snap.get("summary").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, sum, Some(snap), false)
        }
        "system.nv-local-system-container.recover" => {
            let module = ctx.arg_str("module");
            let fp = ctx.arg_str("fingerprint");
            if module != "system" || !is_valid_64_hex(fp) {
                return BackendResult::failed(cmd, "共用容器恢复范围或确认指纹无效。");
            }
            let out = nv_container_recover(
                "system",
                "nv-local-system-container",
                "NvContainerLocalSystem",
                "NVIDIA 共用容器服务",
                fp,
            );
            let msg = out.get("message").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, msg, Some(out), false)
        }

        // ---- Reconcile & Recover ----
        "system.reconcile" => {
            let scope = ctx.arg_str("scope");
            if scope == "display-interrupt-priority" {
                let snap = reconcile_display_interrupts();
                let sum = snap
                    .get("summary")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                return BackendResult::ok(cmd, sum, Some(snap), false);
            }
            ctx.report_progress("正在只读核对系统维护状态…", Some(30), "reconcile");
            let snap = build_system_reconcile_snapshot();
            let sum = snap.get("summary").and_then(Value::as_str).unwrap_or("").to_string();
            BackendResult::ok(cmd, sum, Some(snap), false)
        }
        "system.recover" => {
            let scope = ctx.arg_str("scope").trim().to_ascii_lowercase();
            if scope == "display-interrupt-priority" {
                let op = restore_all_display_interrupts();
                let snap = reconcile_display_interrupts();
                let complete = snap
                    .get("complete")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                let remaining_count = snap
                    .get("recoveryScopes")
                    .and_then(Value::as_array)
                    .and_then(|arr| arr.first())
                    .and_then(|s| s.get("affectedCount").and_then(Value::as_u64))
                    .unwrap_or(1);
                let verified = op.success && complete && remaining_count == 0;
                let out = json!({
                    "scope": scope,
                    "success": op.success,
                    "verified": verified,
                    "message": op.message,
                    "verifiedSnapshot": snap
                });
                return BackendResult::ok(cmd, op.message, Some(out), false);
            }
            if scope == "defender" {
                let res = defender_post_apply(false);
                let ok = res
                    .get("cleanupSucceeded")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                let msg = res
                    .get("message")
                    .and_then(Value::as_str)
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or("Defender 会话收尾完成。")
                    .to_string();
                if ok {
                    OWNS_DEFENDER_CLEANUP.store(false, Ordering::Release);
                    AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
                }
                let pending = has_defender_pending_session();
                let verified = ok && !pending;
                let snap = json!({
                    "module": "system",
                    "complete": verified,
                    "summary": msg,
                    "items": [],
                    "recoveryScopes": [{
                        "id": "defender",
                        "description": "清理本程序的 Defender 临时排除项并恢复会话防护",
                        "available": pending,
                        "reason": "",
                        "affectedCount": i32::from(pending),
                        "fingerprint": Value::Null
                    }]
                });
                let out = json!({
                    "scope": scope,
                    "success": ok,
                    "verified": verified,
                    "message": msg,
                    "verifiedSnapshot": snap
                });
                return BackendResult::ok(cmd, msg, Some(out), false);
            }
            let op = match scope.as_str() {
                "clock-environment" => restore_clock_environment_all(),
                "startup" => restore_all_startup_items(),
                "game-recording" => restore_all_game_recordings(),
                "intel-pcore" => restore_intel_pcores(),
                "tweaks" => {
                    let baks = get_backed_up_tweaks();
                    if baks.is_empty() {
                        OperationResult::ok("没有需要恢复的系统深度优化项目（无可信备份）。")
                    } else {
                        let mut msgs = Vec::new();
                        let mut all_ok = true;
                        for t in baks {
                            let r = apply_system_tweak(&t, true);
                            msgs.push(format!("{t}：{}", r.message));
                            if !r.success {
                                all_ok = false;
                            }
                        }
                        if all_ok {
                            OperationResult::ok(msgs.join("；"))
                        } else {
                            OperationResult::fail(msgs.join("；"))
                        }
                    }
                }
                "advanced" => restore_all_advanced_groups(),
                "pagefile" => restore_pagefile_original(),
                _ => {
                    return BackendResult::failed(
                        cmd,
                        format!("未知恢复范围“{}”，已拒绝执行。", ctx.arg_str("scope")),
                    )
                }
            };
            let snap = build_system_reconcile_snapshot();
            let snap_complete = snap
                .get("complete")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let remaining_available = snap
                .get("recoveryScopes")
                .and_then(Value::as_array)
                .and_then(|arr| {
                    arr.iter()
                        .find(|s| s.get("id").and_then(Value::as_str) == Some(scope.as_str()))
                })
                .and_then(|s| s.get("available").and_then(Value::as_bool))
                .unwrap_or(false);
            let needs_complete = matches!(scope.as_str(), "startup" | "clock-environment");
            let verified = op.success && (!needs_complete || snap_complete) && !remaining_available;
            let out = json!({
                "scope": scope,
                "success": op.success,
                "verified": verified,
                "message": op.message,
                "verifiedSnapshot": snap
            });
            BackendResult::ok(cmd, op.message, Some(out), false)
        }

        // ---- Bx TweakDb ----
        "system.bx.status" => {
            let Some(arr) = ctx.args.get("items").and_then(Value::as_array) else {
                return BackendResult::failed(cmd, "缺少条目列表，已拒绝。");
            };
            if arr.is_empty() {
                return BackendResult::failed(cmd, "缺少条目列表，已拒绝。");
            }
            if arr.len() > 2000 {
                return BackendResult::failed(cmd, "一次最多读取 2000 个条目。");
            }
            let mut out = Vec::new();
            let mut invalid = Vec::new();
            for r in arr {
                let sec = r.get("sectionId").and_then(Value::as_str).unwrap_or("");
                let name = r.get("name").and_then(Value::as_str).unwrap_or("");
                match find_bx_item(sec, name) {
                    Some(item) => {
                        out.push(json!({
                            "sectionId": sec,
                            "name": item.name,
                            "state": read_bx_item_state(item)
                        }));
                    }
                    None => invalid.push(format!("{sec}/{name}")),
                }
            }
            if !invalid.is_empty() {
                return BackendResult::failed(
                    cmd,
                    format!("包含未知或伪造条目（{}），已拒绝执行。", invalid.join("、")),
                );
            }
            BackendResult::ok(
                cmd,
                format!("读取 {} 个条目状态。", out.len()),
                Some(Value::Array(out)),
                false,
            )
        }
        "system.bx.gear.info" => {
            let sec = ctx.arg_str("sectionId");
            let name = ctx.arg_str("name");
            let Some(item) = find_bx_item(sec, name) else {
                return BackendResult::failed(cmd, format!("未知或伪造条目「{sec}/{name}」，已拒绝执行。"));
            };
            match get_bx_gear_info(item) {
                Some(info) => BackendResult::ok(cmd, "已读取多档位信息。", Some(info), false),
                None => BackendResult::ok(cmd, "非多档位条目。", Some(Value::Null), false),
            }
        }
        "system.bx.apply" => {
            let sec = ctx.arg_str("sectionId");
            let name = ctx.arg_str("name");
            let turn_on = ctx.args.get("turnOn").and_then(Value::as_bool).unwrap_or(true);
            let Some(item) = find_bx_item(sec, name) else {
                return BackendResult::failed(cmd, format!("未知或伪造条目「{sec}/{name}」，已拒绝执行。"));
            };
            AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
            wrap_op(cmd, apply_bx_item(item, turn_on))
        }
        "system.bx.gear.apply" => {
            let sec = ctx.arg_str("sectionId");
            let name = ctx.arg_str("name");
            let idx = ctx.args.get("gearIndex").and_then(Value::as_i64).unwrap_or(-1);
            let Some(item) = find_bx_item(sec, name) else {
                return BackendResult::failed(cmd, format!("未知或伪造条目「{sec}/{name}」，已拒绝执行。"));
            };
            if idx < 0 {
                return BackendResult::failed(cmd, "档位下标无效，已拒绝执行。");
            }
            AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
            wrap_op(cmd, apply_bx_gear(item, idx as usize))
        }
        "system.bx.service-group.resolve" => {
            let gid = ctx.arg_str("groupId");
            let Some(svcs) = find_bx_service_group(gid) else {
                return BackendResult::failed(cmd, format!("未知或伪造服务组「{gid}」，已拒绝执行。"));
            };
            let expanded = expand_service_patterns(svcs);
            let existing: Vec<String> = expanded
                .into_iter()
                .filter(|s| query_service(s).exists)
                .collect();
            BackendResult::ok(
                cmd,
                format!("服务组 {gid} 含 {} 个本机存在的服务。", existing.len()),
                Some(serde_json::to_value(existing).unwrap_or_default()),
                false,
            )
        }
        "system.bx.service-group.status" => {
            let gid = ctx.arg_str("groupId");
            let Some(svcs) = find_bx_service_group(gid) else {
                return BackendResult::failed(cmd, format!("未知或伪造服务组「{gid}」，已拒绝执行。"));
            };
            let expanded = expand_service_patterns(svcs);
            let present: Vec<_> = expanded
                .iter()
                .map(|s| query_service(s))
                .filter(|s| s.exists)
                .collect();
            let state = if present.is_empty() {
                "NotApplicable"
            } else if present.iter().all(|s| s.start_type == 4) {
                "On"
            } else if present.iter().all(|s| s.start_type != 4) {
                "Off"
            } else {
                "Mixed"
            };
            BackendResult::ok(
                cmd,
                format!("服务组 {gid} 状态：{state}。"),
                Some(Value::String(state.to_string())),
                false,
            )
        }
        "system.bx.service-group.apply" => {
            if !is_elevated() {
                return BackendResult::failed(cmd, NOT_ELEVATED_MSG);
            }
            let gid = ctx.arg_str("groupId");
            let turn_on = ctx.args.get("turnOn").and_then(Value::as_bool).unwrap_or(true);
            if find_bx_service_group(gid).is_none() {
                return BackendResult::failed(cmd, format!("未知或伪造服务组「{gid}」，已拒绝执行。"));
            }
            AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
            let (_all_ok, _summary_msg, raw_items, op) = apply_bx_service_group(gid, turn_on);
            let items: Vec<BackendResultItem> = raw_items
                .into_iter()
                .map(|v| BackendResultItem {
                    id: v.get("id").and_then(Value::as_str).unwrap_or("").to_string(),
                    status: v
                        .get("status")
                        .and_then(Value::as_str)
                        .unwrap_or("failed")
                        .to_string(),
                    message: v
                        .get("message")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string(),
                })
                .collect();
            if op.is_partial {
                BackendResult::partial(
                    cmd,
                    op.message.clone(),
                    items,
                    Some(serde_json::to_value(&op).unwrap_or_default()),
                    true,
                    false,
                )
            } else if op.success {
                wrap_op(cmd, op)
            } else {
                let mut r = BackendResult::failed(cmd, op.message.clone());
                r.items = items;
                r.data = Some(serde_json::to_value(&op).unwrap_or_default());
                r
            }
        }
        "system.bx.backups" => {
            let status = get_bx_backup_status();
            let cnt = status.get("count").and_then(Value::as_u64).unwrap_or(0);
            BackendResult::ok(
                cmd,
                format!("已读取 {cnt} 条扩展库备份。"),
                Some(status),
                false,
            )
        }
        "system.bx.restore-all" => {
            ctx.report_progress("正在一键恢复扩展库备份…", Some(20), "bx.restore-all");
            let sum = restore_all_bx_backups();
            let restored = sum.get("restored").and_then(Value::as_i64).unwrap_or(0);
            let failed = sum.get("failed").and_then(Value::as_i64).unwrap_or(0);
            if failed == 0 {
                BackendResult::ok(cmd, format!("已恢复 {restored} 项。"), Some(sum), false)
            } else {
                BackendResult::partial(
                    cmd,
                    format!("已恢复 {restored} 项，失败 {failed} 项。"),
                    Vec::new(),
                    Some(sum),
                    false,
                    false,
                )
            }
        }
        "system.bx.cache.invalidate" => {
            let what = ctx.arg_str("what").trim().to_ascii_lowercase();
            if !matches!(what.as_str(), "appx" | "task" | "all") {
                return BackendResult::failed(
                    cmd,
                    format!("未知缓存类型「{}」，已拒绝。", ctx.arg_str("what")),
                );
            }
            BackendResult::ok(
                cmd,
                "扩展库缓存已作废。",
                Some(json!({ "invalidated": what })),
                false,
            )
        }

        // ---- Defender ----
        "system.defender.preflight" => {
            let Some(items) = ctx.args.get("items").and_then(Value::as_array) else {
                return BackendResult::failed(cmd, "缺少批次条目，已拒绝。");
            };
            if items.is_empty() {
                return BackendResult::failed(cmd, "缺少批次条目，已拒绝。");
            }
            if items.len() > 2000 {
                return BackendResult::failed(cmd, "批次条目过多（>2000）。");
            }
            match defender_preflight(items) {
                Some(report) => {
                    OWNS_DEFENDER_CLEANUP.store(true, Ordering::Release);
                    AWAITING_FIRST_BATCH_WRITE.store(true, Ordering::Release);
                    BackendResult::ok(cmd, "已生成 Defender 预检报告。", Some(report), false)
                }
                None => {
                    AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
                    BackendResult::ok(cmd, "批次不含安全类条目，无需引导。", Some(Value::Null), false)
                }
            }
        }
        "system.defender.protection-state" => match defender_protection_state() {
            Some((rt, tamper)) => BackendResult::ok(
                cmd,
                "已查询防护状态。",
                Some(json!({ "realTimeOn": rt, "tamperOn": tamper })),
                false,
            ),
            None => BackendResult::failed(
                cmd,
                "未能复核 Defender 防护状态，本次检查未通过。",
            ),
        },
        "system.defender.exclusions.add" => {
            OWNS_DEFENDER_CLEANUP.store(true, Ordering::Release);
            match defender_add_session_exclusions() {
                Ok(()) => BackendResult::ok(
                    cmd,
                    "Defender 会话排除项已复核，恢复记录已持久化。",
                    Some(json!({ "added": true })),
                    false,
                ),
                Err(e) => BackendResult::partial(
                    cmd,
                    e,
                    Vec::new(),
                    Some(json!({ "added": false })),
                    true,
                    false,
                ),
            }
        }
        "system.defender.post-apply" => {
            OWNS_DEFENDER_CLEANUP.store(true, Ordering::Release);
            let arg_not_started = ctx
                .args
                .get("batchNotStarted")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let not_started =
                AWAITING_FIRST_BATCH_WRITE.load(Ordering::Acquire) || arg_not_started;
            let res = defender_post_apply(not_started);
            let ok = res
                .get("cleanupSucceeded")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let remind = res
                .get("remind")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let msg = res
                .get("message")
                .and_then(Value::as_str)
                .filter(|s| !s.trim().is_empty())
                .map(|s| s.to_string())
                .unwrap_or_else(|| {
                    if remind {
                        "请重新开启安全防护。".to_string()
                    } else {
                        "安全防护无需恢复提醒。".to_string()
                    }
                });
            if ok {
                OWNS_DEFENDER_CLEANUP.store(false, Ordering::Release);
                AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
                BackendResult::ok(cmd, msg, Some(res), false)
            } else {
                BackendResult::partial(cmd, msg, Vec::new(), Some(res), true, false)
            }
        }

        // ---- Memory & OptimizeRun & Processes ----
        "system.memory.status" => match query_memory() {
            Some(m) => BackendResult::ok(
                cmd,
                format!(
                    "物理内存 {:.1} GB，可用 {:.1} GB。",
                    (m.total_phys as f64) / 1073741824.0,
                    (m.avail_phys as f64) / 1073741824.0
                ),
                Some(json!({
                    "totalPhys": m.total_phys,
                    "availPhys": m.avail_phys,
                    "loadPercent": m.load_percent,
                    "availRatio": m.avail_ratio
                })),
                false,
            ),
            None => BackendResult::failed(cmd, "无法读取物理内存状态（GlobalMemoryStatusEx 失败）。"),
        },
        "system.memory.purge" => {
            ctx.report_progress("正在清空待备内存列表…", Some(30), "memory.purge");
            let (ok, msg, freed) = purge_standby_list();
            let dto = json!({
                "success": ok,
                "message": msg,
                "freedBytes": freed
            });
            if ok {
                BackendResult::ok(cmd, msg, Some(dto), false)
            } else {
                BackendResult::failed(cmd, msg)
            }
        }
        "system.optimize.run" => {
            let ult = ctx.args.get("ultimatePower").and_then(Value::as_bool).unwrap_or(false);
            let mouse = ctx
                .args
                .get("disableMouseAcceleration")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let purge = ctx
                .args
                .get("purgeStandbyList")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if !ult && !mouse && !purge {
                return BackendResult::failed(cmd, "未选择任何优化步骤，已拒绝。");
            }
            let mut applied = Vec::new();
            let mut failures = Vec::new();
            let mut reclaimed_mb = 0.0f64;
            if ult {
                let r = set_power_scheme(ULTIMATE_TEMPLATE_GUID);
                if r.success {
                    applied.push("电源计划 → 卓越性能".to_string());
                } else {
                    failures.push(format!("电源计划：{}", r.message));
                }
            }
            if mouse {
                let r = apply_system_tweak("MouseAccelerationOff", false);
                if r.success {
                    applied.push("鼠标加速已关闭".to_string());
                } else {
                    failures.push(format!("鼠标加速：{}", r.message));
                }
            }
            if purge {
                let (ok, msg, freed) = purge_standby_list();
                if ok {
                    reclaimed_mb += (freed.max(0) as f64) / (1024.0 * 1024.0);
                    applied.push("清空待备内存列表".to_string());
                } else {
                    failures.push(format!("内存整理：{msg}"));
                }
            }
            let report = json!({
                "appliedSteps": applied,
                "reclaimedMemoryMb": reclaimed_mb
            });
            if failures.is_empty() {
                BackendResult::ok(cmd, format!("优化完成，执行 {} 步。", applied.len()), Some(report), false)
            } else if !applied.is_empty() {
                BackendResult::partial(
                    cmd,
                    format!("部分完成 {} 步，失败 {} 步。", applied.len(), failures.len()),
                    Vec::new(),
                    Some(report),
                    false,
                    false,
                )
            } else {
                BackendResult::failed(cmd, format!("优化未完成：{}", failures.join("；")))
            }
        }
        "system.processes.scan" => BackendResult::ok(
            cmd,
            "已扫描后台进程。",
            Some(Value::Array(scan_background_processes())),
            false,
        ),
        "system.processes.kill" => {
            let report = apply_process_maintenance(ctx, &ctx.args, false);
            wrap_process_report(cmd, report, false)
        }
        "system.processes.trim" => {
            let report = apply_process_maintenance(ctx, &ctx.args, true);
            wrap_process_report(cmd, report, true)
        }
        _ => BackendResult::failed(cmd, format!("未知系统维护命令：{cmd}")),
    }
}

fn wrap_process_report(cmd: &str, report: Value, trim: bool) -> BackendResult {
    let arr = report
        .get("items")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let cancelled = report
        .get("cancelled")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let completed = arr
        .iter()
        .filter(|i| i.get("status").and_then(Value::as_str) == Some("ok"))
        .count();
    let unknown = arr
        .iter()
        .any(|i| i.get("status").and_then(Value::as_str) == Some("unknown"));
    let all_ok = !arr.is_empty() && completed == arr.len();
    let mut msg = format!(
        "完成 {completed}/{} 项{}",
        arr.len(),
        if cancelled { "，后续已取消。" } else { "。" }
    );
    if !trim {
        msg.push_str("结束进程的内存量为原工作集估算。");
    }
    let items: Vec<BackendResultItem> = arr
        .iter()
        .map(|i| BackendResultItem {
            id: i.get("pid").and_then(Value::as_i64).unwrap_or(0).to_string(),
            status: i
                .get("status")
                .and_then(Value::as_str)
                .unwrap_or("failed")
                .to_string(),
            message: i
                .get("message")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
        })
        .collect();
    if completed == 0 && !unknown {
        let mut r = if cancelled {
            BackendResult::cancelled(cmd, msg, items)
        } else {
            let mut f = BackendResult::failed(cmd, msg);
            f.items = items;
            f
        };
        r.data = Some(report);
        r
    } else if !cancelled && all_ok {
        BackendResult::ok(cmd, msg, Some(report), false)
    } else {
        BackendResult::partial(cmd, msg, items, Some(report), false, unknown)
    }
}

fn on_stopping() -> OperationResult {
    if OWNS_DEFENDER_CLEANUP.load(Ordering::Acquire)
        && (has_defender_pending_session() || has_defender_in_memory_report())
    {
        let not_started = AWAITING_FIRST_BATCH_WRITE.load(Ordering::Acquire);
        let res = defender_post_apply(not_started);
        let ok = res
            .get("cleanupSucceeded")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let msg = res
            .get("message")
            .and_then(Value::as_str)
            .filter(|s| !s.trim().is_empty())
            .unwrap_or("Defender 会话收尾已完成。")
            .to_string();
        if ok {
            OWNS_DEFENDER_CLEANUP.store(false, Ordering::Release);
            AWAITING_FIRST_BATCH_WRITE.store(false, Ordering::Release);
            OperationResult::ok(msg)
        } else {
            OperationResult::fail(msg)
        }
    } else {
        OperationResult::ok("本会话无 Defender 恢复责任。")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wrap_op_never_maps_requires_reboot_to_pending_restore() {
        let res = wrap_op(
            "system.pagefile.custom",
            OperationResult::ok_reboot("重启后生效"),
        );
        assert_eq!(res.status, "ok");
        assert!(!res.pending_restore);
        assert_eq!(
            res.data
                .as_ref()
                .and_then(|d| d.get("requiresReboot"))
                .and_then(Value::as_bool),
            Some(true)
        );
    }

    #[test]
    fn wrap_process_report_flags_unknown_for_review() {
        let report = json!({
            "items": [
                { "pid": 1234, "status": "unknown", "message": "未确认退出", "memoryMb": 0.0 }
            ],
            "cancelled": false
        });
        let res = wrap_process_report("system.processes.kill", report, false);
        assert_eq!(res.status, "partial");
        assert!(res.requires_review);
        assert!(res.data.is_some());

        let ok_report = json!({
            "items": [
                { "pid": 1234, "status": "ok", "message": "已结束", "memoryMb": 64.0 }
            ],
            "cancelled": false
        });
        let res_ok = wrap_process_report("system.processes.kill", ok_report, false);
        assert_eq!(res_ok.status, "ok");
        assert!(!res_ok.requires_review);
    }

    #[test]
    fn parse_i32_strict_rejects_64bit_wrap() {
        let wrapped_pagefile = (1i64 << 32) | 16384;
        let wrapped_hetero = (1i64 << 32) | 2;
        assert!(parse_i32_strict(Some(&json!(wrapped_pagefile)), "minMb").is_err());
        assert!(parse_i32_strict(Some(&json!(wrapped_hetero)), "acValue").is_err());
        assert!(parse_i32_strict(None, "minMb").is_err());
        assert_eq!(parse_i32_strict(Some(&json!(16384)), "minMb").unwrap(), 16384);
        assert_eq!(parse_i32_strict(Some(&json!(0)), "acValue").unwrap(), 0);
    }
}

fn parse_i32_strict(v: Option<&Value>, name: &str) -> Result<i32, String> {
    let Some(raw) = v else {
        return Err(format!("缺少整数参数 {name}。"));
    };
    let Some(n) = raw.as_i64() else {
        return Err(format!("参数 {name} 必须是整数。"));
    };
    i32::try_from(n).map_err(|_| format!("参数 {name} 超出 32 位有符号整数范围。"))
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut options = BackendHostOptions::new(system_module_spec());
    options.capabilities = CapabilityVersions {
        game_installation_scope_version: 1,
        manual_asd_version: 1,
        clock_environment_version: 4,
        nv_display_container_version: 4,
        ..Default::default()
    };
    options.on_stopping = Some(Box::new(on_stopping));
    let spec = system_module_spec();
    for cmd in spec.commands {
        options.register(cmd, dispatch);
    }
    let code = run_backend_host(options, &args);
    std::process::exit(code);
}
