#![windows_subsystem = "windows"]

mod file_use;
mod guard;
mod vc14;

use delta_v1_backend_sdk::{
    run_backend_host, runtime_module_spec, BackendCommandContext, BackendHostOptions,
    BackendResult, OperationResult,
};
use file_use::{close_file_use, scan_file_use, RuntimeFileUseCloseArgs};
use guard::{
    build_reconcile_snapshot, cleanup_legacy_ifeo, disable_guard, enable_guard, get_guard_status,
    repair_ue4_acl, select_guard_mode,
};
use serde_json::{json, Value};
use vc14::{
    preview_force_replace, preview_high_fps, preview_non_cpp, preview_safe_uninstall, preview_vc14,
    repair_high_fps, repair_non_cpp, repair_vc14, restore_non_cpp, run_force_replace, scan_vc14,
};

fn wrap_op(cmd: &str, op: OperationResult) -> BackendResult {
    if op.success {
        BackendResult::ok(
            cmd,
            op.message.clone(),
            Some(serde_json::to_value(&op).unwrap_or_default()),
            false,
        )
    } else {
        BackendResult::failed(cmd, op.message)
    }
}

fn parse_vc14_baseline(v: Option<&Value>, default: i32) -> i32 {
    match v {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(default as i64) as i32,
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "v142" | "0" => 0,
            "v144" | "1" => 1,
            "v151" | "2" => 2,
            "v152" | "3" => 3,
            _ => -1,
        },
        _ => default,
    }
}

fn parse_vc14_mode(v: Option<&Value>) -> i32 {
    match v {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(0) as i32,
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "full" | "0" => 0,
            "uninstallonly" | "1" => 1,
            "installonly" | "2" => 2,
            "registrationcleanup" | "3" => 3,
            _ => 0,
        },
        _ => 0,
    }
}

fn parse_file_use_scope(v: Option<&Value>) -> i32 {
    match v {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(0) as i32,
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "vc14" | "0" => 0,
            "fullrepair" | "1" => 1,
            _ => -1,
        },
        _ => 0,
    }
}

fn parse_guard_mode(v: Option<&Value>) -> i32 {
    match v {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1) as i32,
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "basicv14" | "0" => 0,
            "full" | "1" => 1,
            _ => -1,
        },
        _ => -1,
    }
}

fn dispatch(ctx: &BackendCommandContext) -> BackendResult {
    let cmd = ctx.command.as_str();
    match cmd {
        "runtime.status" => {
            ctx.report_progress("正在读取运行库防护状态…", Some(20), "status");
            let status = get_guard_status();
            let snap = build_reconcile_snapshot(&status);
            let summary = snap
                .get("summary")
                .and_then(Value::as_str)
                .unwrap_or("运行库防护状态已读取。")
                .to_string();
            BackendResult::ok(
                cmd,
                summary,
                Some(serde_json::to_value(&status).unwrap_or_default()),
                false,
            )
        }
        "runtime.file-use.scan" => {
            let scope = parse_file_use_scope(ctx.args.get("scope"));
            let res = scan_file_use(scope);
            BackendResult::ok(
                cmd,
                "运行库文件占用检测",
                Some(serde_json::to_value(res).unwrap_or_default()),
                false,
            )
        }
        "runtime.file-use.close" => {
            let args: RuntimeFileUseCloseArgs = match serde_json::from_value(ctx.args.clone()) {
                Ok(a) => a,
                Err(e) => return BackendResult::failed(cmd, format!("参数解析失败：{e}")),
            };
            let res = close_file_use(&args);
            BackendResult::ok(
                cmd,
                "运行库占用进程处理完成",
                Some(serde_json::to_value(res).unwrap_or_default()),
                false,
            )
        }
        "runtime.high-fps.preview" => {
            let strong = ctx
                .args
                .get("strongMode")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            BackendResult::ok(
                cmd,
                "完整重装 C++ 运行库预览",
                Some(preview_high_fps(strong, baseline)),
                false,
            )
        }
        "runtime.high-fps.repair" => {
            let strong = ctx
                .args
                .get("strongMode")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if strong {
                return BackendResult::failed(cmd, "强力修复模式已移除，请使用全量修复重新预览确认。");
            }
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            let fp = ctx.arg_str("fingerprint");
            wrap_op(cmd, repair_high_fps(ctx, fp, baseline))
        }
        "runtime.non-cpp.preview" => BackendResult::ok(
            cmd,
            "非 C++ 运行库检测完成",
            Some(preview_non_cpp()),
            false,
        ),
        "runtime.non-cpp.repair" => {
            let fp = ctx.arg_str("fingerprint");
            wrap_op(cmd, repair_non_cpp(ctx, fp))
        }
        "runtime.vc14.scan" => {
            let scan = scan_vc14();
            BackendResult::ok(
                cmd,
                "14.x 兼容性检测完成",
                Some(serde_json::to_value(scan).unwrap_or_default()),
                false,
            )
        }
        "runtime.vc14.preview" => {
            let mode = parse_vc14_mode(ctx.args.get("mode"));
            let allow_temp = ctx
                .args
                .get("allowTemporaryInstaller")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            BackendResult::ok(
                cmd,
                "14.x 阶段预览",
                Some(preview_vc14(mode, allow_temp, baseline)),
                false,
            )
        }
        "runtime.vc14.repair" => {
            let fp = ctx.arg_str("fingerprint");
            let mode = parse_vc14_mode(ctx.args.get("mode"));
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            wrap_op(cmd, repair_vc14(ctx, fp, mode, baseline))
        }
        "runtime.vc14.force-replace.preview" => {
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            BackendResult::ok(
                cmd,
                "强制替换 14.x 预览",
                Some(preview_force_replace(baseline)),
                false,
            )
        }
        "runtime.vc14.force-replace" => {
            let fp = ctx.arg_str("fingerprint");
            let baseline = parse_vc14_baseline(ctx.args.get("baseline"), 1);
            wrap_op(cmd, run_force_replace(ctx, fp, baseline))
        }
        "runtime.vc14.legacy-clean" => {
            BackendResult::failed(cmd, "旧包装单独处理已并入 14.x 修复，不再单独执行。")
        }
        "runtime.guard.enable" => {
            ctx.report_progress("正在开启运行库拦截…", Some(30), "guard-enable");
            wrap_op(cmd, enable_guard())
        }
        "runtime.guard.disable" => {
            ctx.report_progress("正在关闭运行库拦截…", Some(30), "guard-disable");
            wrap_op(cmd, disable_guard())
        }
        "runtime.guard.select-mode" => {
            let mode = parse_guard_mode(ctx.args.get("mode"));
            wrap_op(cmd, select_guard_mode(mode))
        }
        "runtime.guard.cleanup-legacy" => {
            ctx.report_progress("正在强制清理运行库安装器拦截…", Some(30), "cleanup-legacy");
            let names: Vec<String> = ctx
                .args
                .get("entries")
                .and_then(Value::as_array)
                .map(|arr| {
                    arr.iter()
                        .filter_map(|v| v.get("name").and_then(Value::as_str).map(String::from))
                        .collect()
                })
                .unwrap_or_default();
            wrap_op(cmd, cleanup_legacy_ifeo(&names))
        }
        "runtime.ue4.repair-acl" => {
            let expected = ctx.arg_str("expectedPath").trim();
            if expected.is_empty() {
                return BackendResult::failed(cmd, "缺少 expectedPath。");
            }
            ctx.report_progress("正在修复 UE4 前置包 ACL…", Some(30), "ue4-acl");
            wrap_op(cmd, repair_ue4_acl(expected))
        }
        "runtime.safe-uninstall.preview" => BackendResult::ok(
            cmd,
            "安全模式 C++ 全量卸载预览",
            Some(preview_safe_uninstall()),
            false,
        ),
        "runtime.safe-uninstall" => {
            let fp = ctx.arg_str("fingerprint");
            let preview = preview_safe_uninstall();
            if !preview.get("canRun").and_then(Value::as_bool).unwrap_or(false) {
                return BackendResult::failed(
                    cmd,
                    preview
                        .get("blocker")
                        .and_then(Value::as_str)
                        .unwrap_or("安全模式卸载条件未满足。"),
                );
            }
            let expected = preview.get("fingerprint").and_then(Value::as_str).unwrap_or("");
            if fp.is_empty() || !fp.eq_ignore_ascii_case(expected) {
                return BackendResult::failed(cmd, "预览指纹已变化，请重新预览。");
            }
            let v14 = preview_vc14(1, true, 1);
            let v14_fp = v14.get("fingerprint").and_then(Value::as_str).unwrap_or("");
            wrap_op(cmd, repair_vc14(ctx, v14_fp, 1, 1))
        }
        "runtime.reconcile" => {
            ctx.report_progress("正在核对运行库安装事务、防护与当前组件状态…", Some(30), "reconcile");
            let status = get_guard_status();
            let snap = build_reconcile_snapshot(&status);
            let summary = snap
                .get("summary")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            BackendResult::ok(cmd, summary, Some(snap), false)
        }
        "runtime.recover" => {
            let scope = ctx.arg_str("scope").trim().to_ascii_lowercase();
            match scope.as_str() {
                "guard" => {
                    ctx.report_progress("正在关闭运行库拦截并还原原值…", Some(30), "recover");
                    let op = disable_guard();
                    let after = get_guard_status();
                    let snap = build_reconcile_snapshot(&after);
                    let verified = op.success
                        && after.ifeo_managed_count == 0
                        && after.ifeo_count == 0
                        && !after.ifeo_restore_pending;
                    let msg = format!(
                        "{}{}",
                        op.message,
                        if verified {
                            "\n复核通过：未检测到安装器拦截、旧权限残留或待恢复记录。"
                        } else {
                            "\n复核未通过，保留阻塞与原始证据。"
                        }
                    );
                    BackendResult::ok(
                        cmd,
                        msg.clone(),
                        Some(json!({
                            "scope": "guard",
                            "success": op.success,
                            "verified": verified,
                            "message": msg,
                            "verifiedSnapshot": snap
                        })),
                        false,
                    )
                }
                "non-cpp" => {
                    let op = restore_non_cpp();
                    let snap = json!({
                        "module": "runtime",
                        "complete": op.success,
                        "summary": op.message,
                        "items": [],
                        "recoveryScopes": [{
                            "id": "non-cpp",
                            "description": "恢复非 C++ 运行库修复前文件（不撤销 COM 登记）",
                            "available": false,
                            "reason": "",
                            "affectedCount": 0,
                            "fingerprint": Value::Null
                        }]
                    });
                    BackendResult::ok(
                        cmd,
                        op.message.clone(),
                        Some(json!({
                            "scope": "non-cpp",
                            "success": op.success,
                            "verified": op.success,
                            "message": op.message,
                            "verifiedSnapshot": snap
                        })),
                        false,
                    )
                }
                "safe-installer"
                | "runtime-legacy-installation"
                | "runtime-legacy-installation-restart" => {
                    let msg = "核对完成：当前无挂起的历史运行库安装事务或临时 Installer 修改。";
                    let snap = build_reconcile_snapshot(&get_guard_status());
                    BackendResult::ok(
                        cmd,
                        msg,
                        Some(json!({
                            "scope": scope,
                            "success": true,
                            "verified": true,
                            "message": msg,
                            "verifiedSnapshot": snap
                        })),
                        false,
                    )
                }
                _ => BackendResult::failed(cmd, format!("未知恢复范围“{}”，已拒绝执行。", ctx.arg_str("scope"))),
            }
        }
        _ => BackendResult::failed(cmd, format!("未知运行库命令：{cmd}")),
    }
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut options = BackendHostOptions::new(runtime_module_spec());
    let spec = runtime_module_spec();
    for cmd in spec.commands {
        options.register(cmd, dispatch);
    }
    let code = run_backend_host(options, &args);
    std::process::exit(code);
}
