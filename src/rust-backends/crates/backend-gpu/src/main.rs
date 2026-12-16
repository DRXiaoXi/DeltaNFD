#![windows_subsystem = "windows"]

mod nv_container;
mod nvapi;
mod spoof;

use delta_v1_backend_sdk::{
    gpu_module_spec, run_backend_host, BackendHostOptions, BackendResult, CapabilityVersions,
};
use serde_json::{json, Map, Value};

fn op_value(ok: bool, msg: &str, requires_reboot: bool, outcome_unknown: bool) -> Value {
    json!({
        "success": ok,
        "isPartial": false,
        "requiresReboot": requires_reboot,
        "outcomeUnknown": outcome_unknown,
        "message": msg,
    })
}

fn wrap_setting_save(code: &str, ok: bool, outcome_unknown: bool, msg: String) -> BackendResult {
    let data = op_value(ok, &msg, false, outcome_unknown);
    if outcome_unknown {
        BackendResult::partial(code, msg, vec![], Some(data), false, true)
    } else if ok {
        BackendResult::ok(code, msg, Some(data), false)
    } else {
        let mut r = BackendResult::failed(code, msg);
        r.data = Some(data);
        r
    }
}

fn build_spoof_reconcile_snapshot() -> Value {
    let adapters = spoof::get_adapters();
    let invalidations = spoof::check_invalidation();
    let items: Vec<Value> = adapters
        .iter()
        .map(|a| {
            json!({
                "id": a.registry_path,
                "kind": "adapter",
                "state": if a.is_masked { format!("已伪装：{}", a.display_name) } else { format!("原始：{}", a.display_name) },
                "hasBackup": a.has_backup,
                "detail": a.device_desc,
            })
        })
        .collect();
    let masked = adapters.iter().filter(|a| a.is_masked).count();
    let backed = adapters.iter().filter(|a| a.has_backup).count();
    let summary = format!(
        "显示适配器 {} 个：{masked} 个处于伪装状态，{backed} 个有可恢复原值；伪装失效检测 {} 项。",
        adapters.len(),
        invalidations.len()
    );
    json!({
        "module": "gpu",
        "summary": summary,
        "complete": true,
        "items": items,
        "recoveryScopes": [{
            "id": "spoof",
            "description": "恢复显卡原始型号（需注销或重启生效）",
            "available": backed > 0,
            "reason": if backed > 0 { "" } else { "没有可恢复的原值备份。" },
            "affectedCount": backed,
            "fingerprint": null
        }]
    })
}

fn main() {
    let mut opts = BackendHostOptions::new(gpu_module_spec());
    opts.capabilities = CapabilityVersions {
        nv_settings_save_version: 1,
        nv_display_container_version: 1,
        ..Default::default()
    };

    // 1. gpu.spoof.status
    opts.register("gpu.spoof.status", |ctx| {
        ctx.report_progress("正在枚举显示适配器…", None, "adapters");
        let adapters = spoof::get_adapters();
        let msg = format!("发现 {} 个显示适配器。", adapters.len());
        BackendResult::ok("gpu.spoof.status", msg, serde_json::to_value(&adapters).ok(), false)
    });

    // 2. gpu.spoof.apply
    opts.register("gpu.spoof.apply", |ctx| {
        let path = ctx.arg_str("registryPath");
        let fake = ctx.arg_str("fakeName");
        if path.trim().is_empty() {
            return BackendResult::failed("gpu.spoof.apply", "缺少 registryPath。");
        }
        ctx.report_progress("正在写入伪装型号…", None, "spoof");
        let (ok, reboot, msg) = spoof::spoof_by_path(path, fake);
        let data = op_value(ok, &msg, reboot, false);
        if ok {
            BackendResult::ok("gpu.spoof.apply", msg, Some(data), false)
        } else {
            BackendResult::failed("gpu.spoof.apply", msg)
        }
    });

    // 3. gpu.spoof.restore
    opts.register("gpu.spoof.restore", |ctx| {
        let path = ctx.arg_str("registryPath");
        if path.trim().is_empty() {
            return BackendResult::failed("gpu.spoof.restore", "缺少 registryPath。");
        }
        ctx.report_progress("正在恢复原始型号…", None, "restore");
        let (ok, reboot, msg) = spoof::restore_by_path(path);
        let data = op_value(ok, &msg, reboot, false);
        if ok {
            BackendResult::ok("gpu.spoof.restore", msg, Some(data), false)
        } else {
            BackendResult::failed("gpu.spoof.restore", msg)
        }
    });

    // 4. gpu.spoof.driver-name.preview
    opts.register("gpu.spoof.driver-name.preview", |ctx| {
        let path = ctx.arg_str("registryPath");
        match spoof::preview_driver_name(path) {
            Ok(preview) => BackendResult::ok(
                &ctx.command,
                "已核验当前驱动型号。",
                serde_json::to_value(&preview).ok(),
                false,
            ),
            Err(e) => BackendResult::failed(&ctx.command, e),
        }
    });

    // 5. gpu.spoof.driver-name.restore
    opts.register("gpu.spoof.driver-name.restore", |ctx| {
        let path = ctx.arg_str("registryPath");
        let fp = ctx.arg_str("fingerprint");
        let (ok, unknown, msg) = spoof::restore_driver_name(path, fp);
        let data = op_value(ok, &msg, ok, unknown);
        if ok {
            BackendResult::ok(&ctx.command, msg, Some(data), unknown)
        } else {
            let mut r = BackendResult::failed(&ctx.command, msg);
            r.pending_restore = unknown;
            r.data = Some(data);
            r
        }
    });

    // 6. gpu.spoof.reload
    opts.register("gpu.spoof.reload", |ctx| {
        let inst = ctx.arg_str("instanceId");
        if inst.trim().is_empty() {
            return BackendResult::failed("gpu.spoof.reload", "缺少 instanceId（请由注册表路径解析后传入）。");
        }
        ctx.report_progress("正在重载显卡设备…", None, "reload");
        let (ok, msg) = spoof::reload_device_native(inst);
        let data = op_value(ok, &msg, false, false);
        if ok {
            BackendResult::ok("gpu.spoof.reload", msg, Some(data), false)
        } else {
            BackendResult::failed("gpu.spoof.reload", msg)
        }
    });

    // 7. gpu.watch.evaluate
    opts.register("gpu.watch.evaluate", |_| {
        let list = spoof::check_invalidation();
        let msg = format!("检测到 {} 项伪装失效。", list.len());
        BackendResult::ok("gpu.watch.evaluate", msg, serde_json::to_value(&list).ok(), false)
    });

    // 8. gpu.driver.status
    opts.register("gpu.driver.status", |_| {
        let env = nvapi::get_environment();
        let is_nv = env.get("isNvidia").and_then(Value::as_bool).unwrap_or(false);
        let msg = if is_nv {
            "已检测到 NVIDIA 环境。"
        } else {
            "未检测到 NVIDIA 显卡。"
        };
        BackendResult::ok("gpu.driver.status", msg, Some(env), false)
    });

    // 9. gpu.driver.read
    opts.register("gpu.driver.read", |ctx| {
        let requested_ids: Vec<u32> = ctx
            .args
            .get("ids")
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(|v| v.as_u64().map(|x| x as u32)).collect())
            .unwrap_or_default();
        let Some(values) = nvapi::read_game_settings() else {
            return BackendResult::ok(
                "gpu.driver.read",
                "未读取到驱动配置（目标 EXE 不可用或无覆盖）。",
                None,
                false,
            );
        };
        let mut wire = Map::new();
        for (k, (has_ovr, val)) in values {
            if requested_ids.is_empty() || requested_ids.contains(&k) {
                wire.insert(
                    format!("{k:08X}"),
                    json!({ "hasOverride": has_ovr, "value": val }),
                );
            }
        }
        let msg = format!("读取到 {} 项覆盖状态。", wire.len());
        BackendResult::ok("gpu.driver.read", msg, Some(Value::Object(wire)), false)
    });

    // 10. gpu.driver.apply
    opts.register("gpu.driver.apply", |ctx| {
        let changes: Vec<(u32, Option<u32>)> = ctx
            .args
            .get("changes")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(|item| {
                        let id = item.get("id")?.as_u64()? as u32;
                        let val = item.get("value").and_then(Value::as_u64).map(|x| x as u32);
                        Some((id, val))
                    })
                    .collect()
            })
            .unwrap_or_default();
        if changes.is_empty() {
            return BackendResult::failed("gpu.driver.apply", "没有要应用的设置。");
        }
        let accepted = ctx.arg_bool("rebarWarningAccepted", false);
        ctx.report_progress("正在写入驱动设置…", None, "driver");
        let (ok, unknown, msg) = nvapi::apply_game_settings(&changes, accepted);
        wrap_setting_save("gpu.driver.apply", ok, unknown, msg)
    });

    // 11. gpu.driver.restore
    opts.register("gpu.driver.restore", |ctx| {
        let ids: Vec<u32> = ctx
            .args
            .get("ids")
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(|v| v.as_u64().map(|x| x as u32)).collect())
            .unwrap_or_default();
        if ids.is_empty() {
            return BackendResult::failed("gpu.driver.restore", "没有要恢复的设置。");
        }
        ctx.report_progress("正在恢复驱动设置…", None, "driver-restore");
        let changes: Vec<(u32, Option<u32>)> = ids.into_iter().map(|id| (id, None)).collect();
        let (ok, unknown, msg) = nvapi::apply_game_settings(&changes, true);
        wrap_setting_save("gpu.driver.restore", ok, unknown, msg)
    });

    // 12. gpu.driver.profile-reset
    opts.register("gpu.driver.profile-reset", |ctx| {
        ctx.report_progress("正在备份并重置三角洲驱动配置…", None, "profile-reset");
        let (ok, unknown, msg) = nvapi::reset_delta_profile();
        wrap_setting_save(&ctx.command, ok, unknown, msg)
    });

    // 13. gpu.driver.lock
    opts.register("gpu.driver.lock", |ctx| {
        let ro = ctx.arg_bool("readOnly", false);
        ctx.report_progress(
            if ro {
                "正在锁定驱动配置数据库…"
            } else {
                "正在解除只读锁定…"
            },
            None,
            "driver-lock",
        );
        let (ok, msg) = nvapi::set_drs_files_readonly(ro);
        let data = op_value(ok, &msg, false, false);
        if ok {
            BackendResult::ok("gpu.driver.lock", msg, Some(data), false)
        } else {
            BackendResult::failed("gpu.driver.lock", msg)
        }
    });

    // 14. gpu.dlss-indicator.set
    opts.register("gpu.dlss-indicator.set", |ctx| {
        let enabled = ctx.arg_bool("enabled", false);
        ctx.report_progress("正在保存 DLSS 指示器…", None, "dlss-indicator");
        let (ok, unknown, msg) = nvapi::set_dlss_indicator(enabled);
        wrap_setting_save(&ctx.command, ok, unknown, msg)
    });

    // 15. gpu.nv-display-container.status
    opts.register("gpu.nv-display-container.status", |ctx| {
        let (st, _) = nv_container::inspect_status();
        BackendResult::ok(&ctx.command, st.detail.clone(), serde_json::to_value(&st).ok(), false)
    });

    // 16. gpu.nv-display-container.change
    opts.register("gpu.nv-display-container.change", |ctx| {
        let restore = ctx.arg_bool("restore", false);
        let fp = ctx.arg_str("fingerprint");
        ctx.report_progress("正在核验显示容器服务…", None, "nv-display-container");
        let (ok, unknown, msg) = nv_container::change_container(restore, fp);
        wrap_setting_save(&ctx.command, ok, unknown, msg)
    });

    // 17. gpu.shader-cache.apply
    opts.register("gpu.shader-cache.apply", |ctx| {
        let scope = ctx.arg_str("scope");
        let val = ctx.args.get("value").and_then(Value::as_u64).map(|x| x as u32);
        let (ok, unknown, msg) = nvapi::set_shader_cache_size(scope, val);
        let data = op_value(ok, &msg, false, unknown);
        if ok {
            BackendResult::ok(&ctx.command, msg, Some(data), unknown)
        } else {
            let mut r = BackendResult::failed(&ctx.command, msg);
            r.pending_restore = unknown;
            r.data = Some(data);
            r
        }
    });

    // 18. gpu.reconcile
    opts.register("gpu.reconcile", |ctx| {
        ctx.report_progress("正在只读核对显卡状态…", None, "reconcile");
        let scope = ctx.arg_str("scope");
        let snapshot = match scope {
            "dlss-indicator" => {
                let (_, can_set, detail, _) = nvapi::read_dlss_indicator();
                json!({
                    "module": "gpu",
                    "summary": format!("DLSS 指示器（整机）：{detail}"),
                    "complete": can_set,
                    "items": [{ "id": "dlss-indicator", "kind": "driver-setting", "state": detail, "hasBackup": false, "detail": "" }],
                    "recoveryScopes": []
                })
            }
            "nv-display-container" => nv_container::reconcile_snapshot(),
            "driver-settings" => {
                let values = nvapi::read_game_settings();
                let items: Vec<Value> = nvapi::MANAGED_CATALOG_IDS
                    .iter()
                    .map(|&id| {
                        let st = match values.as_ref().and_then(|m| m.get(&id)) {
                            Some(&(true, v)) => format!("覆盖值 0x{v:08X}"),
                            Some(&(false, _)) => "驱动默认（无覆盖）".to_string(),
                            None => "未读取".to_string(),
                        };
                        json!({
                            "id": format!("{id:08X}"),
                            "kind": "driver-setting",
                            "state": st,
                            "hasBackup": false,
                            "detail": format!("0x{id:08X}")
                        })
                    })
                    .collect();
                json!({
                    "module": "gpu",
                    "summary": "驱动设置只读核对（不代表已应用或还原）",
                    "complete": values.as_ref().map(|m| m.len()) == Some(nvapi::MANAGED_CATALOG_IDS.len()),
                    "items": items,
                    "recoveryScopes": []
                })
            }
            _ => build_spoof_reconcile_snapshot(),
        };
        let summary = snapshot
            .get("summary")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        BackendResult::ok("gpu.reconcile", summary, Some(snapshot), false)
    });

    // 19. gpu.recover
    opts.register("gpu.recover", |ctx| {
        let scope = ctx.arg_str("scope").trim().to_ascii_lowercase();
        if scope != "spoof" {
            return BackendResult::failed(
                "gpu.recover",
                format!("未知恢复范围“{}”，已拒绝执行。", ctx.arg_str("scope")),
            );
        }
        ctx.report_progress("正在按备份恢复显卡原始型号…", None, "recover");
        let targets: Vec<_> = spoof::get_adapters()
            .into_iter()
            .filter(|a| a.has_backup)
            .collect();
        let mut msgs = Vec::new();
        let mut ok = true;
        for a in &targets {
            let (r_ok, _, r_msg) = spoof::restore_by_path(&a.registry_path);
            msgs.push(format!("{}：{r_msg}", a.display_name));
            if !r_ok {
                ok = false;
            }
        }
        if targets.is_empty() {
            msgs.push("没有需要恢复的显卡伪装（无可信原值备份）。".to_string());
        }
        let snapshot = build_spoof_reconcile_snapshot();
        let still_masked = snapshot
            .get("items")
            .and_then(Value::as_array)
            .is_some_and(|arr| {
                arr.iter().any(|i| {
                    i.get("kind").and_then(Value::as_str) == Some("adapter")
                        && i.get("state")
                            .and_then(Value::as_str)
                            .is_some_and(|s| s.starts_with("已伪装"))
                })
            });
        let verified = ok && !still_masked;
        let tail = if verified {
            "复核通过：已恢复原始型号（注销或重启后生效）。"
        } else {
            "复核未通过，保留阻塞与原始证据。"
        };
        let message = format!("{}{tail}", msgs.join("；"));
        BackendResult::ok(
            "gpu.recover",
            message.clone(),
            Some(json!({
                "scope": "spoof",
                "success": ok,
                "verified": verified,
                "message": message,
                "verifiedSnapshot": snapshot
            })),
            false,
        )
    });

    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = run_backend_host(opts, &args);
    std::process::exit(code);
}
