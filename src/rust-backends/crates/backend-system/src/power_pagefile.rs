use crate::win_util::{
    app_assets_root, atomic_write, is_elevated, query_memory, query_service, reg_read_dword,
    reg_read_multi_sz, reg_write_dword, reg_write_multi_sz, run_cmd, set_service_start_and_state,
    NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

pub const ULTIMATE_TEMPLATE_GUID: &str = "e9a42b02-d5df-448d-aa00-03f14749eb61";
const SUB_PROCESSOR_GUID: &str = "54533251-82be-4824-96c1-47b60b740d00";
const HETERO_POLICY: (&str, &str) = ("7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5", "生效的异类策略");
const HETERO_SCHED: (&str, &str) = ("93b8b6dc-0698-4d1c-9ee4-0644e900c85d", "异类线程调度策略");
const HETERO_SHORT: (&str, &str) = ("bae08b81-2d5e-4688-ad6a-132433566544", "异类短线程调度策略");

const MEM_MGMT_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
const PREFETCH_KEY: &str =
    r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
const POWER_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Power";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PowerSchemeInfo {
    pub guid: String,
    pub name: String,
    pub is_active: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HeteroPolicyInfo {
    pub setting_guid: String,
    pub title: String,
    pub supported: bool,
    pub ac_value: Option<i32>,
    pub dc_value: Option<i32>,
}

pub fn get_power_schemes() -> Vec<PowerSchemeInfo> {
    let Ok((0, stdout, _)) = run_cmd("powercfg.exe", &["/list"]) else {
        return Vec::new();
    };
    let mut schemes = Vec::new();
    for line in stdout.lines() {
        let Some(pos) = line.find(':') else {
            continue;
        };
        let rest = line[pos + 1..].trim();
        let Some(guid) = rest.split_whitespace().next() else {
            continue;
        };
        if guid.len() != 36 || guid.chars().filter(|&c| c == '-').count() != 4 {
            continue;
        }
        let is_active = rest.ends_with('*');
        let name = if let (Some(l), Some(r)) = (rest.find('('), rest.rfind(')')) {
            if r > l {
                rest[l + 1..r].trim().to_string()
            } else {
                guid.to_string()
            }
        } else {
            guid.to_string()
        };
        schemes.push(PowerSchemeInfo {
            guid: guid.to_string(),
            name,
            is_active,
        });
    }
    schemes
}

pub fn set_power_scheme(guid: &str) -> OperationResult {
    let target = guid.trim();
    if target.is_empty() {
        return OperationResult::fail("缺少 schemeGuid。");
    }
    let schemes = get_power_schemes();
    let mut actual_guid = target.to_string();
    if !schemes.iter().any(|s| s.guid.eq_ignore_ascii_case(target)) {
        if target.eq_ignore_ascii_case(ULTIMATE_TEMPLATE_GUID) {
            if let Ok((0, out, _)) = run_cmd("powercfg.exe", &["-duplicatescheme", target]) {
                for tok in out.split_whitespace() {
                    if tok.len() == 36 && tok.chars().filter(|&c| c == '-').count() == 4 {
                        actual_guid = tok.to_string();
                        break;
                    }
                }
            }
        }
    }
    match run_cmd("powercfg.exe", &["/setactive", &actual_guid]) {
        Ok((0, _, _)) => OperationResult::ok(format!("已切换电源计划：{actual_guid}。")),
        Ok((c, _, err)) => OperationResult::fail(format!("切换电源计划失败（退出码 {c}）：{err}")),
        Err(e) => OperationResult::fail(e),
    }
}

pub fn import_no_power_save_scheme() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let existing = get_power_schemes();
    if existing.iter().any(|s| {
        s.name.contains("无省电释放模式")
            || s.name.contains("Atlas Power Scheme")
            || s.name.contains("无省电极限模式")
    }) {
        return OperationResult::ok("无省电释放模式电源计划已存在。");
    }
    let pow = app_assets_root().join("NoPowerSave-Scheme.pow");
    if !pow.is_file() {
        return OperationResult::fail(format!("缺少内置电源计划文件：{}", pow.display()));
    }
    match run_cmd("powercfg.exe", &["/import", &pow.to_string_lossy()]) {
        Ok((0, _, _)) => OperationResult::ok("已导入无省电释放模式电源计划。"),
        Ok((c, _, err)) => OperationResult::fail(format!("导入电源计划失败（退出码 {c}）：{err}")),
        Err(e) => OperationResult::fail(e),
    }
}

pub fn ensure_no_power_save_name() -> OperationResult {
    for s in get_power_schemes() {
        if s.name.contains("Atlas Power Scheme") || s.name.contains("无省电极限模式") {
            let _ = run_cmd(
                "powercfg.exe",
                &["/changename", &s.guid, "无省电释放模式"],
            );
            return OperationResult::ok("已将旧计划名称迁移为「无省电释放模式」。");
        }
    }
    OperationResult::ok("电源计划名称已是最新。")
}

pub fn is_hibernate_enabled() -> bool {
    reg_read_dword(HKEY_LOCAL_MACHINE, POWER_KEY, "HibernateEnabled").unwrap_or(0) != 0
}

pub fn set_hibernate(enable: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let arg = if enable { "on" } else { "off" };
    match run_cmd("powercfg.exe", &["/hibernate", arg]) {
        Ok((0, _, _)) => OperationResult::ok(if enable { "休眠已开启。" } else { "休眠已关闭。" }),
        Ok((c, _, err)) => OperationResult::fail(format!("设置休眠失败（退出码 {c}）：{err}")),
        Err(e) => OperationResult::fail(e),
    }
}

fn parse_ac_dc_from_powercfg(output: &str) -> (Option<i32>, Option<i32>) {
    let mut ac = None;
    let mut dc = None;
    for line in output.lines() {
        let lower = line.to_ascii_lowercase();
        if let Some(hex_pos) = lower.rfind("0x") {
            let hex = lower[hex_pos + 2..].trim().trim_end_matches('.');
            if let Ok(val) = i32::from_str_radix(hex, 16) {
                if lower.contains("ac") || line.contains("交流") {
                    ac = Some(val);
                } else if lower.contains("dc") || line.contains("直流") {
                    dc = Some(val);
                }
            }
        }
    }
    (ac, dc)
}

pub fn get_hetero_policies() -> Vec<HeteroPolicyInfo> {
    let mut out = Vec::new();
    for (guid, title) in [HETERO_POLICY, HETERO_SCHED, HETERO_SHORT] {
        match run_cmd(
            "powercfg.exe",
            &["/q", "SCHEME_CURRENT", SUB_PROCESSOR_GUID, guid],
        ) {
            Ok((0, stdout, _)) => {
                let (ac, dc) = parse_ac_dc_from_powercfg(&stdout);
                out.push(HeteroPolicyInfo {
                    setting_guid: guid.to_string(),
                    title: title.to_string(),
                    supported: ac.is_some() || dc.is_some(),
                    ac_value: ac,
                    dc_value: dc,
                });
            }
            _ => out.push(HeteroPolicyInfo {
                setting_guid: guid.to_string(),
                title: title.to_string(),
                supported: false,
                ac_value: None,
                dc_value: None,
            }),
        }
    }
    out
}

pub fn set_hetero_policy_values(setting_guid: &str, ac: i32, dc: i32) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let ac_s = ac.to_string();
    let dc_s = dc.to_string();
    if let Err(e) = run_cmd(
        "powercfg.exe",
        &[
            "/setacvalueindex",
            "SCHEME_CURRENT",
            SUB_PROCESSOR_GUID,
            setting_guid,
            &ac_s,
        ],
    ) {
        return OperationResult::fail(e);
    }
    if let Err(e) = run_cmd(
        "powercfg.exe",
        &[
            "/setdcvalueindex",
            "SCHEME_CURRENT",
            SUB_PROCESSOR_GUID,
            setting_guid,
            &dc_s,
        ],
    ) {
        return OperationResult::fail(e);
    }
    let _ = run_cmd("powercfg.exe", &["/setactive", "SCHEME_CURRENT"]);
    OperationResult::ok("异类调度策略已更新并激活。")
}

pub fn prefer_intel_pcores() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let before = get_hetero_policies();
    let bak_path = app_data_root().join("intel_pcore_backup.json");
    if !bak_path.exists() {
        let _ = atomic_write(
            &bak_path,
            &serde_json::to_string_pretty(&before).unwrap_or_default(),
        );
    }
    for (guid, val) in [(HETERO_POLICY.0, 0), (HETERO_SCHED.0, 2), (HETERO_SHORT.0, 2)] {
        let r = set_hetero_policy_values(guid, val, val);
        if !r.success {
            return r;
        }
    }
    OperationResult::ok("已将当前电源计划的三项异类策略设为 Intel P 核优先（0/2/2）。")
}

pub fn restore_intel_pcores() -> OperationResult {
    let bak_path = app_data_root().join("intel_pcore_backup.json");
    let Ok(raw) = std::fs::read_to_string(&bak_path) else {
        return OperationResult::ok("无待恢复的 Intel P 核策略备份。");
    };
    let Ok(items) = serde_json::from_str::<Vec<HeteroPolicyInfo>>(&raw) else {
        return OperationResult::fail("Intel P 核策略备份格式无法解析。");
    };
    for p in items {
        if let (Some(ac), Some(dc)) = (p.ac_value, p.dc_value) {
            let r = set_hetero_policy_values(&p.setting_guid, ac, dc);
            if !r.success {
                return r;
            }
        }
    }
    let _ = std::fs::remove_file(&bak_path);
    OperationResult::ok("已按备份还原 Intel P 核优先前的异类调度策略。")
}

// ---------------- Pagefile ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PagefileInfo {
    pub automatic_managed: bool,
    pub has_pagefile: bool,
    pub raw_entries: Vec<String>,
    pub summary: String,
}

fn pagefile_backup_path() -> std::path::PathBuf {
    app_data_root().join("pagefile_backup.json")
}

pub fn has_pagefile_backup() -> bool {
    pagefile_backup_path().exists()
}

pub fn get_pagefile_info() -> PagefileInfo {
    let entries = reg_read_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles")
        .unwrap_or_default();
    let auto_managed = entries.iter().any(|e| e.trim().starts_with("?:\\pagefile.sys"));
    let has_pf = !entries.is_empty();
    let summary = if auto_managed {
        "系统自动管理所有驱动器的分页文件大小".to_string()
    } else if entries.is_empty() {
        "未配置虚拟内存（页面文件已关闭）".to_string()
    } else {
        format!("自定义虚拟内存：{}", entries.join("；"))
    };
    PagefileInfo {
        automatic_managed: auto_managed,
        has_pagefile: has_pf,
        raw_entries: entries,
        summary,
    }
}

fn ensure_pagefile_backup() -> Result<(), String> {
    let bak = pagefile_backup_path();
    if bak.exists() {
        return Ok(());
    }
    let cur = get_pagefile_info();
    let content = serde_json::to_string_pretty(&json!({
        "RawEntries": cur.raw_entries,
        "AutomaticManaged": cur.automatic_managed
    }))
    .map_err(|e| e.to_string())?;
    atomic_write(&bak, &content)
}

pub fn set_custom_pagefile(min_mb: i32, max_mb: i32, drive: char) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let drv = drive.to_ascii_uppercase();
    if !drv.is_ascii_alphabetic() {
        return OperationResult::fail("driveLetter 必须是单个盘符。");
    }
    if min_mb < 16384 || max_mb < min_mb {
        return OperationResult::fail("虚拟内存最小与最大均不得低于 16384 MB，且最大不得小于最小。");
    }
    if let Err(e) = ensure_pagefile_backup() {
        return OperationResult::fail(format!("写入虚拟内存前备份失败：{e}"));
    }
    let entry = format!("{drv}:\\pagefile.sys {min_mb} {max_mb}");
    if let Err(e) = reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &[entry]) {
        return OperationResult::fail(e);
    }
    OperationResult::ok_reboot(format!(
        "已将 {drv}: 盘虚拟内存设为 {min_mb}–{max_mb} MB，重启电脑后生效。"
    ))
}

pub fn restore_pagefile_auto() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Err(e) = ensure_pagefile_backup() {
        return OperationResult::fail(format!("切换托管前备份失败：{e}"));
    }
    let auto_entry = r"?:\pagefile.sys".to_string();
    if let Err(e) = reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &[auto_entry]) {
        return OperationResult::fail(e);
    }
    OperationResult::ok_reboot("已恢复系统自动管理虚拟内存，重启电脑后生效。")
}

pub fn restore_pagefile_original() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let bak = pagefile_backup_path();
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::fail("没有找到虚拟内存原配置备份。");
    };
    let Ok(v) = serde_json::from_str::<Value>(&raw) else {
        return OperationResult::fail("虚拟内存备份文件损坏，已保留原文件。");
    };
    let entries: Vec<String> = v
        .get("RawEntries")
        .or_else(|| v.get("rawEntries"))
        .and_then(Value::as_array)
        .map(|a| a.iter().filter_map(Value::as_str).map(String::from).collect())
        .unwrap_or_else(|| vec![r"?:\pagefile.sys".to_string()]);
    if let Err(e) = reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &entries) {
        return OperationResult::fail(e);
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok_reboot("已按原备份恢复虚拟内存配置，重启电脑后生效。")
}

// ---------------- Low Memory Apply ----------------

pub fn apply_low_memory(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let total = query_memory().map(|m| m.total_phys).unwrap_or(0);
    if total == 0 || total > 16 * 1024 * 1024 * 1024 {
        return OperationResult::fail("当前物理内存大于 16 GB，不适用低内存引导调整。");
    }
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "sysmain" | "0" => 0,
            "memorycompression" | "1" => 1,
            "pagecombining" | "2" => 2,
            "prefetch" | "3" => 3,
            _ => -1,
        },
        _ => -1,
    };
    let restore_prefetch = args
        .get("restorePrefetch")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    match action {
        0 => {
            let svc = query_service("SysMain");
            if !svc.exists {
                return OperationResult::fail("本机未找到 SysMain 服务。");
            }
            match set_service_start_and_state("SysMain", 2, false, true) {
                Ok(()) => OperationResult::ok("已将 SysMain 设为自动并请求启动。"),
                Err(e) => OperationResult::fail(e),
            }
        }
        1 => match run_cmd(
            "powershell.exe",
            &[
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Enable-MMAgent -MemoryCompression",
            ],
        ) {
            Ok((0, _, _)) => OperationResult::ok("已开启内存压缩。"),
            Ok((c, _, err)) => OperationResult::fail(format!("开启内存压缩失败（退出码 {c}）：{err}")),
            Err(e) => OperationResult::fail(e),
        },
        2 => match run_cmd(
            "powershell.exe",
            &[
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Enable-MMAgent -PageCombining",
            ],
        ) {
            Ok((0, _, _)) => OperationResult::ok("已开启分页合并。"),
            Ok((c, _, err)) => OperationResult::fail(format!("开启分页合并失败（退出码 {c}）：{err}")),
            Err(e) => OperationResult::fail(e),
        },
        3 => {
            let target = if restore_prefetch { 3u32 } else { 0u32 };
            if let Err(e) = reg_write_dword(HKEY_LOCAL_MACHINE, PREFETCH_KEY, "EnablePrefetcher", target) {
                return OperationResult::fail(e);
            }
            OperationResult::ok(if restore_prefetch {
                "已恢复预读取设置。"
            } else {
                "已关闭应用启动预读取。"
            })
        }
        _ => OperationResult::fail("未知的低内存操作类型。"),
    }
}
