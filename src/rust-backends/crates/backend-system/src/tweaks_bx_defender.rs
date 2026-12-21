use crate::win_util::{
    acquire_file_mutex, app_assets_root, atomic_write, decode_hex_bytes,
    has_reparse_point_in_ancestors, hex_upper, is_elevated, parse_dword_str, parse_hive,
    parse_qword_str, query_service, reg_delete_value, reg_enum_subkeys, reg_read_dword,
    reg_read_string, reg_read_value_checked, reg_write_binary, reg_write_dword,
    reg_write_multi_sz, reg_write_qword, reg_write_string, run_cmd, run_cmd_shell_timeout,
    run_cmd_timeout, run_ps, run_ps_timeout, set_service_start_and_state,
    set_service_start_and_state_ex, split_reg_path, tweak_backup_from_reg_value,
    tweak_backup_get_strict, tweak_backup_make_id, tweak_backup_read_all,
    tweak_backup_read_all_strict, tweak_backup_remove, tweak_backup_restore_reg,
    tweak_backup_save_once, tweak_backup_save_state_once, NamedMutexGuard, RegReadValue,
    TweakBackupEntry, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::path::PathBuf;
use std::sync::{Mutex, OnceLock};
use windows_sys::Win32::System::Registry::{HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

#[link(name = "user32")]
extern "system" {
    fn SystemParametersInfoW(
        uiaction: u32,
        uiparam: u32,
        pvparam: *mut std::ffi::c_void,
        fwinini: u32,
    ) -> i32;
}

const SPI_GETMOUSE: u32 = 0x0003;
const SPI_SETMOUSE: u32 = 0x0004;
const SPIF_UPDATEINIFILE: u32 = 0x0001;
const SPIF_SENDCHANGE: u32 = 0x0002;

fn read_mouse_params_live() -> Option<(i32, i32, i32)> {
    let mut params: [i32; 3] = [0; 3];
    let ok = unsafe {
        SystemParametersInfoW(
            SPI_GETMOUSE,
            0,
            params.as_mut_ptr() as *mut std::ffi::c_void,
            0,
        )
    };
    if ok != 0 {
        Some((params[0], params[1], params[2]))
    } else {
        None
    }
}

fn is_valid_mouse_params(t1: i32, t2: i32, accel: i32) -> bool {
    t1 >= 0 && t2 >= 0 && (0..=2).contains(&accel)
}

fn apply_mouse_params_live_opts(t1: i32, t2: i32, speed: i32, persist: bool) -> bool {
    let mut params: [i32; 3] = [t1, t2, speed];
    let flags = if persist {
        SPIF_UPDATEINIFILE | SPIF_SENDCHANGE
    } else {
        0
    };
    unsafe {
        SystemParametersInfoW(
            SPI_SETMOUSE,
            0,
            params.as_mut_ptr() as *mut std::ffi::c_void,
            flags,
        ) != 0
    }
}

fn acquire_mouse_settings_mutex() -> Result<NamedMutexGuard, String> {
    acquire_file_mutex(r"Global\DeltaNFD.MouseSettings.", &app_data_root(), 10_000)
}

fn parse_mouse_runtime_json(raw: &str) -> Result<(i32, i32, i32), String> {
    let v: Value =
        serde_json::from_str(raw).map_err(|_| "鼠标原始运行参数备份无效。".to_string())?;
    let t1 = v
        .get("Threshold1")
        .and_then(Value::as_i64)
        .and_then(|n| i32::try_from(n).ok())
        .ok_or_else(|| "鼠标原始运行参数备份缺少有效的 Threshold1。".to_string())?;
    let t2 = v
        .get("Threshold2")
        .and_then(Value::as_i64)
        .and_then(|n| i32::try_from(n).ok())
        .ok_or_else(|| "鼠标原始运行参数备份缺少有效的 Threshold2。".to_string())?;
    let accel = v
        .get("Acceleration")
        .and_then(Value::as_i64)
        .and_then(|n| i32::try_from(n).ok())
        .ok_or_else(|| "鼠标原始运行参数备份缺少有效的 Acceleration。".to_string())?;
    if !is_valid_mouse_params(t1, t2, accel) {
        return Err("鼠标原始运行参数备份值无效。".to_string());
    }
    Ok((t1, t2, accel))
}

fn apply_mouse_params_verified(desired: (i32, i32, i32), persist: bool) -> Result<(), String> {
    if !is_valid_mouse_params(desired.0, desired.1, desired.2) {
        return Err("鼠标参数无效，未修改。".to_string());
    }
    let before = read_mouse_params_live()
        .filter(|&(t1, t2, accel)| is_valid_mouse_params(t1, t2, accel))
        .ok_or_else(|| "无法确认鼠标当前运行参数，未修改。".to_string())?;
    let applied = apply_mouse_params_live_opts(desired.0, desired.1, desired.2, persist)
        && read_mouse_params_live() == Some(desired);
    if applied {
        return Ok(());
    }
    let rolled_back = apply_mouse_params_live_opts(before.0, before.1, before.2, persist)
        && read_mouse_params_live() == Some(before);
    if rolled_back {
        Err("Windows 鼠标参数写入或回读不一致，已恢复本次操作前的参数，备份保留。".to_string())
    } else {
        Err("Windows 鼠标参数写入或回读不一致，还原无法确认，备份保留，请核对鼠标设置。".to_string())
    }
}

fn eval_sysmain_tweak_status(
    exists: bool,
    start_type: u32,
    current_state: u32,
    query_error: Option<u32>,
) -> (bool, bool) {
    let known = query_error.is_none()
        && exists
        && matches!(start_type, 2 | 3 | 4)
        && matches!(current_state, 1 | 4);
    let is_optimized = known && (start_type == 4 || current_state == 1);
    (is_optimized, known)
}

fn normalize_hyperv_feature_state(raw: &str) -> Option<&'static str> {
    match raw.trim() {
        "Enabled" | "EnablePending" => Some("Enabled"),
        "Disabled" | "DisablePending" => Some("Disabled"),
        _ => None,
    }
}

fn verify_tweak_backup_reg_readback(entry: &TweakBackupEntry) -> Result<(), String> {
    let hive = if entry.hive.eq_ignore_ascii_case("HKCU") {
        HKEY_CURRENT_USER
    } else {
        HKEY_LOCAL_MACHINE
    };
    let actual = reg_read_value_checked(hive, &entry.key_path, &entry.value_name)?;
    let actual_entry =
        tweak_backup_from_reg_value(&entry.hive, &entry.key_path, &entry.value_name, &actual)?;
    let same = if entry.value_kind.eq_ignore_ascii_case("None") {
        actual_entry.value_kind.eq_ignore_ascii_case("None")
    } else {
        actual_entry.value_kind.eq_ignore_ascii_case(&entry.value_kind)
            && actual_entry.data == entry.data
            && actual_entry.string_data == entry.string_data
    };
    if same {
        Ok(())
    } else {
        Err(format!(
            "注册表回读不一致：{}\\{}",
            entry.key_path, entry.value_name
        ))
    }
}

fn bound_output(s: &str, max_chars: usize) -> String {
    let trimmed = s
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    if trimmed.chars().count() <= max_chars {
        trimmed
    } else {
        let mut out: String = trimmed.chars().take(max_chars).collect();
        out.push('…');
        out
    }
}

fn current_windows_build() -> u32 {
    reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows NT\CurrentVersion",
        "CurrentBuildNumber",
    )
    .and_then(|s| s.trim().parse().ok())
    .unwrap_or(22631)
}

// ---------------- System Tweaks (Unified with C# backups.json) ----------------

pub const ALL_TWEAKS: &[&str] = &[
    "HyperVAndVbs",
    "MemoryCompression",
    "PageCombining",
    "Prefetch",
    "MouseAccelerationOff",
    "HardwareGpuScheduling",
    "WSearchOff",
    "SysMainMemorySupport",
];

const DEVICE_GUARD_KEY: &str = r"SYSTEM\CurrentControlSet\Control\DeviceGuard";
const HVCI_KEY: &str =
    r"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";
const CREDENTIAL_GUARD_KEY: &str =
    r"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\CredentialGuard";
const LSA_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Lsa";
const MEM_MGMT_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
const PREFETCH_KEY: &str =
    r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
const APP_PRELAUNCH_KEY: &str =
    r"Software\Microsoft\Windows\CurrentVersion\ApplicationPreLaunch";
const MOUSE_KEY: &str = r"Control Panel\Mouse";
const GRAPHICS_DRIVERS_KEY: &str = r"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
const WSEARCH_KEY: &str = r"SYSTEM\CurrentControlSet\Services\WSearch";
const SYSMAIN_KEY: &str = r"SYSTEM\CurrentControlSet\Services\SysMain";
const SERVICES_ROOT: &str = r"SYSTEM\CurrentControlSet\Services";

const HYPERV_FEATURES: &[&str] = &[
    "Microsoft-Hyper-V-All",
    "Microsoft-Hyper-V",
    "Microsoft-Hyper-V-Hypervisor",
    "Microsoft-Hyper-V-Services",
    "Microsoft-Hyper-V-Tools-All",
    "Microsoft-Hyper-V-Management-Clients",
    "Microsoft-Hyper-V-Management-PowerShell",
    "HypervisorPlatform",
    "VirtualMachinePlatform",
];

const DEVICE_GUARD_VALUES: &[(&str, &str, &str)] = &[
    (
        DEVICE_GUARD_KEY,
        "EnableVirtualizationBasedSecurity",
        "VBS（基于虚拟化的安全）",
    ),
    (HVCI_KEY, "Enabled", "内核隔离（内存完整性 HVCI）"),
    (CREDENTIAL_GUARD_KEY, "Enabled", "Credential Guard"),
];

const PREFETCH_REG_VALUES: &[(&str, HKEY, &str, &str, &str)] = &[
    (
        "HKLM",
        HKEY_LOCAL_MACHINE,
        MEM_MGMT_KEY,
        "EnableApplicationLaunchPrefetching",
        "应用启动预读取",
    ),
    (
        "HKLM",
        HKEY_LOCAL_MACHINE,
        MEM_MGMT_KEY,
        "EnableOperationAPI",
        "OperationAPI",
    ),
    (
        "HKLM",
        HKEY_LOCAL_MACHINE,
        PREFETCH_KEY,
        "EnablePrefetcher",
        "内核预读取",
    ),
    (
        "HKCU",
        HKEY_CURRENT_USER,
        APP_PRELAUNCH_KEY,
        "Enabled",
        "用户预启动",
    ),
];

fn legacy_system_tweak_backup_path() -> PathBuf {
    app_data_root().join("system_tweak_backups.json")
}

fn read_legacy_system_tweak_backups() -> serde_json::Map<String, Value> {
    std::fs::read_to_string(legacy_system_tweak_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).ok())
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

fn remove_legacy_system_tweak_key(key: &str) {
    let p = legacy_system_tweak_backup_path();
    if !p.is_file() {
        return;
    }
    let mut map = read_legacy_system_tweak_backups();
    if map.remove(key).is_some() {
        if map.is_empty() {
            let _ = std::fs::remove_file(&p);
        } else if let Ok(txt) = serde_json::to_string_pretty(&Value::Object(map)) {
            let _ = atomic_write(&p, &txt);
        }
    }
}

pub fn get_backed_up_tweaks() -> Vec<String> {
    let entries = tweak_backup_read_all();
    let has = |hive: &str, key: &str, val: &str| -> bool {
        let id = tweak_backup_make_id(hive, key, val);
        entries.iter().any(|e| e.id.to_lowercase() == id)
    };
    let legacy = read_legacy_system_tweak_backups();
    let has_legacy = |name: &str| legacy.contains_key(name);

    let mut result = Vec::new();
    if has("State", "HyperV", "LaunchType")
        || has("State", "HyperV", "FeatureBackupProtocol")
        || HYPERV_FEATURES
            .iter()
            .any(|f| has("State", "HyperVFeatures", f))
        || has("HKLM", &format!(r"{SERVICES_ROOT}\HvHost"), "Start")
        || has("HKLM", &format!(r"{SERVICES_ROOT}\vmms"), "Start")
        || DEVICE_GUARD_VALUES
            .iter()
            .any(|(k, v, _)| has("HKLM", k, v))
        || has("HKLM", LSA_KEY, "LsaCfgFlags")
        || has_legacy("HyperVAndVbs")
    {
        result.push("HyperVAndVbs".to_string());
    }
    if has("State", "MMAgent", "MemoryCompression") || has_legacy("MemoryCompression") {
        result.push("MemoryCompression".to_string());
    }
    if has("State", "MMAgent", "PageCombining") || has_legacy("PageCombining") {
        result.push("PageCombining".to_string());
    }
    if PREFETCH_REG_VALUES
        .iter()
        .any(|(h, _, k, v, _)| has(h, k, v))
        || has("State", "MMAgent", "ApplicationPreLaunch")
        || has_legacy("Prefetch")
    {
        result.push("Prefetch".to_string());
    }
    if has("HKCU", MOUSE_KEY, "MouseSpeed")
        || has("State", "MouseAcceleration", "Runtime")
        || has_legacy("MouseAccelerationOff")
    {
        result.push("MouseAccelerationOff".to_string());
    }
    if has("HKLM", GRAPHICS_DRIVERS_KEY, "HwSchMode") || has_legacy("HardwareGpuScheduling") {
        result.push("HardwareGpuScheduling".to_string());
    }
    if has("HKLM", WSEARCH_KEY, "Start") || has_legacy("WSearchOff") {
        result.push("WSearchOff".to_string());
    }
    if has("State", "LowMemory", "SysMain") || has_legacy("SysMainMemorySupport") {
        result.push("SysMainMemorySupport".to_string());
    }
    result
}

pub fn parse_tweak_name(v: Option<&Value>) -> Option<&'static str> {
    match v {
        Some(Value::Number(n)) => ALL_TWEAKS.get(n.as_u64()? as usize).copied(),
        Some(Value::String(s)) => ALL_TWEAKS
            .iter()
            .find(|t| t.eq_ignore_ascii_case(s.trim()))
            .copied(),
        _ => None,
    }
}

fn probe_mmagent_all() -> (Option<bool>, Option<bool>, Option<bool>) {
    let cmd = "$m = Get-MMAgent -ErrorAction Stop; [int]$m.MemoryCompression; [int]$m.PageCombining; if ($m.ApplicationPreLaunch -is [bool]) { [int]$m.ApplicationPreLaunch } else { 'UNKNOWN' }";
    let Ok((0, out, _)) = run_ps(cmd) else {
        return (None, None, None);
    };
    let lines: Vec<&str> = out.lines().map(str::trim).filter(|l| !l.is_empty()).collect();
    let parse_bit = |i: usize| match lines.get(i).copied() {
        Some("0") => Some(false),
        Some("1") => Some(true),
        _ => None,
    };
    (parse_bit(0), parse_bit(1), parse_bit(2))
}

fn query_mmagent_bool_checked(property: &str) -> Result<bool, String> {
    let cmd = format!(
        "$ErrorActionPreference='Stop'; $m=Get-MMAgent -ErrorAction Stop; if ($m.{property} -isnot [bool]) {{ throw '{property} state unavailable' }}; [int]$m.{property}"
    );
    match run_ps(&cmd) {
        Ok((0, out, _)) => match out.trim() {
            "0" => Ok(false),
            "1" => Ok(true),
            other => Err(format!(
                "{property} 状态无法读取：PowerShell 退出码 0；标准输出：{}",
                bound_output(other, 180)
            )),
        },
        Ok((c, out, err)) => Err(format!(
            "{property} 状态无法读取：PowerShell 退出码 {c}；标准错误：{}；标准输出：{}",
            if err.trim().is_empty() {
                "无".to_string()
            } else {
                bound_output(&err, 180)
            },
            if out.trim().is_empty() {
                "无".to_string()
            } else {
                bound_output(&out, 180)
            }
        )),
        Err(e) => Err(format!("{property} 状态无法读取：{e}")),
    }
}

fn query_hypervisor_launch_type() -> Option<&'static str> {
    let Ok((0, out, _)) = run_cmd("bcdedit.exe", &["/enum", "{current}"]) else {
        return None;
    };
    for line in out.lines() {
        let t = line.trim();
        let parts: Vec<&str> = t.split_whitespace().collect();
        if parts.len() >= 2 && parts[0].eq_ignore_ascii_case("hypervisorlaunchtype") {
            return Some(if parts[1].eq_ignore_ascii_case("off") {
                "off"
            } else {
                "auto"
            });
        }
    }
    // Absent in bcdedit output means default "auto"
    Some("auto")
}

pub fn get_system_tweak_statuses() -> Vec<Value> {
    let mouse_live = read_mouse_params_live()
        .filter(|&(t1, t2, accel)| is_valid_mouse_params(t1, t2, accel));
    let (mouse_off, mouse_known, mouse_detail) = match mouse_live {
        Some((_, _, 0)) => (true, true, "Windows 当前已关闭鼠标加速"),
        Some(_) => (false, true, "Windows 当前启用鼠标加速"),
        None => (false, false, "鼠标运行状态待核对"),
    };

    let hw_sch = reg_read_dword(HKEY_LOCAL_MACHINE, GRAPHICS_DRIVERS_KEY, "HwSchMode");
    let hags_on = hw_sch == Some(2);

    let (mc_on, pc_on, prelaunch_on) = probe_mmagent_all();
    let prefetch_regs_zero = PREFETCH_REG_VALUES
        .iter()
        .all(|&(_, hive, path, name, _)| reg_read_dword(hive, path, name) == Some(0));
    let prefetch_known = prelaunch_on.is_some();
    let prefetch_off = prefetch_regs_zero && prelaunch_on == Some(false);

    let wsearch = query_service("WSearch");
    let wsearch_known = wsearch.query_error.is_none();
    let wsearch_off = wsearch_known && wsearch.exists && wsearch.start_type == 4;

    let sysmain = query_service("SysMain");
    let (sysmain_is_opt, sysmain_known) = eval_sysmain_tweak_status(
        sysmain.exists,
        sysmain.start_type,
        sysmain.current_state,
        sysmain.query_error,
    );

    let hv_launch = query_hypervisor_launch_type();
    let vbs_reg = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        DEVICE_GUARD_KEY,
        "EnableVirtualizationBasedSecurity",
    );
    let hvci_reg = reg_read_dword(HKEY_LOCAL_MACHINE, HVCI_KEY, "Enabled");
    let cg_reg = reg_read_dword(HKEY_LOCAL_MACHINE, CREDENTIAL_GUARD_KEY, "Enabled");
    let hv_off = hv_launch == Some("off")
        && vbs_reg == Some(0)
        && hvci_reg.is_none_or(|v| v == 0)
        && cg_reg.is_none_or(|v| v == 0);

    vec![
        json!({
            "tweak": "HyperVAndVbs",
            "displayName": "彻底关闭 Hyper-V / VBS / 内核隔离",
            "description": "关闭 Hypervisor 启动、DISM 虚拟化功能、HvHost/vmms 服务、VBS / 内核隔离 / Credential Guard（需重启）。",
            "isOptimized": hv_off,
            "stateKnown": hv_launch.is_some(),
            "detail": if hv_off { "已彻底关闭（hypervisor off；VBS / 内核隔离 / Credential Guard 均已关）" } else { "默认或未完全关闭" }
        }),
        json!({
            "tweak": "MemoryCompression",
            "displayName": "内存压缩（MemCompression）",
            "description": "大内存设备关闭内存压缩可减少 CPU 压缩/解压抖动。",
            "isOptimized": mc_on == Some(false),
            "stateKnown": mc_on.is_some(),
            "detail": match mc_on {
                Some(false) => "已关闭（优化状态）",
                Some(true) => "已开启（系统默认）",
                None => "状态读取失败（需管理员或 MMAgent 不可用）",
            }
        }),
        json!({
            "tweak": "PageCombining",
            "displayName": "分页合并（Page Combining）",
            "description": "关闭后台内存页扫描合并以降低 CPU 占用。",
            "isOptimized": pc_on == Some(false),
            "stateKnown": pc_on.is_some(),
            "detail": match pc_on {
                Some(false) => "已关闭（优化状态）",
                Some(true) => "已开启（系统默认）",
                None => "状态读取失败（需管理员或 MMAgent 不可用）",
            }
        }),
        json!({
            "tweak": "Prefetch",
            "displayName": "禁用预读取（Prefetch / PreLaunch / OperationAPI）",
            "description": "关闭应用预读取、MMAgent ApplicationPreLaunch 与 OperationAPI，不动 SysMain 服务。",
            "isOptimized": prefetch_off,
            "stateKnown": prefetch_known,
            "detail": if prefetch_off {
                "预读取关闭配置已设置，ApplicationPreLaunch 当前已关闭；请手动重启后再检测"
            } else if !prefetch_known {
                "ApplicationPreLaunch 状态无法确认"
            } else {
                "未全部禁用"
            }
        }),
        json!({
            "tweak": "MouseAccelerationOff",
            "displayName": "关闭鼠标加速",
            "description": "关闭 Windows 提高指针精确度（立即生效）。",
            "isOptimized": mouse_off,
            "stateKnown": mouse_known,
            "detail": mouse_detail
        }),
        json!({
            "tweak": "HardwareGpuScheduling",
            "displayName": "硬件加速 GPU 调度（HAGS）",
            "description": "开启 HwSchMode=2（需显卡支持与重启）。",
            "isOptimized": hags_on,
            "stateKnown": true,
            "detail": if hags_on { "已开启（HwSchMode=2）" } else { "未开启" }
        }),
        json!({
            "tweak": "WSearchOff",
            "displayName": "禁用 Windows Search 索引服务",
            "description": "禁用 WSearch 服务减少磁盘与 CPU 后台索引。",
            "isOptimized": wsearch_off,
            "stateKnown": wsearch_known,
            "detail": if !wsearch_known {
                "WSearch 服务状态读取失败"
            } else if wsearch_off {
                "已禁用"
            } else {
                "启用中"
            }
        }),
        json!({
            "tweak": "SysMainMemorySupport",
            "displayName": "SysMain 内存支持（低内存辅助）",
            "description": "用于低内存引导中的状态核对和按原始备份恢复。",
            "isOptimized": sysmain_is_opt,
            "stateKnown": sysmain_known,
            "detail": if !sysmain.exists && sysmain.query_error.is_none() {
                "本机未找到 SysMain 服务"
            } else if !sysmain_known {
                "SysMain 服务状态不可读"
            } else {
                "SysMain 服务状态"
            }
        }),
    ]
}

fn backup_reg_to_unified_store(
    hive_name: &str,
    hive: HKEY,
    key_path: &str,
    value_name: &str,
) -> Result<(), String> {
    let cur = reg_read_value_checked(hive, key_path, value_name)?;
    let entry = tweak_backup_from_reg_value(hive_name, key_path, value_name, &cur)?;
    tweak_backup_save_once(entry)?;
    Ok(())
}

fn restore_reg_from_unified_store(
    hive_name: &str,
    key_path: &str,
    value_name: &str,
) -> Result<bool, String> {
    let Some(entry) = tweak_backup_get_strict(hive_name, key_path, value_name)? else {
        return Ok(false);
    };
    tweak_backup_restore_reg(&entry)?;
    tweak_backup_remove(hive_name, key_path, value_name)?;
    Ok(true)
}

fn apply_prefetch(restore: bool) -> OperationResult {
    if restore {
        let mut problems = Vec::new();
        let mut restored_any = false;

        // 1. Restore MMAgent ApplicationPreLaunch from backups.json (or legacy)
        let mm_bak = match tweak_backup_get_strict("State", "MMAgent", "ApplicationPreLaunch") {
            Ok(b) => b,
            Err(e) => return OperationResult::fail(format!("读取预读取备份失败：{e}")),
        };
        let legacy = read_legacy_system_tweak_backups();
        let legacy_prefetch = legacy.get("Prefetch").cloned();

        if let Some(ref b) = mm_bak {
            let want_enable = match b.data.as_str() {
                "1" => true,
                "0" => false,
                _ => {
                    problems.push("ApplicationPreLaunch 原状态备份值无效。".to_string());
                    false
                }
            };
            if problems.is_empty() {
                let cmd = if want_enable {
                    "$ErrorActionPreference='Stop'; Enable-MMAgent -ApplicationPreLaunch -ErrorAction Stop"
                } else {
                    "$ErrorActionPreference='Stop'; Disable-MMAgent -ApplicationPreLaunch -ErrorAction Stop"
                };
                match run_ps(cmd) {
                    Ok((0, _, _)) => match query_mmagent_bool_checked("ApplicationPreLaunch") {
                        Ok(cur) if cur == want_enable => {
                            let _ = tweak_backup_remove("State", "MMAgent", "ApplicationPreLaunch");
                            restored_any = true;
                        }
                        Ok(_) => problems.push("ApplicationPreLaunch 恢复后复检不符。".to_string()),
                        Err(e) => problems.push(format!("ApplicationPreLaunch 复检失败：{e}")),
                    },
                    Ok((c, out, err)) => problems.push(format!(
                        "恢复 ApplicationPreLaunch 失败（退出码 {c}）：{}",
                        bound_output(if err.trim().is_empty() { &out } else { &err }, 240)
                    )),
                    Err(e) => problems.push(format!("恢复 ApplicationPreLaunch 失败：{e}")),
                }
            }
        } else if let Some(Value::Object(ref obj)) = legacy_prefetch {
            if obj.get("appLaunchPrefetching").and_then(Value::as_bool) != Some(false) {
                let _ = run_ps(
                    "$ErrorActionPreference='Stop'; Enable-MMAgent -ApplicationPreLaunch -ErrorAction Stop",
                );
            }
        }

        // 2. Restore all 4 registry values from backups.json
        for &(hive_name, _, path, name, label) in PREFETCH_REG_VALUES {
            match restore_reg_from_unified_store(hive_name, path, name) {
                Ok(true) => restored_any = true,
                Ok(false) => {}
                Err(e) => problems.push(format!("{label} 还原失败：{e}")),
            }
        }

        // 3. Fallback to legacy system_tweak_backups.json EnablePrefetcher if unified store had nothing
        if !restored_any {
            if let Some(ref leg) = legacy_prefetch {
                let (orig_val, missing) = match leg {
                    Value::Object(obj) => (
                        obj.get("enablePrefetcher")
                            .and_then(Value::as_u64)
                            .map(|v| v as u32),
                        obj.get("missing").and_then(Value::as_bool).unwrap_or(false),
                    ),
                    Value::Number(n) => (n.as_u64().map(|v| v as u32), false),
                    _ => (None, false),
                };
                let wr = if missing {
                    reg_delete_value(HKEY_LOCAL_MACHINE, PREFETCH_KEY, "EnablePrefetcher")
                } else if let Some(v) = orig_val {
                    reg_write_dword(HKEY_LOCAL_MACHINE, PREFETCH_KEY, "EnablePrefetcher", v)
                } else {
                    Err("旧版预读取备份值无效。".to_string())
                };
                match wr {
                    Ok(()) => {
                        restored_any = true;
                        if problems.is_empty() {
                            remove_legacy_system_tweak_key("Prefetch");
                        }
                    }
                    Err(e) => problems.push(e),
                }
            }
        } else if problems.is_empty() {
            remove_legacy_system_tweak_key("Prefetch");
        }

        if !problems.is_empty() {
            return OperationResult {
                success: false,
                is_partial: restored_any,
                outcome_unknown: true,
                requires_reboot: true,
                message: format!("还原预读取部分失败：{}", problems.join("；")),
                ..Default::default()
            };
        }
        if !restored_any {
            return OperationResult::fail("没有本工具保存的预读取原始备份，未修改。");
        }
        OperationResult::ok_reboot(
            "已按备份恢复预读取设置；ApplicationPreLaunch 仅在有原状态记录时还原。SysMain 未停止、未禁用。",
        )
    } else {
        // Phase 1 (before ANY system write): query MMAgent ApplicationPreLaunch & save backup strictly
        let before_prelaunch = match query_mmagent_bool_checked("ApplicationPreLaunch") {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        match tweak_backup_get_strict("State", "MMAgent", "ApplicationPreLaunch") {
            Ok(Some(existing)) if existing.data != "0" && existing.data != "1" => {
                return OperationResult::fail("ApplicationPreLaunch 原状态备份无效，未修改。");
            }
            Err(e) => return OperationResult::fail(format!("读取预读取备份失败，未修改：{e}")),
            _ => {}
        }
        if let Err(e) = tweak_backup_save_state_once(
            "MMAgent",
            "ApplicationPreLaunch",
            if before_prelaunch { "1" } else { "0" },
        ) {
            return OperationResult::fail(format!(
                "保存 ApplicationPreLaunch 原状态备份失败，未修改：{e}"
            ));
        }

        // Back up ALL 4 registry values BEFORE entering write boundary so backup failure never writes.
        for &(hive_name, hive, path, name, label) in PREFETCH_REG_VALUES {
            if let Err(e) = backup_reg_to_unified_store(hive_name, hive, path, name) {
                return OperationResult::fail(format!("{label} 备份失败，未修改：{e}"));
            }
        }

        // Write boundary begins!
        let mut write_attempted = false;
        if before_prelaunch {
            write_attempted = true;
            match run_ps(
                "$ErrorActionPreference='Stop'; Disable-MMAgent -ApplicationPreLaunch -ErrorAction Stop",
            ) {
                Ok((0, _, _)) => {}
                Ok((c, out, err)) => {
                    return OperationResult {
                        success: false,
                        is_partial: true,
                        outcome_unknown: true,
                        requires_reboot: true,
                        message: format!(
                            "Disable-MMAgent -ApplicationPreLaunch 失败（退出码 {c}）：{}",
                            bound_output(if err.trim().is_empty() { &out } else { &err }, 240)
                        ),
                        ..Default::default()
                    };
                }
                Err(e) => {
                    return OperationResult {
                        success: false,
                        is_partial: true,
                        outcome_unknown: true,
                        requires_reboot: true,
                        message: format!("Disable-MMAgent -ApplicationPreLaunch 异常：{e}"),
                        ..Default::default()
                    };
                }
            }
        }
        match query_mmagent_bool_checked("ApplicationPreLaunch") {
            Ok(false) => {}
            Ok(true) => {
                return OperationResult {
                    success: false,
                    is_partial: write_attempted,
                    outcome_unknown: write_attempted,
                    requires_reboot: write_attempted,
                    message: "ApplicationPreLaunch 关闭后复检仍为开启，原始备份保留。".to_string(),
                    ..Default::default()
                };
            }
            Err(e) => {
                return OperationResult {
                    success: false,
                    is_partial: write_attempted,
                    outcome_unknown: write_attempted,
                    requires_reboot: write_attempted,
                    message: format!("ApplicationPreLaunch 复检失败：{e}"),
                    ..Default::default()
                };
            }
        }

        // Write ALL 4 registry values from PrefetchConfiguration.cs (all already backed up above)
        let mut problems = Vec::new();
        for &(_, hive, path, name, label) in PREFETCH_REG_VALUES {
            write_attempted = true;
            if let Err(e) = reg_write_dword(hive, path, name, 0) {
                problems.push(format!("{label} 写入失败：{e}"));
            }
        }

        if !problems.is_empty() {
            return OperationResult {
                success: false,
                is_partial: write_attempted,
                outcome_unknown: write_attempted,
                requires_reboot: write_attempted,
                message: format!("禁用预读取未完成：{}", problems.join("；")),
                ..Default::default()
            };
        }

        OperationResult::ok_reboot(
            "ApplicationPreLaunch 已通过 MMAgent 定向关闭并复检；其余预读取注册表关闭值已写入，重启后重新检测。SysMain 未停止、未禁用，Windows Search 为独立开关。",
        )
    }
}

fn apply_hyperv_and_vbs(restore: bool) -> OperationResult {
    if restore {
        let mut done = Vec::new();
        let mut skipped = Vec::new();
        let managed = tweak_backup_get_strict("State", "HyperV", "FeatureBackupProtocol")
            .ok()
            .flatten()
            .is_some_and(|b| b.data == "1");

        // 1. Restore hypervisorlaunchtype ONLY if backed up! NEVER force "auto" without backup!
        match tweak_backup_get_strict("State", "HyperV", "LaunchType") {
            Ok(Some(b)) if b.data == "auto" || b.data == "off" => {
                match run_cmd(
                    "bcdedit.exe",
                    &["/set", "{current}", "hypervisorlaunchtype", &b.data],
                ) {
                    Ok((0, _, _)) => {
                        done.push("hypervisor 启动状态已还原".to_string());
                        let _ = tweak_backup_remove("State", "HyperV", "LaunchType");
                    }
                    Ok((c, out, err)) => skipped.push(format!(
                        "bcdedit 失败（退出码 {c}：{}）",
                        bound_output(if err.trim().is_empty() { &out } else { &err }, 180)
                    )),
                    Err(e) => skipped.push(format!("bcdedit 失败（{e}）")),
                }
            }
            Ok(_) if !managed => {
                skipped.push("缺少 hypervisor 原启动状态备份，未改动引导配置".to_string());
            }
            Ok(_) => {}
            Err(e) => return OperationResult::fail(format!("读取 Hyper-V 备份失败：{e}")),
        }

        // 2. Restore backed-up DISM Hyper-V features (Enabled first, Disabled second)
        let mut feature_backups = Vec::new();
        for &feat in HYPERV_FEATURES {
            match tweak_backup_get_strict("State", "HyperVFeatures", feat) {
                Ok(Some(b)) => feature_backups.push((feat, b.data)),
                Ok(None) => {}
                Err(e) => return OperationResult::fail(format!("读取 Hyper-V 功能备份失败：{e}")),
            }
        }
        feature_backups.sort_by_key(|(_, state)| {
            if normalize_hyperv_feature_state(state) == Some("Enabled") {
                0
            } else {
                1
            }
        });
        for (feat, orig_state) in feature_backups {
            let Some(norm_state) = normalize_hyperv_feature_state(&orig_state) else {
                skipped.push(format!(
                    "功能 {feat} 原状态无效（{orig_state}），保留备份且未修改"
                ));
                continue;
            };
            let args: Vec<String> = if norm_state == "Enabled" {
                vec![
                    "/Online".into(),
                    "/NoRestart".into(),
                    "/Enable-Feature".into(),
                    format!("/FeatureName:{feat}"),
                    "/All".into(),
                ]
            } else {
                vec![
                    "/Online".into(),
                    "/NoRestart".into(),
                    "/Disable-Feature".into(),
                    format!("/FeatureName:{feat}"),
                ]
            };
            let refs: Vec<&str> = args.iter().map(String::as_str).collect();
            match run_cmd_timeout("dism.exe", &refs, 300) {
                Ok((0 | 3010, _, _)) => {
                    done.push(format!("功能 {feat} 已还原为 {norm_state}"));
                    let _ = tweak_backup_remove("State", "HyperVFeatures", feat);
                }
                Ok((c, _, _)) => skipped.push(format!("功能 {feat} 恢复失败（退出码 {c}）")),
                Err(e) => skipped.push(format!("功能 {feat} 恢复失败（{e}）")),
            }
        }

        // 3. Restore HvHost / vmms services from backups.json
        for svc in ["HvHost", "vmms"] {
            let svc_key = format!(r"{SERVICES_ROOT}\{svc}");
            match restore_reg_from_unified_store("HKLM", &svc_key, "Start") {
                Ok(true) => done.push(format!("服务 {svc} 启动类型已还原")),
                Ok(false) => {}
                Err(e) => skipped.push(format!("服务 {svc} 还原失败：{e}")),
            }
        }

        // 4. Restore DeviceGuard / HVCI / CredentialGuard ONLY from backup (plus any legacy LsaCfgFlags backup)
        for &(key_path, val_name, label) in DEVICE_GUARD_VALUES {
            match restore_reg_from_unified_store("HKLM", key_path, val_name) {
                Ok(true) => done.push(format!("{label} 已还原")),
                Ok(false) => {}
                Err(e) => skipped.push(format!("{label}：{e}")),
            }
        }
        match restore_reg_from_unified_store("HKLM", LSA_KEY, "LsaCfgFlags") {
            Ok(true) => done.push("Credential Guard (LsaCfgFlags) 已按旧备份还原".to_string()),
            Ok(false) => {}
            Err(e) => skipped.push(format!("Credential Guard (LsaCfgFlags)：{e}")),
        }

        // 5. Transparent legacy fallback: system_tweak_backups.json -> HyperVAndVbs
        let legacy = read_legacy_system_tweak_backups();
        if let Some(leg) = legacy.get("HyperVAndVbs") {
            let (orig_vbs, missing) = match leg {
                Value::Object(obj) => (
                    obj.get("value").and_then(Value::as_u64).map(|v| v as u32),
                    obj.get("missing").and_then(Value::as_bool).unwrap_or(false),
                ),
                Value::Number(n) => (n.as_u64().map(|v| v as u32), false),
                _ => (None, false),
            };
            let wr = if missing {
                reg_delete_value(
                    HKEY_LOCAL_MACHINE,
                    DEVICE_GUARD_KEY,
                    "EnableVirtualizationBasedSecurity",
                )
            } else if let Some(v) = orig_vbs {
                reg_write_dword(
                    HKEY_LOCAL_MACHINE,
                    DEVICE_GUARD_KEY,
                    "EnableVirtualizationBasedSecurity",
                    v,
                )
            } else {
                Err("旧版 VBS 备份无效".to_string())
            };
            match wr {
                Ok(()) => {
                    done.push("VBS 已按旧版备份还原".to_string());
                    remove_legacy_system_tweak_key("HyperVAndVbs");
                }
                Err(e) => skipped.push(e),
            }
        }

        if skipped.is_empty() && managed {
            let _ = tweak_backup_remove("State", "HyperV", "FeatureBackupProtocol");
        }
        if done.is_empty() && !managed {
            return OperationResult::fail(format!(
                "没有 Hyper-V / VBS 的原始备份记录，未改动系统配置。{}",
                if skipped.is_empty() {
                    String::new()
                } else {
                    format!("（{}）", skipped.join("；"))
                }
            ));
        }
        if !skipped.is_empty() {
            return OperationResult::fail(format!(
                "Hyper-V / VBS 已恢复 {} 步，但仍有未恢复项：{}。请检查后重启。",
                done.len(),
                skipped.join("；")
            ));
        }
        OperationResult::ok_reboot(format!(
            "已恢复 Hyper-V / VBS 共 {} 步，重启电脑后生效。",
            done.len()
        ))
    } else {
        let mut done = Vec::new();
        let mut skipped = Vec::new();
        let Some(launch_type) = query_hypervisor_launch_type() else {
            return OperationResult::fail("无法读取 hypervisor 原启动状态，未开始修改。");
        };
        if let Err(e) = tweak_backup_save_state_once("HyperV", "LaunchType", launch_type) {
            return OperationResult::fail(format!("保存 hypervisor 原状态失败，未修改：{e}"));
        }
        if let Err(e) = tweak_backup_save_state_once("HyperV", "FeatureBackupProtocol", "1") {
            return OperationResult::fail(format!("保存 Hyper-V 恢复协议标记失败，未修改：{e}"));
        }

        // 1. bcdedit /set {current} hypervisorlaunchtype off
        match run_cmd(
            "bcdedit.exe",
            &["/set", "{current}", "hypervisorlaunchtype", "off"],
        ) {
            Ok((0, _, _)) => done.push("hypervisor 启动已关闭".to_string()),
            Ok((c, out, err)) => skipped.push(format!(
                "bcdedit 失败（退出码 {c}：{}）",
                bound_output(if err.trim().is_empty() { &out } else { &err }, 180)
            )),
            Err(e) => skipped.push(format!("bcdedit 失败（{e}）")),
        }

        // 2. DISM disable all 9 Hyper-V / VirtualMachinePlatform features with state backup
        for &feat in HYPERV_FEATURES {
            let probe_cmd = format!(
                "(Get-WindowsOptionalFeature -Online -FeatureName '{feat}' -ErrorAction Stop).State.ToString()"
            );
            match run_ps_timeout(&probe_cmd, 45) {
                Ok((0, out, _)) => {
                    let st = out.trim();
                    if let Some(norm_state) = normalize_hyperv_feature_state(st) {
                        if let Err(e) =
                            tweak_backup_save_state_once("HyperVFeatures", feat, norm_state)
                        {
                            skipped.push(format!("功能 {feat} 备份失败：{e}"));
                            continue;
                        }
                        if norm_state == "Disabled" {
                            continue;
                        }
                        let feat_arg = format!("/FeatureName:{feat}");
                        match run_cmd_timeout(
                            "dism.exe",
                            &["/Online", "/NoRestart", "/Disable-Feature", &feat_arg],
                            300,
                        ) {
                            Ok((0 | 3010, _, _)) => done.push(format!("已禁用功能 {feat}")),
                            Ok((c, out2, err2)) => skipped.push(format!(
                                "功能 {feat} 禁用失败（退出码 {c}：{}）",
                                bound_output(
                                    if err2.trim().is_empty() { &out2 } else { &err2 },
                                    160
                                )
                            )),
                            Err(e) => skipped.push(format!("功能 {feat} 禁用失败（{e}）")),
                        }
                    } else {
                        skipped.push(format!("功能 {feat} 原状态不可识别（{st}），未修改"));
                    }
                }
                Ok((_, _, err)) => {
                    skipped.push(format!(
                        "功能 {feat} 原状态无法可靠读取（{}），未修改",
                        bound_output(&err, 120)
                    ));
                }
                Err(e) => skipped.push(format!("功能 {feat} 状态查询失败（{e}）")),
            }
        }

        // 3. HvHost / vmms services: backup Start -> stop -> demand (3)
        for svc in ["HvHost", "vmms"] {
            let svc_key = format!(r"{SERVICES_ROOT}\{svc}");
            if reg_read_dword(HKEY_LOCAL_MACHINE, &svc_key, "Start").is_none() {
                continue;
            }
            if let Err(e) = backup_reg_to_unified_store("HKLM", HKEY_LOCAL_MACHINE, &svc_key, "Start")
            {
                skipped.push(format!("服务 {svc} 备份失败：{e}"));
                continue;
            }
            match set_service_start_and_state(svc, 3, true, false) {
                Ok(()) => done.push(format!("服务 {svc} 已改为手动启动")),
                Err(e) => skipped.push(format!("服务 {svc} 配置失败：{e}")),
            }
        }

        // 4. DeviceGuard: VBS / HVCI / Credential Guard / LsaCfgFlags
        for &(key_path, val_name, label) in DEVICE_GUARD_VALUES {
            if let Err(e) =
                backup_reg_to_unified_store("HKLM", HKEY_LOCAL_MACHINE, key_path, val_name)
            {
                skipped.push(format!("{label} 备份失败：{e}"));
                continue;
            }
            match reg_write_dword(HKEY_LOCAL_MACHINE, key_path, val_name, 0) {
                Ok(()) => done.push(format!("{label} 已关闭")),
                Err(e) => skipped.push(format!("{label} 写入失败：{e}")),
            }
        }

        if done.is_empty() {
            return OperationResult::fail(format!(
                "关闭 Hyper-V / VBS 失败，所有步骤均未成功：{}",
                skipped.join("；")
            ));
        }
        let skip_note = if skipped.is_empty() {
            String::new()
        } else {
            format!(
                "（跳过 {} 项：{}{}）",
                skipped.len(),
                skipped.iter().take(2).cloned().collect::<Vec<_>>().join("；"),
                if skipped.len() > 2 { " 等" } else { "" }
            )
        };
        OperationResult::ok_reboot(format!(
            "已执行关闭 Hyper-V / VBS 共 {} 步操作{skip_note}。重启电脑后生效；重启后 WSL2、虚拟机、Windows 沙盒将不可用。",
            done.len()
        ))
    }
}

fn apply_mmagent_tweak(property: &str, flag: &str, label: &str, restore: bool) -> OperationResult {
    if restore {
        let bak = match tweak_backup_get_strict("State", "MMAgent", property) {
            Ok(b) => b,
            Err(e) => return OperationResult::fail(format!("读取 {label} 备份失败：{e}")),
        };
        let orig_enabled = if let Some(ref b) = bak {
            match b.data.as_str() {
                "1" => true,
                "0" => false,
                _ => return OperationResult::fail(format!("{label} 备份值损坏，未修改。")),
            }
        } else {
            // Transparent legacy fallback
            let legacy = read_legacy_system_tweak_backups();
            match legacy.get(property).and_then(Value::as_bool) {
                Some(b) => b,
                None => return OperationResult::fail(format!("没有 {label} 的原状态备份。")),
            }
        };
        // P0-19: Honor backed-up original bool on restore!
        let verb = if orig_enabled {
            "Enable-MMAgent"
        } else {
            "Disable-MMAgent"
        };
        let cmd = format!("{verb} {flag} -ErrorAction Stop");
        match run_ps(&cmd) {
            Ok((0, _, _)) => {
                let _ = tweak_backup_remove("State", "MMAgent", property);
                remove_legacy_system_tweak_key(property);
                OperationResult::ok_reboot(format!("已恢复 {label} 修改前的状态，重启后生效。"))
            }
            Ok((c, out, err)) => OperationResult::fail(format!(
                "恢复 {label} 失败（退出码 {c}）：{}",
                bound_output(if err.trim().is_empty() { &out } else { &err }, 240)
            )),
            Err(e) => OperationResult::fail(e),
        }
    } else {
        let orig = match query_mmagent_bool_checked(property) {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(format!("无法读取 {label} 原状态：{e}")),
        };
        if let Err(e) =
            tweak_backup_save_state_once("MMAgent", property, if orig { "1" } else { "0" })
        {
            return OperationResult::fail(format!("保存 {label} 备份失败，未修改：{e}"));
        }
        let cmd = format!("Disable-MMAgent {flag} -ErrorAction Stop");
        match run_ps(&cmd) {
            Ok((0, _, _)) => OperationResult::ok_reboot(format!("已关闭 {label}，重启后生效。")),
            Ok((c, out, err)) => OperationResult::fail(format!(
                "关闭 {label} 失败（退出码 {c}）：{}",
                bound_output(if err.trim().is_empty() { &out } else { &err }, 240)
            )),
            Err(e) => OperationResult::fail(e),
        }
    }
}

pub fn apply_system_tweak(tweak: &str, restore: bool) -> OperationResult {
    if tweak != "MouseAccelerationOff" && !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    match tweak {
        "MouseAccelerationOff" => {
            let _mouse_guard = match acquire_mouse_settings_mutex() {
                Ok(g) => g,
                Err(e) => return OperationResult::fail(e),
            };
            if restore {
                let rt_bak = match tweak_backup_get_strict("State", "MouseAcceleration", "Runtime")
                {
                    Ok(v) => v,
                    Err(e) => return OperationResult::fail(format!("读取鼠标运行参数备份失败：{e}")),
                };
                let sp_bak = match tweak_backup_get_strict("HKCU", MOUSE_KEY, "MouseSpeed") {
                    Ok(v) => v,
                    Err(e) => return OperationResult::fail(format!("读取鼠标备份失败：{e}")),
                };
                let t1_bak = match tweak_backup_get_strict("HKCU", MOUSE_KEY, "MouseThreshold1") {
                    Ok(v) => v,
                    Err(e) => return OperationResult::fail(format!("读取鼠标备份失败：{e}")),
                };
                let t2_bak = match tweak_backup_get_strict("HKCU", MOUSE_KEY, "MouseThreshold2") {
                    Ok(v) => v,
                    Err(e) => return OperationResult::fail(format!("读取鼠标备份失败：{e}")),
                };

                if rt_bak.is_some() || sp_bak.is_some() || t1_bak.is_some() || t2_bak.is_some() {
                    let (t1, t2, accel) = if let Some(ref rt) = rt_bak {
                        match parse_mouse_runtime_json(&rt.data) {
                            Ok(p) => p,
                            Err(e) => return OperationResult::fail(e),
                        }
                    } else {
                        let parse_reg = |bak: &Option<TweakBackupEntry>| -> Result<i32, String> {
                            let Some(b) = bak else {
                                return Err("旧鼠标备份不完整，未猜测默认值，请核对后恢复。".to_string());
                            };
                            if !b.value_kind.eq_ignore_ascii_case("String") {
                                return Err("旧鼠标备份类型损坏，未猜测默认值。".to_string());
                            }
                            b.data
                                .trim()
                                .parse::<i32>()
                                .map_err(|_| "旧鼠标备份数值损坏，未猜测默认值。".to_string())
                        };
                        let t1 = match parse_reg(&t1_bak) {
                            Ok(v) => v,
                            Err(e) => return OperationResult::fail(e),
                        };
                        let t2 = match parse_reg(&t2_bak) {
                            Ok(v) => v,
                            Err(e) => return OperationResult::fail(e),
                        };
                        let accel = match parse_reg(&sp_bak) {
                            Ok(v) => v,
                            Err(e) => return OperationResult::fail(e),
                        };
                        if !is_valid_mouse_params(t1, t2, accel) {
                            return OperationResult::fail("旧鼠标备份参数无效。");
                        }
                        (t1, t2, accel)
                    };
                    if let Err(e) = apply_mouse_params_verified((t1, t2, accel), false) {
                        return OperationResult::unknown(e);
                    }
                    let reg_baks = [
                        ("MouseSpeed", sp_bak),
                        ("MouseThreshold1", t1_bak),
                        ("MouseThreshold2", t2_bak),
                    ];
                    for (name, bak_opt) in &reg_baks {
                        if let Some(entry) = bak_opt {
                            if let Err(e) = tweak_backup_restore_reg(entry) {
                                return OperationResult::unknown(format!(
                                    "鼠标登记值 {name} 恢复失败，备份保留：{e}"
                                ));
                            }
                            if let Err(e) = verify_tweak_backup_reg_readback(entry) {
                                return OperationResult::unknown(format!(
                                    "鼠标登记值 {name} 回读失败，备份保留：{e}"
                                ));
                            }
                        }
                    }
                    for (name, bak_opt) in &reg_baks {
                        if bak_opt.is_some() {
                            if let Err(e) = tweak_backup_remove("HKCU", MOUSE_KEY, name) {
                                return OperationResult::unknown(format!(
                                    "鼠标登记值已恢复，但备份归档失败：{e}"
                                ));
                            }
                        }
                    }
                    if rt_bak.is_some() {
                        if let Err(e) =
                            tweak_backup_remove("State", "MouseAcceleration", "Runtime")
                        {
                            return OperationResult::unknown(format!(
                                "鼠标运行参数已恢复，但备份归档失败：{e}"
                            ));
                        }
                    }
                    remove_legacy_system_tweak_key("MouseAccelerationOff");
                    return OperationResult::ok("已恢复鼠标原设置，立即生效并通过回读。");
                }

                // Legacy system_tweak_backups.json fallback
                let legacy = read_legacy_system_tweak_backups();
                let Some(entry) = legacy.get("MouseAccelerationOff") else {
                    return OperationResult::fail("未找到鼠标加速原始备份，未修改。");
                };
                let (speed, t1, t2) = match entry {
                    Value::Object(obj) => {
                        let Some(sp) = obj.get("MouseSpeed").and_then(Value::as_str) else {
                            return OperationResult::fail("鼠标加速备份缺少 MouseSpeed，已保留。");
                        };
                        let Some(th1) = obj.get("MouseThreshold1").and_then(Value::as_str) else {
                            return OperationResult::fail("鼠标加速备份缺少 MouseThreshold1，已保留。");
                        };
                        let Some(th2) = obj.get("MouseThreshold2").and_then(Value::as_str) else {
                            return OperationResult::fail("鼠标加速备份缺少 MouseThreshold2，已保留。");
                        };
                        (sp.to_string(), th1.to_string(), th2.to_string())
                    }
                    Value::String(s) => (s.clone(), "6".to_string(), "10".to_string()),
                    _ => return OperationResult::fail("鼠标加速备份格式无效，已保留。"),
                };
                let (Ok(n_t1), Ok(n_t2), Ok(n_sp)) = (
                    t1.trim().parse::<i32>(),
                    t2.trim().parse::<i32>(),
                    speed.trim().parse::<i32>(),
                ) else {
                    return OperationResult::fail("鼠标加速备份数值无效，已保留。");
                };
                if !is_valid_mouse_params(n_t1, n_t2, n_sp) {
                    return OperationResult::fail("鼠标加速备份参数超出有效范围，已保留。");
                }
                if let Err(e) = apply_mouse_params_verified((n_t1, n_t2, n_sp), false) {
                    return OperationResult::unknown(e);
                }
                for (k, v) in [
                    ("MouseSpeed", speed.as_str()),
                    ("MouseThreshold1", t1.as_str()),
                    ("MouseThreshold2", t2.as_str()),
                ] {
                    if let Err(e) = reg_write_string(HKEY_CURRENT_USER, MOUSE_KEY, k, v, false) {
                        return OperationResult::unknown(format!(
                            "鼠标登记值 {k} 恢复失败，备份保留：{e}"
                        ));
                    }
                    if reg_read_string(HKEY_CURRENT_USER, MOUSE_KEY, k).as_deref() != Some(v) {
                        return OperationResult::unknown(format!(
                            "鼠标登记值 {k} 回读不一致，备份保留。"
                        ));
                    }
                }
                remove_legacy_system_tweak_key("MouseAccelerationOff");
                OperationResult::ok("已恢复鼠标加速原始设置（MouseSpeed 与双阈值），立即生效并通过回读。")
            } else {
                let Some((rt_t1, rt_t2, rt_accel)) = read_mouse_params_live()
                    .filter(|&(t1, t2, accel)| is_valid_mouse_params(t1, t2, accel))
                else {
                    return OperationResult::fail("无法确认鼠标原始运行参数，未修改。");
                };
                let rt_json = json!({
                    "Threshold1": rt_t1,
                    "Threshold2": rt_t2,
                    "Acceleration": rt_accel,
                })
                .to_string();
                if let Err(e) =
                    tweak_backup_save_state_once("MouseAcceleration", "Runtime", &rt_json)
                {
                    return OperationResult::fail(format!("保存鼠标运行参数备份失败：{e}"));
                }
                for name in ["MouseSpeed", "MouseThreshold1", "MouseThreshold2"] {
                    if let Err(e) =
                        backup_reg_to_unified_store("HKCU", HKEY_CURRENT_USER, MOUSE_KEY, name)
                    {
                        return OperationResult::fail(format!("保存鼠标加速备份失败：{e}"));
                    }
                }
                if let Err(e) = apply_mouse_params_verified((0, 0, 0), true) {
                    return OperationResult::unknown(e);
                }
                for k in ["MouseSpeed", "MouseThreshold1", "MouseThreshold2"] {
                    if let Err(e) = reg_write_string(HKEY_CURRENT_USER, MOUSE_KEY, k, "0", false) {
                        return OperationResult::unknown(format!(
                            "鼠标实时参数已修改，但写入注册表 {k} 失败：{e}"
                        ));
                    }
                    if reg_read_string(HKEY_CURRENT_USER, MOUSE_KEY, k).as_deref() != Some("0") {
                        return OperationResult::unknown(format!(
                            "鼠标实时参数已修改，但注册表 {k} 回读不一致。"
                        ));
                    }
                }
                OperationResult::ok("鼠标加速已关闭（含双阈值并实时生效且通过回读）。")
            }
        }
        "Prefetch" => apply_prefetch(restore),
        "HyperVAndVbs" => apply_hyperv_and_vbs(restore),
        "MemoryCompression" => apply_mmagent_tweak(
            "MemoryCompression",
            "-MemoryCompression",
            "内存压缩",
            restore,
        ),
        "PageCombining" => {
            apply_mmagent_tweak("PageCombining", "-PageCombining", "分页合并", restore)
        }
        "HardwareGpuScheduling" => {
            if restore {
                match restore_reg_from_unified_store("HKLM", GRAPHICS_DRIVERS_KEY, "HwSchMode") {
                    Ok(true) => {
                        remove_legacy_system_tweak_key("HardwareGpuScheduling");
                        return OperationResult::ok_reboot("已按备份恢复 HAGS 设置，重启后生效。");
                    }
                    Ok(false) => {}
                    Err(e) => return OperationResult::fail(e),
                }
                let legacy = read_legacy_system_tweak_backups();
                let Some(rec) = legacy.get("HardwareGpuScheduling") else {
                    return OperationResult::fail("未找到 HAGS 原始备份，未修改。");
                };
                let (orig, missing) = match rec {
                    Value::Object(obj) => (
                        obj.get("value").and_then(Value::as_u64).map(|v| v as u32),
                        obj.get("missing").and_then(Value::as_bool).unwrap_or(false),
                    ),
                    Value::Number(n) => (n.as_u64().map(|v| v as u32), false),
                    _ => return OperationResult::fail("HAGS 备份格式无效，已保留。"),
                };
                let wr = if missing {
                    reg_delete_value(HKEY_LOCAL_MACHINE, GRAPHICS_DRIVERS_KEY, "HwSchMode")
                } else if let Some(v) = orig {
                    reg_write_dword(HKEY_LOCAL_MACHINE, GRAPHICS_DRIVERS_KEY, "HwSchMode", v)
                } else {
                    return OperationResult::fail("HAGS 备份值损坏或缺失，未修改，原始备份已保留。");
                };
                if let Err(e) = wr {
                    return OperationResult::fail(e);
                }
                remove_legacy_system_tweak_key("HardwareGpuScheduling");
                OperationResult::ok_reboot("已按备份恢复 HAGS 设置，重启后生效。")
            } else {
                if let Err(e) = backup_reg_to_unified_store(
                    "HKLM",
                    HKEY_LOCAL_MACHINE,
                    GRAPHICS_DRIVERS_KEY,
                    "HwSchMode",
                ) {
                    return OperationResult::fail(format!("保存 HAGS 备份失败，未写入：{e}"));
                }
                match reg_write_dword(HKEY_LOCAL_MACHINE, GRAPHICS_DRIVERS_KEY, "HwSchMode", 2) {
                    Ok(()) => {
                        OperationResult::ok_reboot("已开启硬件加速 GPU 调度（HwSchMode=2），重启后生效。")
                    }
                    Err(e) => OperationResult::fail(e),
                }
            }
        }
        "WSearchOff" => {
            if restore {
                match restore_reg_from_unified_store("HKLM", WSEARCH_KEY, "Start") {
                    Ok(true) => {
                        remove_legacy_system_tweak_key("WSearchOff");
                        return OperationResult::ok_reboot(
                            "已恢复 Windows Search 服务设置，重启后生效。",
                        );
                    }
                    Ok(false) => {}
                    Err(e) => return OperationResult::fail(e),
                }
                let legacy = read_legacy_system_tweak_backups();
                let Some(orig) = legacy
                    .get("WSearchOff")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32)
                else {
                    return OperationResult::fail("Windows Search 没有本工具的备份记录。");
                };
                if let Err(e) = set_service_start_and_state("WSearch", orig, false, orig == 2) {
                    return OperationResult::fail(e);
                }
                remove_legacy_system_tweak_key("WSearchOff");
                OperationResult::ok_reboot("已按备份恢复 Windows Search 服务。")
            } else {
                let svc = query_service("WSearch");
                if let Some(err) = svc.query_error {
                    return OperationResult::fail(format!(
                        "无法可靠读取 WSearch 服务配置（Win32 {err}），未修改。"
                    ));
                }
                if !svc.exists {
                    return OperationResult::fail("本机未找到 WSearch 服务。");
                }
                if let Err(e) =
                    backup_reg_to_unified_store("HKLM", HKEY_LOCAL_MACHINE, WSEARCH_KEY, "Start")
                {
                    return OperationResult::fail(format!("保存 WSearch 备份失败，未修改：{e}"));
                }
                match set_service_start_and_state("WSearch", 4, true, false) {
                    Ok(()) => OperationResult::ok_reboot(
                        "已禁用 Windows Search 服务，重启后生效。（SysMain 未动，内存压缩不受影响）",
                    ),
                    Err(e) => OperationResult::fail(e),
                }
            }
        }
        "SysMainMemorySupport" => {
            let svc = query_service("SysMain");
            if let Some(err) = svc.query_error {
                return OperationResult::fail(format!(
                    "SysMain 配置或运行状态读取失败（Win32 {err}），未修改。"
                ));
            }
            if !svc.exists {
                return OperationResult::fail("本机未找到 SysMain 服务。");
            }
            if restore {
                match tweak_backup_get_strict("State", "LowMemory", "SysMain") {
                    Ok(Some(b)) => {
                        let Ok(v) = serde_json::from_str::<Value>(&b.data) else {
                            return OperationResult::fail("SysMain 备份值无效。");
                        };
                        let start = v.get("Start").and_then(Value::as_u64).unwrap_or(0) as u32;
                        let running = v.get("Running").and_then(Value::as_bool).unwrap_or(false);
                        let delayed = v.get("Delayed").and_then(Value::as_i64);
                        if !matches!(start, 2 | 3 | 4) {
                            return OperationResult::fail("SysMain 备份启动类型无效。");
                        }
                        if let Err(e) = set_service_start_and_state_ex(
                            "SysMain",
                            start,
                            if start == 2 {
                                Some(delayed == Some(1))
                            } else {
                                None
                            },
                            !running,
                            running,
                            5000,
                            true,
                        ) {
                            return OperationResult::unknown(format!("恢复 SysMain 失败：{e}"));
                        }
                        let delayed_res = match delayed {
                            None => {
                                reg_delete_value(HKEY_LOCAL_MACHINE, SYSMAIN_KEY, "DelayedAutoStart")
                            }
                            Some(d) => reg_write_dword(
                                HKEY_LOCAL_MACHINE,
                                SYSMAIN_KEY,
                                "DelayedAutoStart",
                                d as u32,
                            ),
                        };
                        if let Err(e) = delayed_res {
                            return OperationResult::unknown(format!(
                                "恢复 SysMain 延迟启动原值失败，备份保留：{e}"
                            ));
                        }
                        let _ = tweak_backup_remove("State", "LowMemory", "SysMain");
                        remove_legacy_system_tweak_key("SysMainMemorySupport");
                        return OperationResult::ok_reboot("已按备份恢复 SysMain 原配置。");
                    }
                    Ok(None) => {}
                    Err(e) => return OperationResult::fail(format!("读取 SysMain 备份失败：{e}")),
                }
                let legacy = read_legacy_system_tweak_backups();
                let Some(orig) = legacy
                    .get("SysMainMemorySupport")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32)
                    .filter(|&v| matches!(v, 2 | 3 | 4))
                else {
                    return OperationResult::fail("未找到有效的 SysMain 原始备份，未修改。");
                };
                if let Err(e) = set_service_start_and_state("SysMain", orig, orig == 4, orig == 2) {
                    return OperationResult::fail(e);
                }
                remove_legacy_system_tweak_key("SysMainMemorySupport");
                OperationResult::ok("已按备份恢复 SysMain 服务配置。")
            } else {
                if !matches!(svc.start_type, 2 | 3 | 4) || !matches!(svc.current_state, 1 | 4) {
                    return OperationResult::fail("SysMain 配置或运行状态待确认，未修改。");
                }
                let delayed = match reg_read_value_checked(
                    HKEY_LOCAL_MACHINE,
                    SYSMAIN_KEY,
                    "DelayedAutoStart",
                ) {
                    Ok(RegReadValue::Missing) => None,
                    Ok(RegReadValue::Dword(v)) if v == 0 || v == 1 => Some(v as i32),
                    _ => return OperationResult::fail("SysMain 延迟启动配置不可读，未修改。"),
                };
                let orig_json = json!({
                    "Start": svc.start_type as i32,
                    "Running": svc.running,
                    "Delayed": delayed,
                })
                .to_string();
                if let Err(e) = tweak_backup_save_state_once("LowMemory", "SysMain", &orig_json) {
                    return OperationResult::fail(format!("保存 SysMain 备份失败，未修改：{e}"));
                }
                match set_service_start_and_state_ex(
                    "SysMain",
                    2,
                    Some(delayed == Some(1)),
                    false,
                    true,
                    5000,
                    true,
                ) {
                    Ok(()) => OperationResult::ok("已将 SysMain 设为自动启动并确认运行。"),
                    Err(e) => OperationResult::unknown(e),
                }
            }
        }
        _ => OperationResult::fail(format!("未支持的系统优化项：{tweak}")),
    }
}

pub fn get_vbs_runtime_summary() -> String {
    let vbs = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        DEVICE_GUARD_KEY,
        "EnableVirtualizationBasedSecurity",
    );
    match vbs {
        Some(0) => "DeviceGuard 注册表已配置关闭 VBS（如需确认内核实时状态请核对系统信息）。".to_string(),
        Some(1) => "DeviceGuard 注册表已启用 VBS。".to_string(),
        _ => "VBS 未显式配置（系统默认状态）。".to_string(),
    }
}

// ---------------- Advanced Tweak Groups (All 15 Official Groups, Unified backups.json) ----------------

#[derive(Clone, Copy)]
enum AdvRegVal {
    Dword(u32),
    Str(&'static str),
}

#[derive(Clone, Copy)]
struct AdvRegSpec {
    hkcu: bool,
    path: &'static str,
    name: &'static str,
    val: AdvRegVal,
}

#[derive(Clone, Copy)]
struct AdvGroupDef {
    id: &'static str,
    name: &'static str,
    desc: &'static str,
    risk_note: &'static str,
    risk: &'static str,
    category: &'static str,
    regs: &'static [AdvRegSpec],
    services: &'static [&'static str],
    tasks: &'static [&'static str],
}

const fn rd(hkcu: bool, path: &'static str, name: &'static str, v: u32) -> AdvRegSpec {
    AdvRegSpec {
        hkcu,
        path,
        name,
        val: AdvRegVal::Dword(v),
    }
}
const fn rs(hkcu: bool, path: &'static str, name: &'static str, v: &'static str) -> AdvRegSpec {
    AdvRegSpec {
        hkcu,
        path,
        name,
        val: AdvRegVal::Str(v),
    }
}

const ADV_GROUPS: &[AdvGroupDef] = &[
    AdvGroupDef {
        id: "telemetry",
        name: "遥测与数据采集",
        desc: "禁用诊断跟踪服务（DiagTrack/dmwappush/diagsvc）、遥测策略 AllowTelemetry=0、兼容性数据采集与 CEIP 计划任务",
        risk_note: "影响 Microsoft 诊断数据的收集能力；个别系统诊断功能将没有数据",
        risk: "High",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\SQMClient\Windows", "CEIPEnable", 0),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\CompatTelRunner.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\DeviceCensus.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\AggregatorHost.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\mobsync.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
        ],
        services: &["DiagTrack", "dmwappushservice", "diagsvc", "diagnosticshub.standardcollector.service"],
        tasks: &[
            r"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            r"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
            r"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
            r"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
            r"\Microsoft\Windows\Application Experience\PcaPatchDbTask",
        ],
    },
    AdvGroupDef {
        id: "wer",
        name: "错误报告（WER）",
        desc: "禁用 Windows 错误报告服务与队列上报任务，写入 Disabled=1",
        risk_note: "应用崩溃后不再上传错误报告；错误报告中心将无数据",
        risk: "Medium",
        category: "Telemetry",
        regs: &[rd(false, r"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1)],
        services: &["WerSvc", "WercplSupport"],
        tasks: &[r"\Microsoft\Windows\Windows Error Reporting\QueueReporting"],
    },
    AdvGroupDef {
        id: "cortana",
        name: "Cortana 与输入个性化",
        desc: "关闭语音激活、云端输入个性化（TIPC）、手写/墨迹隐式收集、Cortana 策略",
        risk_note: "开始菜单/输入法的云联想与语音助手能力下降",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(true, r"Software\Microsoft\Input\TIPC", "Enabled", 0),
            rd(true, r"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsActivateWithVoice", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0),
            rd(true, r"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "location",
        name: "位置与搜索",
        desc: "禁用定位服务与策略、Bing 网页搜索、搜索使用位置",
        risk_note: "开始菜单/任务栏搜索只搜本机文件；地图与天气等定位功能失效",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsAccessLocation", 2),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "DisableWebSearch", 1),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "AllowSearchToUseLocation", 0),
        ],
        services: &["lfsvc"],
        tasks: &[],
    },
    AdvGroupDef {
        id: "ads",
        name: "广告与推荐内容",
        desc: "关闭锁屏/开始菜单/设置页的推广内容与「建议」、消费者功能推送",
        risk_note: "只影响推广展示，不影响系统功能",
        risk: "Low",
        category: "Telemetry",
        regs: &[
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "ContentDeliveryAllowed", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "OemPreInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "PreInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338393Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-88000326Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableSoftLanding", 1),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "cloudsync",
        name: "云同步与传递优化",
        desc: "禁用设置云同步、地图自动更新、商店自动下载、传递优化（DODownloadMode=0）",
        risk_note: "多设备设置不再同步；Windows 更新不再从局域网/互联网共享下载",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSync", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSyncUserOverride", 1),
            rd(false, r"SYSTEM\Maps", "AutoUpdateEnabled", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\WindowsStore", "AutoDownload", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "uwpbg",
        name: "UWP 后台应用",
        desc: "全局禁用 UWP 应用后台运行（GlobalUserDisabled、BackgroundAppGlobalToggle、embeddedmode 服务）",
        risk_note: "Microsoft Store 应用不能在后台推送/刷新",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0),
        ],
        services: &["embeddedmode"],
        tasks: &[],
    },
    AdvGroupDef {
        id: "updates",
        name: "禁用 Windows 更新",
        desc: "停止并禁用更新服务（wuauserv/UsoSvc/WaaSMedicSvc/uhssvc）、策略 NoAutoUpdate=1、排除驱动更新、禁用更新计划任务",
        risk_note: "系统将不再接收安全更新；需恢复时关闭本开关或手动开启 wuauserv 服务",
        risk: "Critical",
        category: "Updates",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", 1),
        ],
        services: &["wuauserv", "UsoSvc", "WaaSMedicSvc", "uhssvc"],
        tasks: &[
            r"\Microsoft\Windows\WindowsUpdate\Scheduled Start",
            r"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan",
        ],
    },
    AdvGroupDef {
        id: "defender_rt",
        name: "Defender 实时防护",
        desc: "Set-MpPreference 关闭实时监控（含行为监控、PUA 策略归零）",
        risk_note: "系统将失去实时病毒/恶意软件拦截；若篡改保护已开启需先在安全中心手动关闭",
        risk: "Critical",
        category: "Security",
        regs: &[rd(false, r"SOFTWARE\Policies\Microsoft\Windows Defender", "PUAProtection", 0)],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "defender_svc",
        name: "Defender 服务全套",
        desc: "禁用 Microsoft Defender 相关服务与 Defender 计划任务",
        risk_note: "安全中心将显示无防病毒 provider；联网风险自负",
        risk: "Critical",
        category: "Security",
        regs: &[],
        services: &["Sense", "MsSecCore", "MsSecFlt", "wscsvc", "SgrmAgent", "webthreatdefsvc", "WinDefend"],
        tasks: &[
            r"\Microsoft\Windows\Windows Defender\Windows Defender Cache Maintenance",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Cleanup",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Verification",
        ],
    },
    AdvGroupDef {
        id: "smartscreen",
        name: "SmartScreen 关闭",
        desc: "Explorer SmartScreenEnabled=Off、策略 EnableSmartScreen=0、Edge SmartScreen 策略关闭",
        risk_note: "运行未知下载文件时不再弹出拦截；Edge 钓鱼网站防护关闭",
        risk: "Critical",
        category: "Security",
        regs: &[
            rs(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Off"),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Edge", "SmartScreenEnabled", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "uac",
        name: "UAC 降级",
        desc: "ConsentPromptBehaviorAdmin=0 + PromptOnSecureDesktop=0：管理员提权不再弹确认",
        risk_note: "任何程序请求管理员权限时直接通过，强烈不建议日常使用",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 0),
            rd(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "firewall",
        name: "防火墙关闭",
        desc: "三个配置文件（域/专用/公用）EnableFirewall=0",
        risk_note: "系统完全暴露于网络环境（Xbox 联机部分功能可能受影响）",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\DomainProfile", "EnableFirewall", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile", "EnableFirewall", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile", "EnableFirewall", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "miscsec",
        name: "其他安全功能",
        desc: "AMSI 反恶意软件扫描接口、WPBT 固件执行、Smart App Control、安全中心通知",
        risk_note: "AMSI 关闭后部分脚本扫描能力失效；SAC 关闭后不可再次开启，请谨慎",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SOFTWARE\Microsoft\Wbem", "AmsiEnable", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1),
            rd(false, r"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", 0),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "UpdatesDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "FirewallDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "AntiVirusDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "AntiSpywareDisableNotify", 1),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "tasks",
        name: "计划任务批量精简",
        desc: "禁用非必要的系统计划任务：诊断类、体验分析、地图、语言组件、WinSAT、远程协助、设备信息、设置同步上传",
        risk_note: "内存诊断、磁盘诊断等维护能力关闭；可随时还原",
        risk: "Medium",
        category: "Updates",
        regs: &[],
        services: &[],
        tasks: &[
            r"\Microsoft\Windows\Autochk\Proxy",
            r"\Microsoft\Windows\Chkdsk\ProactiveScan",
            r"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
            r"\Microsoft\Windows\MemoryDiagnostic\ProcessMemoryDiagnosticEvents",
            r"\Microsoft\Windows\MemoryDiagnostic\RunFullMemoryDiagnostic",
            r"\Microsoft\Windows\Maps\MapsToastTask",
            r"\Microsoft\Windows\Maps\MapsUpdateTask",
            r"\Microsoft\Windows\LanguageComponentsInstaller\Installation",
            r"\Microsoft\Windows\LanguageComponentsInstaller\ReconcileLanguageResources",
            r"\Microsoft\Windows\WinSAT\WinSAT",
            r"\Microsoft\Windows\RemoteAssistance\RemoteAssistanceTask",
            r"\Microsoft\Windows\Device Information\Device",
            r"\Microsoft\Windows\SettingSync\BackgroundUploadTask",
        ],
    },
];

fn legacy_adv_backup_path() -> PathBuf {
    app_data_root().join("advanced_tweak_backups.json")
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct LegacyAdvBackupRec {
    kind: String,
    data: String,
}

fn load_legacy_adv_backups() -> HashMap<String, LegacyAdvBackupRec> {
    std::fs::read_to_string(legacy_adv_backup_path())
        .ok()
        .and_then(|raw| serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)).ok())
        .unwrap_or_default()
}

fn save_legacy_adv_backups(map: &HashMap<String, LegacyAdvBackupRec>) -> Result<(), String> {
    let p = legacy_adv_backup_path();
    if map.is_empty() {
        match std::fs::remove_file(&p) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(format!("清理旧高级优化备份文件失败：{e}")),
        }
    } else {
        let txt = serde_json::to_string_pretty(map)
            .map_err(|e| format!("序列化旧高级优化备份失败：{e}"))?;
        atomic_write(&p, &txt)
    }
}

fn find_adv_group(id: &str) -> Option<&'static AdvGroupDef> {
    let needle = id.trim();
    ADV_GROUPS.iter().find(|g| g.id.eq_ignore_ascii_case(needle))
}

pub fn has_advanced_group_backup(group_id: &str) -> bool {
    let Some(g) = find_adv_group(group_id) else {
        return false;
    };
    let unified = tweak_backup_read_all();
    let has_u = |hive: &str, key: &str, val: &str| {
        let id = tweak_backup_make_id(hive, key, val);
        unified.iter().any(|e| e.id.to_lowercase() == id)
    };
    let legacy = load_legacy_adv_backups();
    for r in g.regs {
        let hive = if r.hkcu { "HKCU" } else { "HKLM" };
        if has_u(hive, r.path, r.name)
            || legacy.contains_key(&format!("{hive}|{}|{}", r.path, r.name))
        {
            return true;
        }
    }
    for &svc in g.services {
        let sk = format!(r"{SERVICES_ROOT}\{svc}");
        if has_u("HKLM", &sk, "Start") || legacy.contains_key(&format!("SVC|{svc}")) {
            return true;
        }
    }
    for &t in g.tasks {
        if has_u("State", "AdvTask", t) || legacy.contains_key(&format!("TASK|{t}")) {
            return true;
        }
    }
    false
}

pub fn has_any_advanced_group_backup() -> bool {
    ADV_GROUPS.iter().any(|g| has_advanced_group_backup(g.id))
}

pub fn get_advanced_groups() -> Vec<Value> {
    ADV_GROUPS
        .iter()
        .map(|g| {
            let mut applied = true;
            let mut notes = Vec::new();
            for r in g.regs {
                let hive = if r.hkcu {
                    HKEY_CURRENT_USER
                } else {
                    HKEY_LOCAL_MACHINE
                };
                let ok = match r.val {
                    AdvRegVal::Dword(v) => reg_read_dword(hive, r.path, r.name) == Some(v),
                    AdvRegVal::Str(s) => reg_read_string(hive, r.path, r.name)
                        .map(|cur| cur.eq_ignore_ascii_case(s))
                        .unwrap_or(false),
                };
                if !ok {
                    applied = false;
                    break;
                }
            }
            if applied && g.id == "defender_rt" {
                match query_defender_status_ps(defender_config()) {
                    Some((_, false, _)) => {}
                    _ => applied = false,
                }
            }
            if applied {
                for &svc in g.services {
                    let st = query_service(svc);
                    if st.query_error.is_some() {
                        applied = false;
                        break;
                    }
                    if !st.exists {
                        notes.push(format!("{svc} 不存在"));
                        continue;
                    }
                    if st.start_type != 4 {
                        applied = false;
                        break;
                    }
                }
            }
            if applied && !g.tasks.is_empty() {
                let mut unknown = 0usize;
                for &t in g.tasks {
                    match query_task_disabled(t) {
                        Some(false) => {
                            applied = false;
                            break;
                        }
                        None => unknown += 1,
                        Some(true) => {}
                    }
                }
                if applied && unknown == g.tasks.len() {
                    applied = false;
                } else if applied && unknown > 0 {
                    notes.push(format!("{unknown} 个计划任务状态未知"));
                }
            }
            if applied && g.regs.is_empty() && g.services.is_empty() && g.tasks.is_empty() {
                applied = false;
            }
            json!({
                "id": g.id,
                "displayName": g.name,
                "description": g.desc,
                "category": g.category,
                "risk": g.risk,
                "riskNote": g.risk_note,
                "isApplied": applied,
                "detail": if applied { notes.join("；") } else { String::new() }
            })
        })
        .collect()
}

pub fn apply_advanced_group(group_id: &str, restore: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let Some(group) = find_adv_group(group_id) else {
        return OperationResult::fail(format!("未知的高级优化分组：{group_id}"));
    };
    if let Err(e) = tweak_backup_read_all_strict() {
        return OperationResult::fail(format!("高级优化备份读取失败，未修改系统：{e}"));
    }

    if !restore {
        let mut problems = Vec::new();
        for r in group.regs {
            let (hive_name, hive) = if r.hkcu {
                ("HKCU", HKEY_CURRENT_USER)
            } else {
                ("HKLM", HKEY_LOCAL_MACHINE)
            };
            if let Err(e) = backup_reg_to_unified_store(hive_name, hive, r.path, r.name) {
                problems.push(format!("{}\\{}: 原值备份失败，拒绝覆盖 ({e})", r.path, r.name));
                continue;
            }
            let wr = match r.val {
                AdvRegVal::Dword(v) => reg_write_dword(hive, r.path, r.name, v),
                AdvRegVal::Str(s) => reg_write_string(hive, r.path, r.name, s, false),
            };
            if let Err(e) = wr {
                problems.push(format!("{}\\{}: {e}", r.path, r.name));
            }
        }
        for &svc in group.services {
            let st = query_service(svc);
            if let Some(err) = st.query_error {
                problems.push(format!("服务 {svc}: 无法读取配置（Win32 {err}），未修改"));
                continue;
            }
            if !st.exists {
                continue;
            }
            let svc_key = format!(r"{SERVICES_ROOT}\{svc}");
            if let Err(e) =
                backup_reg_to_unified_store("HKLM", HKEY_LOCAL_MACHINE, &svc_key, "Start")
            {
                problems.push(format!("服务 {svc}: 备份失败 ({e})"));
                continue;
            }
            if let Err(e) = set_service_start_and_state(svc, 4, true, false) {
                problems.push(format!("服务 {svc}: {e}"));
            }
        }
        let mut task_failed = 0usize;
        for &t in group.tasks {
            if let Some(was_disabled) = query_task_disabled(t) {
                if let Err(e) = tweak_backup_save_state_once(
                    "AdvTask",
                    t,
                    if was_disabled { "disabled" } else { "enabled" },
                ) {
                    problems.push(format!("计划任务 {t}: 备份失败，拒绝修改 ({e})"));
                    continue;
                }
            }
            if !matches!(
                run_cmd("schtasks.exe", &["/Change", "/TN", t, "/DISABLE"]),
                Ok((0, _, _))
            ) {
                task_failed += 1;
            }
        }
        if group.id == "defender_rt" {
            let cmd = "try { Set-MpPreference -DisableRealtimeMonitoring $true -ErrorAction Stop; Write-Output OK } catch { Write-Output $_.Exception.Message; exit 1 }";
            if !matches!(run_ps(cmd), Ok((0, _, _))) {
                problems.push(
                    "实时监控未能关闭（请在 Windows 安全中心手动关闭篡改防护后重试）".to_string(),
                );
            }
        }
        if !problems.is_empty() {
            return OperationResult::fail(format!(
                "应用「{}」部分失败：{}",
                group.name,
                problems
                    .iter()
                    .take(3)
                    .cloned()
                    .collect::<Vec<_>>()
                    .join("；")
            ));
        }
        let note = if task_failed > 0 {
            format!("（{task_failed} 个计划任务因权限跳过）")
        } else {
            String::new()
        };
        OperationResult::ok(format!("已应用「{}」{note}。", group.name))
    } else {
        let mut restored = 0usize;
        let mut failed_items = Vec::new();
        let mut legacy = load_legacy_adv_backups();
        let mut legacy_changed = false;

        for r in group.regs {
            let (hive_name, hive) = if r.hkcu {
                ("HKCU", HKEY_CURRENT_USER)
            } else {
                ("HKLM", HKEY_LOCAL_MACHINE)
            };
            let bk_key = format!("{hive_name}|{}|{}", r.path, r.name);
            match restore_reg_from_unified_store(hive_name, r.path, r.name) {
                Ok(true) => {
                    restored += 1;
                    if legacy.remove(&bk_key).is_some() {
                        legacy_changed = true;
                    }
                    continue;
                }
                Ok(false) => {}
                Err(e) => {
                    failed_items.push(format!("{}\\{} ({e})", r.path, r.name));
                    continue;
                }
            }
            if let Some(rec) = legacy.get(&bk_key).cloned() {
                let ok = match rec.kind.as_str() {
                    "none" => reg_delete_value(hive, r.path, r.name).is_ok(),
                    "dword" => parse_dword_str(&rec.data)
                        .map(|v| reg_write_dword(hive, r.path, r.name, v).is_ok())
                        .unwrap_or(false),
                    "expand_str" => reg_write_string(hive, r.path, r.name, &rec.data, true).is_ok(),
                    "binary" => decode_hex_bytes(&rec.data)
                        .map(|b| reg_write_binary(hive, r.path, r.name, &b).is_ok())
                        .unwrap_or(false),
                    "str" => reg_write_string(hive, r.path, r.name, &rec.data, false).is_ok(),
                    _ => false,
                };
                if ok {
                    legacy.remove(&bk_key);
                    legacy_changed = true;
                    restored += 1;
                } else {
                    failed_items.push(bk_key);
                }
            }
        }

        for &svc in group.services {
            let svc_key = format!(r"{SERVICES_ROOT}\{svc}");
            let bk_key = format!("SVC|{svc}");
            match restore_reg_from_unified_store("HKLM", &svc_key, "Start") {
                Ok(true) => {
                    restored += 1;
                    if legacy.remove(&bk_key).is_some() {
                        legacy_changed = true;
                    }
                    continue;
                }
                Ok(false) => {}
                Err(e) => {
                    failed_items.push(format!("服务 {svc} ({e})"));
                    continue;
                }
            }
            if let Some(rec) = legacy.get(&bk_key).cloned() {
                let start = parse_dword_str(&rec.data).unwrap_or(3);
                if set_service_start_and_state(svc, start, false, false).is_ok() {
                    legacy.remove(&bk_key);
                    legacy_changed = true;
                    restored += 1;
                } else {
                    failed_items.push(bk_key);
                }
            }
        }

        for &t in group.tasks {
            let bk_key = format!("TASK|{t}");
            let unified_task = match tweak_backup_get_strict("State", "AdvTask", t) {
                Ok(v) => v,
                Err(e) => {
                    failed_items.push(format!("任务 {t} 备份读取失败（{e}）"));
                    continue;
                }
            };
            let orig_disabled = unified_task
                .as_ref()
                .map(|b| b.data == "disabled")
                .or_else(|| legacy.get(&bk_key).map(|r| r.data == "disabled"));
            if let Some(was_disabled) = orig_disabled {
                let flag = if was_disabled { "/DISABLE" } else { "/ENABLE" };
                match run_cmd("schtasks.exe", &["/Change", "/TN", t, flag]) {
                    Ok((0, _, _)) => {
                        if unified_task.is_some() {
                            if let Err(e) = tweak_backup_remove("State", "AdvTask", t) {
                                failed_items.push(format!("任务 {t} 备份归档失败（{e}）"));
                                continue;
                            }
                        }
                        if legacy.remove(&bk_key).is_some() {
                            legacy_changed = true;
                        }
                        restored += 1;
                    }
                    Ok((c, out, err)) => {
                        let detail =
                            bound_output(if err.trim().is_empty() { &out } else { &err }, 160);
                        failed_items.push(format!("任务 {t}（退出码 {c}：{detail}）"));
                    }
                    Err(e) => failed_items.push(format!("任务 {t}（{e}）")),
                }
            } else {
                // Best-effort re-enable when restoring a task-only group without recorded original
                match run_cmd("schtasks.exe", &["/Change", "/TN", t, "/ENABLE"]) {
                    Ok((0, _, _)) => {
                        restored += 1;
                    }
                    Ok((c, out, err)) => {
                        if group.regs.is_empty() && group.services.is_empty() {
                            let detail =
                                bound_output(if err.trim().is_empty() { &out } else { &err }, 160);
                            failed_items.push(format!("任务 {t} 启用失败（退出码 {c}：{detail}）"));
                        }
                    }
                    Err(e) => {
                        if group.regs.is_empty() && group.services.is_empty() {
                            failed_items.push(format!("任务 {t} 启用失败（{e}）"));
                        }
                    }
                }
            }
        }

        if legacy_changed {
            if let Err(e) = save_legacy_adv_backups(&legacy) {
                failed_items.push(e);
            }
        }
        if group.id == "defender_rt" {
            let cmd = "try { Set-MpPreference -DisableRealtimeMonitoring $false -ErrorAction Stop; Write-Output OK } catch { Write-Output $_.Exception.Message; exit 1 }";
            match run_ps(cmd) {
                Ok((0, _, _)) => {
                    restored += 1;
                }
                Ok((c, out, err)) => {
                    let detail =
                        bound_output(if err.trim().is_empty() { &out } else { &err }, 180);
                    failed_items.push(format!(
                        "重新开启实时监控失败（退出码 {c}：{detail}）"
                    ));
                }
                Err(e) => failed_items.push(format!("重新开启实时监控失败（{e}）")),
            }
        }

        if !failed_items.is_empty() {
            OperationResult {
                success: false,
                is_partial: restored > 0,
                message: format!(
                    "还原「{}」部分失败（成功 {} 项，失败 {} 项，备份保留）：{}",
                    group.name,
                    restored,
                    failed_items.len(),
                    failed_items.iter().take(3).cloned().collect::<Vec<_>>().join("；")
                ),
                ..Default::default()
            }
        } else if restored > 0 {
            OperationResult::ok(format!(
                "已还原「{}」（恢复 {restored} 项注册表/服务/任务）。",
                group.name
            ))
        } else {
            OperationResult::fail(format!("「{}」没有本工具的备份记录。", group.name))
        }
    }
}

pub fn restore_all_advanced_groups() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut restored = 0usize;
    let mut failures = Vec::new();
    for g in ADV_GROUPS {
        if !has_advanced_group_backup(g.id) {
            continue;
        }
        let r = apply_advanced_group(g.id, true);
        if r.success {
            restored += 1;
        } else {
            failures.push(format!("{}：{}", g.name, r.message));
        }
    }
    if failures.is_empty() {
        OperationResult::ok(format!("已按备份还原高级优化分组（共处理 {restored} 组）。"))
    } else {
        OperationResult {
            success: false,
            is_partial: restored > 0,
            message: format!(
                "高级优化分组还原部分失败（成功 {restored} 组，失败 {} 组）：{}",
                failures.len(),
                failures.join("；")
            ),
            ..Default::default()
        }
    }
}

// ---------------- Bx TweakDb Catalog & Backups ----------------

const BX_SECTIONS: &[(&str, &str)] = &[
    ("pending", "UpRecommended"),
    ("basic", "BasicSettingsTweaks"),
    ("security", "Security"),
    ("custom", "Customization"),
    ("debloat", "Debloat"),
    ("privacy", "WindowsTelemetry"),
    ("tweaks", "RegistryTweaks"),
    ("tasks", "Tasks"),
    ("tsx", "Placebo"),
];

const BX_SERVICE_GROUPS: &[(&str, &[&str])] = &[
    ("svc-print", &["Spooler", "PrintScanBroker", "PrintNotify", "Fax"]),
    ("svc-remote", &["RemoteRegistry", "TermService", "UmRdpService", "SessionEnv", "RemoteAccess"]),
    ("svc-hyperv", &["vmcompute", "HvHost", "vmickvpexchange", "vmicguestinterface", "vmicheartbeat", "vmicrdv", "vmicshutdown", "vmictimesync", "vmicvmsession", "vmicvss"]),
    ("svc-hdd", &["SysMain"]),
    ("svc-index", &["WSearch"]),
    ("svc-datausage", &["DusmSvc"]),
    ("svc-autorun", &["ShellHWDetection"]),
    ("svc-driverupd", &["DsmSvc"]),
    ("svc-clipboard", &["cbdhsvc*"]),
    ("svc-store", &["InstallService", "ClipSVC"]),
    ("svc-msa", &["wlidsvc", "TokenBroker"]),
    ("svc-xbox", &["XblAuthManager", "XblGameSave", "XboxGipSvc", "XboxNetApiSvc"]),
    ("svc-defrag", &["defragsvc"]),
];

const PROTECTED_SERVICE_NAMES: &[&str] = &[
    "acpi", "acpiex", "pci", "pciide", "atapi", "disk", "volmgr", "volmgrx", "volume", "vdrvroot",
    "fltmgr", "ntfs", "ksecdd", "ksecpkg", "cng", "clfs", "mountmgr", "partmgr", "pdc", "intelpep",
    "iorate", "fvevol", "wdfilter", "telemetry", "null", "ahcache", "bam", "csc", "dam", "filecrypt",
    "afunix", "basicdisplay", "basicrender", "ndiscap", "netbt", "npsvctrig", "mssmbios", "storahci",
    "stornvme", "vmbus", "rdyboost",
    "dcomlaunch", "rpcss", "rpceptmapper", "lsm", "brokerinfrastructure", "gpsvc", "profsvc",
    "usermanager", "power", "winmgmt", "cryptsvc", "samss", "staterepository",
    "textinputmanagementservice", "coremessagingregistrar", "audiosrv", "audioendpointbuilder",
    "dhcp", "dnscache", "nsi", "mpssvc", "bfe", "eventlog", "schedule", "wpnuserservice",
    "appxsvc", "camsvc", "deviceinstall", "msiserver", "trustedinstaller", "plugplay", "netprofm",
    "windefend", "wdnissvc", "sense", "wscsvc", "securityhealthservice", "sppsvc", "keyiso",
    "e1i65x64", "ebdrv", "gencounter", "ipfilterdriver", "ndfltr", "ndisimplatform", "ndisvirtualbus",
    "netadaptercx", "netvsc", "tcpip6", "rmsvc", "wfdsconmgrsvc", "genericusbfn", "iagpio", "intelpmax",
    "kbdhid", "ksthunk", "mouclass", "mouhid", "msgpiowin32", "udecx", "usbhub", "usbhub3", "usbohci",
    "usbxhci", "hdaudbus", "s3cap", "storflt", "synth3dvsc", "terminpt", "virtualrender", "vpci",
    "cnghwassist", "hvcrash", "dmvsc", "msrpc", "storqosflt", "peauth",
];

const POWER_SCHEMES_REG_PATH: &str = r"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";
const USB_SUBGROUP_GUID: &str = "2a737441-1930-4402-8d77-b2bebba308a3";
const USB_SUSPEND_SETTING_GUID: &str = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";
const BX_MOUSE_RUNTIME_ID: &str = r"MouseRuntime|HKCU|Control Panel\Mouse";

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxValueEntry {
    #[serde(default)]
    pub value_types: Vec<String>,
    #[serde(default)]
    pub value: Option<Value>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxTweak {
    #[serde(default)]
    pub tweak_type: String,
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub key: Option<String>,
    #[serde(default)]
    pub value_format: Option<String>,
    #[serde(default)]
    pub values: Vec<BxValueEntry>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxItem {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub no_support: Vec<String>,
    #[serde(default)]
    pub tweaks: Vec<BxTweak>,
}

/// Strips UTF-8 BOM, `//` line comments, `/* ... */` block comments, and trailing commas
/// outside of JSON string literals so TweakDb JSONC files parse cleanly with `serde_json`.
pub(crate) fn strip_jsonc(raw: &str) -> String {
    let bytes = raw.trim_start_matches('\u{FEFF}').as_bytes();
    let mut no_comments = Vec::with_capacity(bytes.len());
    let mut i = 0usize;
    let mut in_str = false;
    let mut esc = false;
    while i < bytes.len() {
        let b = bytes[i];
        if in_str {
            no_comments.push(b);
            if esc {
                esc = false;
            } else if b == b'\\' {
                esc = true;
            } else if b == b'"' {
                in_str = false;
            }
            i += 1;
            continue;
        }
        if b == b'"' {
            in_str = true;
            no_comments.push(b);
            i += 1;
            continue;
        }
        if b == b'/' && i + 1 < bytes.len() && bytes[i + 1] == b'/' {
            i += 2;
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        }
        if b == b'/' && i + 1 < bytes.len() && bytes[i + 1] == b'*' {
            i += 2;
            while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                i += 1;
            }
            i = (i + 2).min(bytes.len());
            continue;
        }
        no_comments.push(b);
        i += 1;
    }

    let mut out = Vec::with_capacity(no_comments.len());
    let mut j = 0usize;
    in_str = false;
    esc = false;
    while j < no_comments.len() {
        let b = no_comments[j];
        if in_str {
            out.push(b);
            if esc {
                esc = false;
            } else if b == b'\\' {
                esc = true;
            } else if b == b'"' {
                in_str = false;
            }
            j += 1;
            continue;
        }
        if b == b'"' {
            in_str = true;
            out.push(b);
            j += 1;
            continue;
        }
        if b == b',' {
            let mut k = j + 1;
            while k < no_comments.len() && no_comments[k].is_ascii_whitespace() {
                k += 1;
            }
            if k < no_comments.len() && (no_comments[k] == b'}' || no_comments[k] == b']') {
                j += 1;
                continue;
            }
        }
        out.push(b);
        j += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn pick_default_entry(t: &BxTweak) -> Option<&BxValueEntry> {
    t.values
        .iter()
        .find(|v| {
            v.value_types
                .iter()
                .any(|vt| vt.eq_ignore_ascii_case("DEFAULT"))
        })
        .or_else(|| {
            t.values.iter().find(|v| {
                v.value_types
                    .iter()
                    .any(|vt| vt.eq_ignore_ascii_case("OFF"))
            })
        })
}

fn pick_applied_entry(t: &BxTweak) -> Option<&BxValueEntry> {
    t.values.iter().find(|v| {
        !v.value_types
            .iter()
            .any(|vt| vt.eq_ignore_ascii_case("DEFAULT"))
    })
}

fn is_item_supported_on_build(item: &BxItem, build: u32) -> bool {
    let os_tag = if build >= 22000 { "W11" } else { "W10" };
    if item
        .no_support
        .iter()
        .any(|s| s.eq_ignore_ascii_case(os_tag))
    {
        return false;
    }
    if (build >= 22621 || (19045..22000).contains(&build))
        && item
            .no_support
            .iter()
            .any(|s| s.eq_ignore_ascii_case("22H2+"))
    {
        return false;
    }
    true
}

fn select_compatible_bx_items(items: Vec<BxItem>, build: u32) -> Vec<BxItem> {
    let mut order = Vec::new();
    let mut groups: HashMap<String, Vec<BxItem>> = HashMap::new();
    for item in items {
        if item.name.trim().is_empty() || item.name.eq_ignore_ascii_case("HPETName") {
            continue;
        }
        let key = item.name.to_ascii_lowercase();
        if !groups.contains_key(&key) {
            order.push(key.clone());
        }
        groups.entry(key).or_default().push(item);
    }
    let mut out = Vec::with_capacity(order.len());
    for key in order {
        if let Some(mut list) = groups.remove(&key) {
            if let Some(pos) = list.iter().position(|it| is_item_supported_on_build(it, build)) {
                out.push(list.swap_remove(pos));
            } else if !list.is_empty() {
                out.push(list.remove(0));
            }
        }
    }
    out
}

fn load_special_ops(root: &std::path::Path) -> HashMap<String, Vec<BxTweak>> {
    let p = root.join("special.json");
    let Ok(raw) = std::fs::read_to_string(&p) else {
        return HashMap::new();
    };
    let clean = strip_jsonc(&raw);
    let Ok(parsed) = serde_json::from_str::<HashMap<String, BxItem>>(&clean) else {
        return HashMap::new();
    };
    parsed
        .into_iter()
        .filter(|(k, _)| !k.eq_ignore_ascii_case("HPETName"))
        .map(|(k, v)| (k.to_ascii_lowercase(), v.tweaks))
        .collect()
}

fn bx_database() -> &'static HashMap<String, Vec<BxItem>> {
    static DB: OnceLock<HashMap<String, Vec<BxItem>>> = OnceLock::new();
    DB.get_or_init(|| {
        let mut map = HashMap::new();
        let root = app_assets_root().join("TweakDb");
        let build = current_windows_build();
        let specials = load_special_ops(&root);
        for &(sec_id, file_stem) in BX_SECTIONS {
            let p = root.join(format!("{file_stem}.json"));
            if let Ok(raw) = std::fs::read_to_string(&p) {
                let clean = strip_jsonc(&raw);
                if let Ok(items) = serde_json::from_str::<Vec<BxItem>>(&clean) {
                    let mut compat = select_compatible_bx_items(items, build);
                    for item in &mut compat {
                        if let Some(extra) = specials.get(&item.name.to_ascii_lowercase()) {
                            item.tweaks.extend(extra.iter().cloned());
                        }
                    }
                    map.insert(sec_id.to_string(), compat);
                }
            }
        }
        map
    })
}

pub fn find_bx_item(section_id: &str, name: &str) -> Option<&'static BxItem> {
    bx_database()
        .get(section_id)?
        .iter()
        .find(|i| i.name.eq_ignore_ascii_case(name))
}

pub fn find_bx_service_group(group_id: &str) -> Option<&'static [&'static str]> {
    BX_SERVICE_GROUPS
        .iter()
        .find(|(id, _)| id.eq_ignore_ascii_case(group_id))
        .map(|(_, svcs)| *svcs)
}

pub fn expand_service_patterns(patterns: &[&str]) -> Vec<String> {
    let mut result = Vec::new();
    let mut seen = HashSet::new();
    let all_subkeys = reg_enum_subkeys(HKEY_LOCAL_MACHINE, SERVICES_ROOT);
    for &pat in patterns {
        if let Some(prefix) = pat.strip_suffix('*') {
            let pref_low = prefix.to_ascii_lowercase();
            for sub in &all_subkeys {
                if sub.to_ascii_lowercase().starts_with(&pref_low) {
                    let key = sub.to_ascii_lowercase();
                    if seen.insert(key) {
                        result.push(sub.clone());
                    }
                }
            }
        } else {
            let key = pat.to_ascii_lowercase();
            if seen.insert(key) {
                result.push(pat.to_string());
            }
        }
    }
    result
}

fn bx_service_default_start_mode(svc_name: &str) -> u32 {
    static DEFAULTS: OnceLock<HashMap<String, u32>> = OnceLock::new();
    let map = DEFAULTS.get_or_init(|| {
        let mut m = HashMap::new();
        let p = app_assets_root().join("TweakDb").join("allServices.json");
        if let Ok(raw) = std::fs::read_to_string(&p) {
            let clean = strip_jsonc(&raw);
            if let Ok(Value::Array(arr)) = serde_json::from_str::<Value>(&clean) {
                for v in arr {
                    if let (Some(name), Some(mode)) = (
                        v.get("ServiceName").and_then(Value::as_str),
                        v.get("DefaultStartMode").and_then(Value::as_u64),
                    ) {
                        if (1..=4).contains(&mode) {
                            m.insert(name.to_ascii_lowercase(), mode as u32);
                        }
                    }
                }
            }
        }
        m
    });
    map.get(&svc_name.to_ascii_lowercase()).copied().unwrap_or(3)
}

fn val_to_str(v: &Option<Value>) -> String {
    match v {
        Some(Value::String(s)) => s.clone(),
        Some(Value::Number(n)) => n.to_string(),
        Some(Value::Bool(b)) => b.to_string(),
        _ => String::new(),
    }
}

fn parse_bx_dword(val: &str, format: Option<&str>) -> Option<u32> {
    let t = val.trim();
    if format.is_some_and(|f| f.eq_ignore_ascii_case("HEX")) {
        let clean = t
            .strip_prefix("0x")
            .or_else(|| t.strip_prefix("0X"))
            .unwrap_or(t);
        u32::from_str_radix(clean, 16)
            .ok()
            .or_else(|| i64::from_str_radix(clean, 16).ok().map(|n| n as u32))
    } else {
        parse_dword_str(t)
    }
}

fn bx_meta() -> &'static serde_json::Map<String, Value> {
    static META: OnceLock<serde_json::Map<String, Value>> = OnceLock::new();
    META.get_or_init(|| {
        let p = app_assets_root().join("TweakDb").join("meta.json");
        std::fs::read_to_string(&p)
            .ok()
            .map(|raw| strip_jsonc(&raw))
            .and_then(|clean| serde_json::from_str::<Value>(&clean).ok())
            .and_then(|v| v.as_object().cloned())
            .unwrap_or_default()
    })
}

fn is_meta_gear_item(name: &str) -> bool {
    bx_meta()
        .get(name)
        .and_then(|v| v.get("g"))
        .and_then(Value::as_str)
        .map(|g| g.eq_ignore_ascii_case("multi"))
        .unwrap_or(false)
}

/// P0-15: Matches zh-CN `"状态:"`, `"模式:"` (actual `schtasks /FO LIST` field on Chinese Windows),
/// and en-US `"status:"`.
fn query_task_disabled(path: &str) -> Option<bool> {
    let tn = if path.starts_with('\\') {
        path.to_string()
    } else {
        format!("\\{path}")
    };
    let (code, out, _) = run_cmd("schtasks.exe", &["/Query", "/TN", &tn, "/FO", "LIST"]).ok()?;
    if code != 0 {
        return None;
    }
    for line in out.lines() {
        let low = line.to_ascii_lowercase();
        if low.contains("status:")
            || line.contains("状态:")
            || line.contains("模式:")
            || line.contains("状态：")
            || line.contains("模式：")
        {
            return Some(low.contains("disabled") || line.contains("已禁用"));
        }
    }
    None
}

fn query_wevt_disabled(channel: &str) -> Option<bool> {
    let (code, out, _) = run_cmd("wevtutil.exe", &["gl", channel]).ok()?;
    if code != 0 || out.trim().is_empty() {
        return None;
    }
    for line in out.lines() {
        let t = line.trim().to_ascii_lowercase();
        if let Some(rest) = t.strip_prefix("enabled:") {
            return Some(rest.trim() == "false");
        }
    }
    let low = out.to_ascii_lowercase();
    let has_true = low.contains("true");
    let has_false = low.contains("false");
    if has_true != has_false {
        Some(has_false)
    } else {
        None
    }
}

fn matches_appx_pattern(name: &str, pattern: &str) -> bool {
    let pat = pattern.trim();
    if pat.is_empty() {
        return false;
    }
    if !pat.contains('*') {
        return name.eq_ignore_ascii_case(pat);
    }
    let name_low = name.to_ascii_lowercase();
    let pat_low = pat.to_ascii_lowercase();
    let mut parts = pat_low.split('*');
    let first = parts.next().unwrap_or("");
    let last = pat_low.rsplit('*').next().unwrap_or("");
    if !name_low.starts_with(first) || !name_low.ends_with(last) {
        return false;
    }
    let mut pos = first.len();
    let middle_parts: Vec<&str> = pat_low.split('*').collect();
    if middle_parts.len() <= 2 {
        return name_low.len() >= first.len() + last.len();
    }
    let end_limit = name_low.len().saturating_sub(last.len());
    for seg in &middle_parts[1..middle_parts.len() - 1] {
        if seg.is_empty() {
            continue;
        }
        let Some(found) = name_low[pos..end_limit].find(seg) else {
            return false;
        };
        pos += found + seg.len();
    }
    pos <= end_limit
}

fn query_appx_absent(pattern: &str) -> Option<bool> {
    let trimmed = pattern.trim();
    if trimmed.is_empty() {
        return None;
    }
    let safe = trimmed.replace('\'', "''");
    let cmd = format!(
        "$ErrorActionPreference='Stop'; \
         $p1 = @(Get-AppxPackage -AllUsers -Name '{safe}' -ErrorAction Stop); \
         $p2 = @(Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object {{ $_.DisplayName -like '{safe}' }}); \
         if ($p1.Count -gt 0 -or $p2.Count -gt 0) {{ 'PRESENT' }} else {{ 'ABSENT' }}"
    );
    let (code, out, _) = run_ps_timeout(&cmd, 180).ok()?;
    if code != 0 {
        return None;
    }
    let trimmed_out = out.trim();
    if trimmed_out.eq_ignore_ascii_case("ABSENT") {
        Some(true)
    } else if trimmed_out.eq_ignore_ascii_case("PRESENT") {
        Some(false)
    } else {
        None
    }
}

fn parse_appx_ps_output(stdout: &str) -> (usize, Vec<String>) {
    let mut count = 0usize;
    let mut failures = Vec::new();
    for raw_line in stdout.lines() {
        let line = raw_line.trim();
        if let Some(rest) = line.strip_prefix("__BX_APPX_COUNT__") {
            if let Ok(parsed) = rest.trim().parse::<usize>() {
                count = parsed;
            }
        } else if let Some(rest) = line.strip_prefix("__BX_APPX_FAIL__") {
            failures.push(rest.to_string());
        }
    }
    (count, failures)
}

fn is_security_feature_item(name: &str) -> bool {
    name.eq_ignore_ascii_case("DefenderName") || name.eq_ignore_ascii_case("SecurityHealthService")
}

#[derive(Debug, Clone)]
struct SecurityServiceEvidence {
    exists: Option<bool>,
    start: Option<u32>,
    runtime_state: Option<u32>,
    error: String,
}

#[derive(Debug, Clone)]
struct SecurityFeatureSnapshot {
    state: &'static str,
    configured_disabled: bool,
    is_stopped_with_enabled_startup: bool,
    detail: String,
}

fn read_security_service_evidence(name: &str) -> SecurityServiceEvidence {
    let reg_start = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        &format!(r"{SERVICES_ROOT}\{name}"),
        "Start",
    );
    let snap = query_service(name);
    if !snap.exists {
        if let Some(err) = snap.query_error {
            return SecurityServiceEvidence {
                exists: None,
                start: reg_start,
                runtime_state: None,
                error: format!("服务查询错误 {err}"),
            };
        }
        return SecurityServiceEvidence {
            exists: Some(false),
            start: reg_start,
            runtime_state: None,
            error: String::new(),
        };
    }
    let start = reg_start.or_else(|| {
        if snap.query_error.is_none() {
            Some(snap.start_type)
        } else {
            None
        }
    });
    let runtime_state = if snap.current_state != 0 {
        Some(snap.current_state)
    } else {
        None
    };
    let error = match snap.query_error {
        Some(err) if start.is_none() || runtime_state.is_none() => format!("服务查询错误 {err}"),
        _ => String::new(),
    };
    SecurityServiceEvidence {
        exists: Some(true),
        start,
        runtime_state,
        error,
    }
}

fn evaluate_security_feature_evidence(
    name: &str,
    primary: &SecurityServiceEvidence,
    network: Option<&SecurityServiceEvidence>,
) -> SecurityFeatureSnapshot {
    if !is_security_feature_item(name) {
        return SecurityFeatureSnapshot {
            state: "Unknown",
            configured_disabled: false,
            is_stopped_with_enabled_startup: false,
            detail: "条目不在固定安全状态检测范围。".to_string(),
        };
    }
    if primary.exists == Some(false) {
        return SecurityFeatureSnapshot {
            state: "NotApplicable",
            configured_disabled: false,
            is_stopped_with_enabled_startup: false,
            detail: "核心服务不存在；不冒充已禁用或已恢复。".to_string(),
        };
    }
    let configured = primary.start == Some(4);
    if primary.exists != Some(true) || primary.start.is_none() || primary.runtime_state.is_none() {
        return SecurityFeatureSnapshot {
            state: "Unknown",
            configured_disabled: configured,
            is_stopped_with_enabled_startup: false,
            detail: format!("核心服务配置或运行状态不可读，不能确认已禁用。{}", primary.error),
        };
    }
    let rt = primary.runtime_state.unwrap_or(0);
    if configured && rt == 1 {
        if let Some(net) = network {
            if net.exists == Some(true) && net.runtime_state.is_none() {
                return SecurityFeatureSnapshot {
                    state: "Unknown",
                    configured_disabled: true,
                    is_stopped_with_enabled_startup: false,
                    detail: "Defender 核心服务已禁用并停止，但网络检查服务状态尚未确认。".to_string(),
                };
            }
            if net.exists.is_none() {
                return SecurityFeatureSnapshot {
                    state: "Unknown",
                    configured_disabled: true,
                    is_stopped_with_enabled_startup: false,
                    detail: "无法确认 Defender 网络检查服务是否存在或运行。".to_string(),
                };
            }
            if net.exists == Some(true) && net.runtime_state != Some(1) {
                return SecurityFeatureSnapshot {
                    state: "Mixed",
                    configured_disabled: true,
                    is_stopped_with_enabled_startup: false,
                    detail: "核心服务已禁用并停止，网络检查服务尚未停止，需重启后核对。".to_string(),
                };
            }
        }
        return SecurityFeatureSnapshot {
            state: "On",
            configured_disabled: true,
            is_stopped_with_enabled_startup: false,
            detail: "核心服务已配置禁用且确认停止；策略兼容项和托盘启动项不作为核心是否运行的证据。".to_string(),
        };
    }
    if configured {
        return SecurityFeatureSnapshot {
            state: "Mixed",
            configured_disabled: true,
            is_stopped_with_enabled_startup: false,
            detail: "已保存禁用启动配置，核心服务尚未停止；需手动重启后核对。".to_string(),
        };
    }
    if rt == 1 {
        return SecurityFeatureSnapshot {
            state: "Mixed",
            configured_disabled: false,
            is_stopped_with_enabled_startup: matches!(primary.start, Some(2 | 3)),
            detail: "核心服务当前停止，但未配置禁用；不能视为持续禁用。".to_string(),
        };
    }
    if rt == 4 {
        SecurityFeatureSnapshot {
            state: "Off",
            configured_disabled: false,
            is_stopped_with_enabled_startup: false,
            detail: "核心服务未禁用且正在运行。".to_string(),
        }
    } else {
        SecurityFeatureSnapshot {
            state: "Mixed",
            configured_disabled: false,
            is_stopped_with_enabled_startup: false,
            detail: "核心服务处于启动或停止过渡状态，需刷新后核对。".to_string(),
        }
    }
}

fn read_security_feature_snapshot(name: &str) -> SecurityFeatureSnapshot {
    if name.eq_ignore_ascii_case("DefenderName") {
        let primary = read_security_service_evidence("WinDefend");
        let network = read_security_service_evidence("WdNisSvc");
        evaluate_security_feature_evidence(name, &primary, Some(&network))
    } else if name.eq_ignore_ascii_case("SecurityHealthService") {
        let primary = read_security_service_evidence("SecurityHealthService");
        evaluate_security_feature_evidence(name, &primary, None)
    } else {
        evaluate_security_feature_evidence(
            name,
            &SecurityServiceEvidence {
                exists: None,
                start: None,
                runtime_state: None,
                error: String::new(),
            },
            None,
        )
    }
}

fn query_cmd_item_state(item_name: &str) -> Option<bool> {
    if item_name.eq_ignore_ascii_case("HandwritingEN") {
        let (code, out, _) = run_ps_timeout(
            "Get-WindowsCapability -Online | Where-Object { $_.Name -like 'Language.Handwriting*en-US*' } | ForEach-Object { Write-Output $_.State }",
            60,
        )
        .ok()?;
        if code != 0 {
            return None;
        }
        let state = out.trim();
        if state.is_empty() {
            return None;
        }
        return Some(!state.to_ascii_lowercase().contains("installed"));
    }
    if item_name.eq_ignore_ascii_case("OneDrive") {
        let mut locations = Vec::new();
        if let Ok(local_app) = std::env::var("LOCALAPPDATA") {
            locations.push(
                PathBuf::from(local_app)
                    .join("Microsoft")
                    .join("OneDrive")
                    .join("OneDrive.exe"),
            );
        }
        if let Ok(pf) = std::env::var("ProgramFiles") {
            locations.push(
                PathBuf::from(pf)
                    .join("Microsoft OneDrive")
                    .join("OneDrive.exe"),
            );
        }
        if let Ok(pf86) = std::env::var("ProgramFiles(x86)") {
            locations.push(
                PathBuf::from(pf86)
                    .join("Microsoft OneDrive")
                    .join("OneDrive.exe"),
            );
        }
        if locations.iter().any(|p| p.is_file()) {
            return Some(false);
        }
        for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
            for suffix in [
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            ] {
                for sub_name in reg_enum_subkeys(hive, suffix) {
                    let sub_path = format!(r"{suffix}\{sub_name}");
                    if let Some(display) = reg_read_string(hive, &sub_path, "DisplayName") {
                        if display.eq_ignore_ascii_case("Microsoft OneDrive") {
                            return Some(false);
                        }
                    }
                }
            }
        }
        return Some(true);
    }
    None
}

fn enumerate_regenum_num_subkeys(hive: HKEY, sub: &str) -> Vec<String> {
    let mut out = Vec::new();
    for name in reg_enum_subkeys(hive, sub) {
        if name.len() == 4
            && name.starts_with("00")
            && name.as_bytes()[2].is_ascii_digit()
            && name.as_bytes()[3].is_ascii_digit()
        {
            let inst_sub = format!(r"{sub}\{name}");
            if let Ok(val) = reg_read_value_checked(hive, &inst_sub, "*IfType") {
                if val != RegReadValue::Missing {
                    out.push(name);
                }
            }
        }
    }
    out
}

fn query_usb_selective_suspend_disabled() -> Option<bool> {
    let scheme = reg_read_string(HKEY_LOCAL_MACHINE, POWER_SCHEMES_REG_PATH, "ActivePowerScheme")?;
    if uuid::Uuid::parse_str(scheme.trim()).is_err() {
        return None;
    }
    let key = format!(
        r"{POWER_SCHEMES_REG_PATH}\{}\{USB_SUBGROUP_GUID}\{USB_SUSPEND_SETTING_GUID}",
        scheme.trim()
    );
    let ac = reg_read_dword(HKEY_LOCAL_MACHINE, &key, "ACSettingIndex")?;
    let dc = reg_read_dword(HKEY_LOCAL_MACHINE, &key, "DCSettingIndex")?;
    Some(ac == 0 && dc == 0)
}

pub fn read_bx_item_state(item: &BxItem) -> &'static str {
    if is_security_feature_item(&item.name) {
        return read_security_feature_snapshot(&item.name).state;
    }
    if item.name.eq_ignore_ascii_case("setsaccel") {
        return match read_mouse_params_live() {
            Some((t1, t2, accel)) if is_valid_mouse_params(t1, t2, accel) => {
                if accel == 0 {
                    "On"
                } else {
                    "Off"
                }
            }
            _ => "Unknown",
        };
    }
    if item.name.eq_ignore_ascii_case("HyperVOffFull") {
        let hv_launch = query_hypervisor_launch_type();
        let vbs = reg_read_dword(
            HKEY_LOCAL_MACHINE,
            DEVICE_GUARD_KEY,
            "EnableVirtualizationBasedSecurity",
        );
        return if hv_launch == Some("off") && vbs == Some(0) {
            "On"
        } else if hv_launch.is_none() {
            "Unknown"
        } else {
            "Off"
        };
    }

    let mut matched = 0usize;
    let mut total = 0usize;
    if item.name == "USBSelectiveSuspendOff" {
        if let Some(disabled) = query_usb_selective_suspend_disabled() {
            total += 1;
            if disabled {
                matched += 1;
            }
        }
    }

    for t in &item.tweaks {
        match t.tweak_type.as_str() {
            "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ" | "REG_BINARY" | "REG_MULTI_SZ" => {
                let Some((hive, sub)) = split_reg_path(&t.path) else {
                    continue;
                };
                let Some(ref key) = t.key else {
                    continue;
                };
                let Some(opt) = pick_applied_entry(t) else {
                    continue;
                };
                total += 1;
                let expected = val_to_str(&opt.value);
                if t.tweak_type == "REG_SZ" || t.tweak_type == "REG_EXPAND_SZ" {
                    let cur = reg_read_string(hive, &sub, key);
                    if (expected.eq_ignore_ascii_case("Null") && cur.is_none())
                        || cur
                            .as_deref()
                            .is_some_and(|c| c.eq_ignore_ascii_case(&expected))
                    {
                        matched += 1;
                    }
                } else if t.tweak_type == "REG_BINARY" {
                    if let Ok(val) = reg_read_value_checked(hive, &sub, key) {
                        match val {
                            RegReadValue::Missing if expected.eq_ignore_ascii_case("Null") => {
                                matched += 1;
                            }
                            RegReadValue::Binary(b)
                                if hex_upper(&b).eq_ignore_ascii_case(&expected) =>
                            {
                                matched += 1;
                            }
                            _ => {}
                        }
                    }
                } else if t.tweak_type == "REG_MULTI_SZ" {
                    if let Ok(val) = reg_read_value_checked(hive, &sub, key) {
                        match val {
                            RegReadValue::Missing if expected.eq_ignore_ascii_case("Null") => {
                                matched += 1;
                            }
                            RegReadValue::MultiSz(arr)
                                if arr.join(";").eq_ignore_ascii_case(&expected) =>
                            {
                                matched += 1;
                            }
                            _ => {}
                        }
                    }
                } else {
                    let cur = reg_read_dword(hive, &sub, key);
                    if expected.eq_ignore_ascii_case("Null") {
                        if cur.is_none() {
                            matched += 1;
                        }
                    } else if let Some(exp_num) =
                        parse_bx_dword(&expected, t.value_format.as_deref())
                    {
                        if cur == Some(exp_num) {
                            matched += 1;
                        }
                    }
                }
            }
            "REGENUM" => {
                let Some((hive, sub)) = split_reg_path(&t.path) else {
                    continue;
                };
                let Some(ref key) = t.key else {
                    continue;
                };
                let Some(opt) = pick_applied_entry(t) else {
                    continue;
                };
                let expected = val_to_str(&opt.value);
                let subs = enumerate_regenum_num_subkeys(hive, &sub);
                for inst in subs {
                    total += 1;
                    let inst_sub = format!(r"{sub}\{inst}");
                    let cur = reg_read_dword(hive, &inst_sub, key);
                    if expected.eq_ignore_ascii_case("Null") {
                        if cur.is_none() {
                            matched += 1;
                        }
                    } else if let Some(exp_num) =
                        parse_bx_dword(&expected, t.value_format.as_deref())
                    {
                        if cur == Some(exp_num) {
                            matched += 1;
                        }
                    }
                }
            }
            "TASK" => {
                if let Some(disabled) = query_task_disabled(&t.path) {
                    total += 1;
                    if disabled {
                        matched += 1;
                    }
                }
            }
            "WEVT" | "WEVTUTIL" => {
                if let Some(disabled) = query_wevt_disabled(&t.path) {
                    total += 1;
                    if disabled {
                        matched += 1;
                    }
                }
            }
            "APPX" => {
                if let Some(absent) = query_appx_absent(&t.path) {
                    total += 1;
                    if absent {
                        matched += 1;
                    }
                }
            }
            "SVC" | "SERVICE" => {
                let svc = query_service(&t.path);
                if svc.query_error.is_some() {
                    return "Unknown";
                }
                if svc.exists {
                    total += 1;
                    let target_start = pick_applied_entry(t)
                        .and_then(|v| parse_dword_str(&val_to_str(&v.value)))
                        .unwrap_or(4);
                    if svc.start_type == target_start {
                        matched += 1;
                    }
                }
            }
            _ => {}
        }
    }
    if total == 0 {
        if let Some(cmd_on) = query_cmd_item_state(&item.name) {
            return if cmd_on { "On" } else { "Off" };
        }
        "Unknown"
    } else if matched == total {
        "On"
    } else if matched == 0 {
        "Off"
    } else {
        "Mixed"
    }
}

pub fn get_bx_gear_info(item: &BxItem) -> Option<Value> {
    if !is_meta_gear_item(&item.name) || item.tweaks.len() != 1 {
        return None;
    }
    let op = &item.tweaks[0];
    if !matches!(
        op.tweak_type.as_str(),
        "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ"
    ) || op.values.len() < 2
    {
        return None;
    }
    let (hive, sub) = split_reg_path(&op.path)?;
    let key = op.key.as_ref()?;
    let is_str = op.tweak_type == "REG_SZ" || op.tweak_type == "REG_EXPAND_SZ";
    let cur_str = if is_str {
        reg_read_string(hive, &sub, key)
    } else {
        None
    };
    let cur_dword = if !is_str {
        reg_read_dword(hive, &sub, key)
    } else {
        None
    };

    let mut options = Vec::new();
    let mut current_index: i32 = -1;
    for entry in &op.values {
        let val = val_to_str(&entry.value);
        if val.is_empty() {
            continue;
        }
        let tag = entry.value_types.first().map(String::as_str).unwrap_or("");
        let label = match tag.to_ascii_uppercase().as_str() {
            "BEST" => format!("最优（{val}）"),
            "OPTIMAL" | "FAST" | "SMOOTH" => format!("流畅（{val}）"),
            "OPTIMIZED" => format!("最优（{val}）"),
            "DEFAULT" => format!("默认（{val}）"),
            "ON" => format!("开（{val}）"),
            "OFF" => format!("关（{val}）"),
            _ if !tag.is_empty() => format!("{tag}（{val}）"),
            _ => val.clone(),
        };
        // P0-18: Match HEX and decimal DWORDs numerically!
        let is_match = if val.eq_ignore_ascii_case("Null") {
            if is_str {
                cur_str.is_none()
            } else {
                cur_dword.is_none()
            }
        } else if is_str {
            cur_str
                .as_deref()
                .is_some_and(|c| c.eq_ignore_ascii_case(&val))
        } else {
            parse_bx_dword(&val, op.value_format.as_deref())
                .is_some_and(|exp| cur_dword == Some(exp))
        };
        options.push(json!({ "label": label, "value": val }));
        if is_match && current_index < 0 {
            current_index = (options.len() - 1) as i32;
        }
    }
    if options.len() < 2 {
        None
    } else {
        Some(json!({
            "options": options,
            "currentIndex": current_index
        }))
    }
}

fn hive_canonical_name(hive: HKEY) -> &'static str {
    if hive == HKEY_CURRENT_USER {
        "HKEY_CURRENT_USER"
    } else {
        "HKEY_LOCAL_MACHINE"
    }
}

fn bx_reg_backup_id(hive: HKEY, sub: &str, key: &str) -> String {
    format!("Reg|{}|{sub}|{key}", hive_canonical_name(hive))
}

fn bx_backup_matches_reg(b: &BxBackupEntry, hive: HKEY, sub: &str, key: &str, full_path: &str) -> bool {
    let cs_id = bx_reg_backup_id(hive, sub, key);
    let legacy_id = format!("{}|{key}", full_path.to_uppercase());
    b.id.eq_ignore_ascii_case(&cs_id) || b.id.eq_ignore_ascii_case(&legacy_id)
}

fn capture_bx_reg_backup(
    hive: HKEY,
    sub: &str,
    key: &str,
) -> Result<BxBackupEntry, String> {
    let id = bx_reg_backup_id(hive, sub, key);
    let (vk, data, string_data) = match reg_read_value_checked(hive, sub, key)? {
        RegReadValue::Missing => (0, None, None),
        RegReadValue::String(s) => (1, Some(s), None),
        RegReadValue::ExpandString(s) => (2, Some(s), None),
        RegReadValue::Binary(b) => (3, Some(hex_upper(&b)), None),
        // Signed 32-bit decimal matching C# `int.ToString()`
        RegReadValue::Dword(d) => (4, Some((d as i32).to_string()), None),
        RegReadValue::MultiSz(v) => (7, Some(v.join(";")), Some(v)),
        RegReadValue::Qword(q) => (11, Some((q as i64).to_string()), None),
        RegReadValue::Other(k) => {
            return Err(format!("注册表值 {sub}\\{key} 类型（{k}）不受备份支持，拒绝覆盖。"));
        }
    };
    Ok(BxBackupEntry {
        kind: "Reg".to_string(),
        id,
        key_path: sub.to_string(),
        value_name: key.to_string(),
        value_kind: vk,
        data,
        string_data,
    })
}

fn resolve_bx_backup_hive_and_subkey(id: &str, key_path: &str) -> (HKEY, String) {
    if let Some(pair) = split_reg_path(key_path) {
        return pair;
    }
    let sub = key_path.trim_start_matches('\\').to_string();
    if let Some(tok) = id.split('|').nth(1) {
        if let Some(h) = parse_hive(tok) {
            return (h, sub);
        }
    }
    let trimmed_id = id
        .strip_prefix("REG:")
        .or_else(|| id.strip_prefix("reg:"))
        .unwrap_or(id);
    if let Some((h, _)) = split_reg_path(trimmed_id) {
        return (h, sub);
    }
    (HKEY_LOCAL_MACHINE, sub)
}

fn restore_single_bx_reg_entry(entry: &BxBackupEntry) -> Result<(), String> {
    // Handle BOTH legacy Rust full-path KeyPath ("HKLM\...") AND C# subkey-only KeyPath
    let (hive, sub) = resolve_bx_backup_hive_and_subkey(&entry.id, &entry.key_path);
    match entry.value_kind {
        0 => reg_delete_value(hive, &sub, &entry.value_name),
        1 | 2 => reg_write_string(
            hive,
            &sub,
            &entry.value_name,
            entry.data.as_deref().unwrap_or(""),
            entry.value_kind == 2,
        ),
        3 => {
            let bytes = entry
                .data
                .as_deref()
                .and_then(decode_hex_bytes)
                .ok_or_else(|| format!("BINARY 备份数据损坏：{}", entry.id))?;
            reg_write_binary(hive, &sub, &entry.value_name, &bytes)
        }
        4 => {
            let num = entry
                .data
                .as_deref()
                .and_then(parse_dword_str)
                .ok_or_else(|| format!("DWORD 备份数据损坏：{}", entry.id))?;
            reg_write_dword(hive, &sub, &entry.value_name, num)
        }
        7 => {
            let items = if let Some(ref arr) = entry.string_data {
                arr.clone()
            } else if entry.data.as_deref() == Some("System.String[]") {
                return Err("旧版 REG_MULTI_SZ 备份损坏，无法安全恢复。".to_string());
            } else {
                entry
                    .data
                    .as_deref()
                    .unwrap_or("")
                    .split(';')
                    .filter(|s| !s.is_empty())
                    .map(String::from)
                    .collect()
            };
            reg_write_multi_sz(hive, &sub, &entry.value_name, &items)
        }
        11 => {
            let num = entry
                .data
                .as_deref()
                .and_then(parse_qword_str)
                .ok_or_else(|| format!("QWORD 备份数据损坏：{}", entry.id))?;
            reg_write_qword(hive, &sub, &entry.value_name, num)
        }
        other => Err(format!("不支持的注册表备份类型：{other}")),
    }
}

pub fn apply_bx_gear(item: &BxItem, gear_index: usize) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if !is_meta_gear_item(&item.name) || item.tweaks.len() != 1 {
        return OperationResult::fail(format!("条目 {} 不是多档位配置。", item.name));
    }
    let op = &item.tweaks[0];
    // P0-18: Filter non-empty entries so gear_index matches `get_bx_gear_info`'s `options` array!
    let non_empty: Vec<&BxValueEntry> = op
        .values
        .iter()
        .filter(|e| !val_to_str(&e.value).is_empty())
        .collect();
    let Some(entry) = non_empty.get(gear_index).copied() else {
        return OperationResult::fail("档位下标超出范围，已拒绝执行。");
    };
    let val_str = val_to_str(&entry.value);
    if val_str.is_empty() {
        return OperationResult::fail("无效的档位值。");
    }
    let Some((hive, sub)) = split_reg_path(&op.path) else {
        return OperationResult::fail("无效的注册表路径。");
    };
    let Some(ref key) = op.key else {
        return OperationResult::fail("缺少注册表值名。");
    };
    let bak = match capture_bx_reg_backup(hive, &sub, key) {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("备份原值失败，已拒绝写入：{e}")),
    };
    if let Err(e) = save_bx_backup_once_locked(bak) {
        return OperationResult::fail(format!("保存扩展库备份失败，已拒绝写入：{e}"));
    }
    if val_str.eq_ignore_ascii_case("Null") {
        if let Err(e) = reg_delete_value(hive, &sub, key) {
            return OperationResult::fail(e);
        }
    } else if op.tweak_type == "REG_SZ" || op.tweak_type == "REG_EXPAND_SZ" {
        if let Err(e) = reg_write_string(hive, &sub, key, &val_str, op.tweak_type == "REG_EXPAND_SZ")
        {
            return OperationResult::fail(e);
        }
    } else {
        match parse_bx_dword(&val_str, op.value_format.as_deref()) {
            Some(num) => {
                if let Err(e) = reg_write_dword(hive, &sub, key, num) {
                    return OperationResult::fail(e);
                }
            }
            None => return OperationResult::fail(format!("档位值格式无效：{val_str}")),
        }
    }
    OperationResult::ok(format!("已切换到「{val_str}」。"))
}

fn bx_backup_path() -> PathBuf {
    app_data_root().join("optimize_backup.json")
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxBackupEntry {
    pub kind: String,
    pub id: String,
    pub key_path: String,
    #[serde(default)]
    pub value_name: String,
    #[serde(default)]
    pub value_kind: i32,
    #[serde(default)]
    pub data: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub string_data: Option<Vec<String>>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase")]
struct BxBackupFile {
    #[serde(default)]
    entries: Vec<BxBackupEntry>,
}

fn parse_bx_backups_str(raw: &str) -> Result<Vec<BxBackupEntry>, String> {
    let parsed: BxBackupFile =
        serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(raw))
            .map_err(|e| e.to_string())?;
    Ok(parsed.entries)
}

fn load_bx_backups_unlocked() -> Result<Vec<BxBackupEntry>, String> {
    let p = bx_backup_path();
    if !p.exists() {
        return Ok(Vec::new());
    }
    let raw = std::fs::read_to_string(&p).map_err(|e| e.to_string())?;
    parse_bx_backups_str(&raw)
}

fn save_bx_backups_unlocked(entries: &[BxBackupEntry]) -> Result<(), String> {
    let file = BxBackupFile {
        entries: entries.to_vec(),
    };
    let txt = serde_json::to_string(&file).map_err(|e| e.to_string())?;
    atomic_write(&bx_backup_path(), &txt)
}

fn load_bx_backups_locked() -> Result<Vec<BxBackupEntry>, String> {
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.BxBackup.", &bx_backup_path(), 30_000)?;
    load_bx_backups_unlocked()
}

fn save_bx_backup_once_locked(entry: BxBackupEntry) -> Result<bool, String> {
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.BxBackup.", &bx_backup_path(), 30_000)?;
    let mut all = load_bx_backups_unlocked()?;
    if all.iter().any(|e| e.id.eq_ignore_ascii_case(&entry.id)) {
        return Ok(false);
    }
    all.push(entry);
    save_bx_backups_unlocked(&all)?;
    Ok(true)
}

fn save_bx_backups_many_locked(entries: Vec<BxBackupEntry>) -> Result<(), String> {
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.BxBackup.", &bx_backup_path(), 30_000)?;
    let mut all = load_bx_backups_unlocked()?;
    let mut added = false;
    for entry in entries {
        if !all.iter().any(|e| e.id.eq_ignore_ascii_case(&entry.id)) {
            all.push(entry);
            added = true;
        }
    }
    if added {
        save_bx_backups_unlocked(&all)?;
    }
    Ok(())
}

fn remove_bx_backup_ids_locked(ids: &[String]) -> Result<(), String> {
    if ids.is_empty() {
        return Ok(());
    }
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.BxBackup.", &bx_backup_path(), 30_000)?;
    let mut all = load_bx_backups_unlocked()?;
    let before = all.len();
    all.retain(|e| !ids.iter().any(|id| e.id.eq_ignore_ascii_case(id)));
    if all.len() != before {
        save_bx_backups_unlocked(&all)?;
    }
    Ok(())
}

pub fn get_bx_backup_status() -> Value {
    match load_bx_backups_locked() {
        Ok(entries) => {
            let camel_entries: Vec<Value> = entries
                .iter()
                .map(|e| {
                    json!({
                        "kind": e.kind,
                        "id": e.id,
                        "keyPath": e.key_path,
                        "valueName": e.value_name,
                        "valueKind": e.value_kind,
                        "data": e.data,
                        "stringData": e.string_data
                    })
                })
                .collect();
            json!({
                "readable": true,
                "count": camel_entries.len(),
                "error": "",
                "entries": camel_entries
            })
        }
        Err(e) => json!({
            "readable": false,
            "count": 0,
            "error": e,
            "entries": []
        }),
    }
}

fn verify_bx_reg_backup_readback(entry: &BxBackupEntry) -> Result<(), String> {
    let (hive, sub) = resolve_bx_backup_hive_and_subkey(&entry.id, &entry.key_path);
    let actual = capture_bx_reg_backup(hive, &sub, &entry.value_name)?;
    let same = if entry.value_kind == 0 {
        actual.value_kind == 0
    } else {
        same_security_reg_value(&actual, entry)
    };
    if same {
        Ok(())
    } else {
        Err(format!(
            "鼠标登记值回读不一致：{}",
            entry.value_name
        ))
    }
}

fn apply_bx_setsaccel(turn_on: bool) -> OperationResult {
    let _mouse_guard = match acquire_mouse_settings_mutex() {
        Ok(g) => g,
        Err(e) => return OperationResult::fail(e),
    };
    if turn_on {
        let Some((rt_t1, rt_t2, rt_accel)) = read_mouse_params_live()
            .filter(|&(t1, t2, accel)| is_valid_mouse_params(t1, t2, accel))
        else {
            return OperationResult::fail("无法确认鼠标原始运行参数，未修改。");
        };
        let mut to_save = Vec::new();
        for name in ["MouseSpeed", "MouseThreshold1", "MouseThreshold2"] {
            match capture_bx_reg_backup(HKEY_CURRENT_USER, MOUSE_KEY, name) {
                Ok(b) => to_save.push(b),
                Err(e) => return OperationResult::fail(format!("备份鼠标原值失败：{e}")),
            }
        }
        to_save.push(BxBackupEntry {
            kind: "MouseRuntime".to_string(),
            id: BX_MOUSE_RUNTIME_ID.to_string(),
            key_path: MOUSE_KEY.to_string(),
            value_name: String::new(),
            value_kind: 0,
            data: Some(
                json!({
                    "Threshold1": rt_t1,
                    "Threshold2": rt_t2,
                    "Acceleration": rt_accel,
                })
                .to_string(),
            ),
            string_data: None,
        });
        if let Err(e) = save_bx_backups_many_locked(to_save) {
            return OperationResult::fail(format!("保存鼠标加速扩展库备份失败：{e}"));
        }
        if let Err(e) = apply_mouse_params_verified((0, 0, 0), true) {
            return OperationResult::unknown(e);
        }
        for name in ["MouseSpeed", "MouseThreshold1", "MouseThreshold2"] {
            if let Err(e) = reg_write_string(HKEY_CURRENT_USER, MOUSE_KEY, name, "0", false) {
                return OperationResult::unknown(format!(
                    "鼠标实时参数已修改，但写入注册表 {name} 失败：{e}"
                ));
            }
            if reg_read_string(HKEY_CURRENT_USER, MOUSE_KEY, name).as_deref() != Some("0") {
                return OperationResult::unknown(format!(
                    "鼠标实时参数已修改，但注册表 {name} 回读不一致。"
                ));
            }
        }
        OperationResult::ok("鼠标加速已关闭并立即生效，通过运行状态回读。")
    } else {
        let all = match load_bx_backups_locked() {
            Ok(b) => b,
            Err(e) => return OperationResult::fail(format!("读取扩展库备份失败：{e}")),
        };
        let mouse_entries: Vec<BxBackupEntry> = all
            .into_iter()
            .filter(is_bx_mouse_backup)
            .collect();
        if !mouse_entries.is_empty() {
            let res = restore_bx_mouse_entries_unlocked(&mouse_entries);
            if res.success {
                let ids: Vec<String> = mouse_entries.iter().map(|e| e.id.clone()).collect();
                if let Err(e) = remove_bx_backup_ids_locked(&ids) {
                    return OperationResult::unknown(format!(
                        "鼠标设置已恢复，但备份归档未完成：{e}"
                    ));
                }
            }
            res
        } else {
            if let Err(e) = apply_mouse_params_verified((6, 10, 1), true) {
                return OperationResult::unknown(e);
            }
            for (name, val) in [
                ("MouseSpeed", "1"),
                ("MouseThreshold1", "6"),
                ("MouseThreshold2", "10"),
            ] {
                if let Err(e) = reg_write_string(HKEY_CURRENT_USER, MOUSE_KEY, name, val, false) {
                    return OperationResult::unknown(format!("恢复默认鼠标登记值 {name} 失败：{e}"));
                }
                if reg_read_string(HKEY_CURRENT_USER, MOUSE_KEY, name).as_deref() != Some(val) {
                    return OperationResult::unknown(format!("默认鼠标登记值 {name} 回读不一致。"));
                }
            }
            OperationResult::ok("已恢复默认鼠标加速参数并立即生效且通过回读。")
        }
    }
}

fn is_bx_mouse_backup(e: &BxBackupEntry) -> bool {
    if e.id.eq_ignore_ascii_case(BX_MOUSE_RUNTIME_ID) || e.kind.eq_ignore_ascii_case("MouseRuntime") {
        return true;
    }
    if e.kind.eq_ignore_ascii_case("Reg")
        && (e.key_path.eq_ignore_ascii_case(MOUSE_KEY)
            || e.key_path.to_ascii_lowercase().ends_with(r"\control panel\mouse"))
        && matches!(
            e.value_name.as_str(),
            "MouseSpeed" | "MouseThreshold1" | "MouseThreshold2"
        )
    {
        return true;
    }
    false
}

fn restore_bx_mouse_entries(entries: &[BxBackupEntry]) -> OperationResult {
    let _mouse_guard = match acquire_mouse_settings_mutex() {
        Ok(g) => g,
        Err(e) => return OperationResult::fail(e),
    };
    restore_bx_mouse_entries_unlocked(entries)
}

fn restore_bx_mouse_entries_unlocked(entries: &[BxBackupEntry]) -> OperationResult {
    let runtime = entries
        .iter()
        .find(|e| e.id.eq_ignore_ascii_case(BX_MOUSE_RUNTIME_ID) || e.kind.eq_ignore_ascii_case("MouseRuntime"));
    let (t1, t2, accel) = if let Some(rt) = runtime {
        let Some(raw) = rt.data.as_deref() else {
            return OperationResult::fail("鼠标原始运行参数备份无效。");
        };
        match parse_mouse_runtime_json(raw) {
            Ok(p) => p,
            Err(e) => return OperationResult::fail(e),
        }
    } else {
        let find_val = |name: &str| -> Result<i32, String> {
            let entry = entries
                .iter()
                .find(|e| e.kind.eq_ignore_ascii_case("Reg") && e.value_name == name)
                .ok_or_else(|| "旧鼠标备份不完整或损坏，未猜测默认值，请核对后恢复。".to_string())?;
            if entry.value_kind != 1 {
                return Err("旧鼠标备份类型损坏，未猜测默认值。".to_string());
            }
            entry
                .data
                .as_deref()
                .and_then(|s| s.trim().parse::<i32>().ok())
                .ok_or_else(|| "旧鼠标备份数值损坏，未猜测默认值。".to_string())
        };
        let t1 = match find_val("MouseThreshold1") {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        let t2 = match find_val("MouseThreshold2") {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        let accel = match find_val("MouseSpeed") {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        if !is_valid_mouse_params(t1, t2, accel) {
            return OperationResult::fail("旧鼠标备份参数无效。");
        }
        (t1, t2, accel)
    };
    if let Err(e) = apply_mouse_params_verified((t1, t2, accel), false) {
        return OperationResult::unknown(e);
    }
    for e in entries.iter().filter(|e| e.kind.eq_ignore_ascii_case("Reg")) {
        if let Err(err) = restore_single_bx_reg_entry(e) {
            return OperationResult::unknown(format!("鼠标登记值恢复未完成：{err}"));
        }
        if let Err(err) = verify_bx_reg_backup_readback(e) {
            return OperationResult::unknown(format!("鼠标登记值回读未通过：{err}"));
        }
    }
    OperationResult::ok("已恢复鼠标原始运行参数及登记值，立即生效并回读通过。")
}

fn read_usb_setting_dword_strict(setting_path: &str, name: &str) -> Result<Option<u32>, String> {
    match reg_read_value_checked(HKEY_LOCAL_MACHINE, setting_path, name) {
        Ok(RegReadValue::Missing) => Ok(None),
        Ok(RegReadValue::Dword(v)) => Ok(Some(v)),
        Ok(_) => Err(format!("USB 电源配置 {name} 类型异常，拒绝覆盖原值备份。")),
        Err(e) => Err(format!("读取 USB 电源原值 {name} 失败，未修改：{e}")),
    }
}

fn disable_usb_selective_suspend() -> Result<(), String> {
    let scheme = match reg_read_value_checked(
        HKEY_LOCAL_MACHINE,
        POWER_SCHEMES_REG_PATH,
        "ActivePowerScheme",
    ) {
        Ok(RegReadValue::String(s)) | Ok(RegReadValue::ExpandString(s)) => s.trim().to_string(),
        Ok(RegReadValue::Missing) => {
            return Err("无法读取当前电源计划，未修改 USB 设置。".to_string());
        }
        Ok(_) => return Err("当前电源计划注册表类型异常，未修改 USB 设置。".to_string()),
        Err(e) => return Err(format!("读取当前电源计划失败，未修改 USB 设置：{e}")),
    };
    if uuid::Uuid::parse_str(&scheme).is_err() {
        return Err("当前电源计划 GUID 无效，未修改 USB 设置。".to_string());
    }
    let setting_path =
        format!(r"{POWER_SCHEMES_REG_PATH}\{scheme}\{USB_SUBGROUP_GUID}\{USB_SUSPEND_SETTING_GUID}");
    let ac = read_usb_setting_dword_strict(&setting_path, "ACSettingIndex")?;
    let dc = read_usb_setting_dword_strict(&setting_path, "DCSettingIndex")?;
    let backup = vec![
        BxBackupEntry {
            kind: "Power".to_string(),
            id: "Power|ActiveScheme".to_string(),
            key_path: POWER_SCHEMES_REG_PATH.to_string(),
            value_name: "ActivePowerScheme".to_string(),
            value_kind: 1,
            data: Some(scheme.clone()),
            string_data: None,
        },
        BxBackupEntry {
            kind: "Power".to_string(),
            id: format!("Power|{scheme}|AC"),
            key_path: setting_path.clone(),
            value_name: "ACSettingIndex".to_string(),
            value_kind: i32::from(ac.is_some()),
            data: ac.map(|v| (v as i32).to_string()),
            string_data: None,
        },
        BxBackupEntry {
            kind: "Power".to_string(),
            id: format!("Power|{scheme}|DC"),
            key_path: setting_path,
            value_name: "DCSettingIndex".to_string(),
            value_kind: i32::from(dc.is_some()),
            data: dc.map(|v| (v as i32).to_string()),
            string_data: None,
        },
    ];
    save_bx_backups_many_locked(backup)?;
    for mode in ["/setacvalueindex", "/setdcvalueindex"] {
        let (code, _, err) = run_cmd(
            "powercfg.exe",
            &[mode, &scheme, USB_SUBGROUP_GUID, USB_SUSPEND_SETTING_GUID, "0"],
        )?;
        if code != 0 {
            return Err(format!("USB 电源设置失败（退出码 {code}）：{}", err.trim()));
        }
    }
    let (code, _, err) = run_cmd("powercfg.exe", &["/setactive", &scheme])?;
    if code != 0 {
        return Err(format!("USB 电源计划刷新失败（退出码 {code}）：{}", err.trim()));
    }
    Ok(())
}

fn restore_usb_selective_suspend_entries(entries: &[BxBackupEntry]) -> Result<Vec<String>, String> {
    let power_entries: Vec<&BxBackupEntry> = entries
        .iter()
        .filter(|e| e.kind.eq_ignore_ascii_case("Power"))
        .collect();
    if power_entries.is_empty() {
        return Err("没有可用的 USB 电源计划原值备份。".to_string());
    }
    let active = power_entries
        .iter()
        .find(|e| e.id.eq_ignore_ascii_case("Power|ActiveScheme"))
        .and_then(|e| e.data.as_deref())
        .unwrap_or("")
        .trim();
    if uuid::Uuid::parse_str(active).is_err() {
        return Err("电源计划备份缺少有效的 ActiveScheme GUID。".to_string());
    }
    for e in power_entries
        .iter()
        .filter(|e| e.value_name == "ACSettingIndex" || e.value_name == "DCSettingIndex")
    {
        if e.value_kind == 0 {
            reg_delete_value(HKEY_LOCAL_MACHINE, &e.key_path, &e.value_name)?;
        } else {
            let v = e
                .data
                .as_deref()
                .and_then(parse_dword_str)
                .ok_or_else(|| format!("电源计划备份值无效：{}", e.value_name))?;
            reg_write_dword(HKEY_LOCAL_MACHINE, &e.key_path, &e.value_name, v)?;
        }
    }
    let (code, _, err) = run_cmd("powercfg.exe", &["/setactive", active])?;
    if code != 0 {
        return Err(format!(
            "原电源计划激活失败（退出码 {code}），备份已保留：{}",
            err.trim()
        ));
    }
    Ok(power_entries.iter().map(|e| e.id.clone()).collect())
}

fn bcd_keys_referenced_by_cmd(command: &str) -> Vec<&'static str> {
    let low = command.to_ascii_lowercase();
    if !low.contains("bcdedit") {
        return Vec::new();
    }
    ["hypervisorlaunchtype", "disabledynamictick", "useplatformtick"]
        .into_iter()
        .filter(|k| low.contains(k))
        .collect()
}

fn backup_bcd_values_for_cmd(command: &str) -> Result<(), String> {
    let keys = bcd_keys_referenced_by_cmd(command);
    if keys.is_empty() {
        return Ok(());
    }
    let (code, out, err) = run_cmd("bcdedit.exe", &["/enum", "{current}"])
        .map_err(|e| format!("读取当前引导配置（bcdedit /enum）失败，已拒绝修改：{e}"))?;
    if code != 0 || out.trim().is_empty() {
        let detail = bound_output(if err.trim().is_empty() { &out } else { &err }, 200);
        return Err(format!(
            "无法读取当前引导配置（bcdedit /enum 退出码 {code}），已拒绝修改：{detail}"
        ));
    }
    let mut to_save = Vec::new();
    for name in keys {
        let matched_line = out.lines().find(|l| {
            l.trim_start()
                .split_whitespace()
                .next()
                .is_some_and(|tok| tok.eq_ignore_ascii_case(name))
        });
        let entry = match matched_line {
            Some(line) => {
                let parts: Vec<&str> = line.split_whitespace().collect();
                if parts.len() < 2 {
                    return Err(format!(
                        "无法解析引导配置项 {name} 的原值，已拒绝修改。"
                    ));
                }
                BxBackupEntry {
                    kind: "Bcd".to_string(),
                    id: format!("Bcd|{name}"),
                    key_path: name.to_string(),
                    value_name: String::new(),
                    value_kind: 1,
                    data: Some(parts[1].to_string()),
                    string_data: None,
                }
            }
            None => BxBackupEntry {
                kind: "Bcd".to_string(),
                id: format!("Bcd|{name}"),
                key_path: name.to_string(),
                value_name: String::new(),
                value_kind: 0,
                data: None,
                string_data: None,
            },
        };
        to_save.push(entry);
    }
    save_bx_backups_many_locked(to_save)
        .map_err(|e| format!("保存引导配置备份失败，已拒绝修改：{e}"))
}

fn restore_bcd_entry(entry: &BxBackupEntry) -> Result<(), String> {
    if entry.value_kind == 0 {
        let (code, out, err) = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", &entry.key_path])?;
        if code == 0 {
            Ok(())
        } else {
            let detail = bound_output(if err.trim().is_empty() { &out } else { &err }, 200);
            Err(format!(
                "引导配置删除恢复失败（{}，退出码 {code}）：{detail}",
                entry.key_path
            ))
        }
    } else {
        let raw_val = entry.data.as_deref().unwrap_or("").trim();
        let norm_val = match raw_val.to_lowercase().as_str() {
            "是" | "yes" | "true" => "true",
            "否" | "no" | "false" => "false",
            _ => raw_val,
        };
        if norm_val.is_empty() {
            return Err(format!("引导配置备份值损坏：{}", entry.key_path));
        }
        let (code, out, err) =
            run_cmd("bcdedit.exe", &["/set", "{current}", &entry.key_path, norm_val])?;
        if code == 0 {
            Ok(())
        } else {
            let detail = bound_output(if err.trim().is_empty() { &out } else { &err }, 200);
            Err(format!(
                "引导配置写回失败（{}={}，退出码 {code}）：{detail}",
                entry.key_path, norm_val
            ))
        }
    }
}

/// Parses compound commands composed solely of `sc[.exe] stop <service> [>nul 2>&1]` segments joined by `&`.
fn parse_sc_stop_compound_services(command: &str) -> Option<Vec<String>> {
    let normalized = command.replace("\r\n", "&").replace('\n', "&");
    // Must not contain shell operators other than `&` (reject `&&`, `||`, `|`, `;`)
    if normalized.contains("&&") || normalized.contains('|') || normalized.contains(';') {
        return None;
    }
    let mut services = Vec::new();
    for raw_seg in normalized.split('&') {
        let seg = raw_seg.trim();
        if seg.is_empty() {
            continue;
        }
        // Strip trailing redirection tokens like `>nul`, `2>&1`, `>nul 2>&1`
        let core = seg.split('>').next().unwrap_or("").trim();
        let tokens: Vec<&str> = core.split_whitespace().collect();
        if tokens.len() != 3 {
            return None;
        }
        let exe = tokens[0];
        if !exe.eq_ignore_ascii_case("sc") && !exe.eq_ignore_ascii_case("sc.exe") {
            return None;
        }
        if !tokens[1].eq_ignore_ascii_case("stop") {
            return None;
        }
        let svc = tokens[2].trim_matches('"').trim();
        if svc.is_empty()
            || !svc
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '-' | '.'))
        {
            return None;
        }
        services.push(svc.to_string());
    }
    if services.is_empty() {
        None
    } else {
        Some(services)
    }
}

struct SecurityRestoreTarget<'a> {
    kind: &'static str,
    path: String,
    name: String,
    op: &'a BxTweak,
}

fn is_bx_reg_type(t: &str) -> bool {
    matches!(
        t,
        "REG" | "REG_SZ" | "REG_BINARY" | "REG_EXPAND_SZ" | "REG_MULTI_SZ" | "REG_DWORD"
    )
}

fn security_restore_scope<'a>(item: &'a BxItem) -> HashMap<String, SecurityRestoreTarget<'a>> {
    let mut scope = HashMap::new();
    if !is_security_feature_item(&item.name) {
        return scope;
    }
    for op in &item.tweaks {
        if is_bx_reg_type(&op.tweak_type) {
            if let Some((hive, sub)) = split_reg_path(&op.path) {
                let val_name = op.key.clone().unwrap_or_default();
                let id = bx_reg_backup_id(hive, &sub, &val_name).to_ascii_lowercase();
                scope.insert(
                    id,
                    SecurityRestoreTarget {
                        kind: "Reg",
                        path: sub,
                        name: val_name,
                        op,
                    },
                );
            }
        } else if matches!(op.tweak_type.as_str(), "SVC" | "SERVICE") {
            let id = format!("Service|{}", op.path).to_ascii_lowercase();
            scope.insert(
                id,
                SecurityRestoreTarget {
                    kind: "Service",
                    path: op.path.clone(),
                    name: String::new(),
                    op,
                },
            );
        }
    }
    scope
}

fn same_security_reg_value(left: &BxBackupEntry, right: &BxBackupEntry) -> bool {
    left.value_kind == right.value_kind
        && left.data == right.data
        && left.string_data.as_deref().unwrap_or(&[])
            == right.string_data.as_deref().unwrap_or(&[])
}

fn bx_reg_backup_matches_tweak_entry(
    current: &BxBackupEntry,
    op: &BxTweak,
    expected: &BxValueEntry,
) -> bool {
    let exp_str = val_to_str(&expected.value);
    if exp_str.is_empty() {
        return false;
    }
    if exp_str.eq_ignore_ascii_case("Null") {
        return current.value_kind == 0;
    }
    if current.value_kind == 0 {
        return false;
    }
    if op.value_format.as_deref().is_some_and(|f| f.eq_ignore_ascii_case("HEX")) {
        let Some(exp_num) = parse_bx_dword(&exp_str, Some("HEX")) else {
            return false;
        };
        return match current.value_kind {
            4 => current
                .data
                .as_deref()
                .and_then(parse_dword_str)
                .is_some_and(|n| n == exp_num),
            11 => current
                .data
                .as_deref()
                .and_then(parse_qword_str)
                .is_some_and(|n| n == exp_num as u64),
            _ => false,
        };
    }
    match current.value_kind {
        3 => current
            .data
            .as_deref()
            .is_some_and(|d| d.eq_ignore_ascii_case(&exp_str)),
        4 => {
            let Some(exp_num) = parse_bx_dword(&exp_str, op.value_format.as_deref()) else {
                return false;
            };
            current
                .data
                .as_deref()
                .and_then(parse_dword_str)
                .is_some_and(|n| n == exp_num)
        }
        7 => {
            let joined = current
                .string_data
                .as_ref()
                .map(|v| v.join(";"))
                .or_else(|| current.data.clone())
                .unwrap_or_default();
            joined.eq_ignore_ascii_case(&exp_str)
        }
        _ => current
            .data
            .as_deref()
            .is_some_and(|d| d.eq_ignore_ascii_case(&exp_str)),
    }
}

fn restore_security_entries_with<F, R>(
    item: &BxItem,
    entries: &[BxBackupEntry],
    mut restore_and_verify: F,
    mut remove_verified: R,
) -> OperationResult
where
    F: FnMut(&BxBackupEntry, &SecurityRestoreTarget<'_>) -> Result<(), String>,
    R: FnMut(&[String]) -> Result<(), String>,
{
    let scope = security_restore_scope(item);
    let selected: Vec<&BxBackupEntry> = entries
        .iter()
        .filter(|e| scope.contains_key(&e.id.to_ascii_lowercase()))
        .collect();
    if selected.is_empty() {
        return OperationResult::fail("没有此项的可核验原值备份，未写入默认值，也未修改其他条目。");
    }
    let mut seen_ids = HashSet::new();
    for entry in &selected {
        if !seen_ids.insert(entry.id.to_ascii_lowercase()) {
            return OperationResult::fail("此项存在重复原值记录，未执行恢复；请先核对记录。");
        }
    }
    let mut restored = Vec::new();
    let mut errors = Vec::new();
    for entry in &selected {
        let Some(target) = scope.get(&entry.id.to_ascii_lowercase()) else {
            continue;
        };
        if entry.kind != target.kind
            || !entry.key_path.eq_ignore_ascii_case(&target.path)
            || !entry.value_name.eq_ignore_ascii_case(&target.name)
        {
            errors.push(format!("本项备份身份不一致，保留：{}", entry.id));
            continue;
        }
        match restore_and_verify(entry, target) {
            Ok(()) => restored.push(entry.id.clone()),
            Err(e) => errors.push(format!("{}：{e}", entry.id)),
        }
    }
    if !restored.is_empty() {
        if let Err(e) = remove_verified(&restored) {
            errors.push(format!("已回读原值，但备份归档未完成：{e}"));
        }
    }
    let suffix = if !errors.is_empty() {
        format!("未完成记录保留：{}", errors.join("；"))
    } else {
        "请手动重启后核对防护；其他条目的备份与设置保持不变。".to_string()
    };
    OperationResult {
        success: errors.is_empty(),
        is_partial: !restored.is_empty() && !errors.is_empty(),
        requires_reboot: !restored.is_empty(),
        message: format!(
            "本项已恢复并回读 {}/{} 个原值。{suffix}",
            restored.len(),
            selected.len()
        ),
        ..Default::default()
    }
}

fn restore_security_item(item: &BxItem) -> OperationResult {
    let entries = match load_bx_backups_locked() {
        Ok(e) => e,
        Err(e) => return OperationResult::fail(format!("本项备份不可读，未执行恢复：{e}")),
    };
    restore_security_entries_with(
        item,
        &entries,
        |entry, target| {
            if entry.kind == "Reg" {
                let (hive, sub) = split_reg_path(&target.op.path)
                    .ok_or_else(|| "注册表路径无效。".to_string())?;
                let current = capture_bx_reg_backup(hive, &sub, &target.name)?;
                let is_original = same_security_reg_value(&current, entry);
                let matches_applied = pick_applied_entry(target.op)
                    .is_some_and(|app| bx_reg_backup_matches_tweak_entry(&current, target.op, app));
                if !is_original && !matches_applied {
                    return Err("当前值不属于备份原值或本工具目标值，拒绝覆盖第三方更改。".to_string());
                }
                if !is_original {
                    restore_single_bx_reg_entry(entry)?;
                }
                let after = capture_bx_reg_backup(hive, &sub, &target.name)?;
                if !same_security_reg_value(&after, entry) {
                    return Err("原值回读失败。".to_string());
                }
                Ok(())
            } else {
                if !(0..=4).contains(&entry.value_kind) {
                    return Err("备份服务启动值无效。".to_string());
                }
                let svc_key = format!(r"{SERVICES_ROOT}\{}", target.path);
                let cur = match reg_read_value_checked(HKEY_LOCAL_MACHINE, &svc_key, "Start") {
                    Ok(RegReadValue::Dword(v)) => v,
                    _ => return Err("服务键不可用，保留原值备份。".to_string()),
                };
                let orig = entry.value_kind as u32;
                if cur != 4 && cur != orig {
                    return Err("服务启动配置发生第三方更改，拒绝覆盖。".to_string());
                }
                if cur != orig {
                    reg_write_dword(HKEY_LOCAL_MACHINE, &svc_key, "Start", orig)?;
                }
                match reg_read_value_checked(HKEY_LOCAL_MACHINE, &svc_key, "Start") {
                    Ok(RegReadValue::Dword(after)) if after == orig => Ok(()),
                    _ => Err("服务启动原值回读失败。".to_string()),
                }
            }
        },
        remove_bx_backup_ids_locked,
    )
}

fn security_apply_result(
    state: &SecurityFeatureSnapshot,
    operations: &OperationResult,
    done: usize,
) -> OperationResult {
    if state.state == "On" {
        return OperationResult {
            success: true,
            is_partial: !operations.success,
            message: format!(
                "核心服务已禁用并确认停止。{}",
                if operations.success {
                    String::new()
                } else {
                    format!(
                        "附加设置未全部完成，原值备份保留，可单独恢复此项。{}",
                        operations.message
                    )
                }
            ),
            ..Default::default()
        };
    }
    if state.configured_disabled && state.state == "Mixed" {
        return OperationResult {
            success: true,
            is_partial: true,
            requires_reboot: true,
            message: format!(
                "{} {} 原值备份保留，可单独恢复此项。",
                state.detail, operations.message
            ),
            ..Default::default()
        };
    }
    OperationResult {
        success: false,
        is_partial: done > 0,
        outcome_unknown: state.state == "Unknown",
        message: format!(
            "未确认核心服务已禁用：{} {} 原值备份保留。",
            state.detail, operations.message
        ),
        ..Default::default()
    }
}

pub fn apply_bx_item(item: &BxItem, turn_on: bool) -> OperationResult {
    if item.name.eq_ignore_ascii_case("HPETName") {
        return OperationResult::fail(
            "旧 HPET 优化已移除。请从主页进入计时器恢复页，未执行启动配置或设备修改。",
        );
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let security_item = is_security_feature_item(&item.name);
    if security_item && !turn_on {
        return restore_security_item(item);
    }
    // Special route: HyperVOffFull & setsaccel (matching BxService.cs:742-743)
    if item.name.eq_ignore_ascii_case("HyperVOffFull") {
        return apply_system_tweak("HyperVAndVbs", !turn_on);
    }
    if item.name.eq_ignore_ascii_case("setsaccel") {
        return apply_bx_setsaccel(turn_on);
    }

    let backups_snapshot = match load_bx_backups_locked() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("备份文件读取失败，已拒绝写入：{e}")),
    };

    let mut applied = 0usize;
    let mut restored_backup_ids = Vec::new();
    let mut usb_cmd_handled = false;
    let mut sec_errors: Vec<String> = Vec::new();

    for t in &item.tweaks {
        match t.tweak_type.as_str() {
            "TASK" => {
                let tn = if t.path.starts_with('\\') {
                    t.path.clone()
                } else {
                    format!("\\{}", t.path)
                };
                let cs_id = format!("Task|{tn}");
                let leg_id = format!("TASK|{}", tn.to_uppercase());
                if turn_on {
                    let Some(was_disabled) = query_task_disabled(&tn) else {
                        return OperationResult::fail(format!(
                            "无法读取计划任务 {tn} 原状态，拒绝覆盖备份或修改。"
                        ));
                    };
                    if let Err(e) = save_bx_backup_once_locked(BxBackupEntry {
                        kind: "Task".to_string(),
                        id: cs_id,
                        key_path: tn.clone(),
                        value_name: String::new(),
                        value_kind: if was_disabled { 0 } else { 1 },
                        data: None,
                        string_data: None,
                    }) {
                        return OperationResult::fail(format!("保存扩展库备份失败：{e}"));
                    }
                    match run_cmd("schtasks.exe", &["/Change", "/TN", &tn, "/DISABLE"]) {
                        Ok((0, _, _)) => applied += 1,
                        Ok((c, _, err)) => {
                            return OperationResult::fail(format!(
                                "修改计划任务 {tn} 失败（退出码 {c}）：{}",
                                bound_output(&err, 240)
                            ));
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                } else {
                    // Restore from backup if present, removing restored entry!
                    let bak = backups_snapshot.iter().find(|b| {
                        b.id.eq_ignore_ascii_case(&cs_id) || b.id.eq_ignore_ascii_case(&leg_id)
                    });
                    let flag = match bak {
                        Some(b) if b.value_kind == 0 => "/DISABLE",
                        _ => "/ENABLE",
                    };
                    match run_cmd("schtasks.exe", &["/Change", "/TN", &tn, flag]) {
                        Ok((0, _, _)) => {
                            applied += 1;
                            if let Some(b) = bak {
                                restored_backup_ids.push(b.id.clone());
                            }
                        }
                        Ok((c, _, err)) => {
                            return OperationResult::fail(format!(
                                "恢复计划任务 {tn} 失败（退出码 {c}）：{}",
                                bound_output(&err, 240)
                            ));
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                }
            }
            "WEVT" | "WEVTUTIL" => {
                let cs_id = format!("Wevt|{}", t.path);
                let leg_id = format!("WEVT|{}", t.path.to_uppercase());
                if turn_on {
                    let Some(was_disabled) = query_wevt_disabled(&t.path) else {
                        return OperationResult::fail(format!(
                            "无法读取事件日志通道 {} 原状态，拒绝覆盖备份或修改。",
                            t.path
                        ));
                    };
                    if let Err(e) = save_bx_backup_once_locked(BxBackupEntry {
                        kind: "Wevt".to_string(),
                        id: cs_id,
                        key_path: t.path.clone(),
                        value_name: String::new(),
                        value_kind: if was_disabled { 0 } else { 1 },
                        data: None,
                        string_data: None,
                    }) {
                        return OperationResult::fail(format!("保存扩展库备份失败：{e}"));
                    }
                    match run_cmd("wevtutil.exe", &["sl", &t.path, "/e:false"]) {
                        Ok((0, _, _)) => applied += 1,
                        Ok((c, _, err)) => {
                            return OperationResult::fail(format!(
                                "修改事件日志通道 {} 失败（退出码 {c}）：{}",
                                t.path,
                                bound_output(&err, 240)
                            ));
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                } else {
                    let bak = backups_snapshot.iter().find(|b| {
                        b.id.eq_ignore_ascii_case(&cs_id) || b.id.eq_ignore_ascii_case(&leg_id)
                    });
                    let flag = match bak {
                        Some(b) if b.value_kind == 0 => "/e:false",
                        _ => "/e:true",
                    };
                    match run_cmd("wevtutil.exe", &["sl", &t.path, flag]) {
                        Ok((0, _, _)) => {
                            applied += 1;
                            if let Some(b) = bak {
                                restored_backup_ids.push(b.id.clone());
                            }
                        }
                        Ok((c, _, err)) => {
                            return OperationResult::fail(format!(
                                "恢复事件日志通道 {} 失败（退出码 {c}）：{}",
                                t.path,
                                bound_output(&err, 240)
                            ));
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                }
            }
            "APPX" => {
                let pattern = t.path.trim();
                if pattern.is_empty() {
                    return OperationResult::fail("APPX 应用包匹配名无效。");
                }
                let safe = pattern.replace('\'', "''");
                if turn_on {
                    let cmd = format!(
                        "$removed = 0; $failures = @(); \
                         Get-AppxPackage -AllUsers -Name '{safe}' -ErrorAction SilentlyContinue | ForEach-Object {{ \
                           $pkg=$_; try {{ Remove-AppxPackage -Package $pkg.PackageFullName -AllUsers -ErrorAction Stop; $removed++ }} \
                           catch {{ $failures += ('Package ' + $pkg.PackageFullName + ': ' + $_.Exception.Message) }} \
                         }}; \
                         Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object {{ $_.DisplayName -like '{safe}' }} | ForEach-Object {{ \
                           $pkg=$_; try {{ Remove-AppxProvisionedPackage -Online -PackageName $pkg.PackageName -ErrorAction Stop | Out-Null; $removed++ }} \
                           catch {{ $failures += ('Provisioned ' + $pkg.PackageName + ': ' + $_.Exception.Message) }} \
                         }}; \
                         Write-Output ('__BX_APPX_COUNT__' + $removed); $failures | ForEach-Object {{ Write-Output ('__BX_APPX_FAIL__' + $_) }}"
                    );
                    match run_ps_timeout(&cmd, 300) {
                        Ok((code, out, err)) => {
                            let (count, failures) = parse_appx_ps_output(&out);
                            if !failures.is_empty() {
                                return OperationResult::fail(format!(
                                    "卸载 APPX 组件 {pattern} 部分失败：{}",
                                    failures
                                        .iter()
                                        .take(3)
                                        .cloned()
                                        .collect::<Vec<_>>()
                                        .join("；")
                                ));
                            }
                            if code != 0 {
                                let detail = bound_output(
                                    if err.trim().is_empty() { &out } else { &err },
                                    240,
                                );
                                return OperationResult::fail(format!(
                                    "卸载 APPX 组件 {pattern} 失败（退出码 {code}）：{detail}"
                                ));
                            }
                            if count == 0 {
                                return OperationResult::fail(
                                    "未找到匹配的应用包（可能已移除）。",
                                );
                            }
                            applied += 1;
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                } else {
                    let cmd = format!(
                        "$restored = 0; $failures = @(); \
                         Get-AppxPackage -AllUsers -Name '{safe}' -ErrorAction SilentlyContinue | ForEach-Object {{ \
                           $pkg=$_; $m = Join-Path $pkg.InstallLocation 'AppxManifest.xml'; \
                           if (Test-Path $m) {{ try {{ Add-AppxPackage -Register $m -DisableDevelopmentMode -ErrorAction Stop; $restored++ }} \
                           catch {{ $failures += ($pkg.PackageFullName + ': ' + $_.Exception.Message) }} }} \
                         }}; \
                         Write-Output ('__BX_APPX_COUNT__' + $restored); $failures | ForEach-Object {{ Write-Output ('__BX_APPX_FAIL__' + $_) }}"
                    );
                    match run_ps_timeout(&cmd, 300) {
                        Ok((code, out, err)) => {
                            let (restored, failures) = parse_appx_ps_output(&out);
                            if !failures.is_empty() {
                                return OperationResult::fail(format!(
                                    "恢复 APPX 组件 {pattern} 失败：{}",
                                    failures
                                        .iter()
                                        .take(3)
                                        .cloned()
                                        .collect::<Vec<_>>()
                                        .join("；")
                                ));
                            }
                            if code != 0 {
                                let detail = bound_output(
                                    if err.trim().is_empty() { &out } else { &err },
                                    240,
                                );
                                return OperationResult::fail(format!(
                                    "恢复 APPX 组件 {pattern} 失败（退出码 {code}）：{detail}"
                                ));
                            }
                            if restored == 0 {
                                return OperationResult::fail(
                                    "该应用已彻底移除，请从 Microsoft Store 重新安装。",
                                );
                            }
                            applied += 1;
                        }
                        Err(e) => return OperationResult::fail(e),
                    }
                }
            }
            "SVC" | "SERVICE" => {
                let target_start_opt = if turn_on {
                    pick_applied_entry(t).and_then(|v| parse_dword_str(&val_to_str(&v.value)))
                } else {
                    pick_default_entry(t).and_then(|v| parse_dword_str(&val_to_str(&v.value)))
                };
                if security_item && turn_on {
                    let Some(target_start) = target_start_opt else {
                        sec_errors.push(format!("服务 {}：缺少有效的目标 Start 值", t.path));
                        continue;
                    };
                    let existing = read_security_service_evidence(&t.path);
                    if existing.exists == Some(false) && !t.path.eq_ignore_ascii_case("WinDefend") {
                        applied += 1;
                        continue;
                    }
                    if existing.exists == Some(true)
                        && existing.start == Some(target_start)
                        && (target_start != 4 || existing.runtime_state == Some(1))
                    {
                        applied += 1;
                        continue;
                    }
                    let svc_key = format!(r"{SERVICES_ROOT}\{}", t.path);
                    let orig_start =
                        match reg_read_value_checked(HKEY_LOCAL_MACHINE, &svc_key, "Start") {
                            Ok(RegReadValue::Dword(v)) if v <= 4 => v,
                            Ok(_) => {
                                sec_errors.push(format!(
                                    "服务 {}：无法读取有效 Start 值，未修改",
                                    t.path
                                ));
                                continue;
                            }
                            Err(e) => {
                                sec_errors.push(format!("服务 {}：读取 Start 失败（{e}）", t.path));
                                continue;
                            }
                        };
                    if let Err(e) = save_bx_backup_once_locked(BxBackupEntry {
                        kind: "Service".to_string(),
                        id: format!("Service|{}", t.path),
                        key_path: t.path.clone(),
                        value_name: String::new(),
                        value_kind: orig_start as i32,
                        data: None,
                        string_data: None,
                    }) {
                        sec_errors.push(format!("服务 {}：保存原值备份失败（{e}）", t.path));
                        continue;
                    }
                    let strict_res = set_service_start_and_state_ex(
                        &t.path,
                        target_start,
                        None,
                        true,
                        false,
                        10_000,
                        true,
                    );
                    let after = read_security_service_evidence(&t.path);
                    let confirmed = after.exists == Some(true)
                        && after.start == Some(target_start)
                        && (target_start != 4 || after.runtime_state == Some(1));
                    match strict_res {
                        Ok(()) if confirmed => {
                            applied += 1;
                        }
                        Ok(()) => {
                            sec_errors.push(format!(
                                "服务 {}：禁用配置已写入，但运行状态尚未确认停止；请手动重启后核对。",
                                t.path
                            ));
                        }
                        Err(_) if confirmed => {
                            applied += 1;
                        }
                        Err(e) => {
                            sec_errors.push(format!("服务 {}：{e}", t.path));
                        }
                    }
                    continue;
                }

                let svc = query_service(&t.path);
                if let Some(err) = svc.query_error {
                    return OperationResult::fail(format!(
                        "无法读取服务 {} 配置（Win32 {err}），拒绝覆盖备份或修改。",
                        t.path
                    ));
                }
                if svc.exists {
                    let cs_id = format!("Service|{}", t.path);
                    let leg_id = format!("SVC|{}", t.path.to_uppercase());
                    if turn_on {
                        if let Err(e) = save_bx_backup_once_locked(BxBackupEntry {
                            kind: "Service".to_string(),
                            id: cs_id,
                            key_path: t.path.clone(),
                            value_name: String::new(),
                            value_kind: svc.start_type as i32,
                            data: None,
                            string_data: None,
                        }) {
                            return OperationResult::fail(format!("保存扩展库备份失败：{e}"));
                        }
                        let target_start = target_start_opt.unwrap_or(4);
                        if let Err(e) =
                            set_service_start_and_state(&t.path, target_start, true, false)
                        {
                            return OperationResult::fail(e);
                        }
                        applied += 1;
                    } else {
                        let bak = backups_snapshot.iter().find(|b| {
                            b.id.eq_ignore_ascii_case(&cs_id) || b.id.eq_ignore_ascii_case(&leg_id)
                        });
                        let target_start = bak
                            .filter(|b| b.value_kind > 0)
                            .map(|b| b.value_kind as u32)
                            .or(target_start_opt)
                            .unwrap_or_else(|| bx_service_default_start_mode(&t.path));
                        if let Err(e) =
                            set_service_start_and_state(&t.path, target_start, false, false)
                        {
                            return OperationResult::fail(e);
                        }
                        applied += 1;
                        if let Some(b) = bak {
                            restored_backup_ids.push(b.id.clone());
                        }
                    }
                }
            }
            "CMD" => {
                if item.name == "USBSelectiveSuspendOff" && !usb_cmd_handled {
                    usb_cmd_handled = true;
                    if turn_on {
                        if let Err(e) = disable_usb_selective_suspend() {
                            return OperationResult::fail(e);
                        }
                    } else {
                        match restore_usb_selective_suspend_entries(&backups_snapshot) {
                            Ok(ids) => restored_backup_ids.extend(ids),
                            Err(e) => return OperationResult::fail(e),
                        }
                    }
                    applied += 1;
                    continue;
                }
                if item.name.eq_ignore_ascii_case("DefenderName") {
                    // Legacy compound sc.exe stop command skipped because SVC ops stop each service strictly
                    continue;
                }
                let target = if turn_on {
                    pick_applied_entry(t)
                } else {
                    pick_default_entry(t)
                };
                let command = target.map(|e| val_to_str(&e.value)).unwrap_or_default();
                if command.trim().is_empty() {
                    continue;
                }
                // Handle compound `sc.exe stop <svc> & ...` commands cleanly, tolerating exit 1062 (ERROR_SERVICE_NOT_ACTIVE)
                if let Some(stop_svcs) = parse_sc_stop_compound_services(&command) {
                    for svc_name in stop_svcs {
                        match run_cmd_timeout("sc.exe", &["stop", &svc_name], 20) {
                            Ok((0 | 1062, _, _)) => {}
                            Ok((1060, _, _)) => {
                                let snap = query_service(&svc_name);
                                if snap.exists || snap.query_error.is_some() {
                                    return OperationResult::fail(format!(
                                        "停止服务 {svc_name} 失败（退出码 1060）。"
                                    ));
                                }
                            }
                            Ok((c, out, err)) => {
                                let detail = bound_output(
                                    if err.trim().is_empty() { &out } else { &err },
                                    240,
                                );
                                return OperationResult::fail(format!(
                                    "停止服务 {svc_name} 失败（退出码 {c}）：{detail}"
                                ));
                            }
                            Err(e) => return OperationResult::fail(e),
                        }
                    }
                    applied += 1;
                    continue;
                }
                // Handle BCD CMD restore from backup (e.g. VBS / VBSW11) instead of blindly writing JSON default
                let bcd_keys = bcd_keys_referenced_by_cmd(&command);
                if !turn_on && !bcd_keys.is_empty() {
                    let mut restored_bcd_any = false;
                    for key_name in &bcd_keys {
                        let bcd_id = format!("Bcd|{key_name}");
                        let Some(bak) = backups_snapshot
                            .iter()
                            .find(|b| b.id.eq_ignore_ascii_case(&bcd_id))
                        else {
                            return OperationResult::fail(format!(
                                "缺少引导配置 {key_name} 原值备份，未改动 BCD。"
                            ));
                        };
                        if let Err(e) = restore_bcd_entry(bak) {
                            return OperationResult::fail(e);
                        }
                        restored_backup_ids.push(bak.id.clone());
                        restored_bcd_any = true;
                    }
                    if restored_bcd_any {
                        applied += 1;
                    }
                    continue;
                }
                if turn_on {
                    if let Err(e) = backup_bcd_values_for_cmd(&command) {
                        return OperationResult::fail(e);
                    }
                }
                let normalized_cmd = command.replace("\r\n", " & ");
                match run_cmd_shell_timeout(&normalized_cmd, 120) {
                    Ok((0, _, _)) => applied += 1,
                    Ok((c, out, err)) => {
                        let detail =
                            bound_output(if err.trim().is_empty() { &out } else { &err }, 240);
                        return OperationResult::fail(format!(
                            "执行扩展库命令失败（退出码 {c}）：{detail}"
                        ));
                    }
                    Err(e) => return OperationResult::fail(e),
                }
            }
            "POWER" => {
                if item.name == "USBSelectiveSuspendOff" && !usb_cmd_handled {
                    usb_cmd_handled = true;
                    if turn_on {
                        if let Err(e) = disable_usb_selective_suspend() {
                            return OperationResult::fail(e);
                        }
                    } else {
                        match restore_usb_selective_suspend_entries(&backups_snapshot) {
                            Ok(ids) => restored_backup_ids.extend(ids),
                            Err(e) => return OperationResult::fail(e),
                        }
                    }
                    applied += 1;
                } else if let Some(entry) = if turn_on {
                    pick_applied_entry(t)
                } else {
                    pick_default_entry(t)
                } {
                    let val_str = val_to_str(&entry.value);
                    let parts: Vec<&str> = t.path.split('\\').collect();
                    if parts.len() == 2 && !val_str.is_empty() {
                        let (c1, _, e1) = match run_cmd(
                            "powercfg.exe",
                            &["/setacvalueindex", "SCHEME_CURRENT", parts[0], parts[1], &val_str],
                        ) {
                            Ok(r) => r,
                            Err(e) => return OperationResult::fail(e),
                        };
                        let (c2, _, e2) = match run_cmd(
                            "powercfg.exe",
                            &["/setdcvalueindex", "SCHEME_CURRENT", parts[0], parts[1], &val_str],
                        ) {
                            Ok(r) => r,
                            Err(e) => return OperationResult::fail(e),
                        };
                        let (c3, _, e3) = match run_cmd("powercfg.exe", &["/setactive", "SCHEME_CURRENT"]) {
                            Ok(r) => r,
                            Err(e) => return OperationResult::fail(e),
                        };
                        if c1 != 0 || c2 != 0 || c3 != 0 {
                            return OperationResult::fail(format!(
                                "电源配置操作失败：{} {} {}",
                                e1.trim(),
                                e2.trim(),
                                e3.trim()
                            ));
                        }
                        applied += 1;
                    }
                }
            }
            "REGENUM" => {
                let Some((hive, sub)) = split_reg_path(&t.path) else {
                    continue;
                };
                let Some(ref key) = t.key else {
                    continue;
                };
                let subs = enumerate_regenum_num_subkeys(hive, &sub);
                if subs.is_empty() {
                    return OperationResult::fail("REGENUM 未找到数字实例子键。");
                }
                for inst in subs {
                    let inst_sub = format!(r"{sub}\{inst}");
                    let inst_full = format!(r"{}\{inst}", t.path);
                    if turn_on {
                        let bak = match capture_bx_reg_backup(hive, &inst_sub, key) {
                            Ok(b) => b,
                            Err(e) => return OperationResult::fail(format!("备份 REGENUM 失败：{e}")),
                        };
                        if let Err(e) = save_bx_backup_once_locked(bak) {
                            return OperationResult::fail(format!("保存 REGENUM 备份失败：{e}"));
                        }
                        let Some(entry) = pick_applied_entry(t) else {
                            continue;
                        };
                        let val_str = val_to_str(&entry.value);
                        if val_str.eq_ignore_ascii_case("Null") {
                            if let Err(e) = reg_delete_value(hive, &inst_sub, key) {
                                return OperationResult::fail(e);
                            }
                        } else if let Some(num) =
                            parse_bx_dword(&val_str, t.value_format.as_deref())
                        {
                            if let Err(e) = reg_write_dword(hive, &inst_sub, key, num) {
                                return OperationResult::fail(e);
                            }
                        } else {
                            return OperationResult::fail(format!(
                                "REGENUM 配置值格式无效：{val_str}"
                            ));
                        }
                        applied += 1;
                    } else {
                        let bak = backups_snapshot
                            .iter()
                            .find(|b| bx_backup_matches_reg(b, hive, &inst_sub, key, &inst_full));
                        if let Some(b) = bak {
                            if let Err(e) = restore_single_bx_reg_entry(b) {
                                return OperationResult::fail(e);
                            }
                            restored_backup_ids.push(b.id.clone());
                            applied += 1;
                        } else if let Some(entry) = pick_default_entry(t) {
                            let val_str = val_to_str(&entry.value);
                            if val_str.eq_ignore_ascii_case("Null") {
                                if let Err(e) = reg_delete_value(hive, &inst_sub, key) {
                                    return OperationResult::fail(e);
                                }
                            } else if let Some(num) =
                                parse_bx_dword(&val_str, t.value_format.as_deref())
                            {
                                if let Err(e) = reg_write_dword(hive, &inst_sub, key, num) {
                                    return OperationResult::fail(e);
                                }
                            } else {
                                return OperationResult::fail(format!(
                                    "REGENUM 默认配置值格式无效：{val_str}"
                                ));
                            }
                            applied += 1;
                        }
                    }
                }
            }
            "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ" | "REG_BINARY" | "REG_MULTI_SZ" => {
                let Some((hive, sub)) = split_reg_path(&t.path) else {
                    continue;
                };
                let Some(ref key) = t.key else {
                    continue;
                };
                if !turn_on {
                    // P0-18: Restore from backup first on turn_on == false and remove restored entry!
                    if let Some(bak) = backups_snapshot
                        .iter()
                        .find(|b| bx_backup_matches_reg(b, hive, &sub, key, &t.path))
                    {
                        if let Err(e) = restore_single_bx_reg_entry(bak) {
                            return OperationResult::fail(e);
                        }
                        restored_backup_ids.push(bak.id.clone());
                        applied += 1;
                        continue;
                    }
                }
                let Some(entry) = (if turn_on {
                    pick_applied_entry(t)
                } else {
                    pick_default_entry(t)
                }) else {
                    continue;
                };
                let val_str = val_to_str(&entry.value);
                if turn_on {
                    let bak = match capture_bx_reg_backup(hive, &sub, key) {
                        Ok(b) => b,
                        Err(e) => {
                            if security_item {
                                sec_errors.push(format!(
                                    "原值备份失败，未写入（{}\\{key}）：{e}",
                                    t.path
                                ));
                                continue;
                            }
                            return OperationResult::fail(format!("备份扩展库原值失败，已拒绝写入：{e}"));
                        }
                    };
                    if let Err(e) = save_bx_backup_once_locked(bak) {
                        if security_item {
                            sec_errors.push(format!(
                                "保存扩展库备份失败，未写入（{}\\{key}）：{e}",
                                t.path
                            ));
                            continue;
                        }
                        return OperationResult::fail(format!("保存扩展库备份失败，已拒绝写入：{e}"));
                    }
                }
                let wr = if val_str.eq_ignore_ascii_case("Null") {
                    reg_delete_value(hive, &sub, key)
                } else if t.tweak_type == "REG_SZ" || t.tweak_type == "REG_EXPAND_SZ" {
                    reg_write_string(hive, &sub, key, &val_str, t.tweak_type == "REG_EXPAND_SZ")
                } else if t.tweak_type == "REG_BINARY" {
                    match decode_hex_bytes(&val_str) {
                        Some(bytes) => reg_write_binary(hive, &sub, key, &bytes),
                        None => Err(format!("二进制配置格式无效：{val_str}")),
                    }
                } else if t.tweak_type == "REG_MULTI_SZ" {
                    let arr: Vec<String> = val_str.split(';').map(String::from).collect();
                    reg_write_multi_sz(hive, &sub, key, &arr)
                } else {
                    match parse_bx_dword(&val_str, t.value_format.as_deref()) {
                        Some(num) => reg_write_dword(hive, &sub, key, num),
                        None => Err(format!("DWORD 配置值无效：{val_str}")),
                    }
                };
                match wr {
                    Ok(()) => applied += 1,
                    Err(e) => {
                        if security_item {
                            sec_errors.push(format!("注册表操作失败（{}\\{key}）：{e}", t.path));
                        } else {
                            return OperationResult::fail(e);
                        }
                    }
                }
            }
            _ => {}
        }
    }

    if !restored_backup_ids.is_empty() {
        let _ = remove_bx_backup_ids_locked(&restored_backup_ids);
    }

    if security_item && turn_on {
        let ops_res = if sec_errors.is_empty() {
            OperationResult::ok("已应用。")
        } else {
            OperationResult::fail(sec_errors.join("；"))
        };
        return security_apply_result(&read_security_feature_snapshot(&item.name), &ops_res, applied);
    }

    if applied == 0 {
        return OperationResult::fail(format!(
            "条目 {} 没有可执行的受支持操作。",
            item.name
        ));
    }
    OperationResult::ok(format!("已应用条目 {}（处理 {} 项操作）。", item.name, applied))
}

/// P0-18: Service group apply with wildcard expansion, protected service guardrail,
/// original Start backup to `optimize_backup.json`, restore from backup on `turn_on == false`,
/// and honest `OperationResult::fail` (`is_partial: true`) when any service fails.
pub fn apply_bx_service_group(
    group_id: &str,
    turn_on: bool,
) -> (bool, String, Vec<Value>, OperationResult) {
    if !is_elevated() {
        let op = OperationResult::fail(NOT_ELEVATED_MSG);
        return (false, op.message.clone(), Vec::new(), op);
    }
    let Some(patterns) = find_bx_service_group(group_id) else {
        let op = OperationResult::fail(format!("未知的服务组：{group_id}"));
        return (false, op.message.clone(), Vec::new(), op);
    };
    let backups_snapshot = match load_bx_backups_locked() {
        Ok(b) => b,
        Err(e) => {
            let op = OperationResult::fail(format!("读取扩展库备份失败，未修改服务：{e}"));
            return (false, op.message.clone(), Vec::new(), op);
        }
    };

    let services: Vec<String> = expand_service_patterns(patterns)
        .into_iter()
        .filter(|name| {
            let s = query_service(name);
            s.exists || s.query_error.is_some()
        })
        .collect();
    if services.is_empty() {
        let op = OperationResult::fail("没有找到组内可操作的服务。");
        return (false, op.message.clone(), Vec::new(), op);
    }

    let mut items = Vec::new();
    let mut done = 0usize;
    let mut failed_names = Vec::new();
    let mut guarded_names = Vec::new();
    let mut restored_ids = Vec::new();

    for svc in &services {
        let snap = query_service(svc);
        if let Some(err) = snap.query_error {
            failed_names.push(svc.clone());
            items.push(json!({
                "id": svc,
                "status": "failed",
                "message": format!("无法可靠读取服务配置（Win32 {err}），未修改")
            }));
            continue;
        }
        if !snap.exists {
            continue;
        }
        if turn_on {
            if snap.start_type <= 1
                || PROTECTED_SERVICE_NAMES
                    .iter()
                    .any(|p| p.eq_ignore_ascii_case(svc))
            {
                guarded_names.push(svc.clone());
                items.push(json!({
                    "id": svc,
                    "status": "partial",
                    "message": "受保护/引导服务，安全跳过"
                }));
                continue;
            }
            let cs_id = format!("Service|{svc}");
            if let Err(e) = save_bx_backup_once_locked(BxBackupEntry {
                kind: "Service".to_string(),
                id: cs_id,
                key_path: svc.clone(),
                value_name: String::new(),
                value_kind: snap.start_type as i32,
                data: None,
                string_data: None,
            }) {
                failed_names.push(svc.clone());
                items.push(json!({
                    "id": svc,
                    "status": "failed",
                    "message": format!("备份原值失败：{e}")
                }));
                continue;
            }
            match set_service_start_and_state(svc, 4, true, false) {
                Ok(()) => {
                    done += 1;
                    items.push(json!({
                        "id": svc,
                        "status": "ok",
                        "message": "启动模式已写入"
                    }));
                }
                Err(e) => {
                    failed_names.push(svc.clone());
                    items.push(json!({
                        "id": svc,
                        "status": "failed",
                        "message": format!("写入或停止失败，原值备份已保留：{e}")
                    }));
                }
            }
        } else {
            if snap.start_type <= 1 {
                guarded_names.push(svc.clone());
                items.push(json!({
                    "id": svc,
                    "status": "partial",
                    "message": "引导/系统驱动（Start<=1），安全跳过"
                }));
                continue;
            }
            let cs_id = format!("Service|{svc}");
            let leg_id = format!("SVC|{}", svc.to_uppercase());
            let bak = backups_snapshot
                .iter()
                .find(|b| b.id.eq_ignore_ascii_case(&cs_id) || b.id.eq_ignore_ascii_case(&leg_id));
            let target_start = bak
                .filter(|b| (2..=4).contains(&b.value_kind))
                .map(|b| b.value_kind as u32)
                .unwrap_or_else(|| bx_service_default_start_mode(svc));
            match set_service_start_and_state(svc, target_start, false, false) {
                Ok(()) => {
                    done += 1;
                    if let Some(b) = bak {
                        restored_ids.push(b.id.clone());
                    }
                    items.push(json!({
                        "id": svc,
                        "status": "ok",
                        "message": format!("启动模式已恢复（Start={target_start}）")
                    }));
                }
                Err(e) => {
                    failed_names.push(svc.clone());
                    items.push(json!({
                        "id": svc,
                        "status": "failed",
                        "message": format!("恢复启动模式失败，原值备份已保留：{e}")
                    }));
                }
            }
        }
    }

    if !restored_ids.is_empty() {
        let _ = remove_bx_backup_ids_locked(&restored_ids);
    }

    let total = services.len();
    let all_ok = failed_names.is_empty();
    let summary = format!("启动模式已写入 {done}/{total} 个服务");
    let op = if !failed_names.is_empty() {
        OperationResult {
            success: false,
            is_partial: true,
            message: format!("{summary}；未处理：{}。", failed_names.join("、")),
            ..Default::default()
        }
    } else if !guarded_names.is_empty() && done + guarded_names.len() == total {
        let msg = format!(
            "{summary}；受保护项安全跳过 {} 个：{}。{}",
            guarded_names.len(),
            guarded_names.join("、"),
            if done == 0 {
                "没有修改任何服务。"
            } else {
                "可操作项已完成。"
            }
        );
        OperationResult {
            success: true,
            is_skipped: done == 0,
            message: msg,
            ..Default::default()
        }
    } else if done > 0 && done == total {
        OperationResult::ok(format!("{summary}。"))
    } else {
        OperationResult {
            success: false,
            is_partial: done > 0,
            message: format!("{summary}，部分成员未完成。"),
            ..Default::default()
        }
    };
    (all_ok && op.success, op.message.clone(), items, op)
}

pub fn restore_all_bx_backups() -> Value {
    if !is_elevated() {
        return json!({
            "restored": 0,
            "failed": 1,
            "errors": [NOT_ELEVATED_MSG]
        });
    }
    let backups = match load_bx_backups_locked() {
        Ok(b) => b,
        Err(e) => {
            return json!({
                "restored": 0,
                "failed": 1,
                "errors": [format!("读取扩展库备份失败：{e}")]
            });
        }
    };

    let mut restored = 0i32;
    let mut failed = 0i32;
    let mut errors = Vec::new();
    let mut restored_ids = Vec::new();

    // 1. Power backups (USB Selective Suspend)
    if backups.iter().any(|e| e.kind.eq_ignore_ascii_case("Power")) {
        match restore_usb_selective_suspend_entries(&backups) {
            Ok(ids) => {
                restored += ids.len() as i32;
                restored_ids.extend(ids);
            }
            Err(e) => {
                failed += 1;
                errors.push(e);
            }
        }
    }

    // 2. MouseRuntime + HKCU\Control Panel\Mouse backups
    let mouse_entries: Vec<BxBackupEntry> = backups
        .iter()
        .filter(|e| is_bx_mouse_backup(e))
        .cloned()
        .collect();
    if !mouse_entries.is_empty() {
        let mr = restore_bx_mouse_entries(&mouse_entries);
        if mr.success {
            restored += mouse_entries.len() as i32;
            restored_ids.extend(mouse_entries.iter().map(|e| e.id.clone()));
        } else {
            failed += 1;
            errors.push(mr.message);
        }
    }

    // 3. Remaining entries (Reg, Service, Task, Wevt, Bcd, Device)
    for entry in &backups {
        if entry.kind.eq_ignore_ascii_case("Power") || is_bx_mouse_backup(entry) {
            continue;
        }
        if entry.kind.eq_ignore_ascii_case("Bcd")
            && (entry.key_path.eq_ignore_ascii_case("disabledynamictick")
                || entry.key_path.eq_ignore_ascii_case("useplatformtick"))
        {
            failed += 1;
            errors.push(
                "旧 HPET 启动项备份保留；请从主页恢复两项启动计时器覆盖，不会写回旧优化值。"
                    .to_string(),
            );
            continue;
        }
        if entry.kind.eq_ignore_ascii_case("Device")
            && entry
                .key_path
                .to_ascii_uppercase()
                .starts_with(r"ACPI\PNP0103\")
        {
            failed += 1;
            errors.push(
                "旧 HPET 设备备份仅作历史证据保留；工具已移除旧设备还原，不会写入设备状态。"
                    .to_string(),
            );
            continue;
        }

        if entry.kind.eq_ignore_ascii_case("Reg") {
            match restore_single_bx_reg_entry(entry) {
                Ok(()) => {
                    restored += 1;
                    restored_ids.push(entry.id.clone());
                }
                Err(e) => {
                    failed += 1;
                    errors.push(format!("恢复注册表失败：{}（{e}）", entry.id));
                }
            }
        } else if entry.kind.eq_ignore_ascii_case("Service") {
            let st = if entry.value_kind > 0 {
                entry.value_kind as u32
            } else {
                3
            };
            if set_service_start_and_state(&entry.key_path, st, false, false).is_ok() {
                restored += 1;
                restored_ids.push(entry.id.clone());
            } else {
                failed += 1;
                errors.push(format!("恢复服务失败：{}", entry.key_path));
            }
        } else if entry.kind.eq_ignore_ascii_case("Task") {
            let flag = if entry.value_kind == 0 {
                "/DISABLE"
            } else {
                "/ENABLE"
            };
            if matches!(
                run_cmd("schtasks.exe", &["/Change", "/TN", &entry.key_path, flag]),
                Ok((0, _, _))
            ) {
                restored += 1;
                restored_ids.push(entry.id.clone());
            } else {
                failed += 1;
                errors.push(format!("恢复计划任务失败：{}", entry.key_path));
            }
        } else if entry.kind.eq_ignore_ascii_case("Wevt") {
            let flag = if entry.value_kind == 0 {
                "/e:false"
            } else {
                "/e:true"
            };
            if matches!(
                run_cmd("wevtutil.exe", &["sl", &entry.key_path, flag]),
                Ok((0, _, _))
            ) {
                restored += 1;
                restored_ids.push(entry.id.clone());
            } else {
                failed += 1;
                errors.push(format!("恢复事件日志通道失败：{}", entry.key_path));
            }
        } else if entry.kind.eq_ignore_ascii_case("Bcd") {
            let ok = if entry.value_kind == 0 {
                matches!(
                    run_cmd("bcdedit.exe", &["/deletevalue", "{current}", &entry.key_path]),
                    Ok((0, _, _))
                )
            } else {
                let raw_val = entry.data.as_deref().unwrap_or("").trim();
                let norm_val = match raw_val.to_lowercase().as_str() {
                    "是" | "yes" | "true" => "true",
                    "否" | "no" | "false" => "false",
                    _ => raw_val,
                };
                !norm_val.is_empty()
                    && matches!(
                        run_cmd(
                            "bcdedit.exe",
                            &["/set", "{current}", &entry.key_path, norm_val]
                        ),
                        Ok((0, _, _))
                    )
            };
            if ok {
                restored += 1;
                restored_ids.push(entry.id.clone());
            } else {
                failed += 1;
                errors.push(format!("引导配置恢复失败：{}", entry.key_path));
            }
        } else if entry.kind.eq_ignore_ascii_case("Device") {
            let cmdlet = if entry.value_kind == 1 {
                "Enable-PnpDevice"
            } else {
                "Disable-PnpDevice"
            };
            let safe_id = entry.key_path.replace('\'', "''");
            let ps = format!(
                "$ErrorActionPreference='Stop'; {cmdlet} -InstanceId '{safe_id}' -Confirm:$false -ErrorAction Stop"
            );
            if matches!(run_ps(&ps), Ok((0, _, _))) {
                restored += 1;
                restored_ids.push(entry.id.clone());
            } else {
                failed += 1;
                errors.push(format!("设备状态恢复失败：{}", entry.key_path));
            }
        } else {
            failed += 1;
            errors.push(format!(
                "无法识别的扩展库备份类型（{}），已保留原记录：{}",
                entry.kind, entry.id
            ));
        }
    }

    if !restored_ids.is_empty() {
        let _ = remove_bx_backup_ids_locked(&restored_ids);
    }

    json!({
        "restored": restored,
        "failed": failed,
        "errors": errors
    })
}

// ---------------- P0-20: Defender Guard ----------------

#[derive(Debug, Clone, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct DefenderGuardConfig {
    #[serde(default)]
    status_query: String,
    #[serde(default)]
    av_products_query: String,
    #[serde(default)]
    enable_realtime_cmd: String,
    #[serde(default)]
    start_protection_service_cmd: String,
    #[serde(default)]
    exclusions_query: String,
    #[serde(default)]
    add_exclusion_cmd: String,
    #[serde(default)]
    remove_exclusion_cmd: String,
    #[serde(default)]
    av_product_ignore_names: Vec<String>,
    #[serde(default)]
    intercept_targets: Vec<String>,
    #[serde(default)]
    defender_off_targets: Vec<String>,
}

fn defender_config() -> &'static DefenderGuardConfig {
    static CFG: OnceLock<DefenderGuardConfig> = OnceLock::new();
    CFG.get_or_init(|| {
        let p = app_assets_root().join("TweakDb").join("DefenderGuard.json");
        std::fs::read_to_string(&p)
            .ok()
            .map(|raw| strip_jsonc(&raw))
            .and_then(|clean| serde_json::from_str::<DefenderGuardConfig>(&clean).ok())
            .unwrap_or_default()
    })
}

static LAST_PREFLIGHT_REPORT: OnceLock<Mutex<Option<Value>>> = OnceLock::new();

fn last_preflight_slot() -> &'static Mutex<Option<Value>> {
    LAST_PREFLIGHT_REPORT.get_or_init(|| Mutex::new(None))
}

pub fn has_defender_in_memory_report() -> bool {
    last_preflight_slot()
        .lock()
        .ok()
        .is_some_and(|g| g.is_some())
}

fn defender_journal_path() -> PathBuf {
    app_data_root().join("defender-session.json")
}

fn legacy_defender_journal_path() -> PathBuf {
    app_data_root().join("defender_session.json")
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase")]
struct DefenderSessionJournal {
    #[serde(default)]
    paths: Vec<String>,
    #[serde(default)]
    report: Option<Value>,
}

pub fn has_defender_pending_session() -> bool {
    let check = |p: PathBuf| -> bool {
        match std::fs::symlink_metadata(&p) {
            Ok(_) => true,
            Err(e) => e.kind() != std::io::ErrorKind::NotFound,
        }
    };
    check(defender_journal_path()) || check(legacy_defender_journal_path())
}

fn defender_candidate_paths() -> Vec<String> {
    let mut paths = Vec::new();
    let app_root = app_assets_root()
        .parent()
        .map(|p| p.to_string_lossy().trim_end_matches(['\\', '/']).to_string())
        .unwrap_or_default();
    if !app_root.is_empty() {
        paths.push(app_root);
    }
    let data_dir = app_data_root()
        .to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_string();
    if !data_dir.is_empty() && !paths.iter().any(|p| p.eq_ignore_ascii_case(&data_dir)) {
        paths.push(data_dir);
    }
    paths
}

fn parse_defender_journal_str(raw: &str) -> Result<DefenderSessionJournal, String> {
    let journal: DefenderSessionJournal =
        serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(raw))
            .map_err(|e| format!("Defender 会话恢复记录损坏：{e}。原始记录已保留。"))?;
    let allowed = defender_candidate_paths();
    if journal
        .paths
        .iter()
        .any(|p| !allowed.iter().any(|a| a.eq_ignore_ascii_case(p)))
    {
        return Err("Defender 会话恢复记录包含非本程序目录。原始记录已保留。".to_string());
    }
    Ok(journal)
}

/// P0-20: Refuses to swallow corrupt, directory, or symlinked `defender-session.json`!
fn load_defender_journal_strict() -> Result<Option<DefenderSessionJournal>, String> {
    let primary = defender_journal_path();
    let legacy = legacy_defender_journal_path();
    let chosen = match std::fs::symlink_metadata(&primary) {
        Ok(_) => Some(primary),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            match std::fs::symlink_metadata(&legacy) {
                Ok(_) => Some(legacy),
                Err(e2) if e2.kind() == std::io::ErrorKind::NotFound => None,
                Err(e2) => return Err(format!("无法访问 Defender 会话记录：{e2}。原始记录已保留。")),
            }
        }
        Err(e) => return Err(format!("无法访问 Defender 会话记录：{e}。原始记录已保留。")),
    };
    let Some(path) = chosen else {
        return Ok(None);
    };
    let meta = std::fs::symlink_metadata(&path)
        .map_err(|e| format!("无法核对 Defender 会话记录属性：{e}。原始记录已保留。"))?;
    use std::os::windows::fs::MetadataExt;
    if (meta.file_attributes() & 0x0410) != 0
        || has_reparse_point_in_ancestors(&path).unwrap_or(true)
    {
        return Err("Defender 会话记录路径无效（重解析点或目录）。原始记录已保留。".to_string());
    }
    let raw = std::fs::read_to_string(&path)
        .map_err(|e| format!("读取 Defender 会话恢复记录失败：{e}。原始记录已保留。"))?;
    parse_defender_journal_str(&raw).map(Some)
}

fn save_defender_journal(j: &DefenderSessionJournal) -> Result<(), String> {
    let path = defender_journal_path();
    if has_reparse_point_in_ancestors(&path)? {
        return Err("Defender 会话记录路径包含重解析点。".to_string());
    }
    let txt = serde_json::to_string_pretty(j).map_err(|e| e.to_string())?;
    atomic_write(&path, &txt)
}

fn remove_defender_journal_files() {
    let _ = std::fs::remove_file(defender_journal_path());
    let _ = std::fs::remove_file(legacy_defender_journal_path());
}

fn query_defender_exclusions(cfg: &DefenderGuardConfig) -> Result<Vec<String>, String> {
    if cfg.exclusions_query.is_empty() {
        return Err("缺少 Defender 排除项核对命令。".to_string());
    }
    let (code, out, err) = run_ps_timeout(&cfg.exclusions_query, 90)?;
    if code != 0 || out.trim().is_empty() {
        return Err(format!(
            "无法核对 Defender 排除项（PowerShell 退出码 {code}）：{}",
            bound_output(&err, 240)
        ));
    }
    let parsed: Value = serde_json::from_str(out.trim()).map_err(|e| e.to_string())?;
    let mut list = Vec::new();
    match parsed {
        Value::Array(arr) => {
            for v in arr {
                if let Some(s) = v.as_str() {
                    if !s.is_empty() {
                        list.push(s.to_string());
                    }
                }
            }
        }
        Value::String(s) if !s.is_empty() => list.push(s),
        _ => {}
    }
    Ok(list)
}

fn query_defender_status_ps(cfg: &DefenderGuardConfig) -> Option<(bool, bool, Option<bool>)> {
    if cfg.status_query.is_empty() {
        return None;
    }
    let (code, out, _) = run_ps_timeout(&cfg.status_query, 90).ok()?;
    if code != 0 {
        return None;
    }
    let v: Value = serde_json::from_str(out.trim()).ok()?;
    let av = v.get("av").and_then(Value::as_bool)?;
    let rtp = v.get("rtp").and_then(Value::as_bool)?;
    let tamper = v.get("tamper").and_then(Value::as_bool);
    Some((av, rtp, tamper))
}

/// P0-20: Returns `Option<(real_time_on, tamper_on)>`. NEVER falls back to
/// `DisableRealtimeMonitoring != 1` as `realTimeOn = true` when PowerShell fails!
pub fn defender_protection_state() -> Option<(bool, bool)> {
    let cfg = defender_config();
    let (_, rtp, tamper) = query_defender_status_ps(cfg)?;
    let tamper_val = tamper?;
    Some((rtp, tamper_val))
}

fn query_third_party_av_raw(cfg: &DefenderGuardConfig) -> Vec<String> {
    if cfg.av_products_query.is_empty() {
        return Vec::new();
    }
    let Ok((_, out, _)) = run_ps_timeout(&cfg.av_products_query, 90) else {
        return Vec::new();
    };
    let mut res = Vec::new();
    for line in out.lines() {
        let name = line.trim();
        if !name.is_empty() && !res.iter().any(|x: &String| x.eq_ignore_ascii_case(name)) {
            res.push(name.to_string());
        }
    }
    res
}

pub fn defender_preflight(items: &[Value]) -> Option<Value> {
    let cfg = defender_config();
    let mut sec_names = Vec::new();
    let mut def_off = false;
    let mut def_restore = false;
    for item in items {
        let name = item.get("name").and_then(Value::as_str).unwrap_or("");
        let ops = item.get("ops").and_then(Value::as_str).unwrap_or("");
        let turn_on = item.get("turnOn").and_then(Value::as_bool).unwrap_or(true);
        let text = ops.to_ascii_lowercase();
        let fallback_text = format!("{name} {ops}").to_ascii_lowercase();
        let hit_intercept = if !cfg.intercept_targets.is_empty() {
            cfg.intercept_targets.iter().any(|t| text.contains(t))
        } else {
            fallback_text.contains("defender")
                || fallback_text.contains("security")
                || fallback_text.contains("antivirus")
        };
        if !hit_intercept {
            continue;
        }
        sec_names.push(name.to_string());
        let hit_off = if !cfg.defender_off_targets.is_empty() {
            cfg.defender_off_targets.iter().any(|t| text.contains(t))
        } else {
            fallback_text.contains("defender")
        };
        if hit_off {
            if turn_on {
                def_off = true;
            } else {
                def_restore = true;
            }
        }
    }
    if sec_names.is_empty() {
        return None;
    }
    let raw_avs = query_third_party_av_raw(cfg);
    let (present, rt_on, tamper_on) = match query_defender_status_ps(cfg) {
        Some((av, rtp, Some(tamper))) => (av, rtp, tamper),
        _ => {
            // Match DefenderGuard.cs:165-169 conservative fallback when status unavailable
            let def_in_sc2 = raw_avs
                .iter()
                .any(|n| n.eq_ignore_ascii_case("Windows Defender"));
            (def_in_sc2, def_in_sc2, def_in_sc2)
        }
    };
    let third_party: Vec<String> = raw_avs
        .into_iter()
        .filter(|name| {
            !cfg.av_product_ignore_names
                .iter()
                .any(|ig| ig.eq_ignore_ascii_case(name))
        })
        .collect();
    let report = json!({
        "securityItemNames": sec_names,
        "defenderPresent": present,
        "initialRealTimeProtectionOn": rt_on,
        "tamperProtectionOn": tamper_on,
        "thirdPartyAvNames": third_party,
        "defenderOffTweakInBatch": def_off,
        "defenderRestoreTweakInBatch": def_restore,
        "exclusionPaths": defender_candidate_paths()
    });
    if let Ok(mut guard) = last_preflight_slot().lock() {
        *guard = Some(report.clone());
    }
    Some(report)
}

pub fn defender_add_session_exclusions() -> Result<(), String> {
    let cfg = defender_config();
    if cfg.add_exclusion_cmd.is_empty() {
        return Err("缺少 Defender 排除项命令。".to_string());
    }
    let mut journal = load_defender_journal_strict()?.unwrap_or_default();
    if journal.report.is_none() {
        if let Ok(guard) = last_preflight_slot().lock() {
            journal.report = guard.clone();
        }
    }
    let existing = query_defender_exclusions(cfg)?;
    if journal.report.is_some() && !has_defender_pending_session() {
        save_defender_journal(&journal)?;
    }
    for path in defender_candidate_paths() {
        if existing.iter().any(|e| e.eq_ignore_ascii_case(&path)) {
            continue;
        }
        if !journal.paths.iter().any(|p| p.eq_ignore_ascii_case(&path)) {
            journal.paths.push(path.clone());
        }
        save_defender_journal(&journal)?;
        let ps = cfg
            .add_exclusion_cmd
            .replace("{0}", &path.replace('\'', "''"));
        let (code, _, err) = run_ps_timeout(&ps, 90)?;
        if code != 0 {
            return Err(format!(
                "Defender 排除项添加失败（退出码 {code}）：{}",
                bound_output(&err, 240)
            ));
        }
        let after = query_defender_exclusions(cfg)?;
        if !after.iter().any(|e| e.eq_ignore_ascii_case(&path)) {
            return Err("Defender 排除项添加未通过复核，已保留恢复记录。".to_string());
        }
    }
    Ok(())
}

/// P0-20: Runs RT protection restore/reminder whenever a preflight report exists (in journal OR in memory),
/// refuses corrupt/symlinked journals, never falls back to registry to falsely assume RT is on,
/// and only deletes journal when cleanup & verification actually succeed!
pub fn defender_post_apply(batch_not_started: bool) -> Value {
    let cfg = defender_config();
    let mut journal = match load_defender_journal_strict() {
        Ok(Some(j)) => j,
        Ok(None) => DefenderSessionJournal::default(),
        Err(e) => {
            return json!({
                "cleanupSucceeded": false,
                "message": e,
                "remind": true,
                "defenderLeftOff": false,
                "requiresReboot": false
            });
        }
    };

    let in_mem_report = last_preflight_slot().lock().ok().and_then(|g| g.clone());
    let mut report = journal.report.clone().or(in_mem_report);

    if !has_defender_pending_session() && report.is_none() {
        return json!({
            "cleanupSucceeded": true,
            "message": "没有待收尾的 Defender 临时会话记录。",
            "remind": false,
            "defenderLeftOff": false,
            "requiresReboot": false
        });
    }

    if batch_not_started {
        if let Some(ref mut rep) = report {
            rep["defenderOffTweakInBatch"] = json!(false);
            rep["defenderRestoreTweakInBatch"] = json!(false);
            journal.report = Some(rep.clone());
            if let Err(e) = save_defender_journal(&journal) {
                return json!({
                    "cleanupSucceeded": false,
                    "message": format!("保存 Defender 会话记录失败：{e}"),
                    "remind": true,
                    "defenderLeftOff": false,
                    "requiresReboot": false
                });
            }
        }
    } else if report.is_some() && !has_defender_pending_session() {
        journal.report = report.clone();
        if let Err(e) = save_defender_journal(&journal) {
            return json!({
                "cleanupSucceeded": false,
                "message": format!("持久化 Defender 会话记录失败：{e}"),
                "remind": true,
                "defenderLeftOff": false,
                "requiresReboot": false
            });
        }
    }

    // Remove tracked exclusions & independently verify each removal
    if !journal.paths.is_empty() {
        match query_defender_exclusions(cfg) {
            Ok(existing) => {
                let mut remaining = Vec::new();
                for path in &journal.paths {
                    if existing.iter().any(|e| e.eq_ignore_ascii_case(path)) {
                        if cfg.remove_exclusion_cmd.is_empty() {
                            remaining.push(path.clone());
                            continue;
                        }
                        let ps = cfg
                            .remove_exclusion_cmd
                            .replace("{0}", &path.replace('\'', "''"));
                        let _ = run_ps_timeout(&ps, 90);
                        let still_there = query_defender_exclusions(cfg)
                            .map(|list| list.iter().any(|e| e.eq_ignore_ascii_case(path)))
                            .unwrap_or(true);
                        if still_there {
                            remaining.push(path.clone());
                        }
                    }
                }
                journal.paths = remaining;
                let _ = save_defender_journal(&journal);
                if !journal.paths.is_empty() {
                    return json!({
                        "cleanupSucceeded": false,
                        "message": "Defender 临时排除项移除未确认，恢复记录保留。",
                        "remind": true,
                        "defenderLeftOff": false,
                        "requiresReboot": false
                    });
                }
            }
            Err(e) => {
                return json!({
                    "cleanupSucceeded": false,
                    "message": e,
                    "remind": true,
                    "defenderLeftOff": false,
                    "requiresReboot": false
                });
            }
        }
    }

    let mut remind = false;
    let mut defender_left_off = false;
    let mut requires_reboot = false;
    let mut message = "Defender 会话收尾已完成。".to_string();

    if let Some(ref rep) = report {
        let present = rep
            .get("defenderPresent")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let init_rt = rep
            .get("initialRealTimeProtectionOn")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let off_in_batch = rep
            .get("defenderOffTweakInBatch")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let restore_in_batch = rep
            .get("defenderRestoreTweakInBatch")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let third_party = rep
            .get("thirdPartyAvNames")
            .and_then(Value::as_array)
            .is_some_and(|a| !a.is_empty());

        if present && init_rt {
            if off_in_batch && !restore_in_batch {
                let svc = query_service("WinDefend");
                let configured_disabled = svc.exists && svc.start_type == 4;
                if configured_disabled && !svc.running {
                    defender_left_off = true;
                    remind = true;
                    message = "Defender 核心服务已按本批意图禁用并确认停止；临时排除项已复核清理，可单独恢复 Defender 条目。".to_string();
                } else if configured_disabled {
                    requires_reboot = true;
                    remind = true;
                    message = "Defender 已回读到本次选择的启动配置，运行状态仍待重启后核对。临时排除项已复核清理。".to_string();
                } else {
                    // Disable didn't actually take effect; check RT status below
                    let status = query_defender_status_ps(cfg);
                    match status {
                        Some((_, true, Some(true))) => {
                            remind = third_party;
                        }
                        Some((_, true, _)) => {
                            remind = true;
                            message = "实时保护已确认开启。请在 Windows 安全中心核对篡改防护。".to_string();
                        }
                        _ => {
                            return json!({
                                "cleanupSucceeded": false,
                                "message": "临时排除项已核对。Defender 防护状态仍无法复核，会话记录保留。",
                                "remind": true,
                                "defenderLeftOff": false,
                                "requiresReboot": false
                            });
                        }
                    }
                }
            } else if restore_in_batch && !off_in_batch {
                let svc = query_service("WinDefend");
                if svc.exists && svc.start_type != 4 {
                    requires_reboot = true;
                    remind = true;
                    message = "Defender 核心服务当前未配置禁用；实际防护仍须手动重启后核对。临时排除项已复核清理。".to_string();
                } else {
                    return json!({
                        "cleanupSucceeded": false,
                        "message": "临时排除项已核对。Defender 服务仍未确认恢复，会话记录保留。",
                        "remind": true,
                        "defenderLeftOff": false,
                        "requiresReboot": false
                    });
                }
            } else {
                let mut status = query_defender_status_ps(cfg);
                if status.map(|(_, rtp, _)| rtp) != Some(true) {
                    let svc = query_service("WinDefend");
                    if svc.exists
                        && svc.start_type != 4
                        && !svc.running
                        && !cfg.start_protection_service_cmd.is_empty()
                    {
                        let _ = run_ps_timeout(&cfg.start_protection_service_cmd, 90);
                        status = query_defender_status_ps(cfg);
                    }
                }
                if status.is_none() {
                    let svc = query_service("WinDefend");
                    if !(svc.exists && svc.start_type != 4 && svc.running) {
                        return json!({
                            "cleanupSucceeded": false,
                            "message": "临时排除项已核对。Defender 防护状态仍无法复核，会话记录保留。请在 Windows 安全中心查看防护状态后再核对。",
                            "remind": true,
                            "defenderLeftOff": false,
                            "requiresReboot": false
                        });
                    }
                }
                if let Some((_, true, Some(true))) = status {
                    remind = third_party;
                } else {
                    if status.map(|(_, rtp, _)| rtp) != Some(true) {
                        if cfg.enable_realtime_cmd.is_empty() {
                            return json!({
                                "cleanupSucceeded": false,
                                "message": "缺少 Defender 实时保护恢复命令，会话记录保留。",
                                "remind": true,
                                "defenderLeftOff": false,
                                "requiresReboot": false
                            });
                        }
                        let (code, _, _) = run_ps_timeout(&cfg.enable_realtime_cmd, 90)
                            .unwrap_or((-1, String::new(), String::new()));
                        status = query_defender_status_ps(cfg);
                        if status.map(|(_, rtp, _)| rtp) != Some(true) {
                            return json!({
                                "cleanupSucceeded": false,
                                "message": format!("Defender 实时保护恢复未通过复核（PowerShell 退出码 {code}），会话记录保留。"),
                                "remind": true,
                                "defenderLeftOff": false,
                                "requiresReboot": false
                            });
                        }
                        message = "临时排除项已清理，实时保护已恢复。".to_string();
                    } else if matches!(status, Some((_, true, None))) {
                        message = "实时保护已确认开启。请在 Windows 安全中心核对篡改防护。".to_string();
                    }
                    remind = true;
                }
            }
        }
    }

    remove_defender_journal_files();
    if let Ok(mut guard) = last_preflight_slot().lock() {
        *guard = None;
    }
    json!({
        "cleanupSucceeded": true,
        "message": message,
        "remind": remind,
        "defenderLeftOff": defender_left_off,
        "requiresReboot": requires_reboot
    })
}

#[cfg(test)]
mod bx_jsonc_tests {
    use super::*;

    #[test]
    fn parses_all_nine_tweakdb_jsonc_sections_and_special_json() {
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .ancestors()
            .nth(3)
            .expect("src root")
            .join("DeltaNFD")
            .join("Assets")
            .join("TweakDb");
        let specials = load_special_ops(&root);
        assert!(
            specials.contains_key("defendername") && specials.contains_key("setsupdate"),
            "special.json must load DefenderName and setsupdate"
        );
        let mut hags_found = false;
        let mut ctx_delay_found = false;
        for &(sec_id, stem) in BX_SECTIONS {
            let p = root.join(format!("{stem}.json"));
            let raw = std::fs::read_to_string(&p)
                .unwrap_or_else(|e| panic!("failed reading {}: {e}", p.display()));
            let clean = strip_jsonc(&raw);
            let items: Vec<BxItem> = serde_json::from_str(&clean)
                .unwrap_or_else(|e| panic!("failed parsing {sec_id} ({stem}.json): {e}"));
            let compat = select_compatible_bx_items(items, 22631);
            assert!(!compat.is_empty(), "section {sec_id} should not be empty");
            if sec_id == "basic" {
                if let Some(hags) = compat.iter().find(|i| i.name.eq_ignore_ascii_case("HAGS")) {
                    hags_found = true;
                    let tw = hags.tweaks.first().expect("HAGS tweak");
                    assert!(
                        pick_applied_entry(tw).is_some(),
                        "HAGS must resolve applied entry"
                    );
                    assert!(
                        pick_default_entry(tw).is_some(),
                        "HAGS must resolve default entry"
                    );
                }
            }
            if sec_id == "custom" {
                if compat
                    .iter()
                    .any(|i| i.name.eq_ignore_ascii_case("ContextMenuDelay"))
                {
                    ctx_delay_found = true;
                }
            }
        }
        assert!(hags_found, "HAGS must exist in basic section");
        assert!(
            ctx_delay_found,
            "ContextMenuDelay must exist in custom section"
        );
    }

    #[test]
    fn parses_hex_and_negative_dwords() {
        assert_eq!(parse_bx_dword("80000001", Some("HEX")), Some(0x8000_0001));
        assert_eq!(parse_bx_dword("-1", None), Some(u32::MAX));
        assert_eq!(parse_bx_dword("0x1A", Some("HEX")), Some(0x1A));
    }

    #[test]
    fn honors_no_support_and_resolves_csharp_subkey_backup_hives() {
        let raw = r#"[
            { "Name": "DupItem", "NoSupport": ["W11"], "Tweaks": [{ "Type": "REG", "Path": "HKCU\\A", "Key": "K", "Value": "1", "DefaultValue": "0" }] },
            { "Name": "DupItem", "NoSupport": ["W10"], "Tweaks": [{ "Type": "REG", "Path": "HKCU\\B", "Key": "K", "Value": "2", "DefaultValue": "0" }] }
        ]"#;
        let items: Vec<BxItem> = serde_json::from_str(raw).unwrap();
        let w11 = select_compatible_bx_items(items.clone(), 22631);
        assert_eq!(w11.len(), 1);
        assert_eq!(w11[0].tweaks[0].path, "HKCU\\B");
        let w10 = select_compatible_bx_items(items, 19045);
        assert_eq!(w10.len(), 1);
        assert_eq!(w10[0].tweaks[0].path, "HKCU\\A");

        let (h1, s1) = resolve_bx_backup_hive_and_subkey(
            r"REG|HKCU|Software\Test|Val",
            r"Software\Test",
        );
        assert_eq!(h1, HKEY_CURRENT_USER);
        assert_eq!(s1, r"Software\Test");

        let (h2, s2) = resolve_bx_backup_hive_and_subkey(
            r"HKCU\Software\Test\Val",
            r"Software\Test",
        );
        assert_eq!(h2, HKEY_CURRENT_USER);
        assert_eq!(s2, r"Software\Test");

        let (h3, s3) = resolve_bx_backup_hive_and_subkey(
            r"REG|HKLM|SYSTEM\Test|Val",
            r"SYSTEM\Test",
        );
        assert_eq!(h3, HKEY_LOCAL_MACHINE);
        assert_eq!(s3, r"SYSTEM\Test");
    }

    #[test]
    fn bx_backup_and_defender_journal_strip_utf8_bom() {
        let bx_bom = "\u{FEFF}{\"Entries\":[{\"Kind\":\"Reg\",\"Id\":\"Reg|HKLM|Test|V\",\"KeyPath\":\"Test\",\"ValueName\":\"V\",\"ValueKind\":4,\"Data\":\"1\"}]}";
        let entries = parse_bx_backups_str(bx_bom).expect("BOM optimize_backup.json should parse");
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].id, "Reg|HKLM|Test|V");

        let dj_bom = "\u{FEFF}{\"Paths\":[],\"Report\":{\"defenderPresent\":true}}";
        let journal = parse_defender_journal_str(dj_bom).expect("BOM defender-session.json should parse");
        assert!(journal.paths.is_empty());
        assert_eq!(journal.report.unwrap()["defenderPresent"], json!(true));
    }
}
