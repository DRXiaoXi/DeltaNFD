use crate::win_util::{
    atomic_write, is_elevated, query_service, reg_delete_value, reg_enum_string_values,
    reg_enum_subkeys, reg_read_dword, reg_read_string, reg_write_dword, reg_write_string, run_cmd,
    set_service_start_and_state, sha256_upper, to_wide, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use windows_sys::Win32::System::Registry::{
    HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, KEY_WOW64_64KEY,
};

#[link(name = "cfgmgr32")]
extern "system" {
    fn CM_Locate_DevNodeW(devinst: *mut u32, device_id: *const u16, flags: u32) -> u32;
    fn CM_Get_DevNode_Status(
        status: *mut u32,
        problem: *mut u32,
        devinst: u32,
        flags: u32,
    ) -> u32;
    fn CM_Disable_DevNode(devinst: u32, flags: u32) -> u32;
    fn CM_Enable_DevNode(devinst: u32, flags: u32) -> u32;
}

const RUN_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
const KERNEL_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
const DISPLAY_CLASS_GUID: &str = "{4d36e968-e325-11ce-bfc1-08002be10318}";

// ---------------- Clock Environment v4 (HPET Device-Only + BCD Source) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HpetDeviceState {
    pub instance_id: String,
    pub identity: String,
    pub name: String,
    pub status: u32,
    pub problem: u32,
}

fn find_hpet_devices() -> Vec<HpetDeviceState> {
    let mut out = Vec::new();
    let base = r"SYSTEM\CurrentControlSet\Enum\ACPI\PNP0103";
    for sub in reg_enum_subkeys(HKEY_LOCAL_MACHINE, base) {
        let inst_id = format!(r"ACPI\PNP0103\{sub}");
        let full_key = format!(r"{base}\{sub}");
        let name = reg_read_string(HKEY_LOCAL_MACHINE, &full_key, "FriendlyName")
            .or_else(|| reg_read_string(HKEY_LOCAL_MACHINE, &full_key, "DeviceDesc"))
            .unwrap_or_else(|| "High precision event timer".to_string());
        let w = to_wide(&inst_id);
        let mut devinst = 0u32;
        if unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 1 /* CM_LOCATE_DEVNODE_PHANTOM */) }
            == 0
        {
            let mut status = 0u32;
            let mut problem = 0u32;
            if unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, devinst, 0) } == 0 {
                out.push(HpetDeviceState {
                    identity: sha256_upper(inst_id.to_ascii_uppercase().as_bytes()),
                    instance_id: inst_id,
                    name,
                    status,
                    problem,
                });
            }
        }
    }
    out
}

fn read_bcd_clock_values() -> Option<(String, String, String)> {
    let Ok((0, out, _)) = run_cmd("bcdedit.exe", &["/enum", "{current}"]) else {
        return None;
    };
    let mut clock = String::new();
    let mut tick = String::new();
    let mut dyn_tick = String::new();
    for line in out.lines() {
        let trimmed = line.trim();
        let parts: Vec<&str> = trimmed.split_whitespace().collect();
        if parts.len() >= 2 {
            let k = parts[0].to_ascii_lowercase();
            let v = parts[1].to_ascii_lowercase();
            match k.as_str() {
                "useplatformclock" => clock = v,
                "useplatformtick" => tick = v,
                "disabledynamictick" => dyn_tick = v,
                _ => {}
            }
        }
    }
    Some((clock, tick, dyn_tick))
}

fn hpet_backup_path() -> PathBuf {
    app_data_root().join("clock-environment-hpet-v4.json")
}

fn source_backup_path() -> PathBuf {
    app_data_root().join("clock-environment-source.json")
}

pub fn read_clock_environment() -> Value {
    let devices = find_hpet_devices();
    let bcd_raw = read_bcd_clock_values();
    let bcd = bcd_raw.as_ref().map(|(c, t, _)| {
        json!({
            "entryId": "{current}",
            "clock": c,
            "tick": t,
            "inheritance": "",
            "inheritedOverride": false
        })
    });
    let hpet_bak = hpet_backup_path().exists();
    let src_bak = source_backup_path().exists();
    let can_disable = devices.iter().any(|d| d.problem == 0 && (d.status & 0x2000) != 0);
    let can_default_src = bcd_raw
        .as_ref()
        .map(|(c, t, _)| !c.is_empty() || !t.is_empty())
        .unwrap_or(false);
    let vendor = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        "VendorIdentifier",
    )
    .unwrap_or_default();
    let machine = std::env::var("COMPUTERNAME").unwrap_or_default();
    let system_obj = json!({
        "machine": machine,
        "cpuVendor": vendor,
        "bootId": "live",
        "bcd": bcd,
        "devices": devices,
        "devicesReadable": true,
        "error": ""
    });
    let fp = sha256_upper(system_obj.to_string().as_bytes());
    let msg = if devices.is_empty() {
        "未发现 ACPI HPET 设备。".to_string()
    } else if devices.iter().all(|d| d.problem == 22) {
        "HPET 设备已全部禁用（仅设备禁用方案，不写 BCD）。".to_string()
    } else {
        format!("检测到 {} 个 HPET 设备。", devices.len())
    };
    json!({
        "system": system_obj,
        "recordsReadable": true,
        "canDefaultSource": can_default_src,
        "canDisableHpet": can_disable,
        "canRestoreSource": src_bak,
        "canRestoreHpet": hpet_bak,
        "sourceBackup": src_bak,
        "hpetBackup": hpet_bak,
        "pendingRestart": false,
        "incomplete": false,
        "revision": fp.get(..16).unwrap_or(&fp).to_string(),
        "fingerprint": fp,
        "message": msg
    })
}

pub fn change_clock_environment(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let confirmed = args.get("confirmed").and_then(Value::as_bool).unwrap_or(false);
    if !confirmed {
        return OperationResult::fail("操作未确认，未修改计时器或 HPET 设备。");
    }
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "restoredefaultsource" | "0" => 0,
            "disablehpet" | "1" => 1,
            "restoresource" | "2" => 2,
            "restorehpet" | "3" => 3,
            _ => -1,
        },
        _ => -1,
    };
    match action {
        0 => {
            if let Some((c, t, _)) = read_bcd_clock_values() {
                if !source_backup_path().exists() {
                    let _ = atomic_write(
                        &source_backup_path(),
                        &json!({ "clock": c, "tick": t }).to_string(),
                    );
                }
            }
            let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "useplatformclock"]);
            let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "useplatformtick"]);
            OperationResult::ok_reboot("已清除 BCD 平台计时源覆盖（动态节拍保持不变），重启后生效。")
        }
        1 => {
            let devices = find_hpet_devices();
            if devices.is_empty() {
                return OperationResult::fail("未找到可禁用的 ACPI HPET 设备。");
            }
            if !hpet_backup_path().exists() {
                let bak = json!({
                    "schema": 4,
                    "devices": devices.iter().map(|d| json!({
                        "instanceId": d.instance_id,
                        "wasDisabled": d.problem == 22
                    })).collect::<Vec<_>>()
                });
                let _ = atomic_write(&hpet_backup_path(), &bak.to_string());
            }
            for d in &devices {
                if d.problem == 22 {
                    continue;
                }
                let w = to_wide(&d.instance_id);
                let mut devinst = 0u32;
                if unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 0) } == 0 {
                    let st = unsafe { CM_Disable_DevNode(devinst, 0) };
                    if st != 0 {
                        return OperationResult::fail(format!(
                            "禁用 HPET 设备 {} 失败（CR=0x{:X}）。",
                            d.instance_id, st
                        ));
                    }
                }
            }
            OperationResult::ok("已按仅设备禁用方案禁用 HPET 设备，未修改 BCD。")
        }
        2 => restore_clock_source(),
        3 => restore_hpet_devices(),
        _ => OperationResult::fail("未知的计时环境操作。"),
    }
}

pub fn restore_clock_source() -> OperationResult {
    let bak = source_backup_path();
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::ok("无待恢复的平台计时源备份。");
    };
    let Ok(v) = serde_json::from_str::<Value>(&raw) else {
        return OperationResult::fail("平台计时源备份损坏。");
    };
    let c = v.get("clock").and_then(Value::as_str).unwrap_or("");
    let t = v.get("tick").and_then(Value::as_str).unwrap_or("");
    if c.is_empty() {
        let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "useplatformclock"]);
    } else {
        let _ = run_cmd("bcdedit.exe", &["/set", "{current}", "useplatformclock", c]);
    }
    if t.is_empty() {
        let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "useplatformtick"]);
    } else {
        let _ = run_cmd("bcdedit.exe", &["/set", "{current}", "useplatformtick", t]);
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok_reboot("已按原始备份恢复平台计时源设置。")
}

pub fn restore_hpet_devices() -> OperationResult {
    let bak = hpet_backup_path();
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::ok("无待恢复的 HPET 设备备份。");
    };
    let Ok(v) = serde_json::from_str::<Value>(&raw) else {
        return OperationResult::fail("HPET 设备备份损坏。");
    };
    if let Some(arr) = v.get("devices").and_then(Value::as_array) {
        for item in arr {
            if item.get("wasDisabled").and_then(Value::as_bool).unwrap_or(false) {
                continue;
            }
            if let Some(id) = item.get("instanceId").and_then(Value::as_str) {
                let w = to_wide(id);
                let mut devinst = 0u32;
                if unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 1) } == 0 {
                    let _ = unsafe { CM_Enable_DevNode(devinst, 0) };
                }
            }
        }
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok("已按原始备份恢复 HPET 设备状态。")
}

pub fn restore_clock_environment_all() -> OperationResult {
    let a = restore_hpet_devices();
    let b = restore_clock_source();
    if a.success && b.success {
        OperationResult::ok("已按原始备份恢复平台计时源与 HPET 设备。")
    } else {
        OperationResult::fail(format!("{}；{}", a.message, b.message))
    }
}

pub fn configure_pendulum_global(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let enabled = args.get("enabled").and_then(Value::as_bool).unwrap_or(false);
    let val = if enabled { 1u32 } else { 0u32 };
    match reg_write_dword(HKEY_LOCAL_MACHINE, KERNEL_KEY, "GlobalTimerResolutionRequests", val) {
        Ok(()) => OperationResult::ok_reboot(if enabled {
            "已启用全局计时器分辨率请求（GlobalTimerResolutionRequests=1），重启电脑后生效。"
        } else {
            "已恢复默认计时器作用域（GlobalTimerResolutionRequests=0），重启电脑后生效。"
        }),
        Err(e) => OperationResult::fail(e),
    }
}

pub fn run_timer_recovery(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let restore_dev = args
        .get("restoreDisabledDevices")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "disabledynamictick"]);
    let _ = run_cmd("bcdedit.exe", &["/deletevalue", "{current}", "useplatformtick"]);
    if restore_dev {
        for d in find_hpet_devices() {
            if d.problem == 22 {
                let w = to_wide(&d.instance_id);
                let mut devinst = 0u32;
                if unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 1) } == 0 {
                    let _ = unsafe { CM_Enable_DevNode(devinst, 0) };
                }
            }
        }
    }
    OperationResult::ok_reboot("计时器启动覆盖已清除，重启电脑后生效。")
}

// ---------------- Display Interrupt Priority ----------------

fn display_interrupt_backup_path() -> PathBuf {
    app_data_root().join("display-interrupt-backups.json")
}

fn read_display_interrupt_backups() -> serde_json::Map<String, Value> {
    std::fs::read_to_string(display_interrupt_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(&s).ok())
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

pub fn list_display_interrupts() -> Value {
    let backups = read_display_interrupt_backups();
    let mut items = Vec::new();
    let pci_root = r"SYSTEM\CurrentControlSet\Enum\PCI";
    for dev in reg_enum_subkeys(HKEY_LOCAL_MACHINE, pci_root) {
        let dev_path = format!(r"{pci_root}\{dev}");
        for inst in reg_enum_subkeys(HKEY_LOCAL_MACHINE, &dev_path) {
            let full = format!(r"{dev_path}\{inst}");
            let class_guid = reg_read_string(HKEY_LOCAL_MACHINE, &full, "ClassGUID")
                .unwrap_or_default();
            if !class_guid.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
                continue;
            }
            let instance_id = format!(r"PCI\{dev}\{inst}");
            let name = reg_read_string(HKEY_LOCAL_MACHINE, &full, "FriendlyName")
                .or_else(|| reg_read_string(HKEY_LOCAL_MACHINE, &full, "DeviceDesc"))
                .unwrap_or_else(|| instance_id.clone());
            let driver_key = reg_read_string(HKEY_LOCAL_MACHINE, &full, "Driver").unwrap_or_default();
            let aff_key = format!(r"{full}\Device Parameters\Interrupt Management\Affinity Policy");
            let prio = reg_read_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority");
            let has_bak = backups.contains_key(&instance_id.to_ascii_uppercase());
            let identity = sha256_upper(instance_id.to_ascii_uppercase().as_bytes());
            let adapter = json!({
                "instanceId": instance_id,
                "name": name,
                "driverVersion": "",
                "driverKey": driver_key,
                "identity": identity,
                "started": true,
                "readable": true,
                "priority": prio,
                "detail": ""
            });
            let fp = sha256_upper(format!("{instance_id}|{prio:?}|{has_bak}").as_bytes());
            items.push(json!({
                "adapter": adapter,
                "fingerprint": fp,
                "hasBackup": has_bak,
                "canApply": prio != Some(3),
                "canRestore": has_bak,
                "detail": match prio {
                    Some(3) => "已设为高优先级 (High / 3)",
                    Some(v) => if v == 2 { "当前为正常 (Normal / 2)" } else { "已自定义中断优先级" },
                    None => "默认（未显式设置 DevicePriority）"
                }
            }));
        }
    }
    json!({
        "items": items,
        "complete": true,
        "backupCount": backups.len(),
        "message": format!("检测到 {} 个 PCI 显示适配器。", items.len())
    })
}

pub fn change_display_interrupt(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let inst_id = args.get("instanceId").and_then(Value::as_str).unwrap_or("").trim();
    let restore = args.get("restore").and_then(Value::as_bool).unwrap_or(false);
    let confirmed = args.get("confirmed").and_then(Value::as_bool).unwrap_or(false);
    if !confirmed || !inst_id.to_ascii_uppercase().starts_with("PCI\\VEN_") {
        return OperationResult::fail("无效的显示适配器实例 ID 或未确认。");
    }
    let aff_key = format!(
        r"SYSTEM\CurrentControlSet\Enum\{inst_id}\Device Parameters\Interrupt Management\Affinity Policy"
    );
    let mut backups = read_display_interrupt_backups();
    let key_upper = inst_id.to_ascii_uppercase();
    if restore {
        let Some(orig) = backups.remove(&key_upper) else {
            return OperationResult::fail("没有找到该显示适配器的中断优先级备份。");
        };
        if let Some(v) = orig.as_u64() {
            if let Err(e) = reg_write_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority", v as u32) {
                return OperationResult::fail(e);
            }
        } else {
            let _ = reg_delete_value(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority");
        }
        let _ = atomic_write(
            &display_interrupt_backup_path(),
            &Value::Object(backups).to_string(),
        );
        OperationResult::ok_reboot("已按原始备份恢复显示适配器中断优先级，重启后生效。")
    } else {
        if !backups.contains_key(&key_upper) {
            let cur = reg_read_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority");
            backups.insert(
                key_upper,
                cur.map(|v| json!(v)).unwrap_or(Value::Null),
            );
            let _ = atomic_write(
                &display_interrupt_backup_path(),
                &Value::Object(backups).to_string(),
            );
        }
        match reg_write_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority", 3) {
            Ok(()) => OperationResult::ok_reboot("已将显示适配器中断优先级设为高（3），重启或重载显卡后生效。"),
            Err(e) => OperationResult::fail(e),
        }
    }
}

pub fn restore_all_display_interrupts() -> OperationResult {
    let backups = read_display_interrupt_backups();
    if backups.is_empty() {
        return OperationResult::ok("没有待恢复的显示适配器中断优先级备份。");
    }
    for (inst, _) in backups {
        let _ = change_display_interrupt(&json!({
            "instanceId": inst,
            "fingerprint": "",
            "restore": true,
            "confirmed": true
        }));
    }
    OperationResult::ok_reboot("已还原全部显示适配器中断优先级备份。")
}

// ---------------- Startup Items ----------------

fn startup_backup_path() -> PathBuf {
    app_data_root().join("startup-item-backups.json")
}

fn read_startup_backups() -> serde_json::Map<String, Value> {
    std::fs::read_to_string(startup_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(&s).ok())
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

pub fn list_startup_items() -> Value {
    let backups = read_startup_backups();
    let mut items = Vec::new();
    let scopes: &[(&str, windows_sys::Win32::System::Registry::HKEY, u32, &str)] = &[
        ("UserRun", HKEY_CURRENT_USER, KEY_WOW64_64KEY, "当前用户注册表 Run"),
        ("MachineRun", HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY, "本机注册表 Run (64位)"),
        ("MachineRun32", HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, "本机注册表 Run (32位)"),
    ];
    for &(scope_id, hive, flag, label) in scopes {
        for (name, cmd) in reg_enum_string_values(hive, RUN_KEY, flag) {
            let id = format!("{scope_id}:{name}");
            let has_bak = backups.contains_key(&id);
            let fp = sha256_upper(format!("{id}|{cmd}|{has_bak}").as_bytes());
            items.push(json!({
                "id": id,
                "name": name,
                "source": label,
                "command": cmd,
                "state": "已启用",
                "detail": "",
                "fingerprint": fp,
                "hasBackup": has_bak,
                "canDisable": true,
                "canRestore": has_bak,
                "canKeepCurrent": false
            }));
        }
    }
    for (id, entry) in &backups {
        if !items.iter().any(|i| i.get("id").and_then(Value::as_str) == Some(id.as_str())) {
            let name = entry.get("name").and_then(Value::as_str).unwrap_or(id);
            let source = entry.get("source").and_then(Value::as_str).unwrap_or("");
            let cmd = entry.get("command").and_then(Value::as_str).unwrap_or("");
            let fp = sha256_upper(format!("{id}|disabled|{cmd}").as_bytes());
            items.push(json!({
                "id": id,
                "name": name,
                "source": source,
                "command": cmd,
                "state": "已停用（有备份）",
                "detail": "本工具已停用并保留原始备份。",
                "fingerprint": fp,
                "hasBackup": true,
                "canDisable": false,
                "canRestore": true,
                "canKeepCurrent": true
            }));
        }
    }
    json!({
        "items": items,
        "errors": []
    })
}

pub fn change_startup_item(args: &Value) -> OperationResult {
    let id = args.get("id").and_then(Value::as_str).unwrap_or("");
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "disable" | "0" => 0,
            "restore" | "1" => 1,
            "keepcurrent" | "2" => 2,
            _ => -1,
        },
        _ => -1,
    };
    let Some((scope, name)) = id.split_once(':') else {
        return OperationResult::fail("无效的自启动项标识。");
    };
    let hive = match scope {
        "UserRun" => HKEY_CURRENT_USER,
        "MachineRun" | "MachineRun32" => HKEY_LOCAL_MACHINE,
        _ => return OperationResult::fail("不支持的自启动项作用域。"),
    };
    if hive == HKEY_LOCAL_MACHINE && !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut backups = read_startup_backups();
    match action {
        0 => {
            let Some(cmd) = reg_read_string(hive, RUN_KEY, name) else {
                return OperationResult::fail("该自启动项已不存在。");
            };
            backups.insert(
                id.to_string(),
                json!({ "scope": scope, "name": name, "source": scope, "command": cmd }),
            );
            if let Err(e) = atomic_write(&startup_backup_path(), &Value::Object(backups).to_string()) {
                return OperationResult::fail(format!("备份自启动项失败：{e}"));
            }
            let _ = reg_delete_value(hive, RUN_KEY, name);
            OperationResult::ok(format!("已停用自启动项「{name}」并保留原始备份。"))
        }
        1 => {
            let Some(entry) = backups.remove(id) else {
                return OperationResult::fail("没有找到该自启动项的原始备份。");
            };
            let cmd = entry.get("command").and_then(Value::as_str).unwrap_or("");
            if let Err(e) = reg_write_string(hive, RUN_KEY, name, cmd, false) {
                return OperationResult::fail(e);
            }
            let _ = atomic_write(&startup_backup_path(), &Value::Object(backups).to_string());
            OperationResult::ok(format!("已恢复自启动项「{name}」。"))
        }
        2 => {
            backups.remove(id);
            let _ = atomic_write(&startup_backup_path(), &Value::Object(backups).to_string());
            OperationResult::ok("已保留当前状态并移除备份记录。")
        }
        _ => OperationResult::fail("未知的自启动项操作。"),
    }
}

pub fn restore_all_startup_items() -> OperationResult {
    let backups = read_startup_backups();
    if backups.is_empty() {
        return OperationResult::ok("没有需要恢复的自启动项备份。");
    }
    let mut restored = 0usize;
    for (id, _) in backups {
        if change_startup_item(&json!({ "id": id, "fingerprint": "", "action": "Restore" })).success {
            restored += 1;
        }
    }
    OperationResult::ok(format!("已按原始备份恢复 {restored} 个自启动项。"))
}

// ---------------- NVIDIA 3 Containers (Display / Telemetry / LocalSystem) ----------------

fn nv_container_backup_path(svc_name: &str) -> PathBuf {
    app_data_root().join(format!("nv-container-{}.json", svc_name.to_ascii_lowercase()))
}

pub fn nv_container_status(svc_name: &str, label: &str) -> Value {
    let svc = query_service(svc_name);
    let has_bak = nv_container_backup_path(svc_name).exists();
    let fp = sha256_upper(
        format!("{svc_name}|{}|{}|{}|{has_bak}", svc.exists, svc.start_type, svc.running).as_bytes(),
    );
    let detail = if !svc.exists {
        format!("本机未检测到 {label}（{svc_name}）。")
    } else {
        let start_str = match svc.start_type {
            2 => "自动",
            3 => "手动",
            4 => "已禁用",
            _ => "其他",
        };
        let run_str = if svc.running { "运行中" } else { "已停止" };
        format!("{label}（{svc_name}）：启动类型={start_str}，状态={run_str}。")
    };
    json!({
        "detail": detail,
        "fingerprint": if svc.exists { Value::String(fp) } else { Value::Null },
        "restore": has_bak
    })
}

pub fn nv_container_change(svc_name: &str, label: &str, args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let restore = args.get("restore").and_then(Value::as_bool).unwrap_or(false);
    let fp = args.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fp.len() != 64 || !fp.chars().all(|c| c.is_ascii_hexdigit()) {
        return OperationResult::fail("确认指纹无效，未修改 NVIDIA 服务。");
    }
    let cur_status = nv_container_status(svc_name, label);
    let cur_fp = cur_status.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if !fp.eq_ignore_ascii_case(cur_fp) {
        return OperationResult::fail("NVIDIA 服务状态已变化，请刷新后再操作。");
    }
    let bak_path = nv_container_backup_path(svc_name);
    if restore {
        let orig_start = std::fs::read_to_string(&bak_path)
            .ok()
            .and_then(|s| serde_json::from_str::<Value>(&s).ok())
            .and_then(|v| v.get("startType").and_then(Value::as_u64))
            .unwrap_or(2) as u32;
        if let Err(e) = set_service_start_and_state(svc_name, orig_start, false, true) {
            return OperationResult::fail(e);
        }
        let _ = std::fs::remove_file(&bak_path);
        OperationResult::ok(format!("已按备份恢复 {label}（{svc_name}）并请求启动。"))
    } else {
        let svc = query_service(svc_name);
        if !bak_path.exists() {
            let _ = atomic_write(
                &bak_path,
                &json!({ "serviceName": svc_name, "startType": svc.start_type, "wasRunning": svc.running }).to_string(),
            );
        }
        if let Err(e) = set_service_start_and_state(svc_name, 4, true, false) {
            return OperationResult::fail(e);
        }
        OperationResult::ok(format!("已停用并禁用 {label}（{svc_name}），原配置已备份。"))
    }
}

pub fn nv_container_reconcile(module: &str, scope_id: &str, svc_name: &str, label: &str) -> Value {
    let status = nv_container_status(svc_name, label);
    let has_bak = nv_container_backup_path(svc_name).exists();
    let detail = status.get("detail").and_then(Value::as_str).unwrap_or("");
    let fp = status.get("fingerprint").cloned().unwrap_or(Value::Null);
    json!({
        "module": module,
        "summary": detail,
        "complete": true,
        "items": [{
            "id": scope_id,
            "kind": "service",
            "state": detail,
            "hasBackup": has_bak,
            "detail": ""
        }],
        "recoveryScopes": [{
            "id": scope_id,
            "description": format!("按原值备份恢复 {label}（{svc_name}）"),
            "available": has_bak,
            "reason": if has_bak { "" } else { "无待恢复备份。" },
            "affectedCount": i32::from(has_bak),
            "fingerprint": fp
        }]
    })
}

pub fn nv_container_recover(
    module: &str,
    scope_id: &str,
    svc_name: &str,
    label: &str,
    fp: &str,
) -> Value {
    let op = nv_container_change(
        svc_name,
        label,
        &json!({ "restore": true, "fingerprint": fp }),
    );
    let snap = nv_container_reconcile(module, scope_id, svc_name, label);
    let verified = op.success && !nv_container_backup_path(svc_name).exists();
    json!({
        "scope": scope_id,
        "success": op.success,
        "verified": verified,
        "message": op.message,
        "verifiedSnapshot": snap
    })
}

pub fn is_reparse_point(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    std::fs::symlink_metadata(path)
        .map(|m| (m.file_attributes() & 0x0400) != 0)
        .unwrap_or(false)
}
