use crate::clock_startup_gpu::is_reparse_point;
use crate::win_util::{
    acquire_global_mutex, atomic_write, computer_name, current_user_name, current_user_sid,
    current_user_sid_for_process, full_path_upper, has_reparse_point_in_ancestors, is_elevated,
    move_file_replace_atomic, read_settings_json, reg_enum_subkeys, reg_read_string, sha256_upper,
    utc_now_iso, NamedMutexGuard, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{
    app_data_root, has_reparse_point_in_chain, BackendCommandContext, OperationResult,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::ffi::c_void;
use std::io::Read;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32EmptyWorkingSet, K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ, REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    GetProcessTimes, OpenProcess, QueryFullProcessImageNameW, TerminateProcess,
    PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE,
};

const SYNCHRONIZE_ACCESS: u32 = 0x0010_0000;
const WAIT_OBJECT_0_VAL: u32 = 0x0000_0000;
const INVALID_FILE_ATTRIBUTES_VAL: u32 = 0xFFFF_FFFF;
const FILE_ATTR_READONLY: u32 = 0x0000_0001;
const FILE_ATTR_DIRECTORY: u32 = 0x0000_0010;
const FILE_ATTR_REPARSE_POINT: u32 = 0x0000_0400;
const FILE_ATTR_PRESERVABLE_MASK: u32 = 0x0000_20A7; // READONLY|HIDDEN|SYSTEM|ARCHIVE|NORMAL|NOT_CONTENT_INDEXED
const FILE_SHARE_READ_VAL: u32 = 0x0000_0001;
const FILE_SHARE_WRITE_VAL: u32 = 0x0000_0002;
const FILE_SHARE_DELETE_VAL: u32 = 0x0000_0004;
const FILE_READ_ATTRIBUTES_VAL: u32 = 0x0000_0080;
const FILE_WRITE_ATTRIBUTES_VAL: u32 = 0x0000_0100;
const OPEN_EXISTING_VAL: u32 = 3;
const ERROR_FILE_NOT_FOUND_VAL: u32 = 2;
const ERROR_PATH_NOT_FOUND_VAL: u32 = 3;
const ERROR_INVALID_PARAMETER_VAL: u32 = 87;
const ERROR_NO_MORE_ITEMS_VAL: u32 = 259;
const STILL_ACTIVE_VAL: u32 = 259;
const SHADER_OPERATION_GATE_MUTEX: &str = r"Local\DeltaNFD.OperationGate.ShaderWarm";
const DELTA_ONLY_MESSAGE: &str = "此功能仅适用于三角洲，当前已开启“不玩三角洲辣”模式。";

#[link(name = "kernel32")]
extern "system" {
    fn IsProcessCritical(hprocess: HANDLE, critical: *mut i32) -> i32;
    fn GetExitCodeProcess(hprocess: HANDLE, lp_exit_code: *mut u32) -> i32;
    fn GetFullPathNameW(
        lp_file_name: *const u16,
        n_buffer_length: u32,
        lp_buffer: *mut u16,
        lp_file_part: *mut *mut u16,
    ) -> u32;
    fn GetFileAttributesW(lp_file_name: *const u16) -> u32;
    fn SetFileAttributesW(lp_file_name: *const u16, dw_file_attributes: u32) -> i32;
    fn SetFileTime(
        h_file: HANDLE,
        lp_creation_time: *const FILETIME,
        lp_last_access_time: *const FILETIME,
        lp_last_write_time: *const FILETIME,
    ) -> i32;
    fn CreateFileW(
        lp_file_name: *const u16,
        dw_desired_access: u32,
        dw_share_mode: u32,
        lp_security_attributes: *mut c_void,
        dw_creation_disposition: u32,
        dw_flags_and_attributes: u32,
        h_template_file: HANDLE,
    ) -> HANDLE;
    fn GetFinalPathNameByHandleW(
        h_file: HANDLE,
        lpsz_file_path: *mut u16,
        cch_file_path: u32,
        dw_flags: u32,
    ) -> u32;
    fn WaitForSingleObject(h_handle: HANDLE, dw_milliseconds: u32) -> u32;
    fn GetLastError() -> u32;
}

#[repr(C)]
#[derive(Clone, Copy)]
struct GuidRaw {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[repr(C)]
struct SpDevinfoData {
    cb_size: u32,
    class_guid: GuidRaw,
    dev_inst: u32,
    reserved: usize,
}

#[link(name = "setupapi")]
extern "system" {
    fn SetupDiGetClassDevsW(
        class_guid: *const c_void,
        enumerator: *const u16,
        hwnd_parent: *mut c_void,
        flags: u32,
    ) -> *mut c_void;
    fn SetupDiEnumDeviceInfo(
        dev_info_set: *mut c_void,
        member_index: u32,
        dev_info_data: *mut c_void,
    ) -> i32;
    fn SetupDiDestroyDeviceInfoList(dev_info_set: *mut c_void) -> i32;
    fn SetupDiGetDeviceInstanceIdW(
        dev_info_set: *mut c_void,
        dev_info_data: *mut c_void,
        device_instance_id: *mut u16,
        device_instance_id_size: u32,
        required_size: *mut u32,
    ) -> i32;
    fn SetupDiGetDeviceRegistryPropertyW(
        dev_info_set: *mut c_void,
        dev_info_data: *mut c_void,
        property: u32,
        property_reg_data_type: *mut u32,
        property_buffer: *mut u8,
        property_buffer_size: u32,
        required_size: *mut u32,
    ) -> i32;
    fn SetupDiOpenDevRegKey(
        dev_info_set: *mut c_void,
        dev_info_data: *mut c_void,
        scope: u32,
        hw_profile: u32,
        key_type: u32,
        sam_desired: u32,
    ) -> HKEY;
}

#[link(name = "cfgmgr32")]
extern "system" {
    fn CM_Get_DevNode_Status(
        status: *mut u32,
        problem: *mut u32,
        devinst: u32,
        flags: u32,
    ) -> u32;
}

const GUID_DEVCLASS_DISPLAY: GuidRaw = GuidRaw {
    data1: 0x4d36e968,
    data2: 0xe325,
    data3: 0x11ce,
    data4: [0xbf, 0xc1, 0x08, 0x00, 0x2b, 0xe1, 0x03, 0x18],
};
const DIGCF_PRESENT: u32 = 0x0000_0002;
const SPDRP_DEVICEDESC: u32 = 0x0000_0000;
const SPDRP_FRIENDLYNAME: u32 = 0x0000_000C;
const DICS_FLAG_GLOBAL: u32 = 0x0000_0001;
const DIREG_DRV: u32 = 0x0000_0002;
const DN_HAS_PROBLEM: u32 = 0x0000_0400;

const PROTECTED_PROCESSES: &[&str] = &[
    "system",
    "idle",
    "registry",
    "csrss",
    "wininit",
    "winlogon",
    "smss",
    "lsass",
    "services",
    "svchost",
    "dwm",
    "explorer",
    "fontdrvhost",
    "sihost",
    "taskhostw",
    "conhost",
    "runtimebroker",
    "ctfmon",
    "audiodg",
    "wudfhost",
    "spoolsv",
    "searchindexer",
    "securityhealthservice",
    "msmpeng",
    "nissrv",
    "memcompression",
    "wudfcompanionhost",
    "dashboard",
    "deltanfd",
    "deltaoptimizer",
    "powershell",
    "pwsh",
    "cmd",
    "openconsole",
    "applicationframehost",
    "systemsettings",
    "shellexperiencehost",
    "startmenuexperiencehost",
    "searchhost",
    "textinputhost",
    "lockapp",
    "phoneexperiencehost",
    "deltaforceclient-win64-shipping",
    "sguard64",
    "sguardsvc64",
    "sguardmk64",
    "sguard64e",
    "ace-base",
    "ace-guimgr",
    "sguard",
];

const DISPLAY_CLASS_PATH: &str =
    r"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const GAME_EXE_NAME: &str = "DeltaForceClient-Win64-Shipping.exe";
const NVPH_MIN_BYTES: u64 = 256 * 1024 * 1024;
const MIN_DRIVER_VERSION: u32 = 57688;
const DRIVER_621_VERSION: u32 = 62100;
const GAME_VER_ABNORMAL_THRESHOLD: usize = 2;

const RECORDING_COMPONENTS: &[(&str, &str, &str)] = &[
    ("icreate", "洲洲时刻界面 · icreateDF.exe", r"icreate\icreate-df\icreateDF.exe"),
    ("recorder", "录制组件 · recorder.exe", r"icreate\recorder-release\recorder.exe"),
];

fn to_wide_path(path: &Path) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    path.as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

fn get_file_attrs_win32(path: &Path) -> Result<Option<u32>, String> {
    let w = to_wide_path(path);
    let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
    if attrs == INVALID_FILE_ATTRIBUTES_VAL {
        let err = unsafe { GetLastError() };
        if err == ERROR_FILE_NOT_FOUND_VAL || err == ERROR_PATH_NOT_FOUND_VAL {
            return Ok(None);
        }
        return Err(format!(
            "无法读取路径属性（Win32={err}）：{}",
            path.display()
        ));
    }
    Ok(Some(attrs))
}

fn reject_links(path: &Path) -> Result<(), String> {
    if is_reparse_point(path) || has_reparse_point_in_ancestors(path)? {
        return Err(format!("不操作链接/重解析路径：{}", path.display()));
    }
    Ok(())
}

fn is_drive_root(path: &Path) -> bool {
    let s = path.to_string_lossy();
    let trimmed = s.trim().trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        return true;
    }
    // e.g. "C:" or "C:\"
    let bytes = trimmed.as_bytes();
    if bytes.len() == 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        return true;
    }
    path.parent().is_none()
}

fn clear_readonly_attr(path: &Path) -> Result<bool, String> {
    let Some(attrs) = get_file_attrs_win32(path)? else {
        return Ok(false);
    };
    if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
        return Err(format!("不操作链接/重解析路径：{}", path.display()));
    }
    if (attrs & FILE_ATTR_READONLY) != 0 {
        let w = to_wide_path(path);
        if unsafe { SetFileAttributesW(w.as_ptr(), attrs & !FILE_ATTR_READONLY) } == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "清除只读属性失败（Win32={err}）：{}",
                path.display()
            ));
        }
        return Ok(true);
    }
    Ok(false)
}

fn restore_readonly_attr(path: &Path) -> Result<(), String> {
    if is_reparse_point(path) || has_reparse_point_in_ancestors(path).unwrap_or(true) {
        return Ok(());
    }
    if let Some(attrs) = get_file_attrs_win32(path)? {
        let w = to_wide_path(path);
        if unsafe { SetFileAttributesW(w.as_ptr(), attrs | FILE_ATTR_READONLY) } == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "恢复只读属性失败（Win32={err}）：{}",
                path.display()
            ));
        }
    }
    Ok(())
}

fn clear_readonly_and_remove(path: &Path) -> Result<(), String> {
    reject_links(path)?;
    let _ = clear_readonly_attr(path);
    match std::fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e.to_string()),
    }
}

fn acquire_shader_operation_gate() -> Result<NamedMutexGuard, String> {
    acquire_global_mutex(SHADER_OPERATION_GATE_MUTEX, 0)
        .map_err(|_| "着色器预热或缓存清理正在运行，请等待完成后再试。".to_string())
}

fn full_path_preserve_case(path: &Path) -> Result<PathBuf, String> {
    let raw = path.to_string_lossy();
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("路径为空。".to_string());
    }
    let w = to_wide_path(Path::new(trimmed));
    let needed =
        unsafe { GetFullPathNameW(w.as_ptr(), 0, std::ptr::null_mut(), std::ptr::null_mut()) };
    if needed == 0 || needed >= 32768 {
        let err = unsafe { GetLastError() };
        return Err(format!("无法规范化路径（Win32={err}）：{trimmed}"));
    }
    let mut buf = vec![0u16; needed as usize];
    let written = unsafe {
        GetFullPathNameW(
            w.as_ptr(),
            needed,
            buf.as_mut_ptr(),
            std::ptr::null_mut(),
        )
    };
    if written == 0 || (written as usize) >= buf.len() {
        let err = unsafe { GetLastError() };
        return Err(format!("无法规范化路径（Win32={err}）：{trimmed}"));
    }
    let full = String::from_utf16_lossy(&buf[..written as usize]);
    let trimmed_sep = if full.len() > 3 {
        full.trim_end_matches(['\\', '/'])
    } else {
        full.as_str()
    };
    Ok(PathBuf::from(trimmed_sep))
}

fn set_file_timestamps_and_attrs(
    path: &Path,
    creation_ft: u64,
    write_ft: u64,
    orig_attrs: u32,
) -> Result<(), String> {
    reject_links(path)?;
    clear_readonly_attr(path)?;
    let w = to_wide_path(path);
    if creation_ft > 0 && write_ft > 0 {
        let h = unsafe {
            CreateFileW(
                w.as_ptr(),
                FILE_WRITE_ATTRIBUTES_VAL,
                FILE_SHARE_READ_VAL | FILE_SHARE_WRITE_VAL | FILE_SHARE_DELETE_VAL,
                std::ptr::null_mut(),
                OPEN_EXISTING_VAL,
                0,
                std::ptr::null_mut(),
            )
        };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "打开文件以恢复时间戳失败（Win32={err}）：{}",
                path.display()
            ));
        }
        let c_ft = FILETIME {
            dwLowDateTime: (creation_ft & 0xFFFF_FFFF) as u32,
            dwHighDateTime: (creation_ft >> 32) as u32,
        };
        let w_ft = FILETIME {
            dwLowDateTime: (write_ft & 0xFFFF_FFFF) as u32,
            dwHighDateTime: (write_ft >> 32) as u32,
        };
        let ok = unsafe { SetFileTime(h, &c_ft, std::ptr::null(), &w_ft) };
        unsafe { CloseHandle(h) };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "恢复文件时间戳失败（Win32={err}）：{}",
                path.display()
            ));
        }
    }
    let safe_attrs = orig_attrs & FILE_ATTR_PRESERVABLE_MASK;
    if safe_attrs != 0 {
        if unsafe { SetFileAttributesW(w.as_ptr(), safe_attrs) } == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "恢复文件属性失败（Win32={err}）：{}",
                path.display()
            ));
        }
    }
    Ok(())
}

fn canonicalize_exe_path_strict(path: &str) -> Option<String> {
    let trimmed = path.trim().trim_matches('"');
    if trimmed.is_empty() {
        return None;
    }
    let w = to_wide_path(Path::new(trimmed));
    let h = unsafe {
        CreateFileW(
            w.as_ptr(),
            FILE_READ_ATTRIBUTES_VAL,
            FILE_SHARE_READ_VAL | FILE_SHARE_WRITE_VAL | FILE_SHARE_DELETE_VAL,
            std::ptr::null_mut(),
            OPEN_EXISTING_VAL,
            0,
            std::ptr::null_mut(),
        )
    };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return None;
    }
    let mut buf = vec![0u16; 32768];
    let len = unsafe { GetFinalPathNameByHandleW(h, buf.as_mut_ptr(), buf.len() as u32, 0) };
    unsafe { CloseHandle(h) };
    if len == 0 || (len as usize) >= buf.len() {
        return None;
    }
    let mut s = String::from_utf16_lossy(&buf[..len as usize]);
    if let Some(rest) = s
        .strip_prefix(r"\\?\UNC\")
        .or_else(|| s.strip_prefix(r"\\?\unc\"))
    {
        s = format!(r"\\{rest}");
    } else if let Some(rest) = s.strip_prefix(r"\\?\") {
        s = rest.to_string();
    }
    if s.is_empty() { None } else { Some(s) }
}

#[derive(Clone, Debug, Default)]
struct CustomGameTargetInfo {
    enabled: bool,
    read_failed: bool,
    exe_path: String,
    canonical_path: String,
    stem: String,
}

fn read_custom_game_target() -> CustomGameTargetInfo {
    let settings = match read_settings_json() {
        Ok(v) if v.is_object() => v,
        _ => {
            return CustomGameTargetInfo {
                read_failed: true,
                ..Default::default()
            };
        }
    };
    let enabled = settings
        .get("CustomGameModeEnabled")
        .or_else(|| settings.get("customGameModeEnabled"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let exe_path = settings
        .get("CustomGameExecutablePath")
        .or_else(|| settings.get("customGameExecutablePath"))
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim()
        .to_string();
    if !enabled || exe_path.is_empty() {
        return CustomGameTargetInfo {
            enabled,
            read_failed: false,
            exe_path,
            canonical_path: String::new(),
            stem: String::new(),
        };
    }
    let canonical_path = canonicalize_exe_path_strict(&exe_path).unwrap_or_default();
    let stem = Path::new(if canonical_path.is_empty() {
        exe_path.as_str()
    } else {
        canonical_path.as_str()
    })
    .file_stem()
    .or_else(|| Path::new(&exe_path).file_stem())
    .and_then(|s| s.to_str())
    .unwrap_or("")
    .to_ascii_lowercase();
    CustomGameTargetInfo {
        enabled: true,
        read_failed: false,
        exe_path,
        canonical_path,
        stem,
    }
}

fn custom_game_mode_blocker_from(target: &CustomGameTargetInfo) -> Option<String> {
    if target.read_failed {
        Some("无法读取目标游戏配置，未执行操作。".to_string())
    } else if target.enabled {
        Some(DELTA_ONLY_MESSAGE.to_string())
    } else {
        None
    }
}

fn custom_game_mode_blocker() -> Option<String> {
    custom_game_mode_blocker_from(&read_custom_game_target())
}

fn is_custom_game_mode() -> bool {
    read_custom_game_target().enabled
}

#[derive(Clone, Copy)]
struct ShaderCleanOptions {
    clear_read_only_files: bool,
    remove_empty_dirs: bool,
    sharing_retries: u32,
}

impl ShaderCleanOptions {
    const PSO_CACHE: Self = Self {
        clear_read_only_files: true,
        remove_empty_dirs: true,
        sharing_retries: 2,
    };
    const SYSTEM_CACHE: Self = Self {
        clear_read_only_files: false,
        remove_empty_dirs: false,
        sharing_retries: 0,
    };
    const GENERAL_CLEANUP: Self = Self {
        clear_read_only_files: false,
        remove_empty_dirs: false,
        sharing_retries: 0,
    };
}

struct ShaderCleanReport {
    freed_bytes: u64,
    deleted_files: i32,
    failed_items: i32,
    skipped_links: i32,
    remaining_files: i32,
    verification_complete: bool,
    game_started: bool,
    cancelled: bool,
    partial: bool,
    message: String,
    skipped: Vec<String>,
}

impl ShaderCleanReport {
    fn freed_mb(&self) -> f64 {
        ((self.freed_bytes as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0
    }

    fn to_json(&self) -> Value {
        json!({
            "freedMb": self.freed_mb(),
            "deletedFiles": self.deleted_files,
            "failedItems": self.failed_items,
            "skippedLinks": self.skipped_links,
            "remainingFiles": self.remaining_files,
            "verificationComplete": self.verification_complete,
            "gameStarted": self.game_started,
            "cancelled": self.cancelled,
            "partial": self.partial,
            "message": self.message,
            "skipped": self.skipped
        })
    }
}

fn clean_roots_safe(
    roots: &[(PathBuf, ShaderCleanOptions)],
    ctx: Option<&BackendCommandContext>,
    check_game_running: bool,
    progress_stage: Option<&str>,
) -> ShaderCleanReport {
    const MAX_SKIPPED_DETAILS: usize = 200;
    let mut skipped: Vec<String> = Vec::new();
    let mut valid_roots: Vec<(PathBuf, ShaderCleanOptions)> = Vec::new();
    let mut valid_root_keys: HashSet<String> = HashSet::new();
    let mut failed_items = 0i32;
    let mut skipped_links = 0i32;
    let mut deleted_files = 0i32;
    let mut freed_bytes = 0u64;
    let mut game_started = false;
    let mut cancelled = false;
    let mut remaining_files = 0i32;
    let mut verification_complete = false;
    let mut retry_wait_ms = 0u32;
    let mut failed_files: HashSet<String> = HashSet::new();
    let mut linked_paths: HashSet<String> = HashSet::new();
    let mut visited_folders: Vec<PathBuf> = Vec::new();

    let push_skip = |skipped: &mut Vec<String>, detail: String| {
        if skipped.len() < MAX_SKIPPED_DETAILS {
            skipped.push(detail);
        }
    };
    let skip_link = |linked: &mut HashSet<String>,
                     skipped_links: &mut i32,
                     skipped: &mut Vec<String>,
                     p: &Path| {
        let key = p.to_string_lossy().to_ascii_lowercase();
        if linked.insert(key) {
            *skipped_links += 1;
            push_skip(
                skipped,
                format!("{}：链接/重解析项已跳过", p.display()),
            );
        }
    };

    let check_stop = |cancelled: &mut bool, game_started: &mut bool| -> bool {
        if ctx.is_some_and(|c| c.is_cancelled()) {
            *cancelled = true;
            return true;
        }
        if check_game_running && is_delta_game_running() {
            *game_started = true;
            return true;
        }
        false
    };

    // Preflight validate every root & ancestor BEFORE deleting anything.
    if !check_stop(&mut cancelled, &mut game_started) {
        for (raw, opts) in roots {
            if ctx.is_some_and(|c| c.is_cancelled()) {
                cancelled = true;
                break;
            }
            let raw_str = raw.to_string_lossy();
            if raw_str.trim().is_empty() {
                push_skip(&mut skipped, "空缓存路径已忽略".to_string());
                continue;
            }
            if !raw.is_absolute() {
                push_skip(
                    &mut skipped,
                    format!("{}：不是绝对路径，已拒绝", raw.display()),
                );
                failed_items += 1;
                continue;
            }
            let norm = PathBuf::from(raw_str.trim().trim_end_matches(['\\', '/']));
            if is_drive_root(&norm) {
                push_skip(
                    &mut skipped,
                    format!("{}：拒绝清理磁盘根目录", norm.display()),
                );
                failed_items += 1;
                continue;
            }
            let key = norm.to_string_lossy().to_ascii_lowercase();
            if valid_root_keys.contains(&key) {
                continue;
            }
            if has_reparse_point_in_ancestors(&norm).unwrap_or(true) {
                push_skip(
                    &mut skipped,
                    format!("{}：路径包含链接/重解析目录，未清理", norm.display()),
                );
                failed_items += 1;
                continue;
            }
            match get_file_attrs_win32(&norm) {
                Ok(None) => {} // Root does not exist -> nothing to clean
                Ok(Some(attrs)) => {
                    if (attrs & FILE_ATTR_DIRECTORY) == 0 {
                        push_skip(
                            &mut skipped,
                            format!("{}：不是目录，未清理", norm.display()),
                        );
                        failed_items += 1;
                        continue;
                    }
                    if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
                        push_skip(
                            &mut skipped,
                            format!("{}：缓存根是链接/重解析项，未清理", norm.display()),
                        );
                        failed_items += 1;
                        continue;
                    }
                    valid_root_keys.insert(key);
                    valid_roots.push((norm, *opts));
                }
                Err(e) => {
                    push_skip(
                        &mut skipped,
                        format!("{}：无法读取目录属性：{e}", norm.display()),
                    );
                    failed_items += 1;
                }
            }
        }
    }

    if failed_items == 0 && !game_started && !cancelled {
        for (root, opts) in &valid_roots {
            if check_stop(&mut cancelled, &mut game_started) {
                break;
            }
            if let (Some(c), Some(stage)) = (ctx, progress_stage) {
                c.report_progress(format!("正在清理：{}", root.display()), None, stage);
            }
            let mut folders = vec![root.clone()];
            while let Some(folder) = folders.pop() {
                if check_stop(&mut cancelled, &mut game_started) {
                    break;
                }
                if has_reparse_point_in_ancestors(&folder).unwrap_or(true) {
                    skip_link(&mut linked_paths, &mut skipped_links, &mut skipped, &folder);
                    continue;
                }
                match get_file_attrs_win32(&folder) {
                    Ok(None) => continue,
                    Ok(Some(attrs)) => {
                        if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
                            skip_link(
                                &mut linked_paths,
                                &mut skipped_links,
                                &mut skipped,
                                &folder,
                            );
                            continue;
                        }
                        if (attrs & FILE_ATTR_DIRECTORY) == 0 {
                            push_skip(
                                &mut skipped,
                                format!("{}：不再是目录，已跳过", folder.display()),
                            );
                            failed_items += 1;
                            continue;
                        }
                    }
                    Err(e) => {
                        push_skip(
                            &mut skipped,
                            format!("{}：无法进入目录：{e}", folder.display()),
                        );
                        failed_items += 1;
                        continue;
                    }
                }

                let rd = match std::fs::read_dir(&folder) {
                    Ok(r) => r,
                    Err(e) => {
                        push_skip(
                            &mut skipped,
                            format!("{}：无法枚举目录：{e}", folder.display()),
                        );
                        failed_items += 1;
                        continue;
                    }
                };
                for item in rd {
                    if check_stop(&mut cancelled, &mut game_started) {
                        break;
                    }
                    let entry = match item {
                        Ok(e) => e,
                        Err(e) => {
                            push_skip(
                                &mut skipped,
                                format!("{}：目录项读取失败：{e}", folder.display()),
                            );
                            failed_items += 1;
                            continue;
                        }
                    };
                    let p = entry.path();
                    match get_file_attrs_win32(&p) {
                        Ok(None) => continue,
                        Ok(Some(attrs)) => {
                            if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
                                skip_link(
                                    &mut linked_paths,
                                    &mut skipped_links,
                                    &mut skipped,
                                    &p,
                                );
                                continue;
                            }
                            if (attrs & FILE_ATTR_DIRECTORY) != 0 {
                                folders.push(p);
                                continue;
                            }
                        }
                        Err(e) => {
                            failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                            push_skip(&mut skipped, format!("{}：{e}", p.display()));
                            failed_items += 1;
                            continue;
                        }
                    }

                    // Delete file with optional ReadOnly clearing, sharing-violation retry, and attribute restoration on failure.
                    let max_attempts = opts.sharing_retries.min(2);
                    let mut attempt = 0u32;
                    loop {
                        if has_reparse_point_in_ancestors(&p).unwrap_or(true) {
                            failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                            push_skip(
                                &mut skipped,
                                format!("{}：删除前路径变成链接/重解析项，已拒绝", p.display()),
                            );
                            failed_items += 1;
                            break;
                        }
                        let attrs = match get_file_attrs_win32(&p) {
                            Ok(None) => break,
                            Ok(Some(a)) => a,
                            Err(e) => {
                                failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                                push_skip(&mut skipped, format!("{}：{e}", p.display()));
                                failed_items += 1;
                                break;
                            }
                        };
                        if (attrs & (FILE_ATTR_DIRECTORY | FILE_ATTR_REPARSE_POINT)) != 0 {
                            failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                            push_skip(
                                &mut skipped,
                                format!("{}：删除前文件类型改变，已拒绝", p.display()),
                            );
                            failed_items += 1;
                            break;
                        }
                        let file_len = std::fs::metadata(&p).map(|m| m.len()).unwrap_or(0);
                        let mut ro_changed = false;
                        if opts.clear_read_only_files && (attrs & FILE_ATTR_READONLY) != 0 {
                            match clear_readonly_attr(&p) {
                                Ok(changed) => ro_changed = changed,
                                Err(e) => {
                                    failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                                    push_skip(&mut skipped, format!("{}：{e}", p.display()));
                                    failed_items += 1;
                                    break;
                                }
                            }
                        }
                        match std::fs::remove_file(&p) {
                            Ok(()) => {
                                deleted_files += 1;
                                freed_bytes = freed_bytes.saturating_add(file_len);
                                break;
                            }
                            Err(e) if e.kind() == std::io::ErrorKind::NotFound => break,
                            Err(e) => {
                                if ro_changed && p.exists() {
                                    if let Err(re) = restore_readonly_attr(&p) {
                                        failed_items += 1;
                                        push_skip(&mut skipped, re);
                                    }
                                }
                                let os_code = e.raw_os_error().unwrap_or(0);
                                if (os_code == 32 || os_code == 33)
                                    && attempt < max_attempts
                                    && retry_wait_ms < 2000
                                {
                                    if check_stop(&mut cancelled, &mut game_started) {
                                        break;
                                    }
                                    attempt += 1;
                                    retry_wait_ms += 100;
                                    std::thread::sleep(std::time::Duration::from_millis(100));
                                    if check_stop(&mut cancelled, &mut game_started) {
                                        break;
                                    }
                                    continue;
                                }
                                failed_files.insert(p.to_string_lossy().to_ascii_lowercase());
                                push_skip(&mut skipped, format!("{}：{e}", p.display()));
                                failed_items += 1;
                                break;
                            }
                        }
                    }
                    if game_started || cancelled {
                        break;
                    }
                }
                if opts.remove_empty_dirs {
                    visited_folders.push(folder);
                }
                if game_started || cancelled {
                    break;
                }
            }
            if game_started || cancelled {
                break;
            }
        }

        // Remove visited empty subdirectories bottom-up (never removing cache roots).
        if !game_started && !cancelled && !visited_folders.is_empty() {
            for folder in visited_folders.iter().rev() {
                let key = folder.to_string_lossy().to_ascii_lowercase();
                if valid_root_keys.contains(&key) {
                    continue;
                }
                if check_stop(&mut cancelled, &mut game_started) {
                    break;
                }
                if has_reparse_point_in_ancestors(folder).unwrap_or(true)
                    || is_reparse_point(folder)
                {
                    continue;
                }
                let is_empty = match std::fs::read_dir(folder) {
                    Ok(mut rd) => rd.next().is_none(),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
                    Err(e) => {
                        failed_items += 1;
                        push_skip(
                            &mut skipped,
                            format!("{}：空目录无法枚举：{e}", folder.display()),
                        );
                        continue;
                    }
                };
                if is_empty {
                    let ro = clear_readonly_attr(folder).unwrap_or(false);
                    if let Err(e) = std::fs::remove_dir(folder) {
                        if e.kind() != std::io::ErrorKind::NotFound {
                            if ro {
                                let _ = restore_readonly_attr(folder);
                            }
                            failed_items += 1;
                            push_skip(
                                &mut skipped,
                                format!("{}：空目录未能删除：{e}", folder.display()),
                            );
                        }
                    }
                }
            }
        }

        // Post-cleanup verification: walk every valid root and count actual remaining files.
        if !game_started && !cancelled {
            verification_complete = true;
            'verify: for (root, _) in &valid_roots {
                let mut pending = vec![root.clone()];
                while let Some(folder) = pending.pop() {
                    if check_stop(&mut cancelled, &mut game_started) {
                        verification_complete = false;
                        break 'verify;
                    }
                    if has_reparse_point_in_ancestors(&folder).unwrap_or(true)
                        || is_reparse_point(&folder)
                    {
                        verification_complete = false;
                        skip_link(&mut linked_paths, &mut skipped_links, &mut skipped, &folder);
                        continue;
                    }
                    let rd = match std::fs::read_dir(&folder) {
                        Ok(r) => r,
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
                        Err(e) => {
                            verification_complete = false;
                            failed_items += 1;
                            push_skip(
                                &mut skipped,
                                format!("{}：无法核对残留：{e}", folder.display()),
                            );
                            continue;
                        }
                    };
                    for entry in rd {
                        if check_stop(&mut cancelled, &mut game_started) {
                            verification_complete = false;
                            break 'verify;
                        }
                        let p = match entry {
                            Ok(e) => e.path(),
                            Err(e) => {
                                verification_complete = false;
                                failed_items += 1;
                                push_skip(
                                    &mut skipped,
                                    format!("{}：无法核对残留：{e}", folder.display()),
                                );
                                continue;
                            }
                        };
                        match get_file_attrs_win32(&p) {
                            Ok(None) => continue,
                            Ok(Some(attrs)) => {
                                if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
                                    verification_complete = false;
                                    skip_link(
                                        &mut linked_paths,
                                        &mut skipped_links,
                                        &mut skipped,
                                        &p,
                                    );
                                    continue;
                                }
                                if (attrs & FILE_ATTR_DIRECTORY) != 0 {
                                    pending.push(p);
                                    continue;
                                }
                                remaining_files += 1;
                                let key = p.to_string_lossy().to_ascii_lowercase();
                                if failed_files.insert(key) {
                                    failed_items += 1;
                                    push_skip(
                                        &mut skipped,
                                        format!("{}：清理后仍存在或重新生成，请重试", p.display()),
                                    );
                                }
                            }
                            Err(e) => {
                                verification_complete = false;
                                failed_items += 1;
                                push_skip(
                                    &mut skipped,
                                    format!("{}：无法核对残留：{e}", p.display()),
                                );
                            }
                        }
                    }
                }
            }
        }
    }

    let partial = failed_items > 0
        || skipped_links > 0
        || game_started
        || cancelled
        || remaining_files > 0
        || (!verification_complete && !valid_roots.is_empty());
    let freed_mb = ((freed_bytes as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0;
    let mut message = format!("已删除 {deleted_files} 个缓存文件，释放 {freed_mb:.1} MB。");
    if game_started {
        message.push_str(" 检测到三角洲已启动，已停止剩余清理。");
    } else if cancelled {
        message.push_str(" 清理已取消。");
    } else if failed_items > 0 {
        message.push_str(&format!(" {failed_items} 项未完成。"));
    } else if skipped_links > 0 {
        message.push_str(&format!(" {skipped_links} 个链接/重解析项已跳过。"));
    }
    if verification_complete {
        message.push_str(&format!(" 已核对剩余 {remaining_files} 个文件。"));
    } else {
        message.push_str(" 残留核对未完成，请按未完成原因处理后重试。");
    }

    ShaderCleanReport {
        freed_bytes,
        deleted_files,
        failed_items,
        skipped_links,
        remaining_files,
        verification_complete,
        game_started,
        cancelled,
        partial,
        message,
        skipped,
    }
}

fn dir_size_bytes(path: &Path) -> u64 {
    if !path.is_dir()
        || is_reparse_point(path)
        || has_reparse_point_in_ancestors(path).unwrap_or(true)
    {
        return 0;
    }
    let mut total = 0u64;
    let Ok(rd) = std::fs::read_dir(path) else {
        return 0;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if is_reparse_point(&p) {
            continue;
        }
        if let Ok(meta) = entry.metadata() {
            if meta.is_dir() {
                total = total.saturating_add(dir_size_bytes(&p));
            } else {
                total = total.saturating_add(meta.len());
            }
        }
    }
    total
}

struct CleanupTargetDef {
    name: &'static str,
    paths: Vec<PathBuf>,
    note: &'static str,
    is_shader: bool,
    file_pattern: Option<&'static str>,
}

fn matches_simple_glob_ascii(name: &str, pattern: &str) -> bool {
    let name_low = name.to_ascii_lowercase();
    let pat_low = pattern.to_ascii_lowercase();
    if let Some((prefix, suffix)) = pat_low.split_once('*') {
        name_low.len() >= prefix.len() + suffix.len()
            && name_low.starts_with(prefix)
            && name_low.ends_with(suffix)
    } else {
        name_low == pat_low
    }
}

fn dir_size_bytes_with_pattern(path: &Path, file_pattern: Option<&str>) -> u64 {
    let Some(pat) = file_pattern else {
        return dir_size_bytes(path);
    };
    if !path.is_dir()
        || is_reparse_point(path)
        || has_reparse_point_in_ancestors(path).unwrap_or(true)
    {
        return 0;
    }
    let Ok(rd) = std::fs::read_dir(path) else {
        return 0;
    };
    let mut total = 0u64;
    for entry in rd.flatten() {
        let p = entry.path();
        if is_reparse_point(&p) {
            continue;
        }
        let name = entry.file_name().to_string_lossy().into_owned();
        if !matches_simple_glob_ascii(&name, pat) {
            continue;
        }
        if let Ok(meta) = entry.metadata() {
            if !meta.is_dir() {
                total = total.saturating_add(meta.len());
            }
        }
    }
    total
}

fn clean_matching_files_top_level(path: &Path, pattern: &str) -> (u64, i32) {
    if !path.is_dir()
        || is_reparse_point(path)
        || has_reparse_point_in_ancestors(path).unwrap_or(true)
    {
        return (0, 0);
    }
    let Ok(rd) = std::fs::read_dir(path) else {
        return (0, 0);
    };
    let mut freed = 0u64;
    let mut failed = 0i32;
    for entry in rd.flatten() {
        let p = entry.path();
        if is_reparse_point(&p) || has_reparse_point_in_ancestors(&p).unwrap_or(true) {
            continue;
        }
        let name = entry.file_name().to_string_lossy().into_owned();
        if !matches_simple_glob_ascii(&name, pattern) {
            continue;
        }
        let Ok(Some(attrs)) = get_file_attrs_win32(&p) else {
            continue;
        };
        if (attrs & (FILE_ATTR_DIRECTORY | FILE_ATTR_REPARSE_POINT)) != 0 {
            continue;
        }
        let file_len = std::fs::metadata(&p).map(|m| m.len()).unwrap_or(0);
        match std::fs::remove_file(&p) {
            Ok(()) => freed = freed.saturating_add(file_len),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(_) => failed += 1,
        }
    }
    (freed, failed)
}

fn cleanup_targets_list() -> Vec<CleanupTargetDef> {
    let local = std::env::var("LOCALAPPDATA")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .or_else(|| {
            std::env::var("USERPROFILE")
                .ok()
                .filter(|s| !s.trim().is_empty())
                .map(|u| {
                    PathBuf::from(u)
                        .join("AppData")
                        .join("Local")
                        .to_string_lossy()
                        .into_owned()
                })
        })
        .unwrap_or_default();
    let temp = std::env::var("TEMP").unwrap_or_default();
    let win = std::env::var("SystemRoot")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| r"C:\Windows".to_string());
    let local_path = |parts: &[&str]| -> Vec<PathBuf> {
        if local.is_empty() {
            return Vec::new();
        }
        let mut p = PathBuf::from(&local);
        for part in parts {
            p.push(part);
        }
        vec![p]
    };
    let win_path = |parts: &[&str]| -> PathBuf {
        let mut p = PathBuf::from(&win);
        for part in parts {
            p.push(part);
        }
        p
    };

    let user_temp_paths = if !local.is_empty() {
        vec![PathBuf::from(&local).join("Temp")]
    } else if !temp.is_empty() {
        vec![PathBuf::from(&temp)]
    } else {
        Vec::new()
    };

    let mut crash_paths = local_path(&["CrashDumps"]);
    crash_paths.push(win_path(&["LiveKernelReports"]));
    crash_paths.push(win_path(&["Minidump"]));

    let nv_paths = if local.is_empty() {
        Vec::new()
    } else {
        vec![
            PathBuf::from(&local).join("NVIDIA").join("DXCache"),
            PathBuf::from(&local).join("NVIDIA").join("GLCache"),
        ]
    };
    let amd_paths = if local.is_empty() {
        Vec::new()
    } else {
        vec![
            PathBuf::from(&local).join("AMD").join("DxCache"),
            PathBuf::from(&local).join("AMD").join("DxcCache"),
            PathBuf::from(&local).join("AMD").join("GLCache"),
        ]
    };
    let clr_paths = if local.is_empty() {
        Vec::new()
    } else {
        vec![
            PathBuf::from(&local).join("Microsoft").join("CLR_v4.0"),
            PathBuf::from(&local).join("Microsoft").join("CLR_v4.0_32"),
        ]
    };

    vec![
        CleanupTargetDef {
            name: "用户临时文件",
            paths: user_temp_paths,
            note: "个别正在使用的文件会自动跳过",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Windows 临时文件",
            paths: vec![win_path(&["Temp"])],
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Prefetch 预读取",
            paths: vec![win_path(&["Prefetch"])],
            note: "已关闭 Prefetch 时此目录不再增长",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "DirectX / D3DSCache 着色器缓存",
            paths: local_path(&["D3DSCache"]),
            note: "游戏首次启动会重新编译着色器",
            is_shader: true,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "NVIDIA 着色器缓存",
            paths: nv_paths,
            note: "其他游戏首次启动会重新编译着色器",
            is_shader: true,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "AMD 着色器缓存",
            paths: amd_paths,
            note: "其他游戏首次启动会重新编译着色器",
            is_shader: true,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Intel 着色器缓存",
            paths: local_path(&["Intel", "ShaderCache"]),
            note: "存在时清理；其他游戏首次启动会重新编译着色器",
            is_shader: true,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Windows 更新下载缓存",
            paths: vec![win_path(&["SoftwareDistribution", "Download"])],
            note: "清理后 Windows 更新需重新下载，更新服务运行时部分文件跳过",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "缩略图缓存",
            paths: local_path(&["Microsoft", "Windows", "Explorer"]),
            note: "仅清 thumbcache_*.db，资源管理器会自动重建",
            is_shader: false,
            file_pattern: Some("thumbcache_*.db"),
        },
        CleanupTargetDef {
            name: "错误报告与转储",
            paths: crash_paths,
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Windows 错误报告队列",
            paths: local_path(&["Microsoft", "Windows", "WER"]),
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "INetCache 低权限缓存",
            paths: local_path(&["Microsoft", "Windows", "INetCache"]),
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "Cryptnet URL 缓存",
            paths: local_path(&["Microsoft", "CryptnetUrlCache"]),
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "CLR / .NET 使用日志",
            paths: clr_paths,
            note: "",
            is_shader: false,
            file_pattern: None,
        },
        CleanupTargetDef {
            name: "传输优化文件",
            paths: vec![win_path(&["DeliveryOptimization"])],
            note: "",
            is_shader: false,
            file_pattern: None,
        },
    ]
}

pub fn scan_cleanup() -> Vec<Value> {
    cleanup_targets_list()
        .into_iter()
        .map(|target| {
            let size_bytes: u64 = target
                .paths
                .iter()
                .map(|p| dir_size_bytes_with_pattern(p, target.file_pattern))
                .sum();
            let joined = target
                .paths
                .iter()
                .map(|p| p.to_string_lossy().into_owned())
                .collect::<Vec<_>>()
                .join("；");
            json!({
                "name": target.name,
                "path": joined,
                "sizeMb": ((size_bytes as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0,
                "note": target.note
            })
        })
        .collect()
}

pub fn run_cleanup(ctx: &BackendCommandContext) -> Value {
    let _shader_gate = match acquire_shader_operation_gate() {
        Ok(g) => g,
        Err(e) => {
            return json!({
                "freedMb": 0.0,
                "skipped": [e]
            });
        }
    };
    let mut freed = 0u64;
    let mut skipped = Vec::new();
    let mut shader_roots = Vec::new();
    for target in cleanup_targets_list() {
        if target.is_shader {
            for p in target.paths {
                shader_roots.push((p, ShaderCleanOptions::SYSTEM_CACHE));
            }
            continue;
        }
        if let Some(pat) = target.file_pattern {
            ctx.report_progress(format!("正在清理：{}", target.name), None, "cleanup");
            for p in target.paths {
                let (bytes, failed) = clean_matching_files_top_level(&p, pat);
                freed = freed.saturating_add(bytes);
                if failed > 0 {
                    skipped.push(format!("{}：{failed} 个文件被占用，已跳过", target.name));
                }
            }
            continue;
        }
        ctx.report_progress(format!("正在清理：{}", target.name), None, "cleanup");
        let roots: Vec<(PathBuf, ShaderCleanOptions)> = target
            .paths
            .into_iter()
            .map(|p| (p, ShaderCleanOptions::GENERAL_CLEANUP))
            .collect();
        if roots.is_empty() {
            continue;
        }
        let rep = clean_roots_safe(&roots, Some(ctx), false, None);
        freed = freed.saturating_add(rep.freed_bytes);
        skipped.extend(rep.skipped);
        if rep.failed_items > 0 {
            skipped.push(format!("{}：{} 项未完成", target.name, rep.failed_items));
        }
    }
    if !shader_roots.is_empty() {
        invalidate_manual_asd_for_cleanup();
        ctx.report_progress("正在清理系统着色器缓存…", None, "cleanup");
        let rep = clean_roots_safe(&shader_roots, Some(ctx), true, None);
        freed = freed.saturating_add(rep.freed_bytes);
        skipped.extend(rep.skipped);
        if rep.game_started {
            skipped.push("系统着色器缓存：检测到三角洲启动，已停止剩余清理".to_string());
        } else if rep.cancelled {
            skipped.push("系统着色器缓存：清理已取消".to_string());
        } else if rep.failed_items > 0 {
            skipped.push(format!("系统着色器缓存：{} 项未完成", rep.failed_items));
        }
    }
    json!({
        "freedMb": ((freed as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0,
        "skipped": skipped
    })
}

pub fn clean_system_shader_caches(ctx: &BackendCommandContext) -> Value {
    let _shader_gate = match acquire_shader_operation_gate() {
        Ok(g) => g,
        Err(e) => {
            return ShaderCleanReport {
                freed_bytes: 0,
                deleted_files: 0,
                failed_items: 1,
                skipped_links: 0,
                remaining_files: 0,
                verification_complete: false,
                game_started: false,
                cancelled: false,
                partial: true,
                message: e.clone(),
                skipped: vec![e],
            }
            .to_json();
        }
    };
    invalidate_manual_asd_for_cleanup();
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    let dirs = [
        PathBuf::from(&local).join("D3DSCache"),
        PathBuf::from(&local).join("NVIDIA").join("DXCache"),
        PathBuf::from(&local).join("NVIDIA").join("GLCache"),
        PathBuf::from(&local).join("AMD").join("DxCache"),
        PathBuf::from(&local).join("AMD").join("DxcCache"),
        PathBuf::from(&local).join("AMD").join("GLCache"),
        PathBuf::from(&local).join("Intel").join("ShaderCache"),
    ];
    let roots: Vec<(PathBuf, ShaderCleanOptions)> = dirs
        .into_iter()
        .map(|d| (d, ShaderCleanOptions::SYSTEM_CACHE))
        .collect();
    let report = clean_roots_safe(&roots, Some(ctx), true, Some("shader-cache"));
    report.to_json()
}

// ---------------- Shader Status & Diagnosis ----------------

fn format_nv_driver_version(raw: &str) -> String {
    let parts: Vec<&str> = raw.split('.').collect();
    if parts.len() == 4 {
        let p2 = parts[2];
        let p3 = parts[3];
        if let (Ok(v2), Ok(v3)) = (p2.parse::<u32>(), p3.parse::<u32>()) {
            let combined = (v2 % 10) * 10000 + v3;
            let major = combined / 100;
            let minor = combined % 100;
            return format!("{major}.{minor:02}");
        }
    }
    String::new()
}

fn read_reg_str_from_handle(hkey: HKEY, name: &str) -> String {
    let vw: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    let mut kind = 0u32;
    let mut size = 0u32;
    let st = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            std::ptr::null_mut(),
            &mut size,
        )
    };
    if st != 0 || size == 0 || size > 4096 || (kind != REG_SZ && kind != REG_EXPAND_SZ) {
        return String::new();
    }
    let mut buf = vec![0u8; size as usize];
    let st2 = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            buf.as_mut_ptr(),
            &mut size,
        )
    };
    if st2 != 0 {
        return String::new();
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    String::from_utf16_lossy(&u16s[..end])
}

fn is_nvidia_adapter(provider: &str, desc: &str, pnp: &str) -> bool {
    let pnp_up = pnp.to_ascii_uppercase();
    if pnp_up.contains("VEN_10DE") {
        return true;
    }
    if pnp_up.contains("VEN_") {
        return false;
    }
    provider.to_ascii_lowercase().contains("nvidia")
        || desc.to_ascii_lowercase().contains("nvidia")
}

#[derive(Debug, Clone)]
struct NvidiaDriverReading {
    gpu_state: &'static str, // "Nvidia" | "NotPresent" | "Unknown"
    friendly: String,
    raw: String,
    source: &'static str, // "SetupAPI" | "注册表" | ""
    adapter: String,
    pnp: String,
}

/// Returns structured NVIDIA driver reading matching C# `ShaderInspection.ReadNvidiaDriver()`.
fn detect_nvidia_driver_reading() -> NvidiaDriverReading {
    let mut present: Vec<(String, String, String, String, bool)> = Vec::new();
    let mut any_adapter = false;
    let mut found_nvidia_native = false;
    let mut enum_complete = false;

    let h_dev_info = unsafe {
        SetupDiGetClassDevsW(
            (&GUID_DEVCLASS_DISPLAY as *const GuidRaw).cast::<c_void>(),
            std::ptr::null(),
            std::ptr::null_mut(),
            DIGCF_PRESENT,
        )
    };
    if !h_dev_info.is_null() && h_dev_info != INVALID_HANDLE_VALUE {
        let mut idx = 0u32;
        loop {
            let mut data = SpDevinfoData {
                cb_size: std::mem::size_of::<SpDevinfoData>() as u32,
                class_guid: GUID_DEVCLASS_DISPLAY,
                dev_inst: 0,
                reserved: 0,
            };
            if unsafe {
                SetupDiEnumDeviceInfo(
                    h_dev_info,
                    idx,
                    (&mut data as *mut SpDevinfoData).cast::<c_void>(),
                )
            } == 0
            {
                let err = unsafe { GetLastError() };
                if err == ERROR_NO_MORE_ITEMS_VAL {
                    enum_complete = true;
                }
                break;
            }
            idx += 1;
            any_adapter = true;
            let mut id_buf = [0u16; 512];
            let pnp = if unsafe {
                SetupDiGetDeviceInstanceIdW(
                    h_dev_info,
                    (&mut data as *mut SpDevinfoData).cast::<c_void>(),
                    id_buf.as_mut_ptr(),
                    id_buf.len() as u32,
                    std::ptr::null_mut(),
                )
            } != 0
            {
                let end = id_buf.iter().position(|&c| c == 0).unwrap_or(id_buf.len());
                String::from_utf16_lossy(&id_buf[..end])
            } else {
                String::new()
            };

            let mut read_prop = |prop: u32| -> String {
                let mut buf = [0u8; 1024];
                let mut req = 0u32;
                let mut reg_ty = 0u32;
                if unsafe {
                    SetupDiGetDeviceRegistryPropertyW(
                        h_dev_info,
                        (&mut data as *mut SpDevinfoData).cast::<c_void>(),
                        prop,
                        &mut reg_ty,
                        buf.as_mut_ptr(),
                        buf.len() as u32,
                        &mut req,
                    )
                } != 0
                {
                    let len = (req as usize).min(buf.len());
                    let u16s: Vec<u16> = buf[..len]
                        .chunks_exact(2)
                        .map(|c| u16::from_le_bytes([c[0], c[1]]))
                        .collect();
                    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
                    String::from_utf16_lossy(&u16s[..end])
                } else {
                    String::new()
                }
            };
            let mut desc = read_prop(SPDRP_DEVICEDESC);
            if desc.trim().is_empty() {
                desc = read_prop(SPDRP_FRIENDLYNAME);
            }
            let mut raw = String::new();
            let mut provider = String::new();
            let mut drv_desc = String::new();
            let hkey = unsafe {
                SetupDiOpenDevRegKey(
                    h_dev_info,
                    (&mut data as *mut SpDevinfoData).cast::<c_void>(),
                    DICS_FLAG_GLOBAL,
                    0,
                    DIREG_DRV,
                    KEY_READ,
                )
            };
            if !hkey.is_null() && hkey != INVALID_HANDLE_VALUE {
                raw = read_reg_str_from_handle(hkey, "DriverVersion");
                provider = read_reg_str_from_handle(hkey, "ProviderName");
                drv_desc = read_reg_str_from_handle(hkey, "DriverDesc");
                unsafe { RegCloseKey(hkey) };
            }
            if desc.trim().is_empty() {
                desc = drv_desc;
            }
            if !is_nvidia_adapter(&provider, &desc, &pnp) {
                continue;
            }
            found_nvidia_native = true;
            let friendly = format_nv_driver_version(&raw);
            if friendly.is_empty() {
                continue;
            }
            let mut st = 0u32;
            let mut prob = 0u32;
            let cm_ok = unsafe { CM_Get_DevNode_Status(&mut st, &mut prob, data.dev_inst, 0) } == 0;
            let healthy = cm_ok && (st & DN_HAS_PROBLEM) == 0 && prob == 0;
            present.push((desc, pnp, raw, friendly, healthy));
        }
        unsafe { SetupDiDestroyDeviceInfoList(h_dev_info) };
    }

    if !present.is_empty() {
        present.sort_by(|a, b| {
            let ha = u8::from(a.4);
            let hb = u8::from(b.4);
            let va = to_version_number(&a.3).unwrap_or(0);
            let vb = to_version_number(&b.3).unwrap_or(0);
            hb.cmp(&ha).then_with(|| vb.cmp(&va))
        });
        let chosen = &present[0];
        return NvidiaDriverReading {
            gpu_state: "Nvidia",
            friendly: chosen.3.clone(),
            raw: chosen.2.clone(),
            source: "SetupAPI",
            adapter: chosen.0.clone(),
            pnp: chosen.1.clone(),
        };
    }

    if enum_complete && any_adapter {
        return if found_nvidia_native {
            NvidiaDriverReading {
                gpu_state: "Nvidia",
                friendly: String::new(),
                raw: String::new(),
                source: "SetupAPI",
                adapter: String::new(),
                pnp: String::new(),
            }
        } else {
            NvidiaDriverReading {
                gpu_state: "NotPresent",
                friendly: String::new(),
                raw: String::new(),
                source: "",
                adapter: String::new(),
                pnp: String::new(),
            }
        };
    }

    let mut found_nvidia_registry = false;
    let mut best: Option<(u32, String, String, String)> = None;
    for sub in reg_enum_subkeys(HKEY_LOCAL_MACHINE, DISPLAY_CLASS_PATH) {
        if sub.len() != 4 || !sub.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        let full = format!(r"{DISPLAY_CLASS_PATH}\{sub}");
        let desc = reg_read_string(HKEY_LOCAL_MACHINE, &full, "DriverDesc").unwrap_or_default();
        let prov = reg_read_string(HKEY_LOCAL_MACHINE, &full, "ProviderName").unwrap_or_default();
        let match_id =
            reg_read_string(HKEY_LOCAL_MACHINE, &full, "MatchingDeviceId").unwrap_or_default();
        if is_nvidia_adapter(&prov, &desc, &match_id) {
            found_nvidia_registry = true;
            let raw = reg_read_string(HKEY_LOCAL_MACHINE, &full, "DriverVersion").unwrap_or_default();
            let friendly = format_nv_driver_version(&raw);
            if let Some(num) = to_version_number(&friendly) {
                if best.as_ref().map(|b| num > b.0).unwrap_or(true) {
                    let adapter = if desc.is_empty() { sub } else { desc };
                    best = Some((num, friendly, raw, adapter));
                }
            }
        }
    }
    if let Some((_, friendly, raw, adapter)) = best {
        return NvidiaDriverReading {
            gpu_state: "Nvidia",
            friendly,
            raw,
            source: "注册表",
            adapter,
            pnp: String::new(),
        };
    }
    if found_nvidia_native || found_nvidia_registry {
        NvidiaDriverReading {
            gpu_state: "Nvidia",
            friendly: String::new(),
            raw: String::new(),
            source: "",
            adapter: String::new(),
            pnp: String::new(),
        }
    } else {
        NvidiaDriverReading {
            gpu_state: "Unknown",
            friendly: String::new(),
            raw: String::new(),
            source: "",
            adapter: String::new(),
            pnp: String::new(),
        }
    }
}

fn check_process_running_any(targets: &[&str]) -> Result<Option<String>, String> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("无法创建进程快照（Win32={err}）。"));
    }
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let mut found = None;
    if unsafe { Process32FirstW(snap, &mut entry) } != 0 {
        loop {
            let end = entry
                .szExeFile
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(entry.szExeFile.len());
            let name = String::from_utf16_lossy(&entry.szExeFile[..end]);
            if targets.iter().any(|t| name.eq_ignore_ascii_case(t)) {
                found = Some(name);
                break;
            }
            if unsafe { Process32NextW(snap, &mut entry) } == 0 {
                break;
            }
        }
    } else {
        let err = unsafe { GetLastError() };
        unsafe { CloseHandle(snap) };
        return Err(format!("无法枚举进程列表（Win32={err}）。"));
    }
    unsafe {
        CloseHandle(snap);
    }
    Ok(found)
}

fn is_delta_game_running() -> bool {
    check_process_running_any(&[GAME_EXE_NAME])
        .map(|o| o.is_some())
        .unwrap_or(true)
}

fn is_delta_game_running_best_effort() -> bool {
    check_process_running_any(&[GAME_EXE_NAME])
        .ok()
        .flatten()
        .is_some()
}

fn looks_like_game_payload(path: &Path) -> bool {
    if !path.is_dir() || is_reparse_point(path) {
        return false;
    }
    path.join("Binaries")
        .join("Win64")
        .join(GAME_EXE_NAME)
        .is_file()
        || path.join("Content").join("Paks").is_dir()
}

fn normalize_scope_root(raw: &str) -> Result<PathBuf, String> {
    let trimmed = raw.trim().trim_matches('"');
    if trimmed.is_empty() || trimmed.starts_with(r"\\") || trimmed.starts_with("//") {
        return Err("安装目录必须是已识别的本地绝对路径。".to_string());
    }
    let bytes = trimmed.as_bytes();
    if bytes.len() < 3
        || !bytes[0].is_ascii_alphabetic()
        || bytes[1] != b':'
        || (bytes[2] != b'\\' && bytes[2] != b'/')
    {
        return Err("安装目录必须是已识别的本地绝对路径。".to_string());
    }
    let full = full_path_preserve_case(Path::new(trimmed))
        .map_err(|_| "安装目录必须是已识别的本地绝对路径。".to_string())?;
    let full_str = full.to_string_lossy();
    if full_str.starts_with(r"\\") {
        return Err("安装目录必须是已识别的本地绝对路径。".to_string());
    }
    Ok(full)
}

fn payload_key_for_root(root: &Path) -> String {
    let nested = root.join("DeltaForce");
    if looks_like_game_payload(&nested) {
        full_path_upper(&nested).trim_end_matches(['\\', '/']).to_string()
    } else {
        full_path_upper(root).trim_end_matches(['\\', '/']).to_string()
    }
}

fn normalize_inventory_paths(roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut unique: Vec<PathBuf> = Vec::new();
    let mut seen_exact: HashSet<String> = HashSet::new();
    for r in roots {
        let Ok(norm) = normalize_scope_root(&r.to_string_lossy()) else {
            continue;
        };
        let key = norm.to_string_lossy().to_uppercase();
        if seen_exact.insert(key) {
            unique.push(norm);
        }
    }
    let mut by_payload: std::collections::HashMap<String, Vec<PathBuf>> =
        std::collections::HashMap::new();
    for r in unique {
        let pk = payload_key_for_root(&r);
        by_payload.entry(pk).or_default().push(r);
    }
    let mut chosen: Vec<PathBuf> = by_payload
        .into_values()
        .filter_map(|mut group| {
            group.sort_by(|a, b| {
                let sa = a.to_string_lossy();
                let sb = b.to_string_lossy();
                sa.len()
                    .cmp(&sb.len())
                    .then_with(|| sa.to_uppercase().cmp(&sb.to_uppercase()))
            });
            group.into_iter().next()
        })
        .collect();
    chosen.sort_by(|a, b| {
        a.to_string_lossy()
            .to_uppercase()
            .cmp(&b.to_string_lossy().to_uppercase())
    });
    chosen
}

fn try_normalize_game_root(raw: &str) -> Option<PathBuf> {
    let p = normalize_scope_root(raw).ok()?;
    if !p.is_dir() || is_reparse_point(&p) {
        return None;
    }
    if looks_like_game_payload(&p) || looks_like_game_payload(&p.join("DeltaForce")) {
        Some(p)
    } else {
        None
    }
}

fn push_unique_root(roots: &mut Vec<PathBuf>, seen: &mut HashSet<String>, cand: &str) {
    if let Some(norm) = try_normalize_game_root(cand) {
        let key = norm.to_string_lossy().to_ascii_lowercase();
        if seen.insert(key) {
            roots.push(norm);
        }
    }
}

fn discover_all_game_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    let mut seen = HashSet::new();

    // 1. User settings (GameInstallRoots & GameRootOverride)
    let settings_path = app_data_root().join("settings.json");
    if let Ok(raw) = std::fs::read_to_string(&settings_path) {
        if let Ok(v) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) {
            if let Some(arr) = v
                .get("GameInstallRoots")
                .or_else(|| v.get("gameInstallRoots"))
                .and_then(Value::as_array)
            {
                for item in arr {
                    if let Some(s) = item.as_str() {
                        push_unique_root(&mut roots, &mut seen, s);
                    }
                }
            }
            if let Some(s) = v
                .get("GameRootOverride")
                .or_else(|| v.get("gameRootOverride"))
                .and_then(Value::as_str)
            {
                push_unique_root(&mut roots, &mut seen, s);
            }
        }
    }

    // 2. WeGame registry
    let wegame_key = r"SOFTWARE\WOW6432Node\Tencent\WeGame\Games";
    for sub in reg_enum_subkeys(HKEY_LOCAL_MACHINE, wegame_key) {
        let full = format!(r"{wegame_key}\{sub}");
        if let Some(loc) = reg_read_string(HKEY_LOCAL_MACHINE, &full, "InstallLocation") {
            let low = loc.to_ascii_lowercase();
            if low.contains("deltaforce") || loc.contains("三角洲") {
                push_unique_root(&mut roots, &mut seen, &loc);
            }
        }
    }

    // 3. Steam registry & libraryfolders.vdf
    if let Some(steam_path) =
        reg_read_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
    {
        let mut steam_libs = vec![PathBuf::from(&steam_path)];
        let vdf_path = PathBuf::from(&steam_path)
            .join("steamapps")
            .join("libraryfolders.vdf");
        if let Ok(vdf) = std::fs::read_to_string(&vdf_path) {
            for line in vdf.lines() {
                let t = line.trim();
                if t.starts_with("\"path\"") {
                    let parts: Vec<&str> = t.split('"').collect();
                    if parts.len() >= 4 {
                        let lib = parts[3].replace("\\\\", "\\");
                        steam_libs.push(PathBuf::from(lib));
                    }
                }
            }
        }
        for lib in steam_libs {
            let df = lib.join("steamapps").join("common").join("Delta Force");
            push_unique_root(&mut roots, &mut seen, &df.to_string_lossy());
        }
    }

    // 4. Common WeGame / Launcher paths across drives C..Z
    for drive_byte in b'C'..=b'Z' {
        let drv = format!("{}:\\", drive_byte as char);
        let drv_path = PathBuf::from(&drv);
        if !drv_path.is_dir() {
            continue;
        }
        for rel in [
            r"WeGameApps\rail_apps",
            r"Program Files\WeGameApps\rail_apps",
            r"Program Files (x86)\WeGameApps\rail_apps",
            r"Games\WeGameApps\rail_apps",
            r"Games",
        ] {
            let base = drv_path.join(rel);
            if let Ok(rd) = std::fs::read_dir(&base) {
                for entry in rd.flatten() {
                    let name = entry.file_name().to_string_lossy().into_owned();
                    let low = name.to_ascii_lowercase();
                    if low.contains("deltaforce") || low.contains("delta force") || name.contains("三角洲") {
                        push_unique_root(&mut roots, &mut seen, &entry.path().to_string_lossy());
                    }
                }
            }
        }
    }

    normalize_inventory_paths(&roots)
}

/// Validates caller `selection` against the discovered inventory matching C# `GameInstallationScope.Enter`.
fn validate_game_installation_selection(
    selection: Option<&Value>,
    known_raw: &[PathBuf],
    require_choice: bool,
) -> Result<(Vec<PathBuf>, String), String> {
    let known = normalize_inventory_paths(known_raw);
    let expected_inv_id = compute_inventory_id(&known);
    let sel = match selection {
        None | Some(Value::Null) => {
            if require_choice && known.len() > 1 {
                return Err(
                    "识别到多个三角洲安装目录，请先选择一个目录或全部目录，再执行操作。"
                        .to_string(),
                );
            }
            return Ok((known, expected_inv_id));
        }
        Some(v) => v,
    };

    let Some(roots_arr) = sel
        .get("roots")
        .or_else(|| sel.get("Roots"))
        .and_then(Value::as_array)
    else {
        return Err("安装目录清单已变化，请重新选择操作目录。".to_string());
    };
    let inv_id = sel
        .get("inventoryId")
        .or_else(|| sel.get("InventoryId"))
        .and_then(Value::as_str)
        .unwrap_or("");
    if roots_arr.len() > 64 || inv_id != expected_inv_id {
        return Err("安装目录清单已变化，请重新选择操作目录。".to_string());
    }

    let all_installations = sel
        .get("allInstallations")
        .or_else(|| sel.get("AllInstallations"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let shared_confirmed = sel
        .get("sharedCleanupConfirmed")
        .or_else(|| sel.get("SharedCleanupConfirmed"))
        .and_then(Value::as_bool)
        .unwrap_or(false);

    let known_set: HashSet<String> = known
        .iter()
        .map(|p| p.to_string_lossy().to_uppercase())
        .collect();
    let mut requested: Vec<PathBuf> = Vec::with_capacity(roots_arr.len());
    let mut seen_req: HashSet<String> = HashSet::new();
    for item in roots_arr {
        let Some(raw) = item.as_str() else {
            return Err(
                "操作目录选择无效，未执行操作。请重新选择一个目录或全部目录。".to_string(),
            );
        };
        let norm = normalize_scope_root(raw)?;
        let key = norm.to_string_lossy().to_uppercase();
        if !seen_req.insert(key.clone()) || !known_set.contains(&key) {
            return Err(
                "操作目录选择无效，未执行操作。请重新选择一个目录或全部目录。".to_string(),
            );
        }
        requested.push(norm);
    }

    let count_ok = if all_installations {
        requested.len() == known.len()
    } else {
        requested.len() == 1
    };
    if requested.len() != roots_arr.len()
        || !count_ok
        || (!all_installations && shared_confirmed)
    {
        return Err("操作目录选择无效，未执行操作。请重新选择一个目录或全部目录。".to_string());
    }

    Ok((requested, expected_inv_id))
}

fn resolve_game_roots_checked(
    selection: Option<&Value>,
    require_choice: bool,
) -> Result<(Vec<PathBuf>, Vec<PathBuf>, String), String> {
    let known = discover_all_game_roots();
    let (selected, inv_id) = validate_game_installation_selection(selection, &known, require_choice)?;
    Ok((selected, known, inv_id))
}

pub fn resolve_game_roots(selection: Option<&Value>) -> Vec<PathBuf> {
    resolve_game_roots_checked(selection, false)
        .map(|(roots, _, _)| roots)
        .unwrap_or_default()
}

fn find_pso_cache_paths(roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for root in roots {
        for cand in [
            root.join("DeltaForce").join("Saved").join("PSOCache"),
            root.join("Saved").join("PSOCache"),
        ] {
            if cand.is_dir() && !is_reparse_point(&cand) {
                let key = cand.to_string_lossy().to_ascii_lowercase();
                if seen.insert(key) {
                    out.push(cand);
                }
            }
        }
    }
    out
}

fn to_version_number(friendly: &str) -> Option<u32> {
    let parts: Vec<&str> = friendly.split('.').collect();
    if parts.len() != 2 {
        return None;
    }
    let maj = parts[0].parse::<u32>().ok()?;
    let min = parts[1].parse::<u32>().ok()?;
    if maj > 9999 || min > 99 {
        return None;
    }
    Some(maj * 100 + min)
}

pub fn get_shader_status(selection: Option<&Value>) -> Value {
    if let Some(blocker) = custom_game_mode_blocker() {
        return json!({
            "isNvidia": false,
            "gpuDetectionState": "NotPresent",
            "driverVersion": "",
            "driverVersionRaw": "",
            "driverVersionSource": "",
            "driverAdapterName": "",
            "driverState": "NotApplicable",
            "driverAdvice": blocker,
            "psoCachePath": "",
            "psoCachePaths": [],
            "psoCacheSizeMb": 0.0,
            "isGameRunning": false
        });
    }
    let reading = detect_nvidia_driver_reading();
    let is_nv = reading.gpu_state == "Nvidia";
    let (driver_state, advice) = if reading.gpu_state == "Unknown" {
        ("NotApplicable", "显卡信息读取失败，暂无法判定 N 卡驱动状态。".to_string())
    } else if !is_nv {
        ("NotApplicable", "未检测到 N 卡，无需驱动适配检查（AMD / Intel 显卡可忽略本项）。".to_string())
    } else if reading.friendly.is_empty() {
        ("NotApplicable", "驱动版本读取失败，请通过 GeForce App / nvidia.cn 确认驱动版本。".to_string())
    } else if let Some(num) = to_version_number(&reading.friendly) {
        if num < MIN_DRIVER_VERSION {
            ("TooOld", format!("⚠ 驱动过老（{}）：着色器渲染使用旧方法，不适合现在的三角洲。建议升级到 576.88 或更新的驱动，并在升级后一键清除旧着色器文件重新编译。", reading.friendly))
        } else if num / 100 == 591 {
            ("ProblemSeries", format!("⚠ 591 系问题驱动（{}）：本工具将此系列列为三角洲兼容性问题驱动。建议更换其他系列的合适驱动；更换后清理旧着色器并重新预热。", reading.friendly))
        } else {
            ("Ok", format!("✓ 已读取驱动版本（{}），缓存状态请查看着色器健康检测。", reading.friendly))
        }
    } else {
        ("NotApplicable", "驱动版本读取失败，请通过 GeForce App / nvidia.cn 确认驱动版本。".to_string())
    };

    let roots = resolve_game_roots(selection);
    let pso_paths = find_pso_cache_paths(&roots);
    let pso_strings: Vec<String> = pso_paths
        .iter()
        .map(|p| p.to_string_lossy().into_owned())
        .collect();
    let pso_first = pso_strings.first().cloned().unwrap_or_default();
    let pso_bytes: u64 = pso_paths.iter().map(|p| dir_size_bytes(p)).sum();
    let pso_mb = ((pso_bytes as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0;

    json!({
        "isNvidia": is_nv,
        "gpuDetectionState": reading.gpu_state,
        "driverVersion": reading.friendly,
        "driverVersionRaw": reading.raw,
        "driverVersionSource": reading.source,
        "driverAdapterName": reading.adapter,
        "driverState": driver_state,
        "driverAdvice": advice,
        "psoCachePath": pso_first,
        "psoCachePaths": pso_strings,
        "psoCacheSizeMb": pso_mb,
        "isGameRunning": is_delta_game_running_best_effort()
    })
}

fn find_dx_cache_path(game_ver_dir: &Path) -> Option<PathBuf> {
    let sm6 = game_ver_dir.join("SM6").join("DXCache");
    if sm6.is_dir() && !is_reparse_point(&sm6) {
        return Some(sm6);
    }
    let sm5 = game_ver_dir.join("SM5").join("DXCache");
    if sm5.is_dir() && !is_reparse_point(&sm5) {
        return Some(sm5);
    }
    None
}

fn diagnose_pso_at(pso_path: Option<&Path>) -> Value {
    let Some(pso) = pso_path else {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 PSOCache 目录（游戏尚未安装或未生成过着色器缓存）。",
            "details": [],
            "advice": "进入一次游戏让着色器系统初始化后再来检测。"
        });
    };
    if !pso.is_dir() || is_reparse_point(pso) {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 PSOCache 目录（游戏尚未安装或未生成过着色器缓存）。",
            "details": [],
            "advice": "进入一次游戏让着色器系统初始化后再来检测。"
        });
    }

    let pso_rd = match std::fs::read_dir(pso) {
        Ok(rd) => rd,
        Err(e) => {
            return json!({
                "level": "NotApplicable",
                "cacheLayout": "Unspecified",
                "isLayoutUncertain": false,
                "systemCache": Value::Null,
                "summary": format!("无法读取 PSOCache 目录：{e}"),
                "details": [],
                "advice": "请退出游戏并检查缓存目录访问权限后重新检测。"
            });
        }
    };
    let mut game_ver_dirs: Vec<PathBuf> = Vec::new();
    for item in pso_rd {
        match item {
            Ok(entry) => {
                let p = entry.path();
                if p.is_dir() && !is_reparse_point(&p) {
                    game_ver_dirs.push(p);
                }
            }
            Err(e) => {
                return json!({
                    "level": "NotApplicable",
                    "cacheLayout": "Unspecified",
                    "isLayoutUncertain": false,
                    "systemCache": Value::Null,
                    "summary": format!("无法完整读取 PSOCache 目录：{e}"),
                    "details": [],
                    "advice": "请退出游戏并检查缓存目录访问权限后重新检测。"
                });
            }
        }
    }
    game_ver_dirs.sort();

    let mut details = vec![
        format!("GameVer 文件夹：{} 个", game_ver_dirs.len()),
        format!("临时通用判定：GameVer 达到 {GAME_VER_ABNORMAL_THRESHOLD} 个及以上即判异常；AMD / Intel / NVIDIA 均适用。"),
    ];
    for dir in &game_ver_dirs {
        if let Some(name) = dir.file_name().and_then(|n| n.to_str()) {
            details.push(format!("· {name}"));
        }
    }

    if game_ver_dirs.is_empty() {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "PSOCache 下还没有 GameVer 文件夹（游戏尚未生成着色器缓存）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    }

    if game_ver_dirs.len() >= GAME_VER_ABNORMAL_THRESHOLD {
        return json!({
            "level": "Abnormal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("临时通用判定为着色器异常：检测到 {} 个 GameVer 版本文件夹，达到异常阈值（≥{GAME_VER_ABNORMAL_THRESHOLD}；AMD / Intel / NVIDIA 通用）。", game_ver_dirs.len()),
            "details": details,
            "advice": "建议：一键清除旧着色器文件，然后进入游戏重新预热着色器。"
        });
    }

    let reading = detect_nvidia_driver_reading();
    let friendly = reading.friendly.as_str();
    if reading.gpu_state != "Nvidia" {
        if reading.gpu_state == "NotPresent" {
            return json!({
                "level": "Info",
                "cacheLayout": "Unspecified",
                "isLayoutUncertain": false,
                "systemCache": Value::Null,
                "summary": format!("临时通用判定：当前检测到 {} 个 GameVer 版本文件夹，未达到异常阈值（≥{GAME_VER_ABNORMAL_THRESHOLD}）；AMD / Intel 等非 NVIDIA 显卡暂按此规则判定。", game_ver_dirs.len()),
                "details": details,
                "advice": "当前未达到异常阈值。NVPH 文件结构深度检测仅面向 NVIDIA 显卡。"
            });
        }
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "显卡信息读取失败，暂无法判定 NVPH 结构。",
            "details": details,
            "advice": "请检查显卡驱动和设备管理器后重新检测。"
        });
    }

    let Some(dx_cache) = find_dx_cache_path(&game_ver_dirs[0]) else {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 SM6\\DXCache 或 SM5\\DXCache 目录（尚未生成可检测的缓存）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    };

    let sm_label = dx_cache
        .parent()
        .and_then(|p| p.file_name())
        .and_then(|n| n.to_str())
        .unwrap_or("SM6");
    details.push(format!("检测路径：{sm_label}\\DXCache"));

    let Some(ver_num) = to_version_number(&friendly) else {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "已检测到 N 卡，但驱动版本读取失败，暂无法判定 NVPH 结构。",
            "details": details,
            "advice": "请通过 GeForce App 确认驱动版本后重新检测。"
        });
    };

    if ver_num < MIN_DRIVER_VERSION {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("驱动 {friendly} 低于 576.88，旧版驱动的 NVPH 结构不同，拒绝判定。"),
            "details": details,
            "advice": "建议先升级到 576.88 或更新驱动，然后一键清除旧着色器文件并进游戏重新预热。"
        });
    }

    details.push(format!("驱动：{friendly}"));
    let dx_rd = match std::fs::read_dir(&dx_cache) {
        Ok(rd) => rd,
        Err(e) => {
            return json!({
                "level": "NotApplicable",
                "cacheLayout": "Unspecified",
                "isLayoutUncertain": false,
                "systemCache": Value::Null,
                "summary": format!("无法读取 DXCache 目录，暂无法确认缓存结构：{e}"),
                "details": details,
                "advice": "请退出游戏并检查缓存文件访问权限后重新检测。"
            });
        }
    };
    let mut nvph_files: Vec<(String, i64)> = Vec::new();
    for item in dx_rd {
        let entry = match item {
            Ok(e) => e,
            Err(e) => {
                return json!({
                    "level": "NotApplicable",
                    "cacheLayout": "Unspecified",
                    "isLayoutUncertain": false,
                    "systemCache": Value::Null,
                    "summary": format!("无法完整枚举 DXCache 目录，暂无法确认缓存结构：{e}"),
                    "details": details,
                    "advice": "请退出游戏并检查缓存文件访问权限后重新检测。"
                });
            }
        };
        let p = entry.path();
        if p.extension()
            .and_then(|e| e.to_str())
            .map(|e| e.eq_ignore_ascii_case("nvph"))
            .unwrap_or(false)
        {
            if entry.file_type().map(|t| t.is_dir()).unwrap_or(false) {
                continue;
            }
            let name = entry.file_name().to_string_lossy().into_owned();
            let sz = entry.metadata().map(|m| m.len() as i64).unwrap_or(-1);
            nvph_files.push((name, sz));
        }
    }
    nvph_files.sort_by(|a, b| b.1.cmp(&a.1));

    let any_unread = nvph_files.iter().any(|(_, sz)| *sz < 0);
    if any_unread
        && (ver_num < DRIVER_621_VERSION
            || !nvph_files.iter().any(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
            || nvph_files.iter().filter(|(_, sz)| *sz > 0).count() < 2)
    {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "部分 NVPH 文件大小读取失败，暂无法确认缓存结构。",
            "details": details,
            "advice": "请退出游戏并检查缓存文件访问权限后重新检测。"
        });
    }

    if nvph_files.is_empty() {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "DXCache 中未找到 NVPH 文件（尚未预热或刚被清理）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    }

    for (name, sz) in &nvph_files {
        if *sz < 0 {
            details.push(format!("· {name}：大小读取失败，未用于配对。"));
        } else {
            let mb = (*sz as f64) / (1024.0 * 1024.0);
            details.push(format!("· {name}（{mb:.1} MB，{sz} 字节）"));
        }
    }

    if ver_num >= DRIVER_621_VERSION {
        let primary = nvph_files
            .iter()
            .filter(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
            .count();
        let non_empty = nvph_files.iter().filter(|(_, sz)| *sz > 0).count();
        let normal = primary > 0 && non_empty >= 2;
        details.push("621 及以上：至少一个 ≥256MB（268435456 字节）的 NVPH，另有一个非 0KB 的 NVPH；允许额外中间文件。普通检测不判断 ASD 状态。".to_string());
        return json!({
            "level": if normal { "Normal" } else { "Abnormal" },
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": if normal {
                "着色器缓存合格（≥256MB NVPH + 另一个非空 NVPH）。".to_string()
            } else {
                format!("着色器缓存不合格：需要一个 ≥256MB NVPH 和另一个非空 NVPH；实际 ≥256MB 文件 {primary} 个、非空文件 {non_empty} 个。")
            },
            "details": details,
            "advice": if normal {
                "无需处理；如需判断 ASD 是否激活，请使用手动 ASD 判定。"
            } else {
                "请按需清理缓存并进入游戏重新预热。ASD 状态请使用独立手动判定。"
            }
        });
    }

    let zero_files: Vec<&str> = nvph_files
        .iter()
        .filter(|(_, sz)| *sz == 0)
        .map(|(n, _)| n.as_str())
        .collect();
    let large_files: Vec<i64> = nvph_files
        .iter()
        .filter(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
        .map(|(_, sz)| *sz)
        .collect();

    let reason = if !zero_files.is_empty() {
        let sample: Vec<&str> = zero_files.iter().take(3).copied().collect();
        Some(format!(
            "存在 {} 个 0 KB 的损坏 NVPH 文件（{}）",
            zero_files.len(),
            sample.join("、")
        ))
    } else if large_files.len() >= 3 {
        Some(format!(
            "检测到 {} 个 ≥256MB 的 NVPH 缓存文件（正常应为 2 个，且至少一个 >256MB），缓存出现膨胀异常",
            large_files.len()
        ))
    } else if large_files.len() < 2 {
        Some(format!(
            "预期 2 个 ≥256MB 的 NVPH 缓存文件，且至少一个 >256MB，实际只找到 {} 个",
            large_files.len()
        ))
    } else if large_files.iter().all(|&sz| sz == NVPH_MIN_BYTES as i64) {
        Some("旧版驱动不再将两个均恰好 256MB 的 NVPH 文件判为合规".to_string())
    } else {
        None
    };

    if let Some(r) = reason {
        json!({
            "level": "Abnormal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("判定为着色器异常：{r}。"),
            "details": details,
            "advice": "建议：一键清除旧着色器文件，然后进入游戏重新预热着色器。"
        })
    } else {
        json!({
            "level": "Normal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("着色器缓存结构正常（{} 个 ≥256MB 的 NVPH 文件，共 {} 个 NVPH）。", large_files.len(), nvph_files.len()),
            "details": details,
            "advice": "无需处理。若游戏中仍出现着色器异常，可尝试一键清除旧着色器文件后重新预热。"
        })
    }
}

fn diag_level_rank(level: &str) -> i32 {
    match level {
        "Abnormal" | "AbnormalDriverIssue" => 5,
        "Warning" => 4,
        "Info" => 3,
        "NotApplicable" => 2,
        _ => 1,
    }
}

pub fn diagnose_shader(selection: Option<&Value>) -> Value {
    if let Some(blocker) = custom_game_mode_blocker() {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": blocker,
            "details": [],
            "advice": ""
        });
    }
    let (roots, _, _) = match resolve_game_roots_checked(selection, false) {
        Ok(v) => v,
        Err(e) => {
            return json!({
                "level": "NotApplicable",
                "cacheLayout": "Unspecified",
                "isLayoutUncertain": false,
                "systemCache": Value::Null,
                "summary": e,
                "details": [],
                "advice": "请重新选择有效的三角洲安装目录后重试。"
            });
        }
    };
    if roots.len() < 2 {
        let pso_paths = find_pso_cache_paths(&roots);
        return diagnose_pso_at(pso_paths.first().map(PathBuf::as_path));
    }
    let mut results = Vec::new();
    for root in &roots {
        let pso = find_pso_cache_paths(std::slice::from_ref(root));
        let r = diagnose_pso_at(pso.first().map(PathBuf::as_path));
        results.push((root.clone(), r));
    }
    let worst = results
        .iter()
        .max_by_key(|(_, r)| {
            diag_level_rank(r.get("level").and_then(Value::as_str).unwrap_or("Normal"))
        })
        .map(|(_, r)| r.clone())
        .unwrap_or_else(|| diagnose_pso_at(None));
    let mut details = Vec::new();
    for (root, r) in &results {
        details.push(format!("安装目录：{}", root.display()));
        if let Some(s) = r.get("summary").and_then(Value::as_str) {
            details.push(s.to_string());
        }
        if let Some(arr) = r.get("details").and_then(Value::as_array) {
            for item in arr {
                if let Some(s) = item.as_str() {
                    details.push(s.to_string());
                }
            }
        }
    }
    json!({
        "level": worst.get("level").cloned().unwrap_or_else(|| json!("Info")),
        "cacheLayout": "Unspecified",
        "isLayoutUncertain": false,
        "systemCache": Value::Null,
        "summary": format!(
            "已检测 {} 个所选安装目录：{}",
            results.len(),
            worst.get("summary").and_then(Value::as_str).unwrap_or("")
        ),
        "details": details,
        "advice": worst.get("advice").cloned().unwrap_or_else(|| json!(""))
    })
}

fn has_any_file(roots: &[PathBuf]) -> Result<bool, String> {
    let mut count = 0usize;
    for root in roots {
        reject_links(root)?;
        if !root.exists() {
            continue;
        }
        let mut stack = vec![root.clone()];
        while let Some(dir) = stack.pop() {
            count += 1;
            if count > 4096 {
                return Err("缓存空目录核对达到上限。".to_string());
            }
            reject_links(&dir)?;
            let rd = std::fs::read_dir(&dir).map_err(|e| e.to_string())?;
            for item in rd {
                let entry = item.map_err(|e| e.to_string())?;
                let p = entry.path();
                reject_links(&p)?;
                match get_file_attrs_win32(&p)? {
                    None => continue,
                    Some(attrs) if (attrs & FILE_ATTR_REPARSE_POINT) != 0 => {
                        return Err(format!("检测到重解析点/符号链接：{}", p.display()));
                    }
                    Some(attrs) if (attrs & FILE_ATTR_DIRECTORY) != 0 => stack.push(p),
                    Some(_) => return Ok(true),
                }
            }
        }
    }
    Ok(false)
}

fn manual_asd_session_path() -> PathBuf {
    app_data_root().join("Shader").join("manual-asd.json")
}

fn manual_asd_stage_int(stage: &str) -> u32 {
    match stage {
        "Idle" => 0,
        "Cleaning" => 1,
        "Warmup" => 2,
        "Activated" => 3,
        "NotDetected" => 4,
        "Cancelled" => 5,
        "Interrupted" => 6,
        _ => 6,
    }
}

fn compute_inventory_id(roots: &[PathBuf]) -> String {
    let normalized = normalize_inventory_paths(roots);
    let mut upper: Vec<String> = normalized
        .iter()
        .map(|p| {
            p.to_string_lossy()
                .trim_end_matches(['\\', '/'])
                .to_uppercase()
        })
        .collect();
    upper.sort();
    upper.dedup();
    sha256_upper(upper.join("\n").as_bytes())
}

fn compute_manual_asd_owner_hash() -> String {
    let machine = computer_name();
    let user = current_user_name();
    let domain = std::env::var("USERDOMAIN")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| machine.clone());
    sha256_upper(format!("{machine}|{domain}|{user}").as_bytes())
}

fn build_manual_asd_disk_json(
    id: &str,
    owner: &str,
    driver_key: &str,
    inventory_id: &str,
    roots: &[String],
    system_root: &str,
    started_utc: &str,
    cleaned_utc: Option<&str>,
    checked_utc: Option<&str>,
    stage_int: u32,
    message: &str,
    matched_file: &str,
    matched_bytes: i64,
) -> Value {
    // Matches C# SharedDefaultJsonContext.Default.ManualAsdSession (PascalCase + integer ManualAsdStage)
    json!({
        "Schema": 1,
        "Id": id,
        "Owner": owner,
        "DriverKey": driver_key,
        "Selection": {
            "InventoryId": inventory_id,
            "Roots": roots,
            "AllInstallations": true,
            "SharedCleanupConfirmed": true
        },
        "SystemRoot": system_root,
        "StartedUtc": started_utc,
        "CleanedUtc": cleaned_utc,
        "CheckedUtc": checked_utc,
        "Stage": stage_int,
        "Message": message,
        "MatchedFile": matched_file,
        "MatchedBytes": matched_bytes
    })
}

fn save_manual_asd_disk(val: &Value) -> Result<(), String> {
    let path = manual_asd_session_path();
    if has_reparse_point_in_chain(&path) {
        return Err("ASD 判定记录路径包含重解析点，拒绝写入。".to_string());
    }
    let txt = serde_json::to_string(val).map_err(|e| e.to_string())?;
    atomic_write(&path, &txt)
}

/// Invalidates any active/completed manual ASD session when caches are cleared outside manual ASD.
pub fn invalidate_manual_asd_for_cleanup() {
    let path = manual_asd_session_path();
    if !path.is_file() || has_reparse_point_in_chain(&path) {
        return;
    }
    let Ok(raw) = std::fs::read_to_string(&path) else {
        return;
    };
    let Ok(mut val) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) else {
        return;
    };
    let stage = val.get("Stage").and_then(Value::as_u64);
    if matches!(stage, Some(2 | 3 | 4)) {
        val["Stage"] = json!(5); // ManualAsdStage.Cancelled
        val["Message"] = json!("缓存已再次清理，请重新开始手动 ASD 判定。");
        let _ = save_manual_asd_disk(&val);
    }
}

pub fn start_manual_asd(ctx: &BackendCommandContext, args: &Value) -> Result<Value, String> {
    if let Some(blocker) = custom_game_mode_blocker() {
        return Err(blocker);
    }
    let selection = args.get("selection");
    let all_installations = selection
        .and_then(|s| s.get("allInstallations").or_else(|| s.get("AllInstallations")))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let shared_confirmed = selection
        .and_then(|s| {
            s.get("sharedCleanupConfirmed")
                .or_else(|| s.get("SharedCleanupConfirmed"))
        })
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if selection.is_none() || !all_installations || !shared_confirmed {
        return Err("手动 ASD 判定需要选择全部安装目录并确认系统共享缓存清理。".to_string());
    }
    let (roots, _known, inventory_id) = resolve_game_roots_checked(selection, true)?;
    let _shader_gate = acquire_shader_operation_gate()?;
    let reading = detect_nvidia_driver_reading();
    let is_nv = reading.gpu_state == "Nvidia";
    let ver_num = to_version_number(&reading.friendly).unwrap_or(0);
    if !is_nv || ver_num < DRIVER_621_VERSION || roots.is_empty() {
        return Err("手动 ASD 判定仅适用于已确认的 NVIDIA 621 及以上驱动和全部已识别安装目录。".to_string());
    }
    if is_delta_game_running() {
        return Err("请完全退出游戏后再开始清理与判定。".to_string());
    }
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    if local.trim().is_empty() {
        return Err("无法确定 LOCALAPPDATA 目录。".to_string());
    }
    let d3ds = PathBuf::from(&local).join("D3DSCache");
    let d3ds_str = d3ds.to_string_lossy().into_owned();
    let pso_paths = find_pso_cache_paths(&roots);
    let root_strings: Vec<String> = roots
        .iter()
        .map(|p| p.to_string_lossy().trim_end_matches(['\\', '/']).to_string())
        .collect();
    let owner = compute_manual_asd_owner_hash();
    let driver_key = sha256_upper(
        format!(
            "{}|{}|{}|{}|{}",
            reading.gpu_state, reading.friendly, reading.raw, reading.adapter, reading.pnp
        )
        .as_bytes(),
    );
    let expected_context_id = args
        .get("expectedContextId")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if !expected_context_id.is_empty() {
        let actual_context_id = sha256_upper(
            format!(
                "{owner}|{driver_key}|{inventory_id}|{}",
                d3ds_str.to_ascii_uppercase()
            )
            .as_bytes(),
        );
        if !expected_context_id.eq_ignore_ascii_case(&actual_context_id) {
            return Err("驱动、用户或缓存目录与确认时不同，未执行清理。请刷新后重试。".to_string());
        }
    }

    let id = uuid::Uuid::new_v4().simple().to_string();
    let started_utc = utc_now_iso();
    let cleaning_msg = "正在清理 PSOCache 和 D3DSCache；尚未允许预热判定。";

    let disk_cleaning = build_manual_asd_disk_json(
        &id,
        &owner,
        &driver_key,
        &inventory_id,
        &root_strings,
        &d3ds_str,
        &started_utc,
        None,
        None,
        manual_asd_stage_int("Cleaning"),
        cleaning_msg,
        "",
        0,
    );
    save_manual_asd_disk(&disk_cleaning)?;

    let mark_interrupted = |msg: &str| {
        let disk_err = build_manual_asd_disk_json(
            &id,
            &owner,
            &driver_key,
            &inventory_id,
            &root_strings,
            &d3ds_str,
            &started_utc,
            None,
            None,
            manual_asd_stage_int("Interrupted"),
            &format!("本次判定未开始：{msg}"),
            "",
            0,
        );
        let _ = save_manual_asd_disk(&disk_err);
    };

    ctx.report_progress("正在清理游戏 PSOCache 与系统 D3DSCache…", Some(25), "manual-asd");
    let mut mixed_targets: Vec<(PathBuf, ShaderCleanOptions)> = pso_paths
        .iter()
        .map(|p| (p.clone(), ShaderCleanOptions::PSO_CACHE))
        .collect();
    mixed_targets.push((d3ds.clone(), ShaderCleanOptions::SYSTEM_CACHE));
    let mut all_targets = pso_paths.clone();
    all_targets.push(d3ds.clone());

    let report = clean_roots_safe(&mixed_targets, Some(ctx), true, Some("manual-asd"));
    if ctx.is_cancelled() || report.cancelled {
        mark_interrupted("本次判定已取消。");
        return Err("手动 ASD 清理已取消。".to_string());
    }
    if report.partial
        || report.game_started
        || report.failed_items > 0
        || report.skipped_links > 0
        || !report.verification_complete
        || report.remaining_files != 0
    {
        let msg = format!(
            "缓存清理未完整完成，未进入预热判定。{} {}",
            report.message,
            report
                .skipped
                .iter()
                .take(8)
                .cloned()
                .collect::<Vec<_>>()
                .join("；")
        );
        mark_interrupted(&msg);
        return Err(msg);
    }
    let post_reading = detect_nvidia_driver_reading();
    let post_nv = post_reading.gpu_state == "Nvidia";
    let post_driver_key = sha256_upper(
        format!(
            "{}|{}|{}|{}|{}",
            post_reading.gpu_state,
            post_reading.friendly,
            post_reading.raw,
            post_reading.adapter,
            post_reading.pnp
        )
        .as_bytes(),
    );
    if is_delta_game_running() || !post_nv || post_driver_key != driver_key {
        let msg = "清理期间游戏已启动或驱动/目录发生变化，请退出游戏后重新开始。".to_string();
        mark_interrupted(&msg);
        return Err(msg);
    }
    match has_any_file(&all_targets) {
        Ok(true) => {
            let msg =
                "清理后仍有缓存文件或已重新生成，未进入预热判定，请关闭其他图形应用后重试。"
                    .to_string();
            mark_interrupted(&msg);
            return Err(msg);
        }
        Ok(false) => {}
        Err(e) => {
            mark_interrupted(&e);
            return Err(e);
        }
    }

    let cleaned_utc = utc_now_iso();
    let warmup_msg = "第 2 步：缓存已清理。请进入三角洲完成着色器预热，然后返回点击“预热完成”。";
    let disk_warmup = build_manual_asd_disk_json(
        &id,
        &owner,
        &driver_key,
        &inventory_id,
        &root_strings,
        &d3ds_str,
        &started_utc,
        Some(&cleaned_utc),
        None,
        manual_asd_stage_int("Warmup"),
        warmup_msg,
        "",
        0,
    );
    if let Err(e) = save_manual_asd_disk(&disk_warmup) {
        mark_interrupted(&e);
        return Err(e);
    }

    Ok(json!({
        "schema": 1,
        "id": id,
        "owner": owner,
        "driverKey": driver_key,
        "selection": {
            "inventoryId": inventory_id,
            "roots": root_strings,
            "allInstallations": true,
            "sharedCleanupConfirmed": true
        },
        "systemRoot": d3ds_str,
        "startedUtc": started_utc,
        "cleanedUtc": cleaned_utc,
        "checkedUtc": Value::Null,
        "stage": "Warmup",
        "message": warmup_msg,
        "matchedFile": "",
        "matchedBytes": 0
    }))
}

// ---------------- Game Recording Modification ----------------

fn game_mod_data_root() -> PathBuf {
    app_data_root().join("GameModifications")
}

fn sha256_hex_bytes(data: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(data);
    let digest = h.finalize();
    let mut s = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write;
        let _ = write!(&mut s, "{b:02x}");
    }
    s
}

#[repr(C)]
struct ByHandleFileInformation {
    dw_file_attributes: u32,
    ft_creation_low: u32,
    ft_creation_high: u32,
    ft_last_access_low: u32,
    ft_last_access_high: u32,
    ft_last_write_low: u32,
    ft_last_write_high: u32,
    dw_volume_serial_number: u32,
    n_file_size_high: u32,
    n_file_size_low: u32,
    n_number_of_links: u32,
    n_file_index_high: u32,
    n_file_index_low: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetFileInformationByHandle(
        file: *mut std::ffi::c_void,
        info: *mut ByHandleFileInformation,
    ) -> i32;
}

#[derive(Debug, Clone)]
struct RecordingFileProbe {
    identity: String,
    hash: String,
    length: u64,
    executable: bool,
    attributes: u32,
    creation_time: u64,
    write_time: u64,
}

impl RecordingFileProbe {
    fn stamp(&self) -> String {
        format!(
            "{}|{}|{}|{}|{}",
            self.identity, self.length, self.attributes, self.hash, self.write_time
        )
    }
}

fn identity_after_rename(actual: &str, expected: &str, prior: &str) -> bool {
    if actual == expected {
        return true;
    }
    actual.len() == 43
        && expected.len() == 43
        && prior.len() == 43
        && actual.is_ascii()
        && expected.is_ascii()
        && prior.is_ascii()
        && actual[..26] == expected[..26]
        && actual[27..] == prior[27..]
}

fn is_valid_guid_n(token: &str) -> bool {
    token.len() == 32 && token.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_valid_ntfs_identity(id: &str) -> bool {
    let b = id.as_bytes();
    if b.len() != 43 {
        return false;
    }
    for (idx, &ch) in b.iter().enumerate() {
        if idx == 8 || idx == 17 || idx == 26 {
            if ch != b'-' {
                return false;
            }
        } else if !ch.is_ascii_hexdigit() {
            return false;
        }
    }
    true
}

fn equal_norm_path(a: &str, b: &Path) -> bool {
    let na = a.trim().trim_end_matches(['\\', '/']);
    let nb = b.to_string_lossy();
    let nb_trim = nb.trim().trim_end_matches(['\\', '/']);
    if na.eq_ignore_ascii_case(nb_trim) {
        return true;
    }
    let fa = full_path_upper(Path::new(na));
    let fb = full_path_upper(b);
    !fa.is_empty() && fa == fb
}

fn validate_recording_journal(
    j: &RecordingJournal,
    root: &Path,
    comp_id: &str,
) -> Result<(), String> {
    if (j.version != 1 && j.version != 2)
        || !equal_norm_path(&j.installation_root, root)
        || j.component_id != comp_id
        || !is_valid_guid_n(&j.token)
        || j.original_length < 64
        || j.original_hash.len() != 64
        || !j.original_hash.bytes().all(|b| b.is_ascii_hexdigit())
        || !is_valid_ntfs_identity(&j.original_identity)
        || !is_valid_ntfs_identity(&j.placeholder_identity)
        || j.original_identity == j.placeholder_identity
    {
        return Err("恢复记录身份不合法，未操作任何文件。".to_string());
    }
    if j.version == 2
        && (!is_valid_ntfs_identity(&j.backup_identity)
            || j.original_creation_time == 0
            || j.original_write_time == 0)
    {
        return Err("集中备份记录不完整，保留文件并停止操作。".to_string());
    }
    if !j.restore_identity.is_empty() && !is_valid_ntfs_identity(&j.restore_identity) {
        return Err("恢复记录中的还原身份格式不合法，未操作任何文件。".to_string());
    }
    Ok(())
}

/// Probes a recording target/backup/temp file.
/// Returns `Ok(None)` ONLY when the file does not exist; propagates symlink/hardlink/directory/lock errors!
fn probe_recording_file(path: &Path) -> Result<Option<RecordingFileProbe>, String> {
    use std::os::windows::io::AsRawHandle;
    reject_links(path)?;
    let Some(attrs) = get_file_attrs_win32(path)? else {
        return Ok(None);
    };
    if (attrs & FILE_ATTR_REPARSE_POINT) != 0 {
        return Err(format!("拒绝处理符号链接或重解析点：{}", path.display()));
    }
    if (attrs & FILE_ATTR_DIRECTORY) != 0 {
        return Err(format!("目标是目录而非普通文件：{}", path.display()));
    }
    let mut file = match std::fs::OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ_VAL | FILE_SHARE_DELETE_VAL)
        .open(path)
    {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("无法打开文件进行核验（{}）：{e}", path.display())),
    };
    let mut info: ByHandleFileInformation = unsafe { std::mem::zeroed() };
    if unsafe { GetFileInformationByHandle(file.as_raw_handle() as *mut _, &mut info) } == 0 {
        return Err("无法读取 NTFS 文件身份信息。".to_string());
    }
    if info.n_number_of_links != 1 {
        return Err(format!("不操作具有硬链接的文件：{}", path.display()));
    }
    let file_len = ((info.n_file_size_high as u64) << 32) | (info.n_file_size_low as u64);
    if file_len > 512 * 1024 * 1024 {
        return Err("组件文件大小异常，未操作。".to_string());
    }
    let mut bytes = Vec::with_capacity(file_len as usize);
    file.read_to_end(&mut bytes)
        .map_err(|e| format!("无法读取文件内容进行哈希核验（{}）：{e}", path.display()))?;
    drop(file);
    let executable = if bytes.len() >= 64 && bytes[0] == b'M' && bytes[1] == b'Z' {
        let pe_off =
            u32::from_le_bytes([bytes[0x3C], bytes[0x3D], bytes[0x3E], bytes[0x3F]]) as usize;
        pe_off >= 64 && pe_off + 4 <= bytes.len() && &bytes[pe_off..pe_off + 4] == b"PE\0\0"
    } else {
        false
    };
    let hash = sha256_hex_bytes(&bytes).to_ascii_uppercase();
    let identity = format!(
        "{:08X}-{:08X}-{:08X}-{:08X}{:08X}",
        info.dw_volume_serial_number,
        info.n_file_index_high,
        info.n_file_index_low,
        info.ft_creation_high,
        info.ft_creation_low
    );
    let creation_time = ((info.ft_creation_high as u64) << 32) | (info.ft_creation_low as u64);
    let write_time = ((info.ft_last_write_high as u64) << 32) | (info.ft_last_write_low as u64);
    Ok(Some(RecordingFileProbe {
        identity,
        hash,
        length: bytes.len() as u64,
        executable,
        attributes: info.dw_file_attributes,
        creation_time,
        write_time,
    }))
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RecordingJournal {
    #[serde(default = "default_journal_ver")]
    version: i32,
    #[serde(default)]
    installation_root: String,
    #[serde(default)]
    component_id: String,
    #[serde(default)]
    token: String,
    #[serde(default)]
    original_identity: String,
    #[serde(default)]
    original_hash: String,
    #[serde(default)]
    original_length: u64,
    #[serde(default)]
    original_attributes: u32,
    #[serde(default)]
    placeholder_identity: String,
    #[serde(default)]
    backup_identity: String,
    #[serde(default)]
    restore_identity: String,
    #[serde(default)]
    original_creation_time: u64,
    #[serde(default)]
    original_write_time: u64,
}

fn default_journal_ver() -> i32 {
    2
}

fn recording_record_path(target: &Path) -> PathBuf {
    let key = full_path_upper(target).trim_end_matches(['\\', '/']).to_owned();
    let hash = sha256_hex_bytes(key.as_bytes());
    game_mod_data_root().join(format!("{hash}.json"))
}

fn recording_backup_path(token: &str) -> PathBuf {
    game_mod_data_root()
        .join("backups")
        .join(token)
        .join("original.bak")
}

fn recording_write_blocker() -> Option<String> {
    if is_custom_game_mode() {
        return Some(DELTA_ONLY_MESSAGE.to_string());
    }
    let proc_name = match check_process_running_any(&[GAME_EXE_NAME, "icreateDF.exe", "recorder.exe"]) {
        Ok(name) => name,
        Err(e) => return Some(e),
    };
    if let Some(proc_name) = proc_name {
        return Some(format!(
            "请先完全退出三角洲及录制组件（{proc_name}），再进行替换或恢复。"
        ));
    }
    None
}

fn recording_is_orig_bytes(p: Option<&RecordingFileProbe>, j: &RecordingJournal) -> bool {
    matches!(
        p,
        Some(sp)
            if sp.executable
                && sp.hash.eq_ignore_ascii_case(&j.original_hash)
                && sp.length == j.original_length
    )
}

fn recording_is_restored_orig(p: Option<&RecordingFileProbe>, j: &RecordingJournal) -> bool {
    recording_is_orig_bytes(p, j)
        && !j.restore_identity.is_empty()
        && matches!(
            p,
            Some(sp)
                if identity_after_rename(
                    &sp.identity,
                    &j.restore_identity,
                    &j.original_identity
                )
        )
}

fn recording_is_orig(p: Option<&RecordingFileProbe>, j: &RecordingJournal) -> bool {
    recording_is_orig_bytes(p, j)
        && (matches!(p, Some(sp) if sp.identity == j.original_identity)
            || (j.version == 2 && recording_is_restored_orig(p, j)))
}

fn recording_is_saved_orig(p: Option<&RecordingFileProbe>, j: &RecordingJournal) -> bool {
    let expected_id = if j.version == 1 {
        j.original_identity.as_str()
    } else {
        j.backup_identity.as_str()
    };
    recording_is_orig_bytes(p, j) && matches!(p, Some(sp) if sp.identity == expected_id)
}

fn recording_is_placeholder(p: Option<&RecordingFileProbe>, j: &RecordingJournal) -> bool {
    matches!(
        p,
        Some(tp)
            if tp.length == 0
                && identity_after_rename(
                    &tp.identity,
                    &j.placeholder_identity,
                    &j.original_identity
                )
    )
}

struct RecordingInspection {
    item: Value,
    record_path: PathBuf,
    record_hash: String,
    journal: Option<RecordingJournal>,
    backup_path: PathBuf,
    temp_path: PathBuf,
    restore_path: PathBuf,
    target_probe: Option<RecordingFileProbe>,
}

fn inspect_recording_item(
    root: &Path,
    comp_id: &str,
    comp_title: &str,
    comp_rel: &str,
    blocker: Option<&str>,
) -> Result<RecordingInspection, String> {
    let target = root.join(comp_rel);
    reject_links(&target)?;
    let data_root = game_mod_data_root();
    reject_links(&data_root)?;
    let record_path = recording_record_path(&target);
    reject_links(&record_path)?;

    let target_probe = probe_recording_file(&target)?;
    let has_record = match get_file_attrs_win32(&record_path)? {
        Some(attrs) if (attrs & FILE_ATTR_DIRECTORY) != 0 => {
            return Err(format!("恢复记录路径是目录而非文件：{}", record_path.display()));
        }
        Some(_) => true,
        None => false,
    };

    let mut apply = false;
    let mut restore = false;
    let mut archive_record = false;
    let mut managed = false;
    let mut review = false;
    let state: String;
    let mut detail: String;
    let mut rec_hash = String::new();
    let mut journal_opt: Option<RecordingJournal> = None;
    let mut bak_path = PathBuf::new();
    let mut temp_path = PathBuf::new();
    let mut restore_path = PathBuf::new();
    let mut saved_probe: Option<RecordingFileProbe> = None;
    let mut temp_probe: Option<RecordingFileProbe> = None;
    let mut restore_temp_probe: Option<RecordingFileProbe> = None;

    if !has_record {
        apply = matches!(&target_probe, Some(p) if p.executable);
        if apply {
            state = "原文件 · 未替换".to_string();
            detail = format!(
                "可将原件备份到软件数据目录后替换为只读空文件；对应录制功能将无法启动。\n备份目录：{}",
                data_root.join("backups").display()
            );
        } else if target_probe.is_none() {
            state = "未安装此组件".to_string();
            detail = "此安装没有该文件，无需替换。".to_string();
        } else {
            state = "文件异常 · 非本工具管理".to_string();
            detail = "没有本工具的可信恢复记录；请用启动器修复游戏，不接管已有空文件。".to_string();
            review = true;
        }
    } else {
        let meta = std::fs::metadata(&record_path)
            .map_err(|e| format!("无法读取恢复记录属性：{e}"))?;
        if meta.len() > 32 * 1024 {
            return Err("恢复记录大小异常，保留文件并停止操作。".to_string());
        }
        let bytes =
            std::fs::read(&record_path).map_err(|e| format!("无法读取恢复记录：{e}"))?;
        rec_hash = sha256_hex_bytes(&bytes).to_ascii_uppercase();
        let j: RecordingJournal =
            serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
                .map_err(|e| format!("恢复记录损坏：{e}"))?;
        validate_recording_journal(&j, root, comp_id)?;

        bak_path = if j.version == 1 {
            PathBuf::from(format!("{}.deltanfd-{}.bak", target.display(), j.token))
        } else {
            recording_backup_path(&j.token)
        };
        temp_path = PathBuf::from(format!("{}.deltanfd-{}.tmp", target.display(), j.token));
        restore_path = PathBuf::from(format!("{}.deltanfd-{}.restore", target.display(), j.token));

        saved_probe = probe_recording_file(&bak_path)?;
        temp_probe = probe_recording_file(&temp_path)?;
        restore_temp_probe = if j.version == 2 {
            probe_recording_file(&restore_path)?
        } else {
            None
        };

        let saved_valid = recording_is_saved_orig(saved_probe.as_ref(), &j);
        let target_is_orig = recording_is_orig(target_probe.as_ref(), &j);
        let target_is_placeholder = recording_is_placeholder(target_probe.as_ref(), &j);
        let target_is_readonly =
            matches!(&target_probe, Some(tp) if (tp.attributes & FILE_ATTR_READONLY) != 0);
        let temp_valid = (temp_probe.is_none()
            || recording_is_placeholder(temp_probe.as_ref(), &j))
            && (restore_temp_probe.is_none()
                || recording_is_restored_orig(restore_temp_probe.as_ref(), &j));

        if saved_valid && temp_valid && (target_probe.is_none() || target_is_placeholder) {
            managed = target_is_placeholder
                && target_is_readonly
                && temp_probe.is_none()
                && restore_temp_probe.is_none();
            restore = true;
            state = if managed {
                "已替换 · 只读空文件".to_string()
            } else {
                "替换/恢复中断 · 可恢复".to_string()
            };
            detail = format!(
                "{}{}\n{}",
                if j.version == 1 {
                    "旧版同目录备份（恢复后再次替换会使用软件备份目录）："
                } else {
                    "软件目录中的原件备份："
                },
                bak_path.display(),
                if managed {
                    "恢复原文件后可重新使用录制功能。"
                } else {
                    "原件完整，点击恢复原文件完成恢复。"
                }
            );
            review = !managed;
        } else if target_is_orig
            && (saved_probe.is_none() || (j.version == 2 && saved_valid))
            && temp_valid
        {
            restore = true;
            review = true;
            state = "原件在位 · 待清理恢复记录".to_string();
            detail = "原件未改变；点击恢复原文件清理本工具留下的空文件和记录。".to_string();
        } else {
            review = true;
            let reason = if saved_probe.is_none() {
                "未找到记录中的原件备份。"
            } else if !saved_valid {
                "备份内容或文件身份与记录不符。"
            } else if !temp_valid {
                "临时文件与恢复记录不符。"
            } else {
                "目标文件与恢复记录不符。"
            };
            let target_is_orig_bytes = recording_is_orig_bytes(target_probe.as_ref(), &j);
            archive_record = saved_probe.is_none()
                && temp_probe.is_none()
                && restore_temp_probe.is_none()
                && target_is_orig_bytes;
            if archive_record {
                state = "原件内容已核对 · 旧记录待归档".to_string();
                detail = format!(
                    "当前文件的内容哈希和长度与记录中的原件一致，但文件身份已变化，旧备份已缺失。点击“核对处理”可归档旧记录，保留当前文件，然后重新备份并替换。\n旧记录：{}",
                    record_path.display()
                );
            } else {
                state = "文件或备份已变化 · 需核对".to_string();
                detail = format!(
                    "{reason} 不覆盖游戏更新后的文件或未知文件。请检查原安装目录及游戏完整性，并保留备份与恢复记录。\n备份：{}\n记录：{}",
                    bak_path.display(),
                    record_path.display()
                );
            }
        }
        journal_opt = Some(j);
    }

    let target_stamp = target_probe
        .as_ref()
        .map(RecordingFileProbe::stamp)
        .unwrap_or_default();
    let saved_stamp = saved_probe
        .as_ref()
        .map(RecordingFileProbe::stamp)
        .unwrap_or_default();
    let temp_stamp = temp_probe
        .as_ref()
        .map(RecordingFileProbe::stamp)
        .unwrap_or_default();
    let restore_temp_stamp = restore_temp_probe
        .as_ref()
        .map(RecordingFileProbe::stamp)
        .unwrap_or_default();
    let fp_input = format!(
        "{}|{}|{}|{}|{}|{}|{}",
        root.to_string_lossy().to_uppercase(),
        comp_id,
        rec_hash,
        target_stamp,
        saved_stamp,
        temp_stamp,
        restore_temp_stamp
    );
    let fingerprint = sha256_hex_bytes(fp_input.as_bytes());
    if let Some(b) = blocker {
        detail.push('\n');
        detail.push_str(b);
    }

    let item = json!({
        "installationRoot": root.to_string_lossy(),
        "componentId": comp_id,
        "title": comp_title,
        "filePath": target.to_string_lossy(),
        "state": state,
        "detail": detail,
        "fingerprint": fingerprint,
        "canApply": apply && blocker.is_none(),
        "canRestore": restore && blocker.is_none(),
        "canArchiveRecord": archive_record && blocker.is_none(),
        "hasRecord": has_record,
        "isManaged": managed,
        "needsReview": review
    });
    Ok(RecordingInspection {
        item,
        record_path,
        record_hash: rec_hash,
        journal: journal_opt,
        backup_path: bak_path,
        temp_path,
        restore_path,
        target_probe,
    })
}

pub fn get_game_recording_status(selection: Option<&Value>) -> Value {
    let data_root = game_mod_data_root();
    if let Err(e) = reject_links(&data_root) {
        return json!({
            "items": [],
            "message": format!("恢复记录无法读取：{e}"),
            "complete": false,
            "unmatchedRecords": 0,
            "recordCount": 0,
            "recoveryReadFailed": true
        });
    }
    let record_files: Vec<PathBuf> = match get_file_attrs_win32(&data_root) {
        Ok(None) => Vec::new(),
        Ok(Some(attrs)) if (attrs & FILE_ATTR_DIRECTORY) != 0 => {
            match std::fs::read_dir(&data_root) {
                Ok(rd) => {
                    let mut files = Vec::new();
                    for entry in rd {
                        match entry {
                            Ok(e) => {
                                let p = e.path();
                                if p.extension()
                                    .and_then(|x| x.to_str())
                                    .map(|x| x.eq_ignore_ascii_case("json"))
                                    .unwrap_or(false)
                                {
                                    files.push(p);
                                }
                            }
                            Err(e) => {
                                return json!({
                                    "items": [],
                                    "message": format!("恢复记录无法读取：{e}"),
                                    "complete": false,
                                    "unmatchedRecords": 0,
                                    "recordCount": 0,
                                    "recoveryReadFailed": true
                                });
                            }
                        }
                    }
                    files
                }
                Err(e) => {
                    return json!({
                        "items": [],
                        "message": format!("恢复记录无法读取：{e}"),
                        "complete": false,
                        "unmatchedRecords": 0,
                        "recordCount": 0,
                        "recoveryReadFailed": true
                    });
                }
            }
        }
        Ok(Some(_)) => {
            return json!({
                "items": [],
                "message": "恢复记录目录不是有效文件夹。",
                "complete": false,
                "unmatchedRecords": 0,
                "recordCount": 0,
                "recoveryReadFailed": true
            });
        }
        Err(e) => {
            return json!({
                "items": [],
                "message": format!("恢复记录无法读取：{e}"),
                "complete": false,
                "unmatchedRecords": 0,
                "recordCount": 0,
                "recoveryReadFailed": true
            });
        }
    };
    let record_set: HashSet<String> = record_files
        .iter()
        .map(|p| p.to_string_lossy().to_ascii_lowercase())
        .collect();

    let blocker = recording_write_blocker();
    let roots = resolve_game_roots(selection);
    let mut items = Vec::new();
    let mut known_records = HashSet::new();
    let mut complete = true;
    for root in &roots {
        for &(cid, title, rel) in RECORDING_COMPONENTS {
            let target = root.join(rel);
            let rec_key = recording_record_path(&target)
                .to_string_lossy()
                .to_ascii_lowercase();
            known_records.insert(rec_key.clone());
            match inspect_recording_item(root, cid, title, rel, blocker.as_deref()) {
                Ok(insp) => items.push(insp.item),
                Err(e) => {
                    complete = false;
                    items.push(json!({
                        "installationRoot": root.to_string_lossy(),
                        "componentId": cid,
                        "title": title,
                        "filePath": target.to_string_lossy(),
                        "state": "无法核对",
                        "detail": e,
                        "fingerprint": "",
                        "canApply": false,
                        "canRestore": false,
                        "canArchiveRecord": false,
                        "hasRecord": record_set.contains(&rec_key),
                        "isManaged": false,
                        "needsReview": true
                    }));
                }
            }
        }
    }
    let unmatched = record_files
        .iter()
        .filter(|p| !known_records.contains(&p.to_string_lossy().to_ascii_lowercase()))
        .count();
    let scoped = selection
        .and_then(|s| s.get("allInstallations"))
        .and_then(Value::as_bool)
        == Some(false);
    if unmatched > 0 && !scoped {
        complete = false;
    }
    let prefix = if unmatched > 0 {
        if scoped {
            format!("另有 {unmatched} 份恢复记录不在本次所选范围内展示，原记录保留。 ")
        } else {
            format!("另有 {unmatched} 份恢复记录未关联当前安装，请在设置中重新登记原游戏目录。 ")
        }
    } else {
        String::new()
    };
    let tail = if let Some(b) = blocker {
        b
    } else if items.is_empty() {
        "未找到三角洲主程序，请先在设置中登记游戏安装目录。".to_string()
    } else {
        "已读取文件和备份的实际状态。".to_string()
    };

    json!({
        "items": items,
        "message": format!("{prefix}{tail}"),
        "complete": complete,
        "unmatchedRecords": unmatched,
        "recordCount": record_files.len(),
        "recoveryReadFailed": false
    })
}

fn require_journal_unchanged(path: &Path, expected_hash: &str) -> Result<(), String> {
    reject_links(path)?;
    let meta = std::fs::metadata(path).map_err(|e| format!("无法读取恢复记录：{e}"))?;
    if meta.len() > 32 * 1024 {
        return Err("恢复记录大小异常，保留原件和备份并停止操作。".to_string());
    }
    let bytes = std::fs::read(path).map_err(|e| format!("无法读取恢复记录：{e}"))?;
    let actual = sha256_hex_bytes(&bytes).to_ascii_uppercase();
    if !actual.eq_ignore_ascii_case(expected_hash) {
        return Err("恢复记录在操作期间发生变化，保留原件和备份并停止操作。".to_string());
    }
    Ok(())
}

pub fn change_game_recording(args: &Value) -> OperationResult {
    if let Some(b) = recording_write_blocker() {
        return OperationResult::fail(b);
    }
    let restore = args.get("restore").and_then(Value::as_bool).unwrap_or(false);
    let archive = args
        .get("archiveRecord")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if archive && restore {
        return OperationResult::fail("归档旧记录与恢复原文件不能同时执行。");
    }
    let comp_id = args.get("componentId").and_then(Value::as_str).unwrap_or("");
    let Some(&(_, comp_title, comp_rel)) = RECORDING_COMPONENTS
        .iter()
        .find(|(id, _, _)| *id == comp_id)
    else {
        return OperationResult::fail("未知录制组件，未修改文件。");
    };
    let root_arg = args
        .get("installationRoot")
        .and_then(Value::as_str)
        .unwrap_or("");
    let roots = resolve_game_roots(args.get("selection"));
    let Some(root) = roots.iter().find(|r| equal_norm_path(root_arg, r)) else {
        return OperationResult::fail("安装目录已变更或未登记，请刷新后重试。");
    };

    let data_root = game_mod_data_root();
    if let Err(e) = reject_links(&data_root) {
        return OperationResult::fail(e);
    }
    if let Err(e) = std::fs::create_dir_all(&data_root) {
        return OperationResult::fail(format!("创建录制组件数据目录失败：{e}"));
    }
    if let Err(e) = reject_links(&data_root) {
        return OperationResult::fail(e);
    }
    let lock_path = data_root.join("operation.lock");
    if let Err(e) = reject_links(&lock_path) {
        return OperationResult::fail(e);
    }
    let _gate = match std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .share_mode(0)
        .open(&lock_path)
    {
        Ok(f) => f,
        Err(e) => return OperationResult::fail(format!("录制组件维护锁正被占用：{e}")),
    };

    let insp = match inspect_recording_item(root, comp_id, comp_title, comp_rel, None) {
        Ok(i) => i,
        Err(e) => return OperationResult::fail(format!("无法核对录制组件状态：{e}")),
    };
    let current = &insp.item;
    let expected_fp = args
        .get("expectedFingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    let actual_fp = current
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if expected_fp.is_empty() || expected_fp != actual_fp {
        return OperationResult::fail("文件或备份已变化，未执行。请刷新状态后重新确认。");
    }

    let target = root.join(comp_rel);
    if let Err(e) = reject_links(&target) {
        return OperationResult::fail(e);
    }

    if archive {
        if !current
            .get("canArchiveRecord")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        {
            return OperationResult::fail(
                current
                    .get("detail")
                    .and_then(Value::as_str)
                    .unwrap_or("当前状态不可归档旧记录。"),
            );
        }
        let archive_dir = data_root.join("reviewed");
        if let Err(e) = reject_links(&archive_dir) {
            return OperationResult::fail(e);
        }
        if let Err(e) = std::fs::create_dir_all(&archive_dir) {
            return OperationResult::fail(format!("创建归档目录失败：{e}"));
        }
        if let Err(e) = reject_links(&archive_dir) {
            return OperationResult::fail(e);
        }
        if let Err(e) = require_journal_unchanged(&insp.record_path, &insp.record_hash) {
            return OperationResult::fail(e);
        }
        let prefix = format!("{comp_id}-{}", uuid::Uuid::new_v4().simple());
        let receipt_path = archive_dir.join(format!("{prefix}.outcome.json"));
        let dest = archive_dir.join(format!("{prefix}.json"));
        if let Some(ref tp) = insp.target_probe {
            let receipt = json!({
                "Outcome": "original-content-confirmed-record-archived",
                "InstallationRoot": root.to_string_lossy(),
                "ComponentId": comp_id,
                "FilePath": target.to_string_lossy(),
                "RecordHash": insp.record_hash,
                "Identity": tp.identity,
                "Hash": tp.hash,
                "Length": tp.length,
                "Message": "原件内容一致；只归档旧记录，未恢复或替换游戏文件。",
                "CreatedUtc": utc_now_iso()
            });
            if let Ok(txt) = serde_json::to_string_pretty(&receipt) {
                if let Err(e) = atomic_write(&receipt_path, &txt) {
                    return OperationResult::fail(format!("写入归档回执失败：{e}"));
                }
            }
        }
        if let Err(e) = std::fs::rename(&insp.record_path, &dest) {
            return OperationResult::fail(format!("归档旧记录失败：{e}"));
        }
        return OperationResult::ok(
            "已核对当前文件内容并归档旧记录；游戏文件和现存备份均未修改。现在可重新备份并替换，备份保存在软件数据目录。",
        );
    }

    if restore {
        if !current
            .get("canRestore")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        {
            return OperationResult::fail(
                current
                    .get("detail")
                    .and_then(Value::as_str)
                    .unwrap_or("当前状态不可恢复。"),
            );
        }
        let Some(mut journal) = insp.journal.clone() else {
            return OperationResult::fail("恢复记录缺失，未修改文件。");
        };
        if let Err(e) = validate_recording_journal(&journal, root, comp_id) {
            return OperationResult::fail(e);
        }
        let mut rec_hash = insp.record_hash.clone();
        if let Err(e) = require_journal_unchanged(&insp.record_path, &rec_hash) {
            return OperationResult::fail(e);
        }

        let current_target = match probe_recording_file(&target) {
            Ok(p) => p,
            Err(e) => return OperationResult::fail(format!("恢复前目标核对失败：{e}")),
        };
        if !recording_is_orig(current_target.as_ref(), &journal) {
            let bak_probe = match probe_recording_file(&insp.backup_path) {
                Ok(p) => p,
                Err(e) => return OperationResult::fail(format!("读取原件备份失败：{e}")),
            };
            if !recording_is_saved_orig(bak_probe.as_ref(), &journal) {
                return OperationResult::fail("原件备份内容或身份已变化，停止恢复。");
            }
            if let Some(ref tp) = current_target {
                if !recording_is_placeholder(Some(tp), &journal) {
                    return OperationResult::fail("目标不是本工具的空文件，拒绝覆盖。");
                }
            }
            if journal.version == 2 {
                // Stage verified restore copy in target's directory, record RestoreIdentity, then atomically replace target!
                let existing_restore = match probe_recording_file(&insp.restore_path) {
                    Ok(p) => p,
                    Err(e) => return OperationResult::fail(format!("核对恢复临时文件失败：{e}")),
                };
                if existing_restore.is_none() {
                    if let Err(e) = reject_links(&insp.restore_path) {
                        return OperationResult::fail(e);
                    }
                    if let Err(e) = std::fs::copy(&insp.backup_path, &insp.restore_path) {
                        return OperationResult::fail(format!("复制原件备份失败：{e}"));
                    }
                    if let Err(e) = set_file_timestamps_and_attrs(
                        &insp.restore_path, journal.original_creation_time, journal.original_write_time, journal.original_attributes & !FILE_ATTR_READONLY,
                    ) {
                        let _ = clear_readonly_and_remove(&insp.restore_path);
                        return OperationResult::fail(format!("恢复候选时间戳失败，原件备份保留：{e}"));
                    }
                    let cand = match probe_recording_file(&insp.restore_path) {
                        Ok(Some(c)) => c,
                        Ok(None) => {
                            return OperationResult::fail("恢复临时文件丢失，停止恢复。");
                        }
                        Err(e) => {
                            let _ = clear_readonly_and_remove(&insp.restore_path);
                            return OperationResult::fail(format!("校验恢复临时文件失败：{e}"));
                        }
                    };
                    if !recording_is_orig_bytes(Some(&cand), &journal) {
                        let _ = clear_readonly_and_remove(&insp.restore_path);
                        return OperationResult::fail("复制后的恢复临时文件哈希不符，备份保留。");
                    }
                    journal.restore_identity = cand.identity.clone();
                    let j_bytes = match serde_json::to_string_pretty(&journal) {
                        Ok(s) => s,
                        Err(e) => {
                            let _ = clear_readonly_and_remove(&insp.restore_path);
                            return OperationResult::fail(format!("序列化恢复记录失败：{e}"));
                        }
                    };
                    if let Err(e) = atomic_write(&insp.record_path, &j_bytes) {
                        let _ = clear_readonly_and_remove(&insp.restore_path);
                        return OperationResult::fail(format!("更新恢复记录失败：{e}"));
                    }
                    rec_hash = sha256_hex_bytes(j_bytes.as_bytes()).to_ascii_uppercase();
                }
                let staged = match probe_recording_file(&insp.restore_path) {
                    Ok(p) => p,
                    Err(e) => return OperationResult::fail(format!("恢复临时文件异常：{e}")),
                };
                if !recording_is_restored_orig(staged.as_ref(), &journal) {
                    return OperationResult::fail("恢复临时文件身份异常，保留备份和记录。");
                }
                if let Some(b) = recording_write_blocker() {
                    return OperationResult::fail(b);
                }
                if let Err(e) = require_journal_unchanged(&insp.record_path, &rec_hash) {
                    return OperationResult::fail(e);
                }
                if current_target.is_some() {
                    if let Err(e) = clear_readonly_attr(&target) {
                        return OperationResult::fail(format!("清除目标只读属性失败：{e}"));
                    }
                }
                if let Err(e) = move_file_replace_atomic(&insp.restore_path, &target) {
                    return OperationResult::fail(format!("原子替换恢复原文件失败（备份保留）：{e}"));
                }
            } else {
                // Version 1 same-directory backup
                if current_target.is_some() {
                    if let Err(e) = clear_readonly_attr(&target) {
                        return OperationResult::fail(format!("清除目标只读属性失败：{e}"));
                    }
                }
                if let Err(e) = move_file_replace_atomic(&insp.backup_path, &target) {
                    return OperationResult::fail(format!("原子移回旧版原件备份失败：{e}"));
                }
            }
        }

        // Preserve original creation/write timestamps and file attributes.
        if let Err(e) = set_file_timestamps_and_attrs(
            &target,
            journal.original_creation_time,
            journal.original_write_time,
            journal.original_attributes,
        ) {
            return OperationResult::fail(format!("恢复原件属性/时间戳失败（备份保留）：{e}"));
        }

        let after = match probe_recording_file(&target) {
            Ok(p) => p,
            Err(e) => {
                return OperationResult::fail(format!(
                    "恢复后无法校验原件哈希与 NTFS 身份（备份保留）：{e}"
                ))
            }
        };
        if !recording_is_orig(after.as_ref(), &journal) {
            return OperationResult::fail("恢复后原件哈希或 NTFS 身份核对失败，备份与记录保留。");
        }

        // Match each artifact to this journal again before removing it.
        for (path, valid) in [
            (&insp.temp_path, recording_is_placeholder as fn(Option<&RecordingFileProbe>, &RecordingJournal) -> bool),
            (&insp.restore_path, recording_is_restored_orig),
            (&insp.backup_path, recording_is_saved_orig),
        ] {
            if let Err(e) = require_journal_unchanged(&insp.record_path, &rec_hash) {
                return OperationResult::fail(e);
            }
            match probe_recording_file(path) {
                Ok(None) => continue,
                Ok(Some(probe)) if valid(Some(&probe), &journal) => {}
                _ => return OperationResult::fail("原件已恢复，但清理对象身份不明，保留文件和记录。"),
            }
            if let Err(e) = clear_readonly_and_remove(path) {
                return OperationResult::fail(format!("原件已恢复，清理未完成：{e}"));
            }
        }
        if journal.version == 2 {
            if let Some(p) = insp.backup_path.parent() { let _ = std::fs::remove_dir(p); }
        }
        if let Err(e) = require_journal_unchanged(&insp.record_path, &rec_hash) {
            return OperationResult::fail(e);
        }
        if let Err(e) = clear_readonly_and_remove(&insp.record_path) {
            return OperationResult::fail(format!("原件已恢复但清理恢复记录失败：{e}"));
        }
        return OperationResult::ok("已恢复原文件及其原属性，并核对原件哈希。");
    }

    // Apply: backup original -> create read-only placeholder temp -> probe NTFS identities -> write journal -> atomic MoveFileExW replace
    if !current
        .get("canApply")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            current
                .get("detail")
                .and_then(Value::as_str)
                .unwrap_or("当前状态不可替换。"),
        );
    }
    let orig = match probe_recording_file(&target) {
        Ok(Some(o)) => o,
        Ok(None) => return OperationResult::fail("目标文件不存在，拒绝替换。"),
        Err(e) => return OperationResult::fail(format!("无法读取目标原文件的 NTFS 身份：{e}")),
    };
    if !orig.executable {
        return OperationResult::fail("目标文件不是有效的可执行原文件，拒绝替换。");
    }
    let token = uuid::Uuid::new_v4().simple().to_string();
    let bak_path = recording_backup_path(&token);
    let temp_placeholder = PathBuf::from(format!("{}.deltanfd-{}.tmp", target.display(), token));
    if let Err(e) = reject_links(&temp_placeholder).and_then(|_| reject_links(&bak_path)) {
        return OperationResult::fail(e);
    }
    if let Some(p) = bak_path.parent() {
        if let Err(e) = std::fs::create_dir_all(p) {
            return OperationResult::fail(format!("创建备份目录失败：{e}"));
        }
    }
    if let Err(e) = std::fs::copy(&target, &bak_path) {
        return OperationResult::fail(format!("备份原文件失败：{e}"));
    }
    let _ = set_file_timestamps_and_attrs(
        &bak_path,
        orig.creation_time,
        orig.write_time,
        orig.attributes,
    );
    let saved = match probe_recording_file(&bak_path) {
        Ok(Some(s)) => s,
        Ok(None) => return OperationResult::fail("备份核对失败，未修改游戏文件。"),
        Err(e) => {
            let _ = clear_readonly_and_remove(&bak_path);
            return OperationResult::fail(format!("备份核对失败，未修改游戏文件：{e}"));
        }
    };
    if !saved.executable || !saved.hash.eq_ignore_ascii_case(&orig.hash) || saved.length != orig.length {
        let _ = clear_readonly_and_remove(&bak_path);
        return OperationResult::fail("备份哈希与原件不符，未修改游戏文件。");
    }
    if let Err(e) = std::fs::write(&temp_placeholder, b"") {
        let _ = clear_readonly_and_remove(&bak_path);
        return OperationResult::fail(format!("创建只读占位文件失败：{e}"));
    }
    let w_tmp = to_wide_path(&temp_placeholder);
    if let Ok(Some(tmp_attrs)) = get_file_attrs_win32(&temp_placeholder) {
        let _ = unsafe { SetFileAttributesW(w_tmp.as_ptr(), tmp_attrs | FILE_ATTR_READONLY) };
    }
    let placeholder = match probe_recording_file(&temp_placeholder) {
        Ok(Some(p)) => p,
        Ok(None) => {
            let _ = clear_readonly_and_remove(&temp_placeholder);
            let _ = clear_readonly_and_remove(&bak_path);
            return OperationResult::fail("无法核验占位文件 NTFS 身份，未修改游戏文件。");
        }
        Err(e) => {
            let _ = clear_readonly_and_remove(&temp_placeholder);
            let _ = clear_readonly_and_remove(&bak_path);
            return OperationResult::fail(format!("无法核验占位文件 NTFS 身份：{e}"));
        }
    };
    let journal = RecordingJournal {
        version: 2,
        installation_root: root.to_string_lossy().into_owned(),
        component_id: comp_id.to_string(),
        token: token.clone(),
        original_identity: orig.identity.clone(),
        original_hash: orig.hash.clone(),
        original_length: orig.length,
        original_attributes: orig.attributes,
        placeholder_identity: placeholder.identity.clone(),
        backup_identity: saved.identity.clone(),
        restore_identity: String::new(),
        original_creation_time: orig.creation_time,
        original_write_time: orig.write_time,
    };
    let j_text = match serde_json::to_string_pretty(&journal) {
        Ok(s) => s,
        Err(e) => {
            let _ = clear_readonly_and_remove(&temp_placeholder);
            let _ = clear_readonly_and_remove(&bak_path);
            return OperationResult::fail(format!("序列化恢复记录失败：{e}"));
        }
    };
    if let Err(e) = atomic_write(&insp.record_path, &j_text) {
        let _ = clear_readonly_and_remove(&temp_placeholder);
        let _ = clear_readonly_and_remove(&bak_path);
        return OperationResult::fail(format!("写入恢复记录失败：{e}"));
    }
    let rec_hash = sha256_hex_bytes(j_text.as_bytes()).to_ascii_uppercase();

    // Final pre-swap checks before atomic replacement
    if let Some(b) = recording_write_blocker() {
        return OperationResult::fail(b);
    }
    if let Err(e) = require_journal_unchanged(&insp.record_path, &rec_hash) {
        return OperationResult::fail(e);
    }
    match probe_recording_file(&target) {
        Ok(Some(cur)) if cur.stamp() == orig.stamp() => {}
        _ => return OperationResult::fail("原文件已变化，停止替换（备份与记录保留）。"),
    }
    if let Err(e) = clear_readonly_attr(&target) {
        return OperationResult::fail(format!("清除原文件只读属性失败：{e}"));
    }
    if let Err(e) = move_file_replace_atomic(&temp_placeholder, &target) {
        return OperationResult::fail(format!("原子替换为只读空文件失败（原件备份已保留）：{e}"));
    }

    match inspect_recording_item(root, comp_id, comp_title, comp_rel, None) {
        Ok(after)
            if after
                .item
                .get("isManaged")
                .and_then(Value::as_bool)
                .unwrap_or(false) =>
        {
            OperationResult::ok("已替换为只读空文件；原件及恢复记录已保留。")
        }
        _ => OperationResult::fail("操作后的文件状态不符合预期；原件和记录已保留，请刷新核对。"),
    }
}

pub fn restore_all_game_recordings() -> OperationResult {
    let snap = get_game_recording_status(None);
    let mut failures = Vec::new();
    let complete_before = snap
        .get("complete")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let unmatched_before = snap
        .get("unmatchedRecords")
        .and_then(Value::as_u64)
        .unwrap_or(0);
    let read_failed_before = snap
        .get("recoveryReadFailed")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if !complete_before || unmatched_before > 0 || read_failed_before {
        if let Some(msg) = snap.get("message").and_then(Value::as_str) {
            if !msg.trim().is_empty() {
                failures.push(msg.to_string());
            }
        }
        if unmatched_before > 0 && failures.is_empty() {
            failures.push(format!(
                "存在 {unmatched_before} 份未关联当前安装目录的恢复记录。"
            ));
        }
    }

    let items = snap
        .get("items")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let mut restored = 0usize;
    for item in items {
        if !item
            .get("hasRecord")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        {
            continue;
        }
        let args = json!({
            "installationRoot": item.get("installationRoot").cloned().unwrap_or_default(),
            "componentId": item.get("componentId").cloned().unwrap_or_default(),
            "expectedFingerprint": item.get("fingerprint").cloned().unwrap_or_default(),
            "restore": true
        });
        let r = change_game_recording(&args);
        if r.success {
            restored += 1;
        } else {
            let fp = item.get("filePath").and_then(Value::as_str).unwrap_or("");
            if fp.is_empty() {
                failures.push(r.message);
            } else {
                failures.push(format!("{fp}：{}", r.message));
            }
        }
    }

    let after = get_game_recording_status(None);
    let after_complete = after
        .get("complete")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let after_unmatched = after
        .get("unmatchedRecords")
        .and_then(Value::as_u64)
        .unwrap_or(0);
    let after_read_failed = after
        .get("recoveryReadFailed")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let any_remaining = after
        .get("items")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .any(|i| i.get("hasRecord").and_then(Value::as_bool).unwrap_or(false))
        })
        .unwrap_or(false);
    if after_unmatched > 0 && failures.is_empty() {
        failures.push(format!(
            "仍有 {after_unmatched} 份未关联当前安装目录的恢复记录，请在设置中重新登记原游戏目录。"
        ));
    }

    if failures.is_empty() && after_complete && !after_read_failed && after_unmatched == 0 && !any_remaining {
        OperationResult::ok(if restored == 0 {
            "没有游戏录制组件恢复记录。".to_string()
        } else {
            format!("游戏录制组件的原件恢复及复核完成（共 {restored} 项）。")
        })
    } else {
        OperationResult::fail(format!(
            "仍有录制组件记录需要核对，备份保留：{}",
            if failures.is_empty() {
                after
                    .get("message")
                    .and_then(Value::as_str)
                    .unwrap_or("复核未通过")
                    .to_string()
            } else {
                failures.join("；")
            }
        ))
    }
}

pub fn count_game_recording_records() -> usize {
    let data_root = game_mod_data_root();
    if !data_root.is_dir() {
        return 0;
    }
    std::fs::read_dir(&data_root)
        .ok()
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| {
            e.path()
                .extension()
                .and_then(|x| x.to_str())
                .map(|x| x.eq_ignore_ascii_case("json"))
                .unwrap_or(false)
        })
        .count()
}

// ---------------- Background Processes Maintenance ----------------

fn is_protected_process_identity(
    pid: u32,
    exe_path: &str,
    h: HANDLE,
    self_sid: Option<&str>,
    custom_target: &CustomGameTargetInfo,
) -> bool {
    if pid <= 4 || pid == std::process::id() {
        return true;
    }
    let mut is_crit = 0i32;
    if unsafe { IsProcessCritical(h, &mut is_crit) } != 0 && is_crit != 0 {
        return true;
    }
    let low_exe = exe_path.to_ascii_lowercase();
    let win_dir = std::env::var("SystemRoot")
        .unwrap_or_else(|_| r"C:\Windows".to_string())
        .to_ascii_lowercase();
    if low_exe.starts_with(&format!("{win_dir}\\")) {
        return true;
    }
    let name = Path::new(exe_path)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if PROTECTED_PROCESSES.iter().any(|p| *p == name)
        || name.starts_with("deltanfd.")
        || name.starts_with("delta-backend-")
        || name.starts_with("sguard")
        || name.starts_with("ace-")
    {
        return true;
    }
    // Protect custom-target game process configured in settings.json ("不玩三角洲辣").
    if custom_target.enabled {
        if !custom_target.stem.is_empty() && name == custom_target.stem {
            return true;
        }
        if !custom_target.exe_path.is_empty() && exe_path.eq_ignore_ascii_case(&custom_target.exe_path)
        {
            return true;
        }
        if !custom_target.canonical_path.is_empty() {
            match canonicalize_exe_path_strict(exe_path) {
                Some(canon) if canon.eq_ignore_ascii_case(&custom_target.canonical_path) => {
                    return true;
                }
                None => return true, // fail closed when custom target is active and path cannot be canonicalized
                _ => {}
            }
        }
    }
    if let Ok(cur_exe) = std::env::current_exe() {
        if let Some(app_root) = cur_exe.ancestors().nth(3) {
            let root_low = format!(
                "{}\\",
                app_root
                    .to_string_lossy()
                    .trim_end_matches('\\')
                    .to_ascii_lowercase()
            );
            if !root_low.is_empty() && low_exe.starts_with(&root_low) {
                return true;
            }
        }
    }
    if let Some(expected_sid) = self_sid {
        match current_user_sid_for_process(h) {
            Some(proc_sid) if !proc_sid.eq_ignore_ascii_case(expected_sid) => return true,
            None => return true,
            _ => {}
        }
    }
    false
}

fn read_handle_identity(h: HANDLE) -> Option<(i64, String, f64)> {
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    let mut path_buf = vec![0u16; 2048];
    let mut path_len = path_buf.len() as u32;
    let mut mem: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
    mem.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
    if unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } == 0 {
        return None;
    }
    if unsafe { QueryFullProcessImageNameW(h, 0, path_buf.as_mut_ptr(), &mut path_len) } == 0 {
        return None;
    }
    let exe = String::from_utf16_lossy(&path_buf[..path_len as usize]);
    let raw_ft = ((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64);
    let ticks = (raw_ft as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS);
    let mem_mb = if unsafe { K32GetProcessMemoryInfo(h, &mut mem, mem.cb) } != 0 {
        (mem.WorkingSetSize as f64) / (1024.0 * 1024.0)
    } else {
        0.0
    };
    Some((ticks, exe, mem_mb))
}

pub fn scan_background_processes() -> Vec<Value> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Vec::new();
    }
    let self_sid = current_user_sid();
    let custom_target = read_custom_game_target();
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let mut out = Vec::new();
    let self_pid = std::process::id();
    if unsafe { Process32FirstW(snap, &mut entry) } != 0 {
        loop {
            let pid = entry.th32ProcessID;
            if pid > 4 && pid != self_pid {
                let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
                if !h.is_null() && h != INVALID_HANDLE_VALUE {
                    if let Some((ticks, exe, mem_mb)) = read_handle_identity(h) {
                        if mem_mb >= 50.0
                            && !is_protected_process_identity(
                                pid,
                                &exe,
                                h,
                                self_sid.as_deref(),
                                &custom_target,
                            )
                        {
                            let name = Path::new(&exe)
                                .file_stem()
                                .and_then(|s| s.to_str())
                                .unwrap_or("")
                                .to_string();
                            out.push(json!({
                                "pid": pid as i32,
                                "startTimeUtcTicks": ticks,
                                "executablePath": exe,
                                "name": name,
                                "memoryMb": (mem_mb * 10.0).round() / 10.0,
                                "category": "background"
                            }));
                        }
                    }
                    unsafe {
                        CloseHandle(h);
                    }
                }
            }
            if unsafe { Process32NextW(snap, &mut entry) } == 0 {
                break;
            }
        }
    }
    unsafe {
        CloseHandle(snap);
    }
    out
}

pub fn apply_process_maintenance(
    ctx: &BackendCommandContext,
    args: &Value,
    trim: bool,
) -> Value {
    let mut items = Vec::new();
    let procs = args
        .get("processes")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    if procs.is_empty() || procs.len() > 256 {
        return json!({
            "items": [{
                "pid": 0,
                "status": "failed",
                "message": "进程批次无效：应包含 1–256 个进程身份。",
                "memoryMb": 0.0
            }],
            "cancelled": false
        });
    }
    let elevated = is_elevated();
    let self_sid = current_user_sid();
    let mut seen_pids = HashSet::new();
    let mut cancelled = false;
    for p in procs {
        if ctx.is_cancelled() {
            cancelled = true;
            break;
        }
        // Re-read custom target freshly for each item in case user switched targets.
        let custom_target = read_custom_game_target();
        let pid = p.get("pid").and_then(Value::as_i64).unwrap_or(0) as u32;
        let expected_ticks = p
            .get("startTimeUtcTicks")
            .and_then(Value::as_i64)
            .unwrap_or(0);
        let expected_exe = p
            .get("executablePath")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim();
        let display_name = p
            .get("name")
            .and_then(Value::as_str)
            .filter(|s| !s.trim().is_empty())
            .map(|s| s.to_string())
            .unwrap_or_else(|| {
                Path::new(expected_exe)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("进程")
                    .to_string()
            });
        ctx.report_progress(
            format!(
                "{}{display_name}…",
                if trim { "正在整理 " } else { "正在结束 " }
            ),
            None,
            "processes",
        );
        if pid <= 4 || pid == std::process::id() || !seen_pids.insert(pid) {
            items.push(json!({
                "pid": pid as i32,
                "status": "failed",
                "message": "受保护、自身或重复 PID，已跳过。",
                "memoryMb": 0.0
            }));
            continue;
        }
        if expected_ticks <= 0 || expected_exe.is_empty() || !Path::new(expected_exe).is_absolute()
        {
            items.push(json!({
                "pid": pid as i32,
                "status": "failed",
                "message": "缺少完整的进程身份（启动时间/可执行路径），拒绝操作。",
                "memoryMb": 0.0
            }));
            continue;
        }
        if !elevated {
            items.push(json!({
                "pid": pid as i32,
                "status": "failed",
                "message": NOT_ELEVATED_MSG,
                "memoryMb": 0.0
            }));
            continue;
        }
        let access = if trim {
            PROCESS_QUERY_LIMITED_INFORMATION | 0x0100 // PROCESS_SET_QUOTA
        } else {
            PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE_ACCESS
        };
        let h = unsafe { OpenProcess(access, 0, pid) };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            let err = unsafe { GetLastError() };
            let (st, msg) = if err == ERROR_INVALID_PARAMETER_VAL {
                ("exited", "进程已退出，未执行结束，不计入释放量。")
            } else {
                ("failed", "进程已退出或权限不足。")
            };
            items.push(json!({
                "pid": pid as i32,
                "status": st,
                "message": msg,
                "memoryMb": 0.0
            }));
            continue;
        }
        // Verify full identity + protection on the single held handle before any action (zero PID-reuse TOCTOU)
        let (status, msg, mem_mb) = match read_handle_identity(h) {
            None => ("failed", "无法读取进程身份，未操作。".to_string(), 0.0),
            Some((actual_ticks, actual_exe, before_mb)) => {
                if actual_ticks != expected_ticks
                    || !actual_exe.eq_ignore_ascii_case(expected_exe)
                {
                    (
                        "failed",
                        "进程身份（启动时间或路径）已变化，拒绝操作。".to_string(),
                        0.0,
                    )
                } else if is_protected_process_identity(
                    pid,
                    &actual_exe,
                    h,
                    self_sid.as_deref(),
                    &custom_target,
                ) {
                    (
                        "failed",
                        "系统、关键、跨用户、反作弊、工具或目标游戏进程受保护，未操作。".to_string(),
                        0.0,
                    )
                } else if trim {
                    if unsafe { K32EmptyWorkingSet(h) != 0 } {
                        let after_mb = read_handle_identity(h).map(|x| x.2).unwrap_or(before_mb);
                        let delta = (before_mb - after_mb).max(0.0);
                        (
                            "ok",
                            "工作集已整理。".to_string(),
                            (delta * 10.0).round() / 10.0,
                        )
                    } else {
                        ("failed", "工作集裁剪失败。".to_string(), 0.0)
                    }
                } else if unsafe { TerminateProcess(h, 0) != 0 } {
                    // Wait up to 10 seconds to confirm termination (matching ProcessMaintenanceService.cs).
                    let wait = unsafe { WaitForSingleObject(h, 10_000) };
                    if wait == WAIT_OBJECT_0_VAL {
                        (
                            "ok",
                            format!("已结束 {display_name}（原工作集体积为估算，不代表净释放内存）。"),
                            (before_mb * 10.0).round() / 10.0,
                        )
                    } else {
                        (
                            "unknown",
                            "已请求结束但未确认退出，不计入完成数量。".to_string(),
                            0.0,
                        )
                    }
                } else if unsafe { WaitForSingleObject(h, 0) } == WAIT_OBJECT_0_VAL {
                    (
                        "exited",
                        "进程已退出，未执行结束，不计入释放量。".to_string(),
                        0.0,
                    )
                } else {
                    ("failed", "结束进程失败。".to_string(), 0.0)
                }
            }
        };
        unsafe {
            CloseHandle(h);
        }
        items.push(json!({
            "pid": pid as i32,
            "status": status,
            "message": msg,
            "memoryMb": mem_mb
        }));
    }
    json!({
        "items": items,
        "cancelled": cancelled
    })
}

pub fn selection_allows_shared_cleanup(selection: Option<&Value>, known_root_count: usize) -> bool {
    match selection {
        Some(s) if !s.is_null() => {
            s.get("allInstallations")
                .and_then(Value::as_bool)
                .unwrap_or(false)
                && s.get("sharedCleanupConfirmed")
                    .and_then(Value::as_bool)
                    .unwrap_or(false)
        }
        _ => known_root_count <= 1,
    }
}

pub fn includes_system_d3d_cache(is_nv: bool, friendly: &str) -> bool {
    if !is_nv {
        return false;
    }
    to_version_number(friendly)
        .map(|n| n / 100 == 621)
        .unwrap_or(false)
}

pub fn clear_pso_cache(ctx: &BackendCommandContext, selection: Option<&Value>) -> OperationResult {
    if is_custom_game_mode() {
        return OperationResult::fail(DELTA_ONLY_MESSAGE);
    }
    if is_delta_game_running() {
        return OperationResult::fail("三角洲正在运行，PSOCache 文件被游戏锁定。请先完全退出游戏再清理。");
    }
    let _gate = match acquire_shader_operation_gate() {
        Ok(gate) => gate,
        Err(e) => return OperationResult::fail(e),
    };
    let (roots, all_known, _) = match resolve_game_roots_checked(selection, true) {
        Ok(v) => v,
        Err(e) => return OperationResult::fail(e),
    };
    invalidate_manual_asd_for_cleanup();
    let pso_paths = find_pso_cache_paths(&roots);
    let driver = detect_nvidia_driver_reading();
    let include_system = selection_allows_shared_cleanup(selection, all_known.len())
        && includes_system_d3d_cache(driver.gpu_state == "Nvidia", &driver.friendly);
    let system_d3d = if include_system {
        let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
        let local_path = PathBuf::from(&local);
        if local.trim().is_empty() || !local_path.is_absolute() {
            return OperationResult::fail("当前用户系统缓存目录无法确认，未执行清理。");
        }
        Some(local_path.join("D3DSCache"))
    } else {
        None
    };

    if pso_paths.is_empty() && system_d3d.is_none() {
        return OperationResult::ok("已核对 PSOCache 目录（未发现需要清理的旧着色器缓存）。");
    }

    let mut targets: Vec<(PathBuf, ShaderCleanOptions)> = pso_paths
        .iter()
        .map(|p| (p.clone(), ShaderCleanOptions::PSO_CACHE))
        .collect();
    if let Some(ref d3d) = system_d3d {
        targets.push((d3d.clone(), ShaderCleanOptions::SYSTEM_CACHE));
    }

    let report = clean_roots_safe(&targets, Some(ctx), true, Some("shader-clear"));
    let scope_note = match &system_d3d {
        Some(d) => format!(" 本次 NVIDIA 621.xx 联动范围包含当前用户系统 D3DSCache：{}。", d.display()),
        None => String::new(),
    };
    let mut summary = format!(
        "已检查 {} 处 PSOCache。{scope_note}{}",
        pso_paths.len(),
        report.message
    );
    if !report.skipped.is_empty() {
        let sample: Vec<&str> = report.skipped.iter().take(8).map(|s| s.as_str()).collect();
        summary.push_str(&format!(" 部分目录/文件未完成：{}", sample.join("；")));
    }
    if report.partial {
        summary.push_str(
            "\n请按上述路径核对原因；占用时退出对应程序，权限不足时以管理员身份运行，然后再次清理。链接目录不会被强制清理。",
        );
    }
    summary.push_str("\n下次进入游戏会重新编译着色器，首局可能出现卡顿 / 掉帧，属正常现象。");

    let success = !report.partial;
    let mut op = if success || report.deleted_files > 0 {
        OperationResult::ok(summary)
    } else {
        OperationResult::fail(summary)
    };
    op.is_partial = !success && report.deleted_files > 0;
    op
}

pub fn run_shader_recovery_clean(
    ctx: &BackendCommandContext,
    game_cache: bool,
    nvidia_cache: bool,
    selection: Option<&Value>,
) -> OperationResult {
    if !game_cache && !nvidia_cache {
        return OperationResult::fail("请至少选择一种缓存。");
    }
    if game_cache && is_custom_game_mode() {
        return OperationResult::fail(DELTA_ONLY_MESSAGE);
    }
    let _gate = match acquire_shader_operation_gate() {
        Ok(gate) => gate,
        Err(e) => return OperationResult::fail(e),
    };
    let (roots, all_known, _) = match resolve_game_roots_checked(selection, true) {
        Ok(v) => v,
        Err(e) => return OperationResult::fail(e),
    };
    let allow_shared = selection_allows_shared_cleanup(selection, all_known.len());
    if nvidia_cache && !allow_shared {
        return OperationResult::fail("系统/驱动缓存由所有游戏共享，请选择全部目录并确认共享清理。");
    }
    invalidate_manual_asd_for_cleanup();
    let mut targets: Vec<(PathBuf, ShaderCleanOptions)> = Vec::new();
    let mut system_paths: Vec<PathBuf> = Vec::new();
    if game_cache {
        for p in find_pso_cache_paths(&roots) {
            targets.push((p, ShaderCleanOptions::PSO_CACHE));
        }
    }
    let include_d3d_linked = if game_cache && !nvidia_cache && allow_shared {
        let driver = detect_nvidia_driver_reading();
        includes_system_d3d_cache(driver.gpu_state == "Nvidia", &driver.friendly)
    } else {
        false
    };
    if nvidia_cache || include_d3d_linked {
        let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
        let local_path = PathBuf::from(&local);
        if local.trim().is_empty() || !local_path.is_absolute() {
            return OperationResult::fail("当前用户系统缓存目录无法确认，未执行清理。");
        }
        if nvidia_cache {
            let nv_dx = local_path.join("NVIDIA").join("DXCache");
            system_paths.push(nv_dx.clone());
            targets.push((nv_dx, ShaderCleanOptions::SYSTEM_CACHE));
        }
        let d3d = local_path.join("D3DSCache");
        system_paths.push(d3d.clone());
        targets.push((d3d, ShaderCleanOptions::SYSTEM_CACHE));
    }
    let report = clean_roots_safe(&targets, Some(ctx), true, Some("shader-recovery"));
    let success = !report.partial;
    let is_partial = !success && report.deleted_files > 0;
    let mut message = report.message.clone();
    if !system_paths.is_empty() {
        let joined: Vec<String> = system_paths
            .iter()
            .map(|p| p.to_string_lossy().into_owned())
            .collect();
        message = format!("本次包含当前用户系统/驱动缓存：{}。\n{message}", joined.join("；"));
    }
    let details: Vec<&str> = report.skipped.iter().take(12).map(|s| s.as_str()).collect();
    if !details.is_empty() {
        message.push_str(&format!(
            "\n有 {} 项未完成/已跳过：\n{}",
            details.len(),
            details.join("\n")
        ));
    } else if success {
        message.push_str("\n所选缓存清理完成或原本为空。");
    }
    message.push_str("\n请恢复驱动默认，再进入游戏重新预热着色器；缓存删除无法撤销。");
    let mut op = if success {
        OperationResult::ok(message)
    } else {
        OperationResult::fail(message)
    };
    op.is_partial = is_partial;
    op
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_recording_tokens_and_identities_strictly() {
        assert!(is_valid_guid_n("0123456789abcdef0123456789ABCDEF"));
        assert!(!is_valid_guid_n("..\\..\\Windows\\System32\\evil"));
        assert!(!is_valid_guid_n("01234567-89ab-cdef-0123-456789abcdef"));
        assert!(!is_valid_guid_n("short"));

        assert!(is_valid_ntfs_identity(
            "1234ABCD-00010000-00001234-01DA123456789ABC"
        ));
        assert!(!is_valid_ntfs_identity("bad-identity"));
        assert!(!is_valid_ntfs_identity(
            "1234ABCD_00010000-00001234-01DA123456789ABC"
        ));
    }

    #[test]
    fn shader_621_and_shared_selection_policy() {
        assert!(includes_system_d3d_cache(true, "621.00"));
        assert!(includes_system_d3d_cache(true, "621.99"));
        assert!(!includes_system_d3d_cache(false, "621.00"));
        assert!(!includes_system_d3d_cache(true, "591.44"));
        assert!(!includes_system_d3d_cache(true, "620.99"));

        assert!(selection_allows_shared_cleanup(None, 1));
        assert!(selection_allows_shared_cleanup(Some(&Value::Null), 1));
        assert!(!selection_allows_shared_cleanup(None, 2));
        assert!(!selection_allows_shared_cleanup(
            Some(&json!({"allInstallations": true, "sharedCleanupConfirmed": false})),
            1
        ));
        assert!(selection_allows_shared_cleanup(
            Some(&json!({"allInstallations": true, "sharedCleanupConfirmed": true})),
            2
        ));
    }

    #[test]
    fn clean_roots_safe_clears_readonly_and_verifies_empty() {
        let root = std::env::temp_dir().join(format!(
            "deltanfd-shader-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let sub = root.join("nested");
        std::fs::create_dir_all(&sub).unwrap();
        let ro_file = sub.join("readonly.bin");
        let norm_file = root.join("normal.bin");
        std::fs::write(&ro_file, b"readonly-data").unwrap();
        std::fs::write(&norm_file, b"normal-data").unwrap();
        let w = to_wide_path(&ro_file);
        unsafe { SetFileAttributesW(w.as_ptr(), FILE_ATTR_READONLY) };

        let rep = clean_roots_safe(&[(root.clone(), ShaderCleanOptions::PSO_CACHE)], None, false, None);
        assert_eq!(rep.deleted_files, 2);
        assert_eq!(rep.failed_items, 0);
        assert_eq!(rep.remaining_files, 0);
        assert!(rep.verification_complete);
        assert!(!rep.partial);
        assert!(!sub.exists());
        assert!(root.exists());

        // Reject drive root and relative paths before touching anything
        let bad = clean_roots_safe(
            &[
                (PathBuf::from(r"C:\"), ShaderCleanOptions::PSO_CACHE),
                (PathBuf::from("relative\\dir"), ShaderCleanOptions::PSO_CACHE),
            ],
            None,
            false,
            None,
        );
        assert!(bad.failed_items >= 2);
        assert!(bad.partial);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn probe_recording_file_distinguishes_missing_dir_and_pe() {
        let dir = std::env::temp_dir().join(format!(
            "deltanfd-rec-probe-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        assert!(probe_recording_file(&dir.join("missing.exe")).unwrap().is_none());
        assert!(probe_recording_file(&dir).is_err());

        let pe_path = dir.join("fake.exe");
        let mut pe = vec![0u8; 128];
        pe[0] = b'M';
        pe[1] = b'Z';
        pe[0x3C..0x40].copy_from_slice(&64u32.to_le_bytes());
        pe[64..68].copy_from_slice(b"PE\0\0");
        std::fs::write(&pe_path, &pe).unwrap();
        let p = probe_recording_file(&pe_path).unwrap().unwrap();
        assert!(p.executable);
        assert_eq!(p.length, 128);
        assert!(is_valid_ntfs_identity(&p.identity));
        let stage = dir.join("candidate");
        let orig_time = p.creation_time - 864_000_000_000;
        set_file_timestamps_and_attrs(&pe_path, orig_time, p.write_time, p.attributes).unwrap();
        let orig = probe_recording_file(&pe_path).unwrap().unwrap();
        std::fs::copy(&pe_path, &stage).unwrap();
        let previous = probe_recording_file(&stage).unwrap().unwrap();
        set_file_timestamps_and_attrs(&stage, orig_time, p.write_time, p.attributes).unwrap();
        let candidate = probe_recording_file(&stage).unwrap().unwrap();
        move_file_replace_atomic(&stage, &pe_path).unwrap();
        set_file_timestamps_and_attrs(&pe_path, orig_time, p.write_time, p.attributes).unwrap();
        let restored = probe_recording_file(&pe_path).unwrap().unwrap();
        assert_eq!(restored.hash, orig.hash);
        assert_eq!(restored.identity, candidate.identity);
        assert!(identity_after_rename(&restored.identity, &previous.identity, &orig.identity));
        assert!(!identity_after_rename(&restored.identity, &orig.identity, &orig.identity));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
