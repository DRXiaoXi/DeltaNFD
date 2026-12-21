#![windows_subsystem = "windows"]

mod nv_container;
mod nvapi;
mod spoof;

use delta_v1_backend_sdk::{
    gpu_module_spec, run_backend_host, BackendHostOptions, BackendResult, CapabilityVersions,
};
use serde_json::{json, Map, Value};
use std::collections::HashSet;

fn build_spoof_reconcile_snapshot() -> Value {
    let adapters = match spoof::get_adapters() {
        Ok(a) => a,
        Err(e) => {
            return json!({
                "module": "gpu",
                "summary": format!("无法核对显卡伪装状态与备份：{e}"),
                "complete": false,
                "items": [],
                "recoveryScopes": []
            });
        }
    };
    let (invalidations_count, watch_complete, watch_err) = match spoof::check_invalidation() {
        Ok(list) => (list.len(), true, None),
        Err(e) => (0, false, Some(e)),
    };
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
    let mut summary = format!(
        "显示适配器 {} 个：{masked} 个处于伪装状态，{backed} 个有可恢复原值；伪装失效检测 {invalidations_count} 项。",
        adapters.len()
    );
    if let Some(we) = watch_err {
        summary.push_str(&format!("（伪装监测读取异常：{we}）"));
    }
    json!({
        "module": "gpu",
        "summary": summary,
        "complete": watch_complete,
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
    let raw_args: Vec<String> = std::env::args().skip(1).collect();
    let mut opts = BackendHostOptions::new(gpu_module_spec());
    opts.capabilities = CapabilityVersions {
        nv_settings_save_version: 1,
        nv_display_container_version: 1,
        ..Default::default()
    };

    // 1. gpu.spoof.status
    opts.register("gpu.spoof.status", |ctx| {
        ctx.report_progress("正在枚举显示适配器…", None, "adapters");
        match spoof::get_adapters() {
            Ok(adapters) => {
                let msg = format!("发现 {} 个显示适配器。", adapters.len());
                BackendResult::ok(
                    "gpu.spoof.status",
                    msg,
                    serde_json::to_value(&adapters).ok(),
                    false,
                )
            }
            Err(e) => BackendResult::failed("gpu.spoof.status", e),
        }
    });

    // 2. gpu.spoof.apply
    opts.register("gpu.spoof.apply", |ctx| {
        let path = ctx.arg_str("registryPath");
        let fake = ctx.arg_str("fakeName");
        if path.trim().is_empty() {
            return BackendResult::failed("gpu.spoof.apply", "缺少 registryPath。");
        }
        ctx.report_progress("正在写入伪装型号…", None, "spoof");
        spoof::spoof_by_path(path, fake).into_backend_result("gpu.spoof.apply")
    });

    // 3. gpu.spoof.restore
    opts.register("gpu.spoof.restore", |ctx| {
        let path = ctx.arg_str("registryPath");
        if path.trim().is_empty() {
            return BackendResult::failed("gpu.spoof.restore", "缺少 registryPath。");
        }
        ctx.report_progress("正在恢复原始型号…", None, "restore");
        spoof::restore_by_path(path).into_backend_result("gpu.spoof.restore")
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
        spoof::restore_driver_name(path, fp).into_backend_result(&ctx.command)
    });

    // 6. gpu.spoof.reload
    opts.register("gpu.spoof.reload", |ctx| {
        let inst = ctx.arg_str("instanceId");
        if inst.trim().is_empty() {
            return BackendResult::failed(
                "gpu.spoof.reload",
                "缺少 instanceId（请由注册表路径解析后传入）。",
            );
        }
        ctx.report_progress("正在重载显卡设备…", None, "reload");
        let res = spoof::reload_device_native(inst, || ctx.is_cancelled());
        if ctx.is_cancelled() && !res.success {
            return BackendResult::cancelled("gpu.spoof.reload", res.message, vec![]);
        }
        res.into_backend_result("gpu.spoof.reload")
    });

    // 7. gpu.watch.evaluate
    opts.register("gpu.watch.evaluate", |_| match spoof::check_invalidation() {
        Ok(list) => {
            let msg = format!("检测到 {} 项伪装失效。", list.len());
            BackendResult::ok(
                "gpu.watch.evaluate",
                msg,
                serde_json::to_value(&list).ok(),
                false,
            )
        }
        Err(e) => BackendResult::failed("gpu.watch.evaluate", e),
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
        let requested_ids: Vec<u32> = match ctx.args.get("ids") {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(a)) => match parse_u32_id_array(a, false) {
                Ok(ids) => ids,
                Err(e) => return BackendResult::failed("gpu.driver.read", e),
            },
            Some(_) => return BackendResult::failed("gpu.driver.read", "参数 ids 必须是整数数组。"),
        };
        match nvapi::read_game_settings() {
            Err(e) => BackendResult::failed("gpu.driver.read", e),
            Ok(None) => BackendResult::ok(
                "gpu.driver.read",
                "未读取到驱动配置（自定义目标 EXE 不存在）。",
                None,
                false,
            ),
            Ok(Some(values)) => {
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
            }
        }
    });

    // 10. gpu.driver.apply
    opts.register("gpu.driver.apply", |ctx| {
        let changes: Vec<(u32, Option<u32>)> = match ctx.args.get("changes") {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(arr)) => match parse_driver_changes(arr) {
                Ok(c) => c,
                Err(e) => return BackendResult::failed("gpu.driver.apply", e),
            },
            Some(_) => return BackendResult::failed("gpu.driver.apply", "参数 changes 必须是数组。"),
        };
        if changes.is_empty() {
            return BackendResult::failed("gpu.driver.apply", "没有要应用的设置。");
        }
        let accepted = ctx.arg_bool("rebarWarningAccepted", false);
        ctx.report_progress("正在写入驱动设置…", None, "driver");
        nvapi::apply_game_settings(&changes, accepted).into_backend_result("gpu.driver.apply")
    });

    // 11. gpu.driver.restore
    opts.register("gpu.driver.restore", |ctx| {
        let ids: Vec<u32> = match ctx.args.get("ids") {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(a)) => match parse_u32_id_array(a, true) {
                Ok(ids) => ids,
                Err(e) => return BackendResult::failed("gpu.driver.restore", e),
            },
            Some(_) => return BackendResult::failed("gpu.driver.restore", "参数 ids 必须是整数数组。"),
        };
        if ids.is_empty() {
            return BackendResult::failed("gpu.driver.restore", "没有要恢复的设置。");
        }
        ctx.report_progress("正在恢复驱动设置…", None, "driver-restore");
        let changes: Vec<(u32, Option<u32>)> = ids.into_iter().map(|id| (id, None)).collect();
        nvapi::apply_game_settings(&changes, true).into_backend_result("gpu.driver.restore")
    });

    // 12. gpu.driver.profile-reset
    opts.register("gpu.driver.profile-reset", |ctx| {
        ctx.report_progress("正在备份并重置三角洲驱动配置…", None, "profile-reset");
        nvapi::reset_delta_profile().into_backend_result(&ctx.command)
    });

    // 13. gpu.driver.lock
    opts.register("gpu.driver.lock", |ctx| {
        let Some(ro) = ctx.args.get("readOnly").and_then(Value::as_bool) else {
            return BackendResult::failed("gpu.driver.lock", "缺少布尔参数 readOnly。");
        };
        ctx.report_progress(
            if ro {
                "正在锁定驱动配置数据库…"
            } else {
                "正在解除只读锁定…"
            },
            None,
            "driver-lock",
        );
        nvapi::set_drs_files_readonly(ro).into_backend_result("gpu.driver.lock")
    });

    // 14. gpu.dlss-indicator.set
    opts.register("gpu.dlss-indicator.set", |ctx| {
        let Some(enabled) = ctx.args.get("enabled").and_then(Value::as_bool) else {
            return BackendResult::failed(&ctx.command, "缺少布尔参数 enabled。");
        };
        ctx.report_progress("正在保存 DLSS 指示器…", None, "dlss-indicator");
        nvapi::set_dlss_indicator(enabled).into_backend_result(&ctx.command)
    });

    // 15. gpu.nv-display-container.status
    opts.register("gpu.nv-display-container.status", |ctx| {
        let (st, _) = nv_container::inspect_status();
        BackendResult::ok(
            &ctx.command,
            st.detail.clone(),
            serde_json::to_value(&st).ok(),
            false,
        )
    });

    // 16. gpu.nv-display-container.change
    opts.register("gpu.nv-display-container.change", |ctx| {
        let Some(restore) = ctx.args.get("restore").and_then(Value::as_bool) else {
            return BackendResult::failed(&ctx.command, "缺少布尔参数 restore。");
        };
        let fp = ctx.arg_str("fingerprint");
        if fp.trim().is_empty() {
            return BackendResult::failed(&ctx.command, "缺少校验指纹 fingerprint。");
        }
        ctx.report_progress("正在核验显示容器服务…", None, "nv-display-container");
        nv_container::change_container(restore, fp).into_backend_result(&ctx.command)
    });

    // 17. gpu.shader-cache.apply
    opts.register("gpu.shader-cache.apply", |ctx| {
        let scope = ctx.arg_str("scope");
        let val = match parse_optional_u32(ctx.args.get("value"), "value") {
            Ok(v) => v,
            Err(e) => return BackendResult::failed(&ctx.command, e),
        };
        nvapi::set_shader_cache_size(scope, val).into_backend_result(&ctx.command)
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
                let read_res = nvapi::read_game_settings();
                let values = read_res.as_ref().ok().and_then(|opt| opt.as_ref());
                let items: Vec<Value> = nvapi::MANAGED_CATALOG_IDS
                    .iter()
                    .map(|&id| {
                        let st = match values.and_then(|m| m.get(&id)) {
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
                let summary = match &read_res {
                    Err(e) => format!("驱动设置只读核对失败：{e}"),
                    Ok(_) => "驱动设置只读核对（不代表已应用或还原）".to_string(),
                };
                json!({
                    "module": "gpu",
                    "summary": summary,
                    "complete": values.map(|m| m.len()) == Some(nvapi::MANAGED_CATALOG_IDS.len()),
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
        if scope != "spoof" && scope != "all" {
            return BackendResult::failed(
                "gpu.recover",
                format!("未知恢复范围“{}”，已拒绝执行。", ctx.arg_str("scope")),
            );
        }
        ctx.report_progress("正在按备份恢复显卡原始型号…", None, "recover");
        let adapters = match spoof::get_adapters() {
            Ok(a) => a,
            Err(e) => return BackendResult::failed("gpu.recover", format!("无法读取显卡备份：{e}")),
        };
        let targets: Vec<_> = adapters.into_iter().filter(|a| a.has_backup).collect();
        let mut msgs = Vec::new();
        let mut ok = true;
        for a in &targets {
            let res = spoof::restore_by_path(&a.registry_path);
            msgs.push(format!("{}：{}", a.display_name, res.message));
            if !res.success {
                ok = false;
            }
        }
        if targets.is_empty() {
            msgs.push("没有需要恢复的显卡伪装（无可信原值备份）。".to_string());
        }
        let snapshot = build_spoof_reconcile_snapshot();
        let snapshot_complete = snapshot
            .get("complete")
            .and_then(Value::as_bool)
            .unwrap_or(false);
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
        let verified = ok && snapshot_complete && !still_masked;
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
                "scope": scope,
                "success": ok,
                "verified": verified,
                "message": message,
                "verifiedSnapshot": snapshot
            })),
            false,
        )
    });

    let code = run_backend_host(opts, &raw_args);
    std::process::exit(code);
}

fn parse_u32_strict(v: &Value, name: &str) -> Result<u32, String> {
    let Some(n) = v.as_u64() else {
        return Err(format!("参数 {name} 必须是非负整数。"));
    };
    u32::try_from(n).map_err(|_| format!("参数 {name} 超出 32 位无符号整数范围。"))
}

fn parse_optional_u32(v: Option<&Value>, name: &str) -> Result<Option<u32>, String> {
    match v {
        None | Some(Value::Null) => Ok(None),
        Some(raw) => parse_u32_strict(raw, name).map(Some),
    }
}

fn parse_u32_id_array(arr: &[Value], dedup: bool) -> Result<Vec<u32>, String> {
    let mut seen = HashSet::new();
    let mut out = Vec::with_capacity(arr.len());
    for item in arr {
        let id = parse_u32_strict(item, "ids[]")?;
        if !dedup || seen.insert(id) {
            out.push(id);
        }
    }
    Ok(out)
}

fn parse_driver_changes(arr: &[Value]) -> Result<Vec<(u32, Option<u32>)>, String> {
    let mut out = Vec::with_capacity(arr.len());
    for item in arr {
        let Some(obj) = item.as_object() else {
            return Err("驱动更改项必须是 JSON 对象。".to_string());
        };
        let Some(id_val) = obj.get("id") else {
            return Err("驱动更改项缺少 id。".to_string());
        };
        let id = parse_u32_strict(id_val, "id")?;
        let val = parse_optional_u32(obj.get("value"), "value")?;
        out.push((id, val));
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn u32_ipc_parsers_reject_wrapped_64bit_and_invalid_values() {
        let wrapped = (1i64 << 32) | 1;
        assert!(parse_u32_id_array(&[json!(wrapped)], false).is_err());
        assert!(parse_u32_id_array(&[json!(wrapped)], true).is_err());
        assert!(parse_optional_u32(Some(&json!(wrapped)), "value").is_err());
        assert!(parse_driver_changes(&[json!({ "id": wrapped, "value": 1 })]).is_err());
        assert!(parse_driver_changes(&[json!({ "id": 1, "value": wrapped })]).is_err());

        // Reject negative, floating-point, string, bool, and non-object items (never coerce to None/delete!)
        for invalid in [json!(-1), json!(1.5), json!("42"), json!(true), json!({})] {
            assert!(parse_optional_u32(Some(&invalid), "value").is_err());
            assert!(parse_driver_changes(&[json!({ "id": 10, "value": invalid })]).is_err());
        }
        assert!(parse_driver_changes(&[json!(123)]).is_err());

        assert_eq!(parse_u32_id_array(&[json!(10), json!(10)], true).unwrap(), vec![10]);
        assert_eq!(parse_optional_u32(None, "value").unwrap(), None);
        assert_eq!(parse_optional_u32(Some(&Value::Null), "value").unwrap(), None);
        assert_eq!(
            parse_optional_u32(Some(&json!(u32::MAX)), "value").unwrap(),
            Some(u32::MAX)
        );
        assert_eq!(
            parse_driver_changes(&[json!({ "id": 10, "value": null })]).unwrap(),
            vec![(10, None)]
        );
        assert_eq!(
            parse_driver_changes(&[json!({ "id": 10, "value": 2 })]).unwrap(),
            vec![(10, Some(2))]
        );
    }
}
