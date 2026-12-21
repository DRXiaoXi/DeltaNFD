#![windows_subsystem = "windows"]

mod engine;
mod topology;
mod tweaks;
mod win_proc;

use delta_v1_backend_sdk::{
    cpuframe_module_spec, run_backend_host, BackendHostOptions, BackendResult, BackendStatus,
    OperationResult,
};
use engine::CpuFrameEngine;
use serde_json::{json, Value};
use std::sync::Arc;
use tweaks::{CpuFrameTempArgs, FrameIncompletePowerBackup};

fn wrap_op(command: &str, ok: bool, msg: String, requires_reboot: bool, is_partial: bool) -> BackendResult {
    let text = if msg.is_empty() {
        if ok { "操作已完成。" } else { "操作失败。" }.to_string()
    } else {
        msg
    };
    let mut op = if ok {
        OperationResult::ok(text)
    } else {
        OperationResult::fail(text)
    };
    op.requires_reboot = requires_reboot;
    op.is_partial = is_partial;
    op.into_backend_result(command)
}

fn main() {
    let mut opts = BackendHostOptions::new(cpuframe_module_spec());
    let engine = CpuFrameEngine::new();

    // Live status heartbeat (both idle and while busy — matching V1 CpuFrameCommands.Options!)
    let eng_status = Arc::clone(&engine);
    opts.status_source = Some(Box::new(move || {
        let snap = eng_status.snapshot();
        Some(BackendStatus::idle(serde_json::to_value(&snap).ok()))
    }));
    opts.status_while_busy = true;

    let eng_stop = Arc::clone(&engine);
    opts.on_stopping = Some(Box::new(move || {
        if eng_stop.is_session_modified() {
            let (ok, _, msg) = eng_stop.restore_all(|_| {});
            if ok {
                OperationResult::ok(msg)
            } else {
                OperationResult::fail(msg)
            }
        } else {
            let (ok, msg) = eng_stop.stop_monitor();
            if ok {
                OperationResult::ok(msg)
            } else {
                OperationResult::fail(msg)
            }
        }
    }));

    // 1. cpuframe.status
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.status", move |ctx| {
            let snap = e.snapshot();
            let msg = format!(
                "监控{}；游戏{}。",
                if snap.monitor_running { "运行中" } else { "已停止" },
                if snap.game_running { "运行中" } else { "未运行" }
            );
            BackendResult::ok(&ctx.command, msg, serde_json::to_value(&snap).ok(), false)
        });
    }

    // 2. cpuframe.monitor.start
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.monitor.start", move |ctx| {
            e.mark_session_modified();
            let (ok, msg) = e.start_monitor();
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 3. cpuframe.monitor.stop
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.monitor.stop", move |ctx| {
            e.mark_session_modified();
            let (ok, msg) = e.stop_monitor();
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 4. cpuframe.priority.apply
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.priority.apply", move |ctx| {
            e.mark_session_modified();
            let enabled = ctx.arg_bool("enabled", false);
            let (ok, msg) = e.apply_priority(enabled);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 5. cpuframe.affinity.apply
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.affinity.apply", move |ctx| {
            e.mark_session_modified();
            let mask = ctx.args.get("mask").and_then(Value::as_u64).unwrap_or(0);
            let (ok, msg) = e.apply_affinity(mask);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 6. cpuframe.restore
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.restore", move |ctx| {
            ctx.report_progress("正在还原帧格执行状态…", None, "restore");
            let (ok, partial, msg) = e.restore_all(|m| ctx.report_progress(m, None, "restore"));
            wrap_op(&ctx.command, ok, msg, false, partial)
        });
    }

    // 7. cpuframe.dwm.restart
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.dwm.restart", move |ctx| {
            e.mark_session_modified();
            ctx.report_progress("正在重启当前桌面的 DWM 并复查 CPU；屏幕可能短暂闪烁…", None, "dwm");
            let cancel = ctx.cancel_token();
            let (ok, msg) = e.restart_dwm(&cancel);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 8. cpuframe.power.lock
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.power.lock", move |ctx| {
            e.mark_session_modified();
            let enabled = ctx.arg_bool("enabled", false);
            let guid = ctx.arg_str("targetGuid");
            let (ok, msg) = e.set_power_lock(enabled, guid);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 9. cpuframe.power.unlock
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.power.unlock", move |ctx| {
            e.mark_session_modified();
            let (ok, msg) = e.set_power_lock(false, "");
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 10. cpuframe.tweaks.apply
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.tweaks.apply", move |ctx| {
            e.mark_session_modified();
            let args: CpuFrameTempArgs =
                serde_json::from_value(ctx.args.clone()).unwrap_or_default();
            ctx.report_progress("正在应用帧格临时优化…", None, "tweaks.apply");
            let (ok, msg) = e.apply_tweaks(&args);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 11. cpuframe.tweaks.revert
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.tweaks.revert", move |ctx| {
            e.mark_session_modified();
            ctx.report_progress("正在还原帧格临时优化…", None, "tweaks.revert");
            let (ok, msg) = e.revert_tweaks();
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 12. cpuframe.gamepower.apply
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.gamepower.apply", move |ctx| {
            e.mark_session_modified();
            if ctx.arg_bool("coreParking", false) {
                return wrap_op(
                    &ctx.command,
                    false,
                    "核心常驻已移除，请使用新版帧格设置。".to_string(),
                    false,
                    false,
                );
            }
            let eco_qos = ctx.arg_bool("ecoQos", false);
            let (ok, msg) = e.apply_game_power(eco_qos);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 13. cpuframe.memory.clean (compatibility tombstone)
    opts.register("cpuframe.memory.clean", |ctx| {
        wrap_op(
            &ctx.command,
            false,
            "旧帧格内存清理已下线；请使用进程管理中的后台内存回收。".to_string(),
            false,
            false,
        )
    });

    // 14. cpuframe.topology
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.topology", move |ctx| {
            let topo = e.topology();
            let msg = format!(
                "CPU：{}（{} 核 / {} 线程）。",
                topo.cpu_name, topo.physical_cores, topo.logical_processors
            );
            BackendResult::ok(&ctx.command, msg, serde_json::to_value(&topo).ok(), false)
        });
    }

    // 15. cpuframe.affinity.check
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.affinity.check", move |ctx| {
            let mask = ctx.args.get("mask").and_then(Value::as_u64).unwrap_or(0);
            let (ok, reason) = e.can_restore_affinity_rule(mask);
            let msg = if ok {
                "可以安全还原 CPU 亲和性原值。".to_string()
            } else {
                format!("CPU 亲和性归属无法确认：{reason}")
            };
            BackendResult::ok(
                &ctx.command,
                msg,
                Some(json!({ "ok": ok, "reason": reason })),
                false,
            )
        });
    }

    // 16. cpuframe.affinity.pending
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.affinity.pending", move |ctx| {
            let pending = e.has_affinity_pending();
            let msg = if pending {
                "仍有待还原的 CPU 亲和性记录。"
            } else {
                "没有待还原的 CPU 亲和性记录。"
            };
            BackendResult::ok(&ctx.command, msg, Some(json!({ "pending": pending })), false)
        });
    }

    // 17. cpuframe.memorylimit.detect
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.memorylimit.detect", move |ctx| {
            let (detected, removed_mb, raw) = e.detect_mem_limit();
            let msg = if detected {
                format!("检测到 bcdedit removememory 限制 {removed_mb} MB。")
            } else {
                "未检测到 bcdedit removememory 限制。".to_string()
            };
            BackendResult::ok(
                &ctx.command,
                msg,
                Some(json!({ "detected": detected, "removedMb": removed_mb, "rawOutput": raw })),
                false,
            )
        });
    }

    // 18. cpuframe.memorylimit.remove
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.memorylimit.remove", move |ctx| {
            e.mark_session_modified();
            let (ok, reboot, msg) = e.remove_mem_limit();
            wrap_op(&ctx.command, ok, msg, reboot, false)
        });
    }

    // 19. cpuframe.power.incomplete
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.power.incomplete", move |ctx| {
            let list = e.incomplete_power_backups();
            let msg = format!("读取到 {} 条不完整帧格电源备份。", list.len());
            BackendResult::ok(&ctx.command, msg, serde_json::to_value(&list).ok(), false)
        });
    }

    // 20. cpuframe.power.preserve
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.power.preserve", move |ctx| {
            let confirmed: Vec<FrameIncompletePowerBackup> = ctx
                .args
                .get("confirmed")
                .and_then(|v| serde_json::from_value(v.clone()).ok())
                .unwrap_or_default();
            if confirmed.is_empty() {
                return BackendResult::failed(&ctx.command, "缺少确认清单，已拒绝。");
            }
            ctx.report_progress("正在按用户确认归档旧帧格电源记录…", None, "power.preserve");
            let (ok, msg) = e.preserve_power_values(&confirmed);
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    // 21. cpuframe.reconcile
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.reconcile", move |ctx| {
            let snap = e.reconcile();
            let summary = snap
                .get("summary")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            BackendResult::ok(&ctx.command, summary, Some(snap), false)
        });
    }

    // 22. cpuframe.recover
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.recover", move |ctx| {
            let scope = ctx.arg_str("scope");
            if scope.eq_ignore_ascii_case("power-preserve") {
                let confirmed: Vec<FrameIncompletePowerBackup> = ctx
                    .args
                    .get("confirmed")
                    .and_then(|v| serde_json::from_value(v.clone()).ok())
                    .unwrap_or_default();
                if confirmed.is_empty() || confirmed.len() > 3 {
                    return BackendResult::failed(&ctx.command, "缺少有效的电源备份确认清单。");
                }
                let (pok, pmsg) = e.preserve_power_values(&confirmed);
                if !pok {
                    return BackendResult::failed(&ctx.command, pmsg);
                }
                let (rok, mut outcome) = e.recover("all");
                let rmsg = outcome
                    .get("message")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let combined = format!("{pmsg}\n{rmsg}");
                if let Some(obj) = outcome.as_object_mut() {
                    obj.insert("message".to_string(), Value::String(combined.clone()));
                }
                return if rok {
                    BackendResult::ok(&ctx.command, combined, Some(outcome), false)
                } else {
                    let mut r = BackendResult::failed(&ctx.command, combined);
                    r.data = Some(outcome);
                    r
                };
            }
            ctx.report_progress("正在按记录还原帧格执行状态…", None, "recover");
            let (ok, outcome) = e.recover(scope);
            let msg = outcome
                .get("message")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            if ok {
                BackendResult::ok(&ctx.command, msg, Some(outcome), false)
            } else {
                let mut r = BackendResult::failed(&ctx.command, msg);
                r.data = Some(outcome);
                r
            }
        });
    }

    // 23. cpuframe.offline.restore
    {
        let e = Arc::clone(&engine);
        opts.register("cpuframe.offline.restore", move |ctx| {
            let (ok, msg) = e.offline_restore();
            wrap_op(&ctx.command, ok, msg, false, false)
        });
    }

    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = run_backend_host(opts, &args);
    std::process::exit(code);
}
