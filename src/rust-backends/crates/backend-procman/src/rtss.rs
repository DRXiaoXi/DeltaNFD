use crate::capabilities::{enumerate_pids, try_identify};
use crate::stores::{read_app_settings_json, settings_str};
use delta_v1_backend_sdk::{
    app_data_root, ensure_admin_only_directory, has_reparse_point_in_chain,
    read_pe_version_and_product, verify_authenticode_signer, verify_path_admin_protected,
    BackendCommandContext, BackendResult, CancelToken,
};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::ffi::c_void;
use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    CloseHandle, FreeLibrary, ERROR_ACCESS_DENIED, ERROR_SUCCESS, HANDLE, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryExW};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
    KEY_WOW64_32KEY, KEY_WOW64_64KEY,
};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const SYNCHRONIZE_ACCESS: u32 = 0x0010_0000;
const STARTF_USESHOWWINDOW: u32 = 0x0000_0001;
const SW_SHOWMINNOACTIVE: u16 = 7;

pub const RTSS_LOCATION_PROTOCOL_VERSION: i32 = 1;
const GAME_PROFILE_FILE: &str = "DeltaForceClient-Win64-Shipping.exe.cfg";
const MAX_PROFILE_BYTES: usize = 256 * 1024;
const PACKAGE_SHA256: &str = "9B084A8CB3E53EC1A673894D0B66E22B16C9FD8785636B020B2D422F3F2A820E";
const PACKAGE_SIZE: u64 = 17_998_383;
const EXECUTABLE_SHA256: &str = "04F4704CED86A68B650BF87156C02E69160E6C049B576661250250BEEABAA5EF";
const EXECUTABLE_SIZE: u64 = 18_078_504;
const RTSS_PUBLISHER: &str = "MICRO-STAR INTERNATIONAL CO., LTD.";
const PACKAGE_URL: &str =
    "https://ftp.nluug.nl/pub/games/PC/guru3d/afterburner/%5BGuru3D%5D-RTSSSetup737Build28314.zip";

const MISSING_INSTALL_MSG: &str =
    "自动查找未找到可用的 RTSS。若已安装，请选择 RTSS 安装目录或 RTSS.exe。";
const MISSING_PROFILES_MSG: &str =
    "已定位 RTSS 主程序，但安装目录缺少 Profiles 文件夹。请先在 RTSS 中保存应用配置，或核对安装是否完整，再刷新；本工具不会创建文件夹。";
const MISSING_GAME_MSG: &str =
    "已找到 Profiles 文件夹，但没有三角洲专用 .cfg。请在 RTSS 中添加 DeltaForceClient-Win64-Shipping.exe 并保存，再刷新。";

#[repr(C)]
struct StartupInfoW {
    cb: u32,
    lp_reserved: *mut u16,
    lp_desktop: *mut u16,
    lp_title: *mut u16,
    dw_x: u32,
    dw_y: u32,
    dw_x_size: u32,
    dw_y_size: u32,
    dw_x_count_chars: u32,
    dw_y_count_chars: u32,
    dw_fill_attribute: u32,
    dw_flags: u32,
    w_show_window: u16,
    cb_reserved2: u16,
    lp_reserved2: *mut u8,
    h_std_input: HANDLE,
    h_std_output: HANDLE,
    h_std_error: HANDLE,
}

#[repr(C)]
struct ProcessInformation {
    h_process: HANDLE,
    h_thread: HANDLE,
    dw_process_id: u32,
    dw_thread_id: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn OpenFileMappingW(desired_access: u32, inherit_handle: i32, name: *const u16) -> HANDLE;
    fn MapViewOfFile(
        mapping: HANDLE,
        desired_access: u32,
        offset_high: u32,
        offset_low: u32,
        bytes_to_map: usize,
    ) -> *const c_void;
    fn UnmapViewOfFile(base_address: *const c_void) -> i32;
    fn OpenMutexW(desired_access: u32, inherit_handle: i32, name: *const u16) -> HANDLE;
    fn GetLastError() -> u32;
    fn GetCurrentProcessId() -> u32;
    fn ProcessIdToSessionId(process_id: u32, session_id: *mut u32) -> i32;
    fn CreateProcessW(
        application_name: *const u16,
        command_line: *mut u16,
        process_attributes: *const c_void,
        thread_attributes: *const c_void,
        inherit_handles: i32,
        creation_flags: u32,
        environment: *const c_void,
        current_directory: *const u16,
        startup_info: *const StartupInfoW,
        process_information: *mut ProcessInformation,
    ) -> i32;
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssManagementSettings {
    pub enabled: bool,
    pub fps: i32,
    pub mode: i32,
}

impl Default for RtssManagementSettings {
    fn default() -> Self {
        Self {
            enabled: false,
            fps: 120,
            mode: 0,
        }
    }
}

impl RtssManagementSettings {
    pub fn is_valid(&self) -> bool {
        (1..=1000).contains(&self.fps) && (0..=3).contains(&self.mode)
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssBackgroundStatus {
    pub settings: RtssManagementSettings,
    pub profile: Option<RtssFrameLimiterStatus>,
    pub message: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct RtssServerIdentity {
    pid: i32,
    start_ticks: i64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct AppliedRtssState {
    server: RtssServerIdentity,
    settings: RtssManagementSettings,
    fingerprint: String,
}

pub fn read_effective_rtss_management(settings: &Value) -> RtssManagementSettings {
    let override_dir = settings
        .get("RtssDirectoryOverride")
        .or_else(|| settings.get("rtssDirectoryOverride"))
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    let obj = if override_dir.is_empty() {
        settings
            .get("RtssManagement")
            .or_else(|| settings.get("rtssManagement"))
    } else {
        settings
            .get("RtssManualManagement")
            .or_else(|| settings.get("rtssManualManagement"))
    };
    let Some(m) = obj.and_then(Value::as_object) else {
        return RtssManagementSettings::default();
    };
    let enabled = m
        .get("Enabled")
        .or_else(|| m.get("enabled"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let fps = m
        .get("Fps")
        .or_else(|| m.get("fps"))
        .and_then(Value::as_i64)
        .unwrap_or(120) as i32;
    let mode = match m.get("Mode").or_else(|| m.get("mode")) {
        None | Some(Value::Null) => 0,
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1) as i32,
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "async" | "0" => 0,
            "frontedgesync" | "1" => 1,
            "backedgesync" | "2" => 2,
            "nvidiareflex" | "3" => 3,
            _ => -1,
        },
        _ => -1,
    };
    RtssManagementSettings { enabled, fps, mode }
}

pub fn has_original_backup_in(root: &Path) -> bool {
    let dir = root.join("rtss-profile-backups");
    let Ok(rd) = std::fs::read_dir(&dir) else {
        return false;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if p.is_file()
            && p.extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("bak"))
        {
            return true;
        }
    }
    false
}

fn has_original_backup() -> bool {
    has_original_backup_in(&app_data_root())
}

fn is_offline_mode_blocking_in(root: &Path) -> bool {
    let path = root.join("offline-mode.json");
    let bytes = match std::fs::read(&path) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return false,
        Err(_) => return true, // fail-closed if unreadable
    };
    let Ok(val) =
        serde_json::from_slice::<Value>(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
    else {
        return true; // fail-closed if corrupt
    };
    let Some(obj) = val.as_object() else {
        return true;
    };
    let flag = |k1: &str, k2: &str| {
        obj.get(k1)
            .or_else(|| obj.get(k2))
            .and_then(Value::as_bool)
            .unwrap_or(false)
    };
    let enabled = flag("OfflineModeEnabled", "offlineModeEnabled");
    let cancel_req = flag("CancelRequested", "cancelRequested");
    let explicit_blocks = flag("BlocksNormalAutomation", "blocksNormalAutomation");
    let has_saved_prefs = obj
        .get("SavedPreferences")
        .or_else(|| obj.get("savedPreferences"))
        .is_some_and(|v| !v.is_null());
    let has_changes = obj
        .get("CpuSetChanges")
        .or_else(|| obj.get("cpuSetChanges"))
        .and_then(Value::as_array)
        .is_some_and(|a| !a.is_empty());
    let has_helper_pid = obj
        .get("HelperProcessId")
        .or_else(|| obj.get("helperProcessId"))
        .is_some_and(|v| !v.is_null());
    let status = obj
        .get("Status")
        .or_else(|| obj.get("status"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let status_blocks = match status {
        "" => true,
        s if s.eq_ignore_ascii_case("Off")
            || s.eq_ignore_ascii_case("Ready")
            || s.eq_ignore_ascii_case("Kept") =>
        {
            false
        }
        _ => true, // Preparing, WaitingForGame, Applying, RestorePending, Failed, or unknown
    };
    enabled
        || cancel_req
        || explicit_blocks
        || has_saved_prefs
        || has_changes
        || has_helper_pid
        || status_blocks
}

pub(crate) fn is_offline_mode_blocking() -> bool {
    is_offline_mode_blocking_in(&app_data_root())
}

fn is_deployment_mutex_present() -> bool {
    let name = to_wide(r"Local\DeltaNFD_7A3E9C4D_Deployment");
    let h = unsafe { OpenMutexW(SYNCHRONIZE_ACCESS, 0, name.as_ptr()) };
    if !h.is_null() {
        unsafe {
            CloseHandle(h);
        }
        return true;
    }
    unsafe { GetLastError() == ERROR_ACCESS_DENIED }
}

fn procman_unconfirmed_exists() -> bool {
    app_data_root()
        .join("official-backend-unconfirmed")
        .join("procman.json")
        .exists()
}

fn current_session_id() -> Option<u32> {
    let mut sid = 0u32;
    let ok = unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut sid) };
    if ok != 0 {
        Some(sid)
    } else {
        None
    }
}

fn process_session_id(pid: i32) -> Option<u32> {
    if pid <= 0 {
        return None;
    }
    let mut sid = 0u32;
    let ok = unsafe { ProcessIdToSessionId(pid as u32, &mut sid) };
    if ok != 0 {
        Some(sid)
    } else {
        None
    }
}

fn find_rtss_server(dir: &Path) -> Result<Option<RtssServerIdentity>, String> {
    let target_exe = dir.join("RTSS.exe").to_string_lossy().to_ascii_lowercase();
    let my_session = current_session_id();
    let mut found: Option<RtssServerIdentity> = None;
    for pid in enumerate_pids() {
        if let Some(ms) = my_session {
            if process_session_id(pid) != Some(ms) {
                continue;
            }
        }
        let Some(id) = try_identify(pid) else {
            continue;
        };
        let is_rtss = Path::new(&id.executable_path)
            .file_name()
            .and_then(|s| s.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("RTSS.exe"));
        if !is_rtss {
            continue;
        }
        if !id.executable_path.to_ascii_lowercase().eq(&target_exe) || found.is_some() {
            return Err("当前会话有另一位置或多个 RTSS 进程；请仅保留所选安装后再保存或托管。".to_string());
        }
        found = Some(RtssServerIdentity {
            pid: id.pid,
            start_ticks: id.start_time_utc_ticks,
        });
    }
    Ok(found)
}

fn start_rtss_minimized(dir: &Path) -> Result<(), String> {
    verify_path_admin_protected(dir)
        .map_err(|e| format!("RTSS 目录未受管理员保护，已拒绝高权限启动：{e}"))?;
    let exe = dir.join("RTSS.exe");
    let dll = dir.join("RTSSHooks64.dll");
    verify_rtss_main_exe(&exe)?;
    verify_msi_authenticode(&dll)
        .map_err(|e| format!("RTSS SDK 库签名未通过核验，已拒绝启动：{e}"))?;
    if find_rtss_server(dir)?.is_some() {
        return Err("RTSS 进程状态已变化，已跳过重复启动，请刷新。".to_string());
    }
    let app_w = to_wide(&exe.to_string_lossy());
    let mut cmd_w = to_wide(&format!("\"{}\"", exe.to_string_lossy()));
    let dir_w = to_wide(&dir.to_string_lossy());
    let mut si: StartupInfoW = unsafe { std::mem::zeroed() };
    si.cb = std::mem::size_of::<StartupInfoW>() as u32;
    si.dw_flags = STARTF_USESHOWWINDOW;
    si.w_show_window = SW_SHOWMINNOACTIVE;
    let mut pi: ProcessInformation = unsafe { std::mem::zeroed() };
    let ok = unsafe {
        CreateProcessW(
            app_w.as_ptr(),
            cmd_w.as_mut_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            0,
            0,
            std::ptr::null(),
            dir_w.as_ptr(),
            &si,
            &mut pi,
        )
    };
    if ok == 0 {
        return Err(format!(
            "RTSS 后台进程未能启动（Win32 错误 {}）。",
            unsafe { GetLastError() }
        ));
    }
    unsafe {
        if !pi.h_thread.is_null() {
            CloseHandle(pi.h_thread);
        }
        if !pi.h_process.is_null() {
            CloseHandle(pi.h_process);
        }
    }
    Ok(())
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssInstallerStatus {
    pub installation_detected: bool,
    pub detection_complete: bool,
    pub package_ready: bool,
    pub restart_required: bool,
    pub version: String,
    pub message: String,
}

impl Default for RtssInstallerStatus {
    fn default() -> Self {
        Self {
            installation_detected: false,
            detection_complete: false,
            package_ready: false,
            restart_required: false,
            version: "7.3.7".to_string(),
            message: String::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssFrameLimiterStatus {
    pub location_protocol_version: i32,
    pub resolved_directory: String,
    pub installer: RtssInstallerStatus,
    pub version: String,
    pub message: String,
    pub fingerprint: String,
    pub fps: Option<i32>,
    pub mode: Option<i32>,
    pub has_limit: bool,
    pub has_original_backup: bool,
    pub recovery_pending: bool,
    pub management_needs_sync: bool,
    pub management_message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssLocationProbe {
    pub protocol_version: i32,
    pub verified: bool,
    pub directory: String,
    pub message: String,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RtssFrameLimiterChange {
    pub fps: i32,
    #[serde(default, deserialize_with = "de_opt_rtss_mode")]
    pub mode: Option<i32>,
    pub fingerprint: String,
}

fn de_opt_rtss_mode<'de, D>(de: D) -> Result<Option<i32>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let val: Option<serde_json::Value> = Option::deserialize(de)?;
    match val {
        None | Some(serde_json::Value::Null) => Ok(None),
        Some(serde_json::Value::Number(n)) => Ok(n.as_i64().map(|x| x as i32)),
        Some(serde_json::Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "async" | "0" => Ok(Some(0)),
            "frontedgesync" | "1" => Ok(Some(1)),
            "backedgesync" | "2" => Ok(Some(2)),
            "nvidiareflex" | "3" => Ok(Some(3)),
            _ => Ok(Some(-1)),
        },
        _ => Ok(Some(-1)),
    }
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn is_isolated_test() -> bool {
    std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some()
}

pub fn is_elevated() -> bool {
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
        return false;
    }
    let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
    let mut len = 0u32;
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenElevation,
            &mut elev as *mut _ as *mut c_void,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut len,
        )
    };
    unsafe {
        CloseHandle(token);
    }
    ok != 0 && elev.TokenIsElevated != 0
}

fn verify_msi_authenticode(path: &Path) -> Result<(), String> {
    if has_reparse_point_in_chain(path) {
        return Err("路径包含符号链接或目录联接。".to_string());
    }
    let signer = verify_authenticode_signer(path)?;
    if !signer.trim().eq_ignore_ascii_case(RTSS_PUBLISHER) {
        return Err(format!(
            "签名发布者不匹配（期望 {RTSS_PUBLISHER}，实际 {signer}）。"
        ));
    }
    Ok(())
}

fn verify_rtss_main_exe(exe: &Path) -> Result<String, String> {
    verify_msi_authenticode(exe)?;
    let (ver, product) = read_pe_version_and_product(exe)?;
    if !product.eq_ignore_ascii_case("RTSS") {
        return Err(format!("文件 ProductName 不匹配（实际：{product}）。"));
    }
    if (ver.0, ver.1, ver.2) < (7, 3, 5) {
        return Err(format!(
            "RTSS 版本过低（{}.{}.{}.{}，要求 ≥ 7.3.5）。",
            ver.0, ver.1, ver.2, ver.3
        ));
    }
    Ok(format!("{}.{}.{}.{}", ver.0, ver.1, ver.2, ver.3))
}

fn read_hklm_multi_sz(subkey: &str, value_name: &str) -> Result<Option<Vec<String>>, String> {
    let sub_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub_w.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("无法读取注册表键（Win32 {st}）"));
    }
    let mut kind = 0u32;
    let mut size = 0u32;
    let r = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            std::ptr::null_mut(),
            &mut size,
        )
    };
    if r == 2 {
        unsafe { RegCloseKey(hkey) };
        return Ok(None);
    }
    if r != ERROR_SUCCESS {
        unsafe { RegCloseKey(hkey) };
        return Err(format!("读取待重启文件操作失败（Win32 {r}）"));
    }
    if kind != 7 {
        unsafe { RegCloseKey(hkey) };
        return Err("Windows 的待重启文件操作格式无法识别。".to_string());
    }
    if size == 0 {
        unsafe { RegCloseKey(hkey) };
        return Ok(Some(Vec::new()));
    }
    let mut buf = vec![0u8; size as usize];
    let r2 = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            buf.as_mut_ptr(),
            &mut size,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if r2 != ERROR_SUCCESS {
        return Err(format!("读取待重启文件操作内容失败（Win32 {r2}）"));
    }
    let u16s: Vec<u16> = buf[..(size as usize).min(buf.len())]
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let out: Vec<String> = u16s
        .split(|&c| c == 0)
        .filter(|s| !s.is_empty())
        .map(String::from_utf16_lossy)
        .collect();
    Ok(Some(out))
}

fn is_rtss_installer_running() -> bool {
    for pid in enumerate_pids() {
        if let Some(id) = try_identify(pid) {
            let fname = Path::new(&id.executable_path)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("");
            if fname.eq_ignore_ascii_case("RTSSSetup737.exe")
                || fname.eq_ignore_ascii_case("RTSSSetup.exe")
            {
                return true;
            }
        }
    }
    false
}

fn has_pending_rtss_file_rename() -> Result<bool, String> {
    let mut dirs: Vec<String> = Vec::new();
    for env_key in ["ProgramFiles(x86)", "ProgramFiles"] {
        if let Ok(pf) = std::env::var(env_key) {
            dirs.push(
                PathBuf::from(pf)
                    .join("RivaTuner Statistics Server")
                    .to_string_lossy()
                    .to_ascii_lowercase(),
            );
        }
    }
    for name in ["PendingFileRenameOperations", "PendingFileRenameOperations2"] {
        if let Some(entries) = read_hklm_multi_sz(
            r"SYSTEM\CurrentControlSet\Control\Session Manager",
            name,
        )? {
            for entry in entries {
                let mut p = entry.as_str();
                if let Some(rest) = p.strip_prefix("*1") {
                    p = rest;
                } else {
                    p = p.trim_start_matches('!');
                }
                if let Some(rest) = p.strip_prefix(r"\??\") {
                    p = rest;
                }
                let low = p.to_ascii_lowercase();
                if dirs
                    .iter()
                    .any(|d| low == *d || low.starts_with(&format!("{d}\\")))
                {
                    return Ok(true);
                }
            }
        }
    }
    Ok(false)
}

fn read_hklm_string(subkey: &str, value_name: &str, wow64_flag: u32) -> Option<String> {
    let sub_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub_w.as_ptr(),
            0,
            KEY_READ | wow64_flag,
            &mut hkey,
        )
    };
    if st != ERROR_SUCCESS {
        return None;
    }
    let mut kind = 0u32;
    let mut size = 0u32;
    let r = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            std::ptr::null_mut(),
            &mut size,
        )
    };
    if r != ERROR_SUCCESS || size == 0 {
        unsafe {
            RegCloseKey(hkey);
        }
        return None;
    }
    let mut buf = vec![0u8; size as usize];
    let r2 = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            buf.as_mut_ptr(),
            &mut size,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if r2 != ERROR_SUCCESS {
        return None;
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Some(String::from_utf16_lossy(&u16s[..end]))
}

pub fn has_ready_rtss_shared_memory() -> bool {
    let name = to_wide("RTSSSharedMemoryV2");
    let h = unsafe { OpenFileMappingW(4 /* FILE_MAP_READ */, 0, name.as_ptr()) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return false;
    }
    let ptr = unsafe { MapViewOfFile(h, 4, 0, 0, 8) };
    let ok = if !ptr.is_null() {
        let sig = unsafe { *(ptr as *const u32) };
        let ver = unsafe { *((ptr as *const u32).add(1)) };
        unsafe {
            UnmapViewOfFile(ptr);
        }
        sig == 0x5254_5353 && ver >= 0x0002_0000
    } else {
        false
    };
    unsafe {
        CloseHandle(h);
    }
    ok
}

fn discover_rtss_directory() -> Result<Option<(PathBuf, bool)>, String> {
    if is_isolated_test() {
        return Ok(None);
    }
    let settings = read_app_settings_json();
    let override_dir = settings_str(&settings, "RtssDirectoryOverride").trim();
    if !override_dir.is_empty() {
        let p = PathBuf::from(override_dir);
        if p.join("RTSS.exe").is_file() {
            return Ok(Some((p, true)));
        }
        return Err("已指定的 RTSS 位置未通过核验；请重新选择或切回自动查找。".to_string());
    }

    let mut candidates: Vec<PathBuf> = Vec::new();
    for flag in [KEY_WOW64_32KEY, KEY_WOW64_64KEY] {
        if let Some(d) = read_hklm_string(r"Software\Unwinder\RTSS", "InstallDir", flag) {
            if !d.is_empty() {
                candidates.push(PathBuf::from(d));
            }
        }
        if let Some(exe) = read_hklm_string(r"Software\Unwinder\RTSS", "InstallPath", flag) {
            if let Some(parent) = Path::new(&exe).parent() {
                candidates.push(parent.to_path_buf());
            }
        }
    }
    for env_key in ["ProgramFiles(x86)", "ProgramFiles"] {
        if let Ok(pf) = std::env::var(env_key) {
            candidates.push(PathBuf::from(pf).join("RivaTuner Statistics Server"));
        }
    }

    let mut found: Vec<PathBuf> = Vec::new();
    for dir in candidates {
        if !dir.join("RTSS.exe").is_file() {
            continue;
        }
        let norm = dir.to_string_lossy().to_ascii_lowercase();
        if !found
            .iter()
            .any(|f| f.to_string_lossy().to_ascii_lowercase() == norm)
        {
            found.push(dir);
        }
    }
    match found.len() {
        0 => Ok(None),
        1 => Ok(Some((found.into_iter().next().unwrap(), false))),
        _ => Err("找到多套 RTSS 安装，请手动选择要使用的安装目录或 RTSS.exe。".to_string()),
    }
}

struct ParsedProfile {
    has_limit: bool,
    fps: Option<i32>,
    mode: Option<i32>,
    limit_label: String,
}

fn parse_profile_bytes(bytes: &[u8]) -> Result<ParsedProfile, String> {
    if bytes.is_empty() || bytes.len() > MAX_PROFILE_BYTES {
        return Err("RTSS 配置为空或超过安全读取上限。".to_string());
    }
    let text = if bytes.starts_with(&[0xFF, 0xFE]) {
        let u16s: Vec<u16> = bytes[2..]
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        String::from_utf16_lossy(&u16s)
    } else if bytes.starts_with(&[0xFE, 0xFF]) {
        let u16s: Vec<u16> = bytes[2..]
            .chunks_exact(2)
            .map(|c| u16::from_be_bytes([c[0], c[1]]))
            .collect();
        String::from_utf16_lossy(&u16s)
    } else if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        String::from_utf8_lossy(&bytes[3..]).into_owned()
    } else {
        bytes.iter().map(|&b| b as char).collect()
    };

    let mut in_framerate = false;
    let mut vals: HashMap<String, i32> = HashMap::new();
    for line in text.lines() {
        let trimmed = line.trim();
        if trimmed.starts_with('[') && trimmed.ends_with(']') {
            let sec = trimmed[1..trimmed.len() - 1].trim();
            in_framerate = sec.eq_ignore_ascii_case("Framerate");
            continue;
        }
        if !in_framerate {
            continue;
        }
        if let Some((k, v)) = line.split_once('=') {
            let key = k.trim().to_ascii_lowercase();
            if matches!(
                key.as_str(),
                "limit" | "limitdenominator" | "limittime" | "synclimiter"
            ) {
                if let Ok(parsed) = v.trim().parse::<i32>() {
                    vals.insert(key, parsed);
                }
            }
        }
    }
    let limit = *vals.get("limit").unwrap_or(&0);
    let denom = *vals.get("limitdenominator").unwrap_or(&1);
    let limit_time = *vals.get("limittime").unwrap_or(&0);
    let mode = vals.get("synclimiter").copied().filter(|&m| (0..=3).contains(&m));
    let has_limit = limit != 0 || limit_time != 0;
    let fps = if limit_time == 0 && denom > 0 && limit % denom == 0 {
        Some(limit / denom)
    } else {
        None
    };
    let limit_label = if limit_time > 0 {
        "使用帧时间上限".to_string()
    } else if limit == 0 {
        "已关闭上限".to_string()
    } else {
        format!("{} FPS", (limit as f64) / (denom.max(1) as f64))
    };
    Ok(ParsedProfile {
        has_limit,
        fps,
        mode,
        limit_label,
    })
}

fn split_bytes_lines(body: &[u8]) -> (Vec<(Vec<u8>, &'static [u8])>, &'static [u8]) {
    let default_eol: &'static [u8] = if body.windows(2).any(|w| w == b"\r\n") {
        b"\r\n"
    } else {
        b"\n"
    };
    let mut out = Vec::new();
    let mut start = 0usize;
    let mut i = 0usize;
    while i < body.len() {
        if body[i] == b'\r' && i + 1 < body.len() && body[i + 1] == b'\n' {
            out.push((body[start..i].to_vec(), b"\r\n".as_slice()));
            i += 2;
            start = i;
        } else if body[i] == b'\n' {
            out.push((body[start..i].to_vec(), b"\n".as_slice()));
            i += 1;
            start = i;
        } else {
            i += 1;
        }
    }
    if start < body.len() || out.is_empty() {
        out.push((body[start..].to_vec(), b"".as_slice()));
    }
    (out, default_eol)
}

fn trim_ascii_bytes(mut s: &[u8]) -> &[u8] {
    while let Some(&b) = s.first() {
        if matches!(b, b' ' | b'\t' | b'\r') {
            s = &s[1..];
        } else {
            break;
        }
    }
    while let Some(&b) = s.last() {
        if matches!(b, b' ' | b'\t' | b'\r') {
            s = &s[..s.len() - 1];
        } else {
            break;
        }
    }
    s
}

fn rewrite_ascii_ini_bytes(body: &[u8], fps: i32, mode: Option<i32>) -> Vec<u8> {
    let (mut lines, default_eol) = split_bytes_lines(body);
    let mut in_framerate = false;
    let mut has_section = false;
    let mut sec_end = lines.len();
    let mut set_limit = false;
    let mut set_denom = false;
    let mut set_time = false;
    let mut set_sync = false;

    for idx in 0..lines.len() {
        let trimmed = trim_ascii_bytes(&lines[idx].0);
        if trimmed.starts_with(b"[") && trimmed.ends_with(b"]") {
            if in_framerate {
                sec_end = idx;
            }
            let inner = trim_ascii_bytes(&trimmed[1..trimmed.len() - 1]);
            in_framerate = inner.eq_ignore_ascii_case(b"Framerate");
            if in_framerate {
                has_section = true;
            }
            continue;
        }
        if !in_framerate {
            continue;
        }
        if let Some(eq) = lines[idx].0.iter().position(|&b| b == b'=') {
            let key = trim_ascii_bytes(&lines[idx].0[..eq]);
            let replacement: Option<String> = if key.eq_ignore_ascii_case(b"limit") {
                set_limit = true;
                Some(fps.to_string())
            } else if key.eq_ignore_ascii_case(b"limitdenominator") {
                set_denom = true;
                Some("1".to_string())
            } else if key.eq_ignore_ascii_case(b"limittime") {
                set_time = true;
                Some("0".to_string())
            } else if key.eq_ignore_ascii_case(b"synclimiter") {
                mode.map(|m| {
                    set_sync = true;
                    m.to_string()
                })
            } else {
                None
            };
            if let Some(val_str) = replacement {
                let mut rebuilt = lines[idx].0[..=eq].to_vec();
                rebuilt.extend_from_slice(val_str.as_bytes());
                lines[idx].0 = rebuilt;
            }
        }
    }

    let mut additions: Vec<Vec<u8>> = Vec::new();
    if !has_section {
        additions.push(b"[Framerate]".to_vec());
    }
    if !set_limit {
        additions.push(format!("Limit={fps}").into_bytes());
    }
    if !set_denom {
        additions.push(b"LimitDenominator=1".to_vec());
    }
    if !set_time {
        additions.push(b"LimitTime=0".to_vec());
    }
    if let Some(m) = mode {
        if !set_sync {
            additions.push(format!("SyncLimiter={m}").into_bytes());
        }
    }
    if !additions.is_empty() {
        // Ensure a trailing newline exists before appending at EOF when last line had no EOL.
        if sec_end == lines.len() && !lines.is_empty() {
            let last = lines.len() - 1;
            if lines[last].0.is_empty() && lines[last].1.is_empty() {
                // Insert before trailing empty EOF sentinel so we keep final newline clean.
                sec_end = last;
            } else if lines[last].1.is_empty() {
                lines[last].1 = default_eol;
            }
        }
        for (offset, add) in additions.into_iter().enumerate() {
            lines.insert(sec_end + offset, (add, default_eol));
        }
    }

    let mut out = Vec::with_capacity(body.len() + 64);
    for (content, eol) in lines {
        out.extend_from_slice(&content);
        out.extend_from_slice(eol);
    }
    out
}

fn rewrite_utf16_ini(units: &[u16], fps: i32, mode: Option<i32>) -> Vec<u16> {
    const CR: u16 = b'\r' as u16;
    const LF: u16 = b'\n' as u16;
    let crlf: &[u16] = &[CR, LF];
    let lf: &[u16] = &[LF];
    let empty: &[u16] = &[];
    let default_eol: &[u16] = if units.windows(2).any(|w| w == crlf) {
        crlf
    } else {
        lf
    };

    let mut lines: Vec<(Vec<u16>, &'static [u16])> = Vec::new();
    let mut start = 0usize;
    let mut i = 0usize;
    while i < units.len() {
        if units[i] == CR && i + 1 < units.len() && units[i + 1] == LF {
            lines.push((units[start..i].to_vec(), &[CR, LF]));
            i += 2;
            start = i;
        } else if units[i] == LF {
            lines.push((units[start..i].to_vec(), &[LF]));
            i += 1;
            start = i;
        } else {
            i += 1;
        }
    }
    if start < units.len() || lines.is_empty() {
        lines.push((units[start..].to_vec(), empty));
    }

    fn trim_u16(mut s: &[u16]) -> &[u16] {
        const CR: u16 = b'\r' as u16;
        while let Some(&u) = s.first() {
            if u == b' ' as u16 || u == b'\t' as u16 || u == CR {
                s = &s[1..];
            } else {
                break;
            }
        }
        while let Some(&u) = s.last() {
            if u == b' ' as u16 || u == b'\t' as u16 || u == CR {
                s = &s[..s.len() - 1];
            } else {
                break;
            }
        }
        s
    }
    let eq_ascii_u16 = |s: &[u16], target: &[u8]| -> bool {
        s.len() == target.len()
            && s.iter()
                .zip(target.iter())
                .all(|(&u, &b)| u <= 0x7F && (u as u8).eq_ignore_ascii_case(&b))
    };

    let mut in_framerate = false;
    let mut has_section = false;
    let mut sec_end = lines.len();
    let mut set_limit = false;
    let mut set_denom = false;
    let mut set_time = false;
    let mut set_sync = false;

    for idx in 0..lines.len() {
        let trimmed = trim_u16(&lines[idx].0);
        if trimmed.first() == Some(&(b'[' as u16)) && trimmed.last() == Some(&(b']' as u16)) && trimmed.len() >= 2 {
            if in_framerate {
                sec_end = idx;
            }
            let inner = trim_u16(&trimmed[1..trimmed.len() - 1]);
            in_framerate = eq_ascii_u16(inner, b"Framerate");
            if in_framerate {
                has_section = true;
            }
            continue;
        }
        if !in_framerate {
            continue;
        }
        if let Some(eq) = lines[idx].0.iter().position(|&u| u == b'=' as u16) {
            let key = trim_u16(&lines[idx].0[..eq]);
            let replacement: Option<String> = if eq_ascii_u16(key, b"limit") {
                set_limit = true;
                Some(fps.to_string())
            } else if eq_ascii_u16(key, b"limitdenominator") {
                set_denom = true;
                Some("1".to_string())
            } else if eq_ascii_u16(key, b"limittime") {
                set_time = true;
                Some("0".to_string())
            } else if eq_ascii_u16(key, b"synclimiter") {
                mode.map(|m| {
                    set_sync = true;
                    m.to_string()
                })
            } else {
                None
            };
            if let Some(val_str) = replacement {
                let mut rebuilt = lines[idx].0[..=eq].to_vec();
                rebuilt.extend(val_str.encode_utf16());
                lines[idx].0 = rebuilt;
            }
        }
    }

    let mut additions: Vec<Vec<u16>> = Vec::new();
    if !has_section {
        additions.push("[Framerate]".encode_utf16().collect());
    }
    if !set_limit {
        additions.push(format!("Limit={fps}").encode_utf16().collect());
    }
    if !set_denom {
        additions.push("LimitDenominator=1".encode_utf16().collect());
    }
    if !set_time {
        additions.push("LimitTime=0".encode_utf16().collect());
    }
    if let Some(m) = mode {
        if !set_sync {
            additions.push(format!("SyncLimiter={m}").encode_utf16().collect());
        }
    }
    if !additions.is_empty() {
        let eol_static: &'static [u16] = if default_eol == crlf { &[CR, LF] } else { &[LF] };
        if sec_end == lines.len() && !lines.is_empty() {
            let last = lines.len() - 1;
            if lines[last].0.is_empty() && lines[last].1.is_empty() {
                sec_end = last;
            } else if lines[last].1.is_empty() {
                lines[last].1 = eol_static;
            }
        }
        for (offset, add) in additions.into_iter().enumerate() {
            lines.insert(sec_end + offset, (add, eol_static));
        }
    }

    let mut out = Vec::with_capacity(units.len() + 64);
    for (content, eol) in lines {
        out.extend_from_slice(&content);
        out.extend_from_slice(eol);
    }
    out
}

fn update_profile_bytes(bytes: &[u8], fps: i32, mode: Option<i32>) -> Result<Vec<u8>, String> {
    if bytes.starts_with(&[0xFF, 0xFE]) {
        if (bytes.len() - 2) % 2 != 0 {
            return Err("RTSS UTF-16LE 配置文件字节长度异常。".to_string());
        }
        let u16s: Vec<u16> = bytes[2..]
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        let rewritten = rewrite_utf16_ini(&u16s, fps, mode);
        let mut out = Vec::with_capacity(2 + rewritten.len() * 2);
        out.extend_from_slice(&[0xFF, 0xFE]);
        for u in rewritten {
            out.extend_from_slice(&u.to_le_bytes());
        }
        Ok(out)
    } else if bytes.starts_with(&[0xFE, 0xFF]) {
        if (bytes.len() - 2) % 2 != 0 {
            return Err("RTSS UTF-16BE 配置文件字节长度异常。".to_string());
        }
        let u16s: Vec<u16> = bytes[2..]
            .chunks_exact(2)
            .map(|c| u16::from_be_bytes([c[0], c[1]]))
            .collect();
        let rewritten = rewrite_utf16_ini(&u16s, fps, mode);
        let mut out = Vec::with_capacity(2 + rewritten.len() * 2);
        out.extend_from_slice(&[0xFE, 0xFF]);
        for u in rewritten {
            out.extend_from_slice(&u.to_be_bytes());
        }
        Ok(out)
    } else if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        let rewritten = rewrite_ascii_ini_bytes(&bytes[3..], fps, mode);
        let mut out = Vec::with_capacity(3 + rewritten.len());
        out.extend_from_slice(&[0xEF, 0xBB, 0xBF]);
        out.extend_from_slice(&rewritten);
        Ok(out)
    } else {
        Ok(rewrite_ascii_ini_bytes(bytes, fps, mode))
    }
}

fn compute_profile_fingerprint(profile_path: &Path, manual: bool, bytes: &[u8]) -> String {
    let mut hasher = Sha256::new();
    hasher.update(profile_path.to_string_lossy().to_uppercase().as_bytes());
    hasher.update(b"\0");
    hasher.update(if manual { b"manual\0".as_slice() } else { b"automatic\0".as_slice() });
    hasher.update(bytes);
    hex_upper(&hasher.finalize())
}

fn hex_upper(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02X}");
    }
    out
}

pub fn read_installer_status() -> RtssInstallerStatus {
    if is_isolated_test() {
        return RtssInstallerStatus {
            detection_complete: false,
            message: "隔离后端测试中不读取真实 RTSS 安装状态或缓存。".to_string(),
            ..Default::default()
        };
    }
    if !is_elevated() {
        return RtssInstallerStatus {
            detection_complete: false,
            message: "读取和验证管理员保护的 RTSS 安装状态需要管理员后端；为保护现有配置，暂不提供安装操作。".to_string(),
            ..Default::default()
        };
    }
    match discover_rtss_directory() {
        Ok(Some(_)) => RtssInstallerStatus {
            installation_detected: true,
            detection_complete: true,
            message: "已检测到现有 RTSS，无需重复安装。".to_string(),
            ..Default::default()
        },
        Err(e) => RtssInstallerStatus {
            installation_detected: true,
            detection_complete: false,
            message: format!("RTSS 安装状态读取失败，已禁止重复安装：{e}"),
            ..Default::default()
        },
        Ok(None) => {
            if is_rtss_installer_running() {
                return RtssInstallerStatus {
                    installation_detected: true,
                    detection_complete: true,
                    message: "检测到 RTSS 安装器正在运行，已禁止重复安装。".to_string(),
                    ..Default::default()
                };
            }
            match has_pending_rtss_file_rename() {
                Err(e) => {
                    return RtssInstallerStatus {
                        installation_detected: true,
                        detection_complete: false,
                        message: format!("RTSS 安装状态读取失败，已禁止重复安装：{e}"),
                        ..Default::default()
                    };
                }
                Ok(true) => {
                    return RtssInstallerStatus {
                        installation_detected: false,
                        detection_complete: true,
                        package_ready: false,
                        restart_required: true,
                        version: "7.3.7".to_string(),
                        message: "Windows 正等待重启清理 RTSS 残留文件，请重启后再安装。".to_string(),
                    };
                }
                Ok(false) => {}
            }
            let pkg = installer_cache_dir().join("RTSS-7.3.7-verified.zip");
            let ready = verify_package_file(&pkg);
            RtssInstallerStatus {
                installation_detected: false,
                detection_complete: true,
                package_ready: ready,
                restart_required: false,
                version: "7.3.7".to_string(),
                message: if ready {
                    "RTSS 7.3.7 安装包已通过校验，可以静默安装。".to_string()
                } else {
                    "RTSS 未安装。点击「静默安装 RTSS」可自动下载、校验并安装。".to_string()
                },
            }
        }
    }
}

fn installer_cache_dir() -> PathBuf {
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(base).join("DeltaNFD RTSS Installer")
}

fn verify_sha256_and_size(path: &Path, expected_size: u64, expected_sha_upper: &str) -> bool {
    if has_reparse_point_in_chain(path) {
        return false;
    }
    let Ok(meta) = std::fs::metadata(path) else {
        return false;
    };
    if meta.len() != expected_size {
        return false;
    }
    let Ok(bytes) = std::fs::read(path) else {
        return false;
    };
    let mut h = Sha256::new();
    h.update(&bytes);
    hex_upper(&h.finalize()) == expected_sha_upper
}

fn verify_package_file(path: &Path) -> bool {
    verify_sha256_and_size(path, PACKAGE_SIZE, PACKAGE_SHA256)
}

fn verify_installer_exe_file(path: &Path) -> Result<(), String> {
    if !verify_sha256_and_size(path, EXECUTABLE_SIZE, EXECUTABLE_SHA256) {
        return Err("RTSS 安装器大小或 SHA-256 校验未通过。".to_string());
    }
    verify_msi_authenticode(path)
}

pub fn read_rtss_status(bg: &RtssBackgroundManager) -> RtssFrameLimiterStatus {
    let applied = bg.applied_snapshot();
    read_rtss_status_with_applied(applied.as_ref())
}

fn read_rtss_status_with_applied(applied: Option<&AppliedRtssState>) -> RtssFrameLimiterStatus {
    let installer = read_installer_status();
    let has_backup = has_original_backup();
    let discovered = match discover_rtss_directory() {
        Ok(d) => d,
        Err(msg) => {
            return RtssFrameLimiterStatus {
                location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
                resolved_directory: String::new(),
                installer,
                version: String::new(),
                message: msg,
                fingerprint: String::new(),
                fps: None,
                mode: None,
                has_limit: false,
                has_original_backup: has_backup,
                recovery_pending: false,
                management_needs_sync: false,
                management_message: String::new(),
            };
        }
    };
    let Some((dir, manual)) = discovered else {
        return RtssFrameLimiterStatus {
            location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            resolved_directory: String::new(),
            installer,
            version: String::new(),
            message: MISSING_INSTALL_MSG.to_string(),
            fingerprint: String::new(),
            fps: None,
            mode: None,
            has_limit: false,
            has_original_backup: has_backup,
            recovery_pending: false,
            management_needs_sync: false,
            management_message: String::new(),
        };
    };

    let version_str = match verify_rtss_main_exe(&dir.join("RTSS.exe")) {
        Ok(v) => v,
        Err(e) => {
            return RtssFrameLimiterStatus {
                location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
                resolved_directory: dir.to_string_lossy().into_owned(),
                installer,
                version: String::new(),
                message: format!("RTSS 主程序核验失败：{e}"),
                fingerprint: String::new(),
                fps: None,
                mode: None,
                has_limit: false,
                has_original_backup: has_backup,
                recovery_pending: false,
                management_needs_sync: false,
                management_message: String::new(),
            };
        }
    };

    let profiles = dir.join("Profiles");
    if !profiles.is_dir() {
        return RtssFrameLimiterStatus {
            location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            resolved_directory: dir.to_string_lossy().into_owned(),
            installer,
            version: version_str,
            message: MISSING_PROFILES_MSG.to_string(),
            fingerprint: String::new(),
            fps: None,
            mode: None,
            has_limit: false,
            has_original_backup: has_backup,
            recovery_pending: false,
            management_needs_sync: false,
            management_message: String::new(),
        };
    }

    let profile_path = profiles.join(GAME_PROFILE_FILE);
    let Ok(bytes) = std::fs::read(&profile_path) else {
        return RtssFrameLimiterStatus {
            location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            resolved_directory: dir.to_string_lossy().into_owned(),
            installer,
            version: version_str,
            message: MISSING_GAME_MSG.to_string(),
            fingerprint: String::new(),
            fps: None,
            mode: None,
            has_limit: false,
            has_original_backup: has_backup,
            recovery_pending: false,
            management_needs_sync: false,
            management_message: String::new(),
        };
    };

    let parsed = match parse_profile_bytes(&bytes) {
        Ok(p) => p,
        Err(msg) => {
            return RtssFrameLimiterStatus {
                location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
                resolved_directory: dir.to_string_lossy().into_owned(),
                installer,
                version: version_str,
                message: format!("未能核对 RTSS 配置：{msg}"),
                fingerprint: String::new(),
                fps: None,
                mode: None,
                has_limit: false,
                has_original_backup: has_backup,
                recovery_pending: false,
                management_needs_sync: false,
                management_message: String::new(),
            };
        }
    };

    let fp = compute_profile_fingerprint(&profile_path, manual, &bytes);
    let settings = read_app_settings_json();
    let desired = read_effective_rtss_management(&settings);
    let (mgmt_needs_sync, mgmt_msg) = if !desired.enabled {
        (false, String::new())
    } else if is_offline_mode_blocking() {
        (false, "恢复期间已暂停 RTSS 托管。".to_string())
    } else if !desired.is_valid() {
        (false, "请重新保存有效的 FPS 和锁帧模式。".to_string())
    } else {
        match find_rtss_server(&dir) {
            Err(err) => (false, format!("RTSS 托管已暂停：{err}")),
            Ok(None) => (true, "正在等待 RTSS 后台启动。".to_string()),
            Ok(Some(server)) => {
                let shm_ready = has_ready_rtss_shared_memory();
                let value_matches = parsed.fps == Some(desired.fps) && parsed.mode == Some(desired.mode);
                let already_applied = applied.is_some_and(|a| {
                    a.server == server && a.settings == desired && a.fingerprint == fp
                });
                if shm_ready && value_matches && already_applied {
                    (false, "RTSS 后台已就绪，三角洲配置已核对并请求重载。".to_string())
                } else if shm_ready {
                    (true, "RTSS 已在后台运行，等待应用并重载已保存的配置。".to_string())
                } else {
                    (false, "RTSS 进程已启动，正在等待服务就绪。".to_string())
                }
            }
        }
    };

    RtssFrameLimiterStatus {
        location_protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
        resolved_directory: dir.to_string_lossy().into_owned(),
        installer,
        version: version_str,
        message: format!(
            "三角洲专用配置：{}{}",
            parsed.limit_label,
            if parsed.mode.is_some() {
                "。"
            } else {
                "；未单独设定锁帧模式。"
            }
        ),
        fingerprint: fp,
        fps: parsed.fps,
        mode: parsed.mode,
        has_limit: parsed.has_limit,
        has_original_backup: has_backup,
        recovery_pending: false,
        management_needs_sync: mgmt_needs_sync,
        management_message: mgmt_msg,
    }
}

pub fn probe_manual_location(path: &str, is_executable: bool) -> RtssLocationProbe {
    let trimmed = path.trim();
    if trimmed.len() < 4 || trimmed.len() > 4096 {
        return RtssLocationProbe {
            protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            verified: false,
            directory: String::new(),
            message: "所选 RTSS 位置未通过核验：路径格式无效。".to_string(),
        };
    }
    if is_isolated_test() {
        return RtssLocationProbe {
            protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            verified: false,
            directory: String::new(),
            message: "所选 RTSS 位置未通过核验：隔离后端中不读取真实 RTSS 安装。".to_string(),
        };
    }
    let dir = if is_executable {
        let p = Path::new(trimmed);
        if !p
            .file_name()
            .and_then(|s| s.to_str())
            .map(|n| n.eq_ignore_ascii_case("RTSS.exe"))
            .unwrap_or(false)
        {
            return RtssLocationProbe {
                protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
                verified: false,
                directory: String::new(),
                message: "所选 RTSS 位置未通过核验：请选择安装目录中的 RTSS.exe 主程序。".to_string(),
            };
        }
        p.parent().unwrap_or(p).to_path_buf()
    } else {
        PathBuf::from(trimmed.trim_end_matches('\\'))
    };
    let exe = dir.join("RTSS.exe");
    if let Err(e) = verify_rtss_main_exe(&exe) {
        return RtssLocationProbe {
            protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
            verified: false,
            directory: String::new(),
            message: format!("所选 RTSS 位置未通过核验：{e}"),
        };
    }
    let has_cfg = dir.join("Profiles").join(GAME_PROFILE_FILE).is_file();
    RtssLocationProbe {
        protocol_version: RTSS_LOCATION_PROTOCOL_VERSION,
        verified: true,
        directory: dir.to_string_lossy().into_owned(),
        message: if has_cfg {
            "已核验 RTSS 主程序并找到三角洲专用配置。保存位置后可刷新查看；此次定位未启动 RTSS 或更改配置。".to_string()
        } else {
            format!("主程序位置已核验。{MISSING_GAME_MSG}")
        },
    }
}

fn try_reload_rtss_profiles(dir: &Path) -> Result<bool, String> {
    if !has_ready_rtss_shared_memory() {
        return Ok(false);
    }
    verify_path_admin_protected(dir)
        .map_err(|e| format!("RTSS 目录未受管理员保护，已拒绝加载 SDK 库：{e}"))?;
    let dll = dir.join("RTSSHooks64.dll");
    verify_msi_authenticode(&dll)
        .map_err(|e| format!("RTSS SDK 库发布者或签名未通过核验：{e}"))?;
    let wide = to_wide(&dll.to_string_lossy());
    let h = unsafe { LoadLibraryExW(wide.as_ptr(), std::ptr::null_mut(), 0x800) };
    if h.is_null() {
        return Err("无法加载已签名的 RTSS SDK 库。".to_string());
    }
    let proc = unsafe { GetProcAddress(h, b"UpdateProfiles\0".as_ptr()) };
    let res = if let Some(func) = proc {
        let update: unsafe extern "C" fn() = unsafe { std::mem::transmute(func) };
        unsafe { update() };
        Ok(true)
    } else {
        Err("此 RTSS 安装没有提供配置重载接口。".to_string())
    };
    unsafe {
        FreeLibrary(h);
    }
    res
}

fn atomic_write_bytes(path: &Path, content: &[u8]) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("profile");
    let tmp = path.with_file_name(format!(".{file_name}.{}.tmp", uuid::Uuid::new_v4().simple()));
    {
        use std::io::Write;
        let mut f = std::fs::OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&tmp)
            .map_err(|e| e.to_string())?;
        if let Err(e) = f.write_all(content).and_then(|()| f.sync_all()) {
            drop(f);
            let _ = std::fs::remove_file(&tmp);
            return Err(e.to_string());
        }
    }
    delta_v1_backend_sdk::atomic_replace_file(&tmp, path).map_err(|e| {
        let _ = std::fs::remove_file(&tmp);
        e.to_string()
    })
}

pub fn apply_rtss_change(
    change: &RtssFrameLimiterChange,
    cmd: &str,
    bg: &RtssBackgroundManager,
) -> BackendResult {
    let _op_guard = bg.op_lock.lock().unwrap();
    let mut applied = bg.applied_snapshot();
    let res = apply_rtss_change_core(change, cmd, &mut applied);
    bg.update_applied(applied);
    res
}

fn apply_rtss_change_core(
    change: &RtssFrameLimiterChange,
    cmd: &str,
    applied_slot: &mut Option<AppliedRtssState>,
) -> BackendResult {
    let valid_fps = (0..=1000).contains(&change.fps);
    let valid_mode = if change.fps == 0 {
        change.mode.is_none()
    } else {
        change.mode.map(|m| (0..=3).contains(&m)).unwrap_or(false)
    };
    let valid_fp = change.fingerprint.len() == 64
        && change.fingerprint.chars().all(|c| c.is_ascii_hexdigit());
    if !valid_fps || !valid_mode || !valid_fp {
        return BackendResult::failed(
            cmd,
            "请输入 1～1000 的整数 FPS 并选择锁帧模式；关闭上限请用独立按钮。",
        );
    }
    let (dir, manual) = match discover_rtss_directory() {
        Ok(Some(d)) => d,
        Ok(None) => return BackendResult::failed(cmd, MISSING_INSTALL_MSG),
        Err(e) => return BackendResult::failed(cmd, format!("RTSS 未写入：{e}")),
    };
    let profile_path = dir.join("Profiles").join(GAME_PROFILE_FILE);
    let Ok(original) = std::fs::read(&profile_path) else {
        return BackendResult::failed(cmd, format!("RTSS 未写入：{MISSING_GAME_MSG}"));
    };
    if compute_profile_fingerprint(&profile_path, manual, &original) != change.fingerprint {
        return BackendResult::failed(
            cmd,
            "RTSS 未写入：RTSS 配置已变化，请刷新后重新选择；未覆盖原值。",
        );
    }
    let updated = match update_profile_bytes(&original, change.fps, change.mode) {
        Ok(u) => u,
        Err(e) => return BackendResult::failed(cmd, format!("RTSS 未写入：{e}")),
    };
    if updated != original {
        let backup_dir = app_data_root().join("rtss-profile-backups");
        let _ = std::fs::create_dir_all(&backup_dir);
        let backup_file = backup_dir.join(format!("DeltaForce-{}.bak", uuid::Uuid::new_v4().simple()));
        if let Err(e) = atomic_write_bytes(&backup_file, &original) {
            return BackendResult::failed(cmd, format!("RTSS 未写入：原配置备份失败：{e}"));
        }
        if let Err(e) = atomic_write_bytes(&profile_path, &updated) {
            return BackendResult::failed(cmd, format!("RTSS 写入失败，原配置已备份：{e}"));
        }
        // Profile changed on disk; clear stale applied state until reload succeeds.
        *applied_slot = None;
    }
    let reload = try_reload_rtss_profiles(&dir);
    if matches!(reload, Ok(true)) {
        let settings = read_app_settings_json();
        let desired = read_effective_rtss_management(&settings);
        if desired.enabled
            && desired.is_valid()
            && change.fps == desired.fps
            && change.mode == Some(desired.mode)
        {
            if let Ok(Some(server)) = find_rtss_server(&dir) {
                let new_fp = compute_profile_fingerprint(&profile_path, manual, &updated);
                *applied_slot = Some(AppliedRtssState {
                    server,
                    settings: desired,
                    fingerprint: new_fp,
                });
            }
        }
    }
    let status = read_rtss_status_with_applied(applied_slot.as_ref());
    match reload {
        Ok(true) => BackendResult::ok(
            cmd,
            "配置已核对，已请求所选 RTSS 重载；未验证游戏内实际帧率。",
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        ),
        Ok(false) => BackendResult::ok(
            cmd,
            "三角洲专用配置已保存并核对，未重载。所选 RTSS 未运行，将在下次启动后读取。",
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        ),
        Err(e) => BackendResult::partial(
            cmd,
            format!("已核对配置文件，但 RTSS 重载未确认：{e}"),
            Vec::new(),
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
            false,
        ),
    }
}

enum CmdOutcome {
    Exited(i32),
    Cancelled,
    TimedOut,
    SpawnFailed(String),
}

fn run_hidden_bounded_command(
    exe: &Path,
    args: &[&str],
    timeout: Duration,
    cancel: Option<&CancelToken>,
) -> CmdOutcome {
    if cancel.is_some_and(CancelToken::is_cancelled) {
        return CmdOutcome::Cancelled;
    }
    let mut cmd = Command::new(exe);
    cmd.args(args)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW);
    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => return CmdOutcome::SpawnFailed(e.to_string()),
    };
    let out_reader = child.stdout.take().map(|mut s| {
        std::thread::spawn(move || {
            let mut buf = Vec::new();
            let _ = s.read_to_end(&mut buf);
        })
    });
    let err_reader = child.stderr.take().map(|mut s| {
        std::thread::spawn(move || {
            let mut buf = Vec::new();
            let _ = s.read_to_end(&mut buf);
        })
    });
    let start = Instant::now();
    let outcome = loop {
        if cancel.is_some_and(CancelToken::is_cancelled) {
            let _ = child.kill();
            let _ = child.wait();
            break CmdOutcome::Cancelled;
        }
        match child.try_wait() {
            Ok(Some(status)) => break CmdOutcome::Exited(status.code().unwrap_or(-1)),
            Ok(None) => {
                if start.elapsed() >= timeout {
                    let _ = child.kill();
                    let _ = child.wait();
                    break CmdOutcome::TimedOut;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                break CmdOutcome::SpawnFailed(e.to_string());
            }
        }
    };
    if let Some(h) = out_reader {
        let _ = h.join();
    }
    if let Some(h) = err_reader {
        let _ = h.join();
    }
    outcome
}

fn maintain_rtss_internal(
    cmd: &str,
    applied_slot: &mut Option<AppliedRtssState>,
    last_start_slot: &mut Option<Instant>,
) -> BackendResult {
    let settings = read_app_settings_json();
    let desired = read_effective_rtss_management(&settings);
    if !desired.enabled || !desired.is_valid() || is_offline_mode_blocking() {
        return BackendResult::failed(cmd, "RTSS 托管未启用、设置无效或恢复尚未完成。");
    }
    let (dir, _) = match discover_rtss_directory() {
        Ok(Some(d)) => d,
        Ok(None) => return BackendResult::failed(cmd, MISSING_INSTALL_MSG),
        Err(e) => return BackendResult::failed(cmd, e),
    };
    let status = read_rtss_status_with_applied(applied_slot.as_ref());
    if status.fingerprint.len() != 64 {
        return BackendResult::failed(cmd, status.message);
    }
    let server = match find_rtss_server(&dir) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed(cmd, format!("RTSS 托管已暂停：{e}")),
    };
    let Some(server) = server else {
        if last_start_slot.is_some_and(|t| t.elapsed() < Duration::from_secs(15)) {
            return BackendResult::ok(
                cmd,
                "等待 RTSS 后台启动。",
                Some(serde_json::to_value(status).unwrap_or_default()),
                false,
            );
        }
        *last_start_slot = Some(Instant::now());
        if let Err(e) = start_rtss_minimized(&dir) {
            return BackendResult::failed(cmd, format!("RTSS 托管未完成：{e}"));
        }
        return BackendResult::ok(
            cmd,
            "已请求最小化启动 RTSS，服务就绪后会应用配置。",
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        );
    };
    if !has_ready_rtss_shared_memory() {
        return BackendResult::ok(
            cmd,
            "正在等待 RTSS 后台服务就绪。",
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        );
    }
    let already_applied = status.fps == Some(desired.fps)
        && status.mode == Some(desired.mode)
        && applied_slot.as_ref().is_some_and(|a| {
            a.server == server && a.settings == desired && a.fingerprint == status.fingerprint
        });
    if already_applied {
        return BackendResult::ok(
            cmd,
            "RTSS 后台和配置均已核对。",
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        );
    }
    apply_rtss_change_core(
        &RtssFrameLimiterChange {
            fps: desired.fps,
            mode: Some(desired.mode),
            fingerprint: status.fingerprint,
        },
        cmd,
        applied_slot,
    )
}

pub fn maintain_rtss(cmd: &str, bg: &RtssBackgroundManager) -> BackendResult {
    let _op_guard = bg.op_lock.lock().unwrap();
    let (mut applied, mut last_start) = bg.maintain_slots();
    let res = maintain_rtss_internal(cmd, &mut applied, &mut last_start);
    bg.commit_maintain_slots(applied, last_start, &res);
    res
}

struct RtssBgState {
    status: Option<RtssBackgroundStatus>,
    last_settings: Option<RtssManagementSettings>,
    next_check: Option<Instant>,
    next_attempt: Option<Instant>,
    last_start: Option<Instant>,
    applied: Option<AppliedRtssState>,
    in_progress: bool,
}

pub struct RtssBackgroundManager {
    inner: Arc<Mutex<RtssBgState>>,
    op_lock: Arc<Mutex<()>>,
    worker_handle: Mutex<Option<std::thread::JoinHandle<()>>>,
    stopped: Arc<AtomicBool>,
}

impl RtssBackgroundManager {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(RtssBgState {
                status: None,
                last_settings: None,
                next_check: None,
                next_attempt: None,
                last_start: None,
                applied: None,
                in_progress: false,
            })),
            op_lock: Arc::new(Mutex::new(())),
            worker_handle: Mutex::new(None),
            stopped: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn stop(&self) {
        self.stopped.store(true, Ordering::Release);
        if let Some(handle) = self.worker_handle.lock().unwrap().take() {
            let _ = handle.join();
        }
    }

    fn applied_snapshot(&self) -> Option<AppliedRtssState> {
        self.inner.lock().unwrap().applied.clone()
    }

    fn update_applied(&self, applied: Option<AppliedRtssState>) {
        self.inner.lock().unwrap().applied = applied;
    }

    fn maintain_slots(&self) -> (Option<AppliedRtssState>, Option<Instant>) {
        let g = self.inner.lock().unwrap();
        (g.applied.clone(), g.last_start)
    }

    fn commit_maintain_slots(
        &self,
        applied: Option<AppliedRtssState>,
        last_start: Option<Instant>,
        res: &BackendResult,
    ) {
        let settings = read_app_settings_json();
        let desired = read_effective_rtss_management(&settings);
        let profile = res
            .data
            .as_ref()
            .and_then(|d| serde_json::from_value::<RtssFrameLimiterStatus>(d.clone()).ok());
        let mut g = self.inner.lock().unwrap();
        g.applied = applied;
        g.last_start = last_start;
        if desired.enabled {
            g.status = Some(RtssBackgroundStatus {
                settings: desired,
                profile,
                message: res.message.clone(),
            });
        }
    }

    pub fn snapshot_json(&self) -> Value {
        let guard = self.inner.lock().unwrap();
        match &guard.status {
            Some(st) => serde_json::to_value(st).unwrap_or(Value::Null),
            None => Value::Null,
        }
    }

    pub fn tick_if_due(&self, immediate: bool) {
        if self.stopped.load(Ordering::Acquire) {
            return;
        }
        {
            let mut guard = self.inner.lock().unwrap();
            if guard.in_progress {
                return;
            }
            let now = Instant::now();
            if !immediate {
                if let Some(nc) = guard.next_check {
                    if now < nc {
                        return;
                    }
                }
            }
            guard.next_check = Some(now + Duration::from_secs(6));
            guard.in_progress = true;
        }

        let prev_handle = self.worker_handle.lock().unwrap().take();
        if let Some(h) = prev_handle {
            let _ = h.join();
        }

        let inner = Arc::clone(&self.inner);
        let op_lock = Arc::clone(&self.op_lock);
        let stopped = Arc::clone(&self.stopped);
        let handle = std::thread::spawn(move || {
            struct ProgressGuard(Arc<Mutex<RtssBgState>>);
            impl Drop for ProgressGuard {
                fn drop(&mut self) {
                    if let Ok(mut g) = self.0.lock() {
                        g.in_progress = false;
                    }
                }
            }
            let _guard = ProgressGuard(Arc::clone(&inner));
            if stopped.load(Ordering::Acquire) {
                return;
            }
            Self::run_check_once(&inner, &op_lock, &stopped);
        });
        *self.worker_handle.lock().unwrap() = Some(handle);
    }

    fn run_check_once(
        inner: &Arc<Mutex<RtssBgState>>,
        op_lock: &Arc<Mutex<()>>,
        stopped: &Arc<AtomicBool>,
    ) {
        let _op_guard = op_lock.lock().unwrap();
        if stopped.load(Ordering::Acquire) {
            return;
        }
        let settings = read_app_settings_json();
        let desired = read_effective_rtss_management(&settings);
        if !desired.enabled {
            let mut g = inner.lock().unwrap();
            g.status = None;
            g.last_settings = Some(desired);
            g.next_attempt = None;
            g.applied = None;
            return;
        }

        let (prev_applied, prev_last_start, allow_attempt, prev_msg) = {
            let mut g = inner.lock().unwrap();
            if g.last_settings.as_ref() != Some(&desired) {
                g.next_attempt = None;
                g.last_settings = Some(desired.clone());
            }
            let allow = g.next_attempt.is_none_or(|t| Instant::now() >= t);
            let prev_msg = g.status.as_ref().map(|s| s.message.clone()).unwrap_or_default();
            (g.applied.clone(), g.last_start, allow, prev_msg)
        };

        if is_isolated_test() {
            let profile = read_rtss_status_with_applied(prev_applied.as_ref());
            let mut g = inner.lock().unwrap();
            g.status = Some(RtssBackgroundStatus {
                settings: desired,
                profile: Some(profile),
                message: "隔离后端中不执行真实 RTSS 后台托管。".to_string(),
            });
            return;
        }

        if is_offline_mode_blocking() || is_deployment_mutex_present() {
            let mut g = inner.lock().unwrap();
            g.status = Some(RtssBackgroundStatus {
                settings: desired,
                profile: None,
                message: "更新、恢复或紧急策略期间已暂停 RTSS 托管。".to_string(),
            });
            return;
        }

        if procman_unconfirmed_exists() {
            let mut g = inner.lock().unwrap();
            g.status = Some(RtssBackgroundStatus {
                settings: desired,
                profile: None,
                message: "进程管理有未完成或待核对的操作，RTSS 托管暂缓。".to_string(),
            });
            return;
        }

        let profile = read_rtss_status_with_applied(prev_applied.as_ref());
        if !profile.management_needs_sync || !allow_attempt {
            let message = if profile.management_needs_sync && !prev_msg.is_empty() {
                prev_msg
            } else {
                profile.management_message.clone()
            };
            let mut g = inner.lock().unwrap();
            g.status = Some(RtssBackgroundStatus {
                settings: desired,
                profile: Some(profile),
                message,
            });
            return;
        }

        if stopped.load(Ordering::Acquire) {
            return;
        }

        let mut applied_slot = prev_applied;
        let mut last_start_slot = prev_last_start;
        let res = maintain_rtss_internal(
            "procman.rtss.frame-limiter.maintain",
            &mut applied_slot,
            &mut last_start_slot,
        );
        let final_profile = if res.status == "ok" {
            res.data
                .as_ref()
                .and_then(|d| serde_json::from_value::<RtssFrameLimiterStatus>(d.clone()).ok())
                .or(Some(profile))
        } else {
            Some(profile)
        };
        let mut g = inner.lock().unwrap();
        g.applied = applied_slot;
        g.last_start = last_start_slot;
        if res.status != "ok" && res.status != "cancelled" {
            g.next_attempt = Some(Instant::now() + Duration::from_secs(30));
        }
        g.status = Some(RtssBackgroundStatus {
            settings: desired,
            profile: final_profile,
            message: res.message,
        });
    }
}

pub fn download_rtss_installer(ctx: &BackendCommandContext) -> BackendResult {
    let cmd = "procman.rtss.installer.download";
    if ctx.is_cancelled() {
        return BackendResult::cancelled(cmd, "RTSS 下载已取消。", Vec::new());
    }
    if !is_elevated() {
        return BackendResult::failed(cmd, "RTSS 安装包存放目录受管理员保护；当前未启动下载。");
    }
    if is_isolated_test() {
        return BackendResult::failed(cmd, "隔离后端测试拒绝联网下载 RTSS 安装包。");
    }
    let status = read_installer_status();
    if !status.detection_complete || status.installation_detected || status.restart_required {
        return BackendResult::failed(cmd, status.message);
    }
    if status.package_ready {
        return BackendResult::ok(
            cmd,
            status.message.clone(),
            Some(serde_json::to_value(status).unwrap_or_default()),
            false,
        );
    }
    if ctx.is_cancelled() {
        return BackendResult::cancelled(cmd, "RTSS 下载已取消。", Vec::new());
    }
    ctx.report_progress("正在从固定镜像下载 RTSS 安装包…", Some(10), "rtss-installer-download");
    let dir = installer_cache_dir();
    if let Err(e) = ensure_admin_only_directory(&dir) {
        return BackendResult::failed(cmd, format!("锁定安装缓存目录权限失败：{e}"));
    }
    let dest = dir.join("RTSS-7.3.7-verified.zip");
    let tmp = dir.join(format!(".rtss-download-{}.tmp", uuid::Uuid::new_v4().simple()));
    let max_size_str = PACKAGE_SIZE.to_string();
    let tmp_str = tmp.to_string_lossy().into_owned();
    let cancel = ctx.cancel_token();
    let outcome = run_hidden_bounded_command(
        Path::new("curl.exe"),
        &[
            "-fsS",
            "--proto",
            "=https",
            "--max-redirs",
            "0",
            "--connect-timeout",
            "20",
            "--max-time",
            "180",
            "--max-filesize",
            &max_size_str,
            "-o",
            &tmp_str,
            PACKAGE_URL,
        ],
        Duration::from_secs(185),
        Some(&cancel),
    );
    match outcome {
        CmdOutcome::Cancelled => {
            let _ = std::fs::remove_file(&tmp);
            BackendResult::cancelled(cmd, "RTSS 下载已取消。", Vec::new())
        }
        CmdOutcome::TimedOut => {
            let _ = std::fs::remove_file(&tmp);
            BackendResult::failed(cmd, "RTSS 安装包下载超时，请稍后重试。")
        }
        CmdOutcome::SpawnFailed(e) => {
            let _ = std::fs::remove_file(&tmp);
            BackendResult::failed(cmd, format!("RTSS 下载失败：{e}"))
        }
        CmdOutcome::Exited(0) if verify_package_file(&tmp) => {
            if let Err(e) = delta_v1_backend_sdk::atomic_replace_file(&tmp, &dest) {
                let _ = std::fs::remove_file(&tmp);
                return BackendResult::failed(cmd, format!("保存已校验 RTSS 安装包失败：{e}"));
            }
            let final_status = read_installer_status();
            BackendResult::ok(
                cmd,
                final_status.message.clone(),
                Some(serde_json::to_value(final_status).unwrap_or_default()),
                false,
            )
        }
        CmdOutcome::Exited(code) => {
            let _ = std::fs::remove_file(&tmp);
            BackendResult::failed(
                cmd,
                format!("RTSS 下载或 SHA-256 校验失败（退出码 {code}）。"),
            )
        }
    }
}

pub fn install_rtss_silent(ctx: &BackendCommandContext) -> BackendResult {
    let cmd = "procman.rtss.installer.install";
    if ctx.is_cancelled() {
        return BackendResult::cancelled(cmd, "RTSS 安装已取消。", Vec::new());
    }
    if !is_elevated() {
        return BackendResult::failed(cmd, "RTSS 安装需要管理员权限。");
    }
    if is_isolated_test() {
        return BackendResult::failed(cmd, "隔离后端测试拒绝下载、解包或启动 RTSS 安装器。");
    }
    let _ = enumerate_pids();
    let status = read_installer_status();
    if !status.detection_complete || status.installation_detected || status.restart_required {
        return BackendResult::failed(cmd, status.message);
    }
    if !status.package_ready {
        let dl = download_rtss_installer(ctx);
        if dl.status == "cancelled" {
            return BackendResult::cancelled(cmd, dl.message, Vec::new());
        }
        if dl.status != "ok" {
            return BackendResult::failed(cmd, dl.message);
        }
    }
    if ctx.is_cancelled() {
        return BackendResult::cancelled(cmd, "RTSS 安装已取消（尚未启动安装器）。", Vec::new());
    }
    let dir = installer_cache_dir();
    if let Err(e) = ensure_admin_only_directory(&dir) {
        return BackendResult::failed(cmd, format!("锁定安装缓存目录权限失败：{e}"));
    }
    let pkg = dir.join("RTSS-7.3.7-verified.zip");
    if !verify_package_file(&pkg) {
        return BackendResult::failed(cmd, "RTSS 安装包 SHA-256 复核失败。");
    }
    let extract_dir = dir.join(format!("extract-{}", uuid::Uuid::new_v4().simple()));
    if let Err(e) = ensure_admin_only_directory(&extract_dir) {
        return BackendResult::failed(cmd, format!("创建受保护解包目录失败：{e}"));
    }
    ctx.report_progress("正在解包并校验 RTSS 安装器…", Some(40), "rtss-installer-verify");
    let pkg_str = pkg.to_string_lossy().into_owned();
    let ext_str = extract_dir.to_string_lossy().into_owned();
    let cancel = ctx.cancel_token();
    let tar = run_hidden_bounded_command(
        Path::new("tar.exe"),
        &["-xf", &pkg_str, "-C", &ext_str, "RTSSSetup737.exe"],
        Duration::from_secs(60),
        Some(&cancel),
    );
    let exe = extract_dir.join("RTSSSetup737.exe");
    let res = match tar {
        CmdOutcome::Cancelled => BackendResult::cancelled(cmd, "RTSS 安装已取消。", Vec::new()),
        CmdOutcome::TimedOut => BackendResult::failed(cmd, "RTSS 安装器解包超时。"),
        CmdOutcome::SpawnFailed(e) => BackendResult::failed(cmd, format!("RTSS 安装器解包失败：{e}")),
        CmdOutcome::Exited(0) if exe.is_file() && verify_installer_exe_file(&exe).is_ok() => {
            if ctx.is_cancelled() {
                BackendResult::cancelled(cmd, "RTSS 安装已取消（尚未启动安装器）。", Vec::new())
            } else {
                ctx.report_progress("正在静默安装 RTSS，请等待…", Some(60), "rtss-installer-run");
                match run_hidden_bounded_command(&exe, &["/S"], Duration::from_secs(180), None) {
                    CmdOutcome::Exited(0) => {
                        match discover_rtss_directory() {
                            Ok(Some((installed_dir, _)))
                                if verify_rtss_main_exe(&installed_dir.join("RTSS.exe")).is_ok() =>
                            {
                                let final_status = read_installer_status();
                                BackendResult::ok(
                                    cmd,
                                    "RTSS 7.3.7 已静默安装，并已复查主程序的版本与签名。",
                                    Some(serde_json::to_value(final_status).unwrap_or_default()),
                                    false,
                                )
                            }
                            _ => BackendResult::failed(
                                cmd,
                                "RTSS 静默安装器已退出，但未复核到已签名的 RTSS 主程序，请刷新状态或手动核对。",
                            ),
                        }
                    }
                    CmdOutcome::Exited(code) => BackendResult::failed(
                        cmd,
                        format!("RTSS 安装器报告失败（退出码 {code}），请刷新状态。"),
                    ),
                    CmdOutcome::TimedOut => BackendResult::failed(
                        cmd,
                        "RTSS 静默安装器执行超时，请刷新状态核对是否已安装完成。",
                    ),
                    CmdOutcome::Cancelled => {
                        BackendResult::cancelled(cmd, "RTSS 安装已取消。", Vec::new())
                    }
                    CmdOutcome::SpawnFailed(e) => {
                        BackendResult::failed(cmd, format!("启动 RTSS 安装器失败：{e}"))
                    }
                }
            }
        }
        _ => BackendResult::failed(cmd, "RTSS 安装器解包或签名校验失败。"),
    };
    let _ = std::fs::remove_dir_all(&extract_dir);
    res
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn effective_rtss_management_respects_manual_override_and_nested_schema() {
        let auto_settings = json!({
            "RtssDirectoryOverride": "",
            "RtssManagement": { "Enabled": true, "Fps": 144, "Mode": 3 },
            "RtssManualManagement": { "Enabled": false, "Fps": 60, "Mode": 0 }
        });
        let eff_auto = read_effective_rtss_management(&auto_settings);
        assert_eq!(
            eff_auto,
            RtssManagementSettings {
                enabled: true,
                fps: 144,
                mode: 3
            }
        );
        assert!(eff_auto.is_valid());

        let manual_settings = json!({
            "RtssDirectoryOverride": "D:\\Tools\\RTSS",
            "RtssManagement": { "Enabled": true, "Fps": 144, "Mode": 3 },
            "RtssManualManagement": { "Enabled": true, "Fps": 180, "Mode": "FrontEdgeSync" }
        });
        let eff_manual = read_effective_rtss_management(&manual_settings);
        assert_eq!(
            eff_manual,
            RtssManagementSettings {
                enabled: true,
                fps: 180,
                mode: 1
            }
        );

        // When manual override is set but RtssManualManagement is absent, never leak RtssManagement!
        let isolated_override = json!({
            "RtssDirectoryOverride": "D:\\Tools\\RTSS",
            "RtssManagement": { "Enabled": true, "Fps": 144, "Mode": 0 }
        });
        assert!(!read_effective_rtss_management(&isolated_override).enabled);
    }

    #[test]
    fn rtss_background_status_serializes_matching_csharp_contract() {
        let status = RtssBackgroundStatus {
            settings: RtssManagementSettings {
                enabled: true,
                fps: 165,
                mode: 2,
            },
            profile: None,
            message: "RTSS 后台已就绪".to_string(),
        };
        let v = serde_json::to_value(&status).unwrap();
        assert_eq!(v["settings"]["enabled"], true);
        assert_eq!(v["settings"]["fps"], 165);
        assert_eq!(v["settings"]["mode"], 2);
        assert!(v["profile"].is_null());
        assert_eq!(v["message"], "RTSS 后台已就绪");
    }

    #[test]
    fn has_original_backup_detects_bak_files() {
        let root = std::env::temp_dir().join(format!("deltanfd-rtss-bak-test-{}", uuid::Uuid::new_v4().simple()));
        assert!(!has_original_backup_in(&root));
        let bak_dir = root.join("rtss-profile-backups");
        std::fs::create_dir_all(&bak_dir).unwrap();
        assert!(!has_original_backup_in(&root));
        std::fs::write(bak_dir.join("DeltaForce-test.bak"), b"[Framerate]\nLimit=0\n").unwrap();
        assert!(has_original_backup_in(&root));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn run_hidden_bounded_command_honors_pre_cancelled_token() {
        let token = CancelToken::new();
        token.cancel();
        let outcome = run_hidden_bounded_command(
            Path::new("cmd.exe"),
            &["/C", "echo", "should-not-run"],
            Duration::from_secs(5),
            Some(&token),
        );
        assert!(matches!(outcome, CmdOutcome::Cancelled));
    }

    #[test]
    fn update_profile_bytes_preserves_non_ascii_mixed_newlines_and_utf16be() {
        // 1. Non-ASCII GBK/UTF-8 bytes (>= 0x80) MUST NOT be double-UTF8-encoded,
        //    and mixed CRLF + bare LF lines MUST NOT merge adjacent keys.
        let mut raw = Vec::new();
        raw.extend_from_slice(b"; \xD6\xD0\xCE\xC4 comment\r\n"); // GBK "中文"
        raw.extend_from_slice(b"[Framerate]\r\n");
        raw.extend_from_slice(b"Limit=60\nLimitDenominator=1\r\nLimitTime=0\r\n");
        let updated = update_profile_bytes(&raw, 144, Some(3)).expect("rewrite raw");
        assert!(
            updated.windows(4).any(|w| w == [0xD6, 0xD0, 0xCE, 0xC4]),
            "non-ASCII bytes must survive verbatim without double UTF-8 encoding"
        );
        let parsed = parse_profile_bytes(&updated).expect("parse rewritten raw");
        assert_eq!(parsed.fps, Some(144));
        assert_eq!(parsed.mode, Some(3));
        assert!(
            updated.windows(b"LimitDenominator=1".len()).any(|w| w == b"LimitDenominator=1"),
            "bare LF line after Limit=60 must not be swallowed"
        );

        // 2. UTF-16BE with BOM ([0xFE, 0xFF]) round-trips cleanly.
        let src = "[Framerate]\r\nLimit=120\r\nLimitDenominator=1\r\n";
        let mut be = vec![0xFE, 0xFF];
        for u in src.encode_utf16() {
            be.extend_from_slice(&u.to_be_bytes());
        }
        let updated_be = update_profile_bytes(&be, 165, Some(2)).expect("rewrite utf16be");
        assert!(updated_be.starts_with(&[0xFE, 0xFF]));
        let parsed_be = parse_profile_bytes(&updated_be).expect("parse rewritten utf16be");
        assert_eq!(parsed_be.fps, Some(165));
        assert_eq!(parsed_be.mode, Some(2));
    }

    #[test]
    fn offline_mode_json_matches_csharp_schema_and_bom() {
        let root = std::env::temp_dir().join(format!("deltanfd-rtss-bom-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir_all(&root).unwrap();

        // Missing file -> does not block
        assert!(!is_offline_mode_blocking_in(&root));

        // Clean Off state with UTF-8 BOM -> does not block
        let mut content = vec![0xEF, 0xBB, 0xBF];
        content.extend_from_slice(
            br#"{"OfflineModeEnabled":false,"Status":"Off","CancelRequested":false,"SavedPreferences":null,"CpuSetChanges":[],"HelperProcessId":null}"#,
        );
        std::fs::write(root.join("offline-mode.json"), &content).unwrap();
        assert!(!is_offline_mode_blocking_in(&root));

        // RestorePending + CancelRequested (C# offline recovery state) -> MUST block
        std::fs::write(
            root.join("offline-mode.json"),
            br#"{"OfflineModeEnabled":false,"Status":"RestorePending","CancelRequested":true,"SavedPreferences":null,"CpuSetChanges":[]}"#,
        )
        .unwrap();
        assert!(is_offline_mode_blocking_in(&root));

        // Non-empty CpuSetChanges -> MUST block
        std::fs::write(
            root.join("offline-mode.json"),
            br#"{"OfflineModeEnabled":false,"Status":"Off","CancelRequested":false,"CpuSetChanges":[{"ProcessId":1}]}"#,
        )
        .unwrap();
        assert!(is_offline_mode_blocking_in(&root));

        // Non-null HelperProcessId -> MUST block
        std::fs::write(
            root.join("offline-mode.json"),
            br#"{"OfflineModeEnabled":false,"Status":"Off","CancelRequested":false,"HelperProcessId":42}"#,
        )
        .unwrap();
        assert!(is_offline_mode_blocking_in(&root));

        // Missing Status -> fail-closed (blocks)
        std::fs::write(
            root.join("offline-mode.json"),
            br#"{"OfflineModeEnabled":false}"#,
        )
        .unwrap();
        assert!(is_offline_mode_blocking_in(&root));

        // Corrupt JSON -> fail-closed (blocks)
        std::fs::write(root.join("offline-mode.json"), b"{bad json").unwrap();
        assert!(is_offline_mode_blocking_in(&root));

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn atomic_write_bytes_replaces_target_cleanly_without_leaving_tmp() {
        let root = std::env::temp_dir().join(format!("deltanfd-rtss-atomic-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir_all(&root).unwrap();
        let target = root.join("DeltaForceClient-Win64-Shipping.exe.cfg");
        atomic_write_bytes(&target, b"[Framerate]\r\nLimit=120\r\n").unwrap();
        assert_eq!(std::fs::read(&target).unwrap(), b"[Framerate]\r\nLimit=120\r\n");
        atomic_write_bytes(&target, b"[Framerate]\r\nLimit=144\r\n").unwrap();
        assert_eq!(std::fs::read(&target).unwrap(), b"[Framerate]\r\nLimit=144\r\n");
        let tmp_count = std::fs::read_dir(&root)
            .unwrap()
            .filter_map(Result::ok)
            .filter(|e| e.file_name().to_string_lossy().ends_with(".tmp"))
            .count();
        assert_eq!(tmp_count, 0);
        let _ = std::fs::remove_dir_all(&root);
    }
}
