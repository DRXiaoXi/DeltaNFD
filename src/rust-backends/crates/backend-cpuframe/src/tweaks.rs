use crate::win_proc::{
    is_elevated, is_reparse_point, read_active_power_scheme, read_power_ac_dc_native,
    reg_delete_value, reg_enum_subkeys, reg_read_dword, reg_write_dword, run_hidden_command,
    RegHive, NOT_ELEVATED_MESSAGE,
};
use delta_v1_backend_sdk::app_data_root;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::time::Duration;
use uuid::Uuid;

pub const MULTIMEDIA_PROFILE_PATH: &str =
    r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
pub const PRIORITY_CONTROL_PATH: &str = r"SYSTEM\CurrentControlSet\Control\PriorityControl";
pub const NETWORK_CLASS_PATH: &str =
    r"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
pub const USB_CONTROL_PATH: &str = r"SYSTEM\CurrentControlSet\Control\Usb";

pub const USB_SUBGROUP: &str = "2a737441-1930-4402-8d77-b2bebba308a3";
pub const USB_SUSPEND_SETTING: &str = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";
pub const PCIE_SUBGROUP: &str = "501a4d13-42af-4429-9fd1-a8218c268e20";
pub const PCIE_ASPM_SETTING: &str = "ee12f906-d277-404b-b6da-e5fa1a576df5";
pub const DISPLAY_SUBGROUP: &str = "7516b95f-f776-4464-8c53-06167f40cc99";
pub const ULTIMATE_TEMPLATE_GUID: &str = "e9a42b02-d5df-448d-aa00-03f14749eb61";

pub const REG_BACKUP_FILE: &str = "frame_reg_backup.json";
pub const USB_BACKUP_FILE: &str = "frame_usb_power.json";
pub const PCIE_BACKUP_FILE: &str = "frame_pcie_power.json";
pub const SCHEME_SNAPSHOT_FILE: &str = "frame_power_scheme_snapshot.json";
pub const MISSING_PLAN_RECORD: &str = "frame-power-original-plan-missing";

const USER_BRIGHTNESS_SETTINGS: &[&str] = &[
    "aded5e82-b909-4619-9949-f5d71dac0bcb",
    "f1fbfde2-a960-4165-9f88-50667911ce96",
    "fbd9aa66-9553-4097-ba44-ed6e9d65eab8",
];

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct FrameRegBackupEntry {
    pub hive: String,
    pub key_path: String,
    pub value_name: String,
    pub kind: i32,
    pub data: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct PowerSettingBackup {
    pub scheme: String,
    pub ac: Option<i64>,
    pub dc: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct SchemeSettingEntry {
    pub subgroup: String,
    pub setting: String,
    pub ac: i64,
    pub dc: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct SchemeContentSnapshot {
    pub scheme: String,
    #[serde(default)]
    pub previous_scheme: String,
    #[serde(default)]
    pub settings: Vec<SchemeSettingEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FrameIncompletePowerBackup {
    pub file_name: String,
    pub path: String,
    pub fingerprint: String,
    pub reason: String,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CpuFrameTempArgs {
    #[serde(default)]
    pub foreground_responsiveness: bool,
    #[serde(default)]
    pub foreground_priority: bool,
    #[serde(default)]
    pub nic_power_off: bool,
    #[serde(default)]
    pub usb_suspend_off: bool,
    #[serde(default)]
    pub pcie_aspm_off: bool,
    #[serde(default)]
    pub laptop_excluded: bool,
}

fn reg_backup_path() -> PathBuf {
    app_data_root().join(REG_BACKUP_FILE)
}

fn read_reg_backup() -> Vec<FrameRegBackupEntry> {
    let p = reg_backup_path();
    let Ok(bytes) = std::fs::read(&p) else {
        return Vec::new();
    };
    serde_json::from_slice(&bytes).unwrap_or_default()
}

fn save_reg_backup(entries: &[FrameRegBackupEntry]) {
    let p = reg_backup_path();
    if let Some(parent) = p.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    if let Ok(bytes) = serde_json::to_vec_pretty(entries) {
        let tmp = p.with_extension(format!("{}.tmp", Uuid::new_v4().simple()));
        if std::fs::write(&tmp, &bytes).is_ok() {
            let _ = std::fs::rename(&tmp, &p);
        }
        let _ = std::fs::remove_file(&tmp);
    }
}

pub fn is_foreground_boost_applied() -> bool {
    read_reg_backup().iter().any(|b| {
        (b.key_path.eq_ignore_ascii_case(MULTIMEDIA_PROFILE_PATH)
            && b.value_name == "SystemResponsiveness")
            || (b.key_path.eq_ignore_ascii_case(PRIORITY_CONTROL_PATH)
                && b.value_name == "Win32PrioritySeparation")
    })
}

pub fn is_power_save_latency_applied() -> bool {
    let has_reg = read_reg_backup().iter().any(|b| {
        (b.key_path.to_ascii_lowercase().starts_with(&NETWORK_CLASS_PATH.to_ascii_lowercase())
            && matches!(
                b.value_name.as_str(),
                "EnablePowerManagement" | "PnPCapabilities"
            ))
            || (b.key_path.eq_ignore_ascii_case(USB_CONTROL_PATH)
                && b.value_name == "DisableSelectiveSuspend")
    });
    has_reg
        && app_data_root().join(USB_BACKUP_FILE).is_file()
        && app_data_root().join(PCIE_BACKUP_FILE).is_file()
}

pub fn has_power_scheme_snapshot() -> bool {
    app_data_root().join(SCHEME_SNAPSHOT_FILE).is_file()
}

fn write_once_reg_dword(
    hive: RegHive,
    hive_name: &str,
    key_path: &str,
    value_name: &str,
    target_val: u32,
    label: &str,
) -> (bool, String) {
    let mut entries = read_reg_backup();
    let already_backed = entries.iter().any(|e| {
        e.hive.eq_ignore_ascii_case(hive_name)
            && e.key_path.eq_ignore_ascii_case(key_path)
            && e.value_name.eq_ignore_ascii_case(value_name)
    });
    if !already_backed {
        match reg_read_dword(hive, key_path, value_name) {
            Some(orig) => entries.push(FrameRegBackupEntry {
                hive: hive_name.to_string(),
                key_path: key_path.to_string(),
                value_name: value_name.to_string(),
                kind: 4,
                data: orig.to_string(),
            }),
            None => entries.push(FrameRegBackupEntry {
                hive: hive_name.to_string(),
                key_path: key_path.to_string(),
                value_name: value_name.to_string(),
                kind: 0,
                data: String::new(),
            }),
        }
        save_reg_backup(&entries);
    }
    match reg_write_dword(hive, key_path, value_name, target_val) {
        Ok(()) => (true, label.to_string()),
        Err(e) => (false, format!("{label}：{e}")),
    }
}

fn apply_nic_power_off() -> (usize, Vec<String>) {
    let mut done = 0usize;
    let mut failed = Vec::new();
    for sub in reg_enum_subkeys(RegHive::Hklm, NETWORK_CLASS_PATH) {
        if sub.len() != 4 || !sub.starts_with("00") || !sub.bytes().all(|b| b.is_ascii_digit()) {
            continue;
        }
        let full = format!("{NETWORK_CLASS_PATH}\\{sub}");
        if reg_read_dword(RegHive::Hklm, &full, "*IfType").is_none() {
            continue;
        }
        let (ok1, m1) = write_once_reg_dword(
            RegHive::Hklm,
            "HKLM",
            &full,
            "EnablePowerManagement",
            0,
            "EnablePowerManagement",
        );
        if ok1 {
            done += 1;
        } else {
            failed.push(m1);
        }
        let (ok2, m2) = write_once_reg_dword(
            RegHive::Hklm,
            "HKLM",
            &full,
            "PnPCapabilities",
            24,
            "PnPCapabilities",
        );
        if ok2 {
            done += 1;
        } else {
            failed.push(m2);
        }
    }
    (done, failed)
}

fn valid_power_val(v: Option<i64>) -> bool {
    matches!(v, Some(x) if (0..=u32::MAX as i64).contains(&x))
}

fn apply_plan_setting(
    subgroup: &str,
    setting: &str,
    backup_file: &str,
    label: &str,
    target_val: u32,
) -> (bool, String) {
    let Some(scheme) = read_active_power_scheme() else {
        return (false, format!("无法读取当前电源计划，{label}未修改。"));
    };
    let backup_path = app_data_root().join(backup_file);
    if !backup_path.is_file() {
        let Ok((ac, dc)) = read_power_ac_dc_native(&scheme, subgroup, setting) else {
            return (
                false,
                format!("{label} 原值读取失败，未修改设置（不能用默认值代替原值）。计划={scheme}"),
            );
        };
        let b = PowerSettingBackup {
            scheme: scheme.clone(),
            ac: Some(ac as i64),
            dc: Some(dc as i64),
        };
        if let Some(p) = backup_path.parent() {
            let _ = std::fs::create_dir_all(p);
        }
        if let Ok(bytes) = serde_json::to_vec_pretty(&b) {
            let _ = std::fs::write(&backup_path, bytes);
        }
    }
    let Ok(raw) = std::fs::read(&backup_path) else {
        return (false, format!("{label} 备份读取失败，未继续修改。"));
    };
    let Ok(existing) = serde_json::from_slice::<PowerSettingBackup>(&raw) else {
        return (false, format!("{label} 备份无效，未继续修改。"));
    };
    if !existing.scheme.eq_ignore_ascii_case(&scheme)
        || !valid_power_val(existing.ac)
        || !valid_power_val(existing.dc)
    {
        return (
            false,
            format!("{label} 备份无效或属于另一个计划，请先恢复旧记录；未继续修改。"),
        );
    }

    let Ok((cur_ac, cur_dc)) = read_power_ac_dc_native(&scheme, subgroup, setting) else {
        return (
            false,
            format!("{label} 当前设置读取失败，原值备份保留且未修改；计划={scheme}"),
        );
    };

    let mut wrote = false;
    let target_str = target_val.to_string();
    if cur_ac != target_val {
        let (code, _, stderr) = run_hidden_command(
            "powercfg.exe",
            &["/setacvalueindex", &scheme, subgroup, setting, &target_str],
            Duration::from_secs(20),
        );
        if code != 0 {
            return (false, format!("{label} AC 设置失败（退出码 {code}）：{stderr}"));
        }
        wrote = true;
    }
    if cur_dc != target_val {
        let (code, _, stderr) = run_hidden_command(
            "powercfg.exe",
            &["/setdcvalueindex", &scheme, subgroup, setting, &target_str],
            Duration::from_secs(20),
        );
        if code != 0 {
            return (false, format!("{label} DC 设置失败（退出码 {code}）：{stderr}"));
        }
        wrote = true;
    }
    if wrote {
        let (code, _, stderr) =
            run_hidden_command("powercfg.exe", &["/setactive", &scheme], Duration::from_secs(20));
        if code != 0 {
            return (false, format!("{label} 电源计划刷新失败（退出码 {code}）：{stderr}"));
        }
    }
    match read_power_ac_dc_native(&scheme, subgroup, setting) {
        Ok((a, d)) if a == target_val && d == target_val => (true, String::new()),
        _ => (
            false,
            format!("{label} 电源计划写后复检失败；计划={scheme}；已保留原值备份。"),
        ),
    }
}

fn revert_plan_setting(
    subgroup: &str,
    setting: &str,
    backup_file: &str,
    label: &str,
) -> (bool, String) {
    let backup_path = app_data_root().join(backup_file);
    if !backup_path.is_file() {
        return (true, String::new());
    }
    let Ok(raw) = std::fs::read(&backup_path) else {
        return (false, format!("{label} 备份不可读，已保留记录。"));
    };
    let Ok(backup) = serde_json::from_slice::<PowerSettingBackup>(&raw) else {
        return (
            false,
            format!(
                "{label} 原值备份不完整，已保留记录，未使用猜测默认值恢复。备份：{}",
                backup_path.display()
            ),
        );
    };
    let (Some(raw_ac), Some(raw_dc)) = (backup.ac, backup.dc) else {
        return (
            false,
            format!(
                "{label} 原值备份不完整，已保留记录，未使用猜测默认值恢复。备份：{}",
                backup_path.display()
            ),
        );
    };
    if Uuid::try_parse(&backup.scheme).is_err()
        || !valid_power_val(Some(raw_ac))
        || !valid_power_val(Some(raw_dc))
    {
        return (
            false,
            format!(
                "{label} 原值备份不完整，已保留记录，未使用猜测默认值恢复。备份：{}",
                backup_path.display()
            ),
        );
    }
    let orig_ac = raw_ac as u32;
    let orig_dc = raw_dc as u32;
    let Ok((cur_ac, cur_dc)) = read_power_ac_dc_native(&backup.scheme, subgroup, setting) else {
        return (
            false,
            format!(
                "{label} 原计划或设置当前不可读取，未执行恢复写入；计划={}；备份已保留。",
                backup.scheme
            ),
        );
    };

    let mut wrote = false;
    if cur_ac != orig_ac {
        let s = orig_ac.to_string();
        let (code, _, stderr) = run_hidden_command(
            "powercfg.exe",
            &["/setacvalueindex", &backup.scheme, subgroup, setting, &s],
            Duration::from_secs(20),
        );
        if code != 0 {
            return (false, format!("{label} AC 还原失败（{code}）：{stderr}"));
        }
        wrote = true;
    }
    if cur_dc != orig_dc {
        let s = orig_dc.to_string();
        let (code, _, stderr) = run_hidden_command(
            "powercfg.exe",
            &["/setdcvalueindex", &backup.scheme, subgroup, setting, &s],
            Duration::from_secs(20),
        );
        if code != 0 {
            return (false, format!("{label} DC 还原失败（{code}）：{stderr}"));
        }
        wrote = true;
    }
    if wrote {
        if let Some(active) = read_active_power_scheme() {
            if active.eq_ignore_ascii_case(&backup.scheme) {
                let (code, _, stderr) = run_hidden_command(
                    "powercfg.exe",
                    &["/setactive", &backup.scheme],
                    Duration::from_secs(20),
                );
                if code != 0 {
                    return (false, format!("{label} 刷新原电源计划失败（{code}）：{stderr}"));
                }
            }
        }
    }
    match read_power_ac_dc_native(&backup.scheme, subgroup, setting) {
        Ok((a, d)) if a == orig_ac && d == orig_dc => {
            let _ = std::fs::remove_file(&backup_path);
            (
                true,
                if wrote {
                    format!("{label} 已还原。")
                } else {
                    format!("{label} 当前值与原值一致，已核对。")
                },
            )
        }
        _ => (false, format!("{label} 还原后复检不符，已保留备份。")),
    }
}

pub fn apply_tweaks(args: &CpuFrameTempArgs) -> (bool, String) {
    if !is_elevated() {
        return (false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let mut notes = Vec::new();
    let mut failures = Vec::new();
    let mut skips = Vec::new();

    if args.foreground_responsiveness {
        let (ok, msg) = write_once_reg_dword(
            RegHive::Hklm,
            "HKLM",
            MULTIMEDIA_PROFILE_PATH,
            "SystemResponsiveness",
            0x0A,
            "系统后台资源预留 10%",
        );
        if ok { notes.push(msg); } else { failures.push(msg); }
    }
    if args.foreground_priority {
        let (ok, msg) = write_once_reg_dword(
            RegHive::Hklm,
            "HKLM",
            PRIORITY_CONTROL_PATH,
            "Win32PrioritySeparation",
            0x1A,
            "前台游戏优先调度",
        );
        if ok { notes.push(msg); } else { failures.push(msg); }
    }
    if args.laptop_excluded && (args.nic_power_off || args.pcie_aspm_off) {
        skips.push("笔记本不适用，已跳过网卡省电全禁 / 关闭 PCIe 省电".to_string());
    } else {
        if args.nic_power_off {
            let (done, fail) = apply_nic_power_off();
            if done > 0 {
                notes.push(format!("网卡省电全禁（{done} 项）"));
            }
            if !fail.is_empty() {
                failures.push(format!("网卡省电：{}", fail.join("；")));
            }
        }
        if args.pcie_aspm_off {
            let (ok, msg) = apply_plan_setting(
                PCIE_SUBGROUP,
                PCIE_ASPM_SETTING,
                PCIE_BACKUP_FILE,
                "PCIe 链接状态电源管理",
                0,
            );
            if ok {
                notes.push("关闭 PCIe 省电（链接状态电源管理 ASPM）".to_string());
            } else {
                failures.push(msg);
            }
        }
    }
    if args.usb_suspend_off {
        let (ok, msg) = write_once_reg_dword(
            RegHive::Hklm,
            "HKLM",
            USB_CONTROL_PATH,
            "DisableSelectiveSuspend",
            1,
            "USB 选择性暂停关闭（全局）",
        );
        if ok { notes.push(msg); } else { failures.push(msg); }
        let (pok, pmsg) = apply_plan_setting(
            USB_SUBGROUP,
            USB_SUSPEND_SETTING,
            USB_BACKUP_FILE,
            "USB 选择性暂停",
            0,
        );
        if !pok {
            failures.push(pmsg);
        }
    }

    let skip_text = if skips.is_empty() {
        String::new()
    } else {
        format!(" {}。", skips.join("；"))
    };
    if failures.is_empty() {
        let head = if notes.is_empty() {
            "没有需要应用的临时优化。".to_string()
        } else {
            format!("已应用 {} 项帧格临时优化。", notes.len())
        };
        (true, format!("{head}{skip_text}"))
    } else {
        (
            false,
            format!("帧格临时优化部分失败：{}{skip_text}", failures.join("；")),
        )
    }
}

pub fn revert_tweaks() -> (bool, String) {
    let entries = read_reg_backup();
    let mut failures = Vec::new();
    let mut failed_entries = Vec::new();
    let mut restored = 0usize;

    for entry in entries {
        let hive = if entry.hive.eq_ignore_ascii_case("HKCU") {
            RegHive::Hkcu
        } else {
            RegHive::Hklm
        };
        let res = if entry.kind == 0 {
            reg_delete_value(hive, &entry.key_path, &entry.value_name)
        } else if let Ok(v) = entry.data.parse::<u32>() {
            reg_write_dword(hive, &entry.key_path, &entry.value_name, v)
        } else {
            Err("备份值无效".to_string())
        };
        match res {
            Ok(()) => restored += 1,
            Err(e) => {
                failures.push(format!("{}: {e}", entry.value_name));
                failed_entries.push(entry);
            }
        }
    }

    let mut plan_msgs = Vec::new();
    let (uok, umsg) = revert_plan_setting(USB_SUBGROUP, USB_SUSPEND_SETTING, USB_BACKUP_FILE, "USB 选择性暂停");
    if uok {
        if !umsg.is_empty() { plan_msgs.push(umsg); }
    } else {
        failures.push(umsg);
    }
    let (pok, pmsg) = revert_plan_setting(PCIE_SUBGROUP, PCIE_ASPM_SETTING, PCIE_BACKUP_FILE, "PCIe 链接状态电源管理");
    if pok {
        if !pmsg.is_empty() { plan_msgs.push(pmsg); }
    } else {
        failures.push(pmsg);
    }

    if failures.is_empty() {
        let _ = std::fs::remove_file(reg_backup_path());
        if restored > 0 {
            (true, format!("已还原 {restored} 项帧格临时优化。"))
        } else {
            (true, plan_msgs.join(" "))
        }
    } else {
        if !failed_entries.is_empty() {
            save_reg_backup(&failed_entries);
        }
        (
            false,
            format!(
                "帧格临时优化还原失败：{}（重启后再次退出帧格会重试）",
                failures.join("；")
            ),
        )
    }
}

pub fn sha256_upper_hex(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut s = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut s, "{b:02X}");
    }
    s
}

fn is_real_scheme_guid(g: &str) -> bool {
    Uuid::try_parse(g)
        .ok()
        .is_some_and(|u| !u.is_nil() && !g.eq_ignore_ascii_case(ULTIMATE_TEMPLATE_GUID))
}

pub fn snapshot_power_scheme_content(
    scheme: &str,
    _exclude_usb: bool,
    _exclude_pcie: bool,
    previous_scheme: &str,
) -> (bool, String) {
    if !is_real_scheme_guid(scheme) {
        return (false, "目标电源计划 GUID 无效。".to_string());
    }
    let snap = SchemeContentSnapshot {
        scheme: scheme.to_string(),
        previous_scheme: previous_scheme.to_string(),
        settings: Vec::new(),
    };
    let path = app_data_root().join(SCHEME_SNAPSHOT_FILE);
    if let Some(p) = path.parent() {
        let _ = std::fs::create_dir_all(p);
    }
    match serde_json::to_vec_pretty(&snap).and_then(|b| std::fs::write(&path, b).map_err(|e| serde_json::Error::io(e))) {
        Ok(()) => (true, String::new()),
        Err(e) => (false, format!("保存电源快照失败：{e}")),
    }
}

pub fn verify_and_restore_power_scheme_content(expected_scheme: &str) -> (bool, String) {
    let path = app_data_root().join(SCHEME_SNAPSHOT_FILE);
    if !path.is_file() {
        return (true, String::new());
    }
    let Ok(bytes) = std::fs::read(&path) else {
        return (false, "电源内容快照不可读。".to_string());
    };
    let Ok(snap) = serde_json::from_slice::<SchemeContentSnapshot>(&bytes) else {
        return (false, "电源内容快照损坏。".to_string());
    };
    if !snap.scheme.eq_ignore_ascii_case(expected_scheme) {
        return (false, "电源内容快照与锁定计划不符。".to_string());
    }
    for item in &snap.settings {
        if item.subgroup.eq_ignore_ascii_case(DISPLAY_SUBGROUP)
            && USER_BRIGHTNESS_SETTINGS
                .iter()
                .any(|b| b.eq_ignore_ascii_case(&item.setting))
        {
            continue;
        }
        if let Ok((cur_ac, cur_dc)) = read_power_ac_dc_native(&snap.scheme, &item.subgroup, &item.setting) {
            if cur_ac as i64 != item.ac {
                let s = item.ac.to_string();
                let _ = run_hidden_command(
                    "powercfg.exe",
                    &["/setacvalueindex", &snap.scheme, &item.subgroup, &item.setting, &s],
                    Duration::from_secs(20),
                );
            }
            if cur_dc as i64 != item.dc {
                let s = item.dc.to_string();
                let _ = run_hidden_command(
                    "powercfg.exe",
                    &["/setdcvalueindex", &snap.scheme, &item.subgroup, &item.setting, &s],
                    Duration::from_secs(20),
                );
            }
        }
    }
    (true, String::new())
}

pub fn discard_power_scheme_snapshot() -> (bool, String) {
    let path = app_data_root().join(SCHEME_SNAPSHOT_FILE);
    if !path.is_file() {
        return (true, String::new());
    }
    match std::fs::remove_file(&path) {
        Ok(()) => (true, String::new()),
        Err(e) => (false, format!("清理电源快照失败：{e}")),
    }
}

pub fn read_snapshot_previous_scheme(settings_prev: &str) -> Option<String> {
    let path = app_data_root().join(SCHEME_SNAPSHOT_FILE);
    if !path.is_file() {
        return if is_real_scheme_guid(settings_prev) {
            Some(settings_prev.to_string())
        } else {
            None
        };
    }
    let bytes = std::fs::read(&path).ok()?;
    let snap = serde_json::from_slice::<SchemeContentSnapshot>(&bytes).ok()?;
    let prev = if snap.previous_scheme.is_empty() {
        settings_prev
    } else {
        &snap.previous_scheme
    };
    if is_real_scheme_guid(prev) {
        Some(prev.to_string())
    } else {
        None
    }
}

pub fn get_incomplete_power_backups(
    restore_pending: bool,
    prev_guid: &str,
    locked_guid: &str,
    existing_schemes: &[String],
) -> Vec<FrameIncompletePowerBackup> {
    let root = app_data_root();
    let mut out = Vec::new();
    let plan_identity_bytes = serde_json::to_vec(&serde_json::json!({
        "FramePowerRestorePending": restore_pending,
        "FramePowerPreviousSchemeGuid": prev_guid,
        "FramePowerLockedSchemeGuid": locked_guid,
    }))
    .unwrap_or_default();

    for name in [USB_BACKUP_FILE, PCIE_BACKUP_FILE, SCHEME_SNAPSHOT_FILE] {
        let p = root.join(name);
        if !p.is_file() || is_reparse_point(&p) {
            continue;
        }
        let Ok(bytes) = std::fs::read(&p) else {
            continue;
        };
        let reason: Option<String> = if name == SCHEME_SNAPSHOT_FILE {
            match serde_json::from_slice::<SchemeContentSnapshot>(&bytes) {
                Err(_) => Some("电源内容快照损坏，原值无法完整确认".to_string()),
                Ok(snap) => {
                    let prev = if snap.previous_scheme.is_empty() {
                        prev_guid
                    } else {
                        &snap.previous_scheme
                    };
                    if !is_real_scheme_guid(prev) {
                        Some("原活动电源计划身份缺失或冲突，不能猜测还原".to_string())
                    } else if !existing_schemes.iter().any(|s| s.eq_ignore_ascii_case(prev)) {
                        Some("原活动电源计划已不在可读计划列表中".to_string())
                    } else {
                        None
                    }
                }
            }
        } else {
            let (sub, set, label) = if name == USB_BACKUP_FILE {
                (USB_SUBGROUP, USB_SUSPEND_SETTING, "USB 选择性暂停")
            } else {
                (PCIE_SUBGROUP, PCIE_ASPM_SETTING, "PCIe 链接状态电源管理")
            };
            match serde_json::from_slice::<PowerSettingBackup>(&bytes) {
                Err(_) => Some("JSON 损坏，无法取得可靠原值".to_string()),
                Ok(b) => {
                    if Uuid::try_parse(&b.scheme).is_err()
                        || !valid_power_val(b.ac)
                        || !valid_power_val(b.dc)
                    {
                        Some(format!(
                            "计划={}；AC={:?}；DC={:?}",
                            b.scheme, b.ac, b.dc
                        ))
                    } else if read_power_ac_dc_native(&b.scheme, sub, set).is_err() {
                        Some(format!(
                            "计划={}；{label}原值完整，但所属计划或设置当前不可读取。",
                            b.scheme
                        ))
                    } else {
                        None
                    }
                }
            }
        };

        if let Some(reason) = reason {
            let fp = if name == SCHEME_SNAPSHOT_FILE {
                let mut combined = bytes.clone();
                combined.extend_from_slice(&plan_identity_bytes);
                sha256_upper_hex(&combined)
            } else {
                sha256_upper_hex(&bytes)
            };
            out.push(FrameIncompletePowerBackup {
                file_name: name.to_string(),
                path: p.to_string_lossy().into_owned(),
                fingerprint: fp,
                reason,
            });
        }
    }

    if restore_pending && !has_power_scheme_snapshot() {
        let valid = is_real_scheme_guid(prev_guid)
            && existing_schemes.iter().any(|s| s.eq_ignore_ascii_case(prev_guid));
        if !valid {
            out.push(FrameIncompletePowerBackup {
                file_name: MISSING_PLAN_RECORD.to_string(),
                path: root.join("settings.json").to_string_lossy().into_owned(),
                fingerprint: sha256_upper_hex(&plan_identity_bytes),
                reason: if is_real_scheme_guid(prev_guid) {
                    "有待恢复标记，但原活动计划已不在可读计划列表中。".to_string()
                } else {
                    "有待恢复标记，但没有原活动计划身份或内容快照，不能猜测还原。".to_string()
                },
            });
        }
    }
    out
}

pub fn preserve_current_power_values(
    confirmed: &[FrameIncompletePowerBackup],
    restore_pending: bool,
    prev_guid: &str,
    locked_guid: &str,
    existing_schemes: &[String],
) -> (bool, String) {
    if confirmed.is_empty() || confirmed.len() > 3 {
        return (false, "确认清单无效，未移动备份。".to_string());
    }
    let mut names = HashSet::new();
    for item in confirmed {
        if !names.insert(item.file_name.as_str()) {
            return (false, "确认清单无效，未移动备份。".to_string());
        }
    }
    let live = get_incomplete_power_backups(restore_pending, prev_guid, locked_guid, existing_schemes);
    for item in confirmed {
        let matching = live
            .iter()
            .find(|x| x.file_name == item.file_name && x.fingerprint == item.fingerprint);
        if matching.is_none() {
            return (false, "备份已变化，请重新确认；未移动备份。".to_string());
        }
    }

    let root = app_data_root();
    let archive_dir = root.join("unresolved-frame-power");
    if is_reparse_point(&root) || is_reparse_point(&archive_dir) {
        return (false, "归档目录含重解析点。".to_string());
    }
    if let Err(e) = std::fs::create_dir_all(&archive_dir) {
        return (false, format!("创建归档目录失败：{e}"));
    }
    let plan_identity_bytes = serde_json::to_vec(&serde_json::json!({
        "FramePowerRestorePending": restore_pending,
        "FramePowerPreviousSchemeGuid": prev_guid,
        "FramePowerLockedSchemeGuid": locked_guid,
    }))
    .unwrap_or_default();

    for item in confirmed {
        let id = Uuid::new_v4().simple().to_string();
        if item.file_name == MISSING_PLAN_RECORD {
            let dest = archive_dir.join(format!("{id}-missing-plan.json"));
            if let Err(e) = std::fs::write(&dest, &plan_identity_bytes) {
                return (false, format!("旧备份处理未完成，证据保留：{e}"));
            }
        } else {
            let src = root.join(&item.file_name);
            let dest = archive_dir.join(format!("{id}-{}", item.file_name));
            if let Err(e) = std::fs::rename(&src, &dest) {
                return (false, format!("旧备份处理未完成，证据保留：{e}"));
            }
        }
    }
    let _ = Path::new(&archive_dir);
    (
        true,
        format!(
            "已保留当前电源值并归档旧记录（不是还原）；证据目录：{}",
            archive_dir.display()
        ),
    )
}
