use delta_v1_backend_sdk::app_data_root;
use serde::{Deserialize, Serialize};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Command, Stdio};
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, MAX_PATH};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY,
    HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_EXPAND_SZ, REG_MULTI_SZ, REG_SZ,
};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

pub const DISPLAY_CLASS_GUID: &str = "{4d36e968-e325-11ce-bfc1-08002be10318}";
const ENUM_PCI_PATH: &str = r"SYSTEM\CurrentControlSet\Enum\PCI";
const DISPLAY_CLASS_PATH: &str =
    r"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
pub const NOT_ELEVATED_MESSAGE: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

#[link(name = "cfgmgr32")]
extern "system" {
    fn CM_Locate_DevNodeW(pdn_dev_inst: *mut u32, p_device_id: *const u16, ul_flags: u32) -> u32;
    fn CM_Disable_DevNode(dn_dev_inst: u32, ul_flags: u32) -> u32;
    fn CM_Enable_DevNode(dn_dev_inst: u32, ul_flags: u32) -> u32;
}

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn from_wide_nul(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

pub fn is_elevated() -> bool {
    let mut token = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0
        || token.is_null()
    {
        return false;
    }
    let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
    let mut ret_len = 0u32;
    let res = unsafe {
        GetTokenInformation(
            token,
            TokenElevation,
            &mut elev as *mut _ as *mut _,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut ret_len,
        )
    };
    unsafe { CloseHandle(token) };
    res != 0 && elev.TokenIsElevated != 0
}

pub fn reg_enum_subkeys_hklm(subkey: &str) -> Vec<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return Vec::new();
    }
    let mut out = Vec::new();
    let mut idx = 0u32;
    let mut buf = vec![0u16; MAX_PATH as usize + 1];
    loop {
        let mut len = buf.len() as u32;
        if unsafe {
            RegEnumKeyExW(hkey, idx, buf.as_mut_ptr(), &mut len, std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut())
        } != ERROR_SUCCESS
        {
            break;
        }
        out.push(String::from_utf16_lossy(&buf[..len as usize]));
        idx += 1;
        if idx > 4096 { break; }
    }
    unsafe { RegCloseKey(hkey) };
    out
}

pub fn reg_read_string_hklm(subkey: &str, value_name: &str) -> Option<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return None;
    }
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut len = 0u32;
    let rc = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, std::ptr::null_mut(), &mut len) };
    if rc != ERROR_SUCCESS || len == 0 || len > 65536 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    if ty != REG_SZ && ty != REG_EXPAND_SZ && ty != REG_MULTI_SZ {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, buf.as_mut_ptr() as *mut u8, &mut len) };
    unsafe { RegCloseKey(hkey) };
    if rc2 == ERROR_SUCCESS {
        Some(from_wide_nul(&buf))
    } else {
        None
    }
}

pub fn reg_write_string_hklm(subkey: &str, value_name: &str, data: &str) -> Result<(), String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_WRITE | KEY_READ | KEY_WOW64_64KEY, &mut hkey) };
    if rc != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（Win32 {rc}）：HKLM\\{subkey}"));
    }
    let wval = to_wide_null(value_name);
    let wdata = to_wide_null(data);
    let byte_len = (wdata.len() * 2) as u32;
    let wrc = unsafe { RegSetValueExW(hkey, wval.as_ptr(), 0, REG_SZ, wdata.as_ptr() as *const u8, byte_len) };
    unsafe { RegCloseKey(hkey) };
    if wrc == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入注册表值失败（Win32 {wrc}）"))
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DisplayAdapterInfo {
    pub registry_path: String,
    pub device_desc: String,
    pub display_name: String,
    pub is_masked: bool,
    pub has_backup: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuSpoofWatchEntry {
    pub registry_path: String,
    pub expected_name: String,
    pub driver_stamp: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuSpoofInvalidation {
    pub entry: GpuSpoofWatchEntry,
    pub current_driver_stamp: String,
    pub current_name: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuDriverNamePreview {
    pub registry_path: String,
    pub current_description: String,
    pub driver_name: String,
    pub inf_name: String,
    pub hardware_id: String,
    pub fingerprint: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct BackupItem {
    #[serde(default)]
    id: String,
    #[serde(default)]
    hive: String,
    #[serde(default)]
    key_path: String,
    #[serde(default)]
    value_name: String,
    #[serde(default)]
    data: String,
}

fn backup_store_path() -> std::path::PathBuf {
    app_data_root().join("tweak_backups.json")
}

fn load_backups() -> Vec<BackupItem> {
    let p = backup_store_path();
    let Ok(bytes) = std::fs::read(&p) else {
        return Vec::new();
    };
    serde_json::from_slice(&bytes).unwrap_or_default()
}

fn save_backups(items: &[BackupItem]) -> Result<(), String> {
    let p = backup_store_path();
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let bytes = serde_json::to_vec_pretty(items).map_err(|e| e.to_string())?;
    std::fs::write(&p, bytes).map_err(|e| e.to_string())
}

fn find_device_desc_backup(registry_path: &str) -> Option<BackupItem> {
    load_backups().into_iter().find(|b| {
        (b.hive.is_empty() || b.hive.eq_ignore_ascii_case("HKLM"))
            && b.key_path.eq_ignore_ascii_case(registry_path)
            && b.value_name.eq_ignore_ascii_case("DeviceDesc")
    })
}

fn parse_visible_name(desc: &str) -> String {
    if desc.starts_with('@') {
        if let Some(idx) = desc.rfind(';') {
            if idx + 1 < desc.len() {
                return desc[idx + 1..].to_string();
            }
        }
    }
    desc.to_string()
}

fn is_masked_desc(desc: &str) -> bool {
    !desc.trim().is_empty() && !desc.starts_with('@')
}

pub fn get_adapters() -> Vec<DisplayAdapterInfo> {
    let mut out = Vec::new();
    let backups = load_backups();
    for dev in reg_enum_subkeys_hklm(ENUM_PCI_PATH) {
        let dev_path = format!("{ENUM_PCI_PATH}\\{dev}");
        for inst in reg_enum_subkeys_hklm(&dev_path) {
            let rel = format!("{dev_path}\\{inst}");
            let Some(cls) = reg_read_string_hklm(&rel, "ClassGUID") else {
                continue;
            };
            if !cls.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
                continue;
            }
            let desc = reg_read_string_hklm(&rel, "DeviceDesc").unwrap_or_default();
            let has_backup = backups.iter().any(|b| {
                (b.hive.is_empty() || b.hive.eq_ignore_ascii_case("HKLM"))
                    && b.key_path.eq_ignore_ascii_case(&rel)
                    && b.value_name.eq_ignore_ascii_case("DeviceDesc")
            });
            out.push(DisplayAdapterInfo {
                display_name: parse_visible_name(&desc),
                is_masked: is_masked_desc(&desc),
                has_backup,
                registry_path: rel,
                device_desc: desc,
            });
        }
    }
    out.sort_by(|a, b| a.registry_path.to_ascii_lowercase().cmp(&b.registry_path.to_ascii_lowercase()));
    out
}

fn watch_path() -> std::path::PathBuf {
    app_data_root().join("gpu_spoof_watch.json")
}

fn load_watch() -> Vec<GpuSpoofWatchEntry> {
    let Ok(bytes) = std::fs::read(watch_path()) else {
        return Vec::new();
    };
    serde_json::from_slice(&bytes).unwrap_or_default()
}

fn save_watch(entries: &[GpuSpoofWatchEntry]) {
    let p = watch_path();
    if let Some(parent) = p.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    if let Ok(bytes) = serde_json::to_vec_pretty(entries) {
        let _ = std::fs::write(&p, bytes);
    }
}

fn driver_stamp_for(registry_path: &str) -> String {
    let driver_rel = reg_read_string_hklm(registry_path, "Driver").unwrap_or_default();
    if driver_rel.is_empty() {
        return String::new();
    }
    let class_key = format!(r"SYSTEM\CurrentControlSet\Control\Class\{driver_rel}");
    let ver = reg_read_string_hklm(&class_key, "DriverVersion").unwrap_or_default();
    let date = reg_read_string_hklm(&class_key, "DriverDate").unwrap_or_default();
    format!("{ver}|{date}")
}

pub fn check_invalidation() -> Vec<GpuSpoofInvalidation> {
    let mut out = Vec::new();
    for entry in load_watch() {
        let cur_desc = reg_read_string_hklm(&entry.registry_path, "DeviceDesc").unwrap_or_default();
        let cur_name = parse_visible_name(&cur_desc);
        let cur_stamp = driver_stamp_for(&entry.registry_path);
        if !cur_name.eq_ignore_ascii_case(&entry.expected_name) && cur_stamp != entry.driver_stamp {
            out.push(GpuSpoofInvalidation {
                entry,
                current_driver_stamp: cur_stamp,
                current_name: cur_name,
            });
        }
    }
    out
}

pub fn spoof_by_path(registry_path: &str, fake_name: &str) -> (bool, bool, String) {
    if fake_name.trim().is_empty() {
        return (false, false, "伪装型号不能为空。".to_string());
    }
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let Some(current) = reg_read_string_hklm(registry_path, "DeviceDesc") else {
        return (false, false, format!("打开注册表键失败：HKLM\\{registry_path}"));
    };
    if find_device_desc_backup(registry_path).is_none() {
        let mut all = load_backups();
        all.push(BackupItem {
            id: format!("HKLM\\{registry_path}\\DeviceDesc"),
            hive: "HKLM".to_string(),
            key_path: registry_path.to_string(),
            value_name: "DeviceDesc".to_string(),
            data: current,
        });
        if let Err(e) = save_backups(&all) {
            return (false, false, format!("无法保存原始显卡型号备份，未写入伪装：{e}"));
        }
    }
    if let Err(e) = reg_write_string_hklm(registry_path, "DeviceDesc", fake_name) {
        return (false, false, e);
    }
    if reg_read_string_hklm(registry_path, "DeviceDesc").as_deref() != Some(fake_name) {
        return (false, false, "伪装名称写后复核失败。".to_string());
    }
    let mut watch = load_watch();
    watch.retain(|w| !w.registry_path.eq_ignore_ascii_case(registry_path));
    watch.push(GpuSpoofWatchEntry {
        registry_path: registry_path.to_string(),
        expected_name: fake_name.to_string(),
        driver_stamp: driver_stamp_for(registry_path),
    });
    save_watch(&watch);
    (
        true,
        true,
        format!("已伪装为「{fake_name}」。重启电脑后生效（设备管理器与游戏读取到的名称将改变）。"),
    )
}

pub fn restore_by_path(registry_path: &str) -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let Some(backup) = find_device_desc_backup(registry_path) else {
        return (
            false,
            false,
            "没有本工具记录的原始型号备份，无法恢复。（如果是用其他脚本伪装的，请用该脚本恢复）"
                .to_string(),
        );
    };
    if let Err(e) = reg_write_string_hklm(registry_path, "DeviceDesc", &backup.data) {
        return (false, false, e);
    }
    if reg_read_string_hklm(registry_path, "DeviceDesc").as_deref() != Some(backup.data.as_str()) {
        return (false, false, "原始型号恢复复核失败，备份保留。".to_string());
    }
    let mut watch = load_watch();
    watch.retain(|w| !w.registry_path.eq_ignore_ascii_case(registry_path));
    save_watch(&watch);
    let mut all = load_backups();
    all.retain(|b| {
        !(b.key_path.eq_ignore_ascii_case(registry_path)
            && b.value_name.eq_ignore_ascii_case("DeviceDesc"))
    });
    let _ = save_backups(&all);
    (true, true, "已恢复原始显卡型号，重启电脑后生效。".to_string())
}

pub fn preview_driver_name(registry_path: &str) -> Result<GpuDriverNamePreview, String> {
    let cur = reg_read_string_hklm(registry_path, "DeviceDesc")
        .ok_or_else(|| format!("无法读取适配器注册表键：HKLM\\{registry_path}"))?;
    let drv_rel = reg_read_string_hklm(registry_path, "Driver")
        .ok_or_else(|| "适配器缺少 Driver 类键引用。".to_string())?;
    let class_key = format!(r"SYSTEM\CurrentControlSet\Control\Class\{drv_rel}");
    let driver_name = reg_read_string_hklm(&class_key, "DriverDesc").unwrap_or_default();
    let inf_name = reg_read_string_hklm(&class_key, "InfPath").unwrap_or_default();
    let hw_id = reg_read_string_hklm(&class_key, "MatchingDeviceId").unwrap_or_default();
    if driver_name.is_empty() {
        return Err("未能从驱动类键读取原厂型号。".to_string());
    }
    let payload = json!({
        "registryPath": registry_path,
        "driverName": driver_name,
        "infName": inf_name,
        "hardwareId": hw_id,
    });
    let digest = Sha256::digest(serde_json::to_vec(&payload).unwrap_or_default());
    let mut fp = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut fp, "{b:02x}");
    }
    Ok(GpuDriverNamePreview {
        registry_path: registry_path.to_string(),
        current_description: cur,
        driver_name,
        inf_name,
        hardware_id: hw_id,
        fingerprint: fp,
    })
}

pub fn restore_driver_name(registry_path: &str, fingerprint: &str) -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let preview = match preview_driver_name(registry_path) {
        Ok(p) => p,
        Err(e) => return (false, false, e),
    };
    if !preview.fingerprint.eq_ignore_ascii_case(fingerprint) {
        return (false, false, "驱动型号校验指纹已变化，请重新预览确认。".to_string());
    }
    let value = if !preview.inf_name.is_empty() {
        format!("@{};{}", preview.inf_name, preview.driver_name)
    } else {
        preview.driver_name.clone()
    };
    if let Err(e) = reg_write_string_hklm(registry_path, "DeviceDesc", &value) {
        return (false, false, e);
    }
    (
        true,
        false,
        format!("已按已安装驱动重建显卡显示名「{}」，重启电脑后生效。", preview.driver_name),
    )
}

/// Native CfgMgr32 PnP device disable+enable (zero PowerShell!), falling back to pnputil /restart-device.
pub fn reload_device_native(instance_id: &str) -> (bool, String) {
    if instance_id.trim().is_empty() {
        return (false, "无法解析设备实例 ID。".to_string());
    }
    if !is_elevated() {
        return (false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let wide = to_wide_null(instance_id.trim());
    let mut dev_inst: u32 = 0;
    let loc = unsafe { CM_Locate_DevNodeW(&mut dev_inst, wide.as_ptr(), 0) };
    if loc == 0 && dev_inst != 0 {
        let dis = unsafe { CM_Disable_DevNode(dev_inst, 0) };
        let ena = unsafe { CM_Enable_DevNode(dev_inst, 0) };
        if dis == 0 && ena == 0 {
            return (true, "显卡已禁用并重新启用。".to_string());
        }
    }
    // Fallback to pnputil.exe (native Windows tool, zero PowerShell)
    let out = Command::new("pnputil.exe")
        .args(["/restart-device", instance_id.trim()])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(0x08000000)
        .output();
    match out {
        Ok(o) if o.status.success() => (true, "显卡已禁用并重新启用。".to_string()),
        Ok(o) => (
            false,
            format!(
                "重载显卡失败：{}",
                String::from_utf8_lossy(&o.stderr).trim()
            ),
        ),
        Err(e) => (false, format!("重载显卡失败：{e}")),
    }
}

pub fn detect_nvidia_from_display_class() -> (bool, String) {
    for sub in reg_enum_subkeys_hklm(DISPLAY_CLASS_PATH) {
        if sub.len() != 4 || !sub.bytes().all(|b| b.is_ascii_digit()) {
            continue;
        }
        let full = format!("{DISPLAY_CLASS_PATH}\\{sub}");
        let provider = reg_read_string_hklm(&full, "ProviderName").unwrap_or_default();
        let desc = reg_read_string_hklm(&full, "DriverDesc").unwrap_or_default();
        let m_id = reg_read_string_hklm(&full, "MatchingDeviceId").unwrap_or_default();
        if provider.to_ascii_lowercase().contains("nvidia")
            || desc.to_ascii_lowercase().contains("nvidia")
            || m_id.to_ascii_lowercase().contains("ven_10de")
        {
            return (
                true,
                if desc.is_empty() {
                    "NVIDIA 显卡".to_string()
                } else {
                    desc
                },
            );
        }
    }
    let _ = Path::new(DISPLAY_CLASS_PATH);
    (false, String::new())
}
