use delta_v1_backend_sdk::paths::app_data_root;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::ffi::c_void;
use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, HANDLE};
use windows_sys::Win32::Security::{
    AdjustTokenPrivileges, GetTokenInformation, LookupPrivilegeValueW, TokenElevation, TokenUser,
    SE_PRIVILEGE_ENABLED, TOKEN_ADJUST_PRIVILEGES, TOKEN_ELEVATION, TOKEN_PRIVILEGES, TOKEN_QUERY,
    TOKEN_USER,
};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegEnumKeyExW, RegEnumValueW, RegOpenKeyExW,
    RegQueryValueExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ,
    KEY_WOW64_64KEY, KEY_WRITE, REG_BINARY, REG_DWORD, REG_EXPAND_SZ, REG_MULTI_SZ, REG_QWORD,
    REG_SZ,
};
use windows_sys::Win32::System::Services::{
    ChangeServiceConfigW, CloseServiceHandle, ControlService, OpenSCManagerW, OpenServiceW,
    QueryServiceConfigW, QueryServiceStatus, StartServiceW, QUERY_SERVICE_CONFIGW,
    SC_MANAGER_CONNECT, SERVICE_CHANGE_CONFIG, SERVICE_CONTROL_STOP, SERVICE_NO_CHANGE,
    SERVICE_QUERY_CONFIG, SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START, SERVICE_STATUS,
    SERVICE_STOP, SERVICE_STOPPED,
};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

pub const CREATE_NO_WINDOW: u32 = 0x0800_0000;
pub const NOT_ELEVATED_MSG: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

#[link(name = "ntdll")]
extern "system" {
    fn NtSetSystemInformation(info_class: i32, info: *const i32, info_len: u32) -> i32;
    fn NtQuerySystemInformation(
        info_class: i32,
        buffer: *mut u8,
        buffer_size: u32,
        return_len: *mut u32,
    ) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    pub fn GetLastError() -> u32;
    fn LocalFree(hmem: *mut c_void) -> *mut c_void;
    fn GetComputerNameW(lpbuffer: *mut u16, nsize: *mut u32) -> i32;
    fn MultiByteToWideChar(
        code_page: u32,
        dw_flags: u32,
        lp_multi_byte_str: *const u8,
        cb_multi_byte: i32,
        lp_wide_char_str: *mut u16,
        cch_wide_char: i32,
    ) -> i32;
    fn GetFullPathNameW(
        lp_file_name: *const u16,
        n_buffer_length: u32,
        lp_buffer: *mut u16,
        lp_file_part: *mut *mut u16,
    ) -> u32;
    fn MoveFileExW(
        lp_existing_file_name: *const u16,
        lp_new_file_name: *const u16,
        dw_flags: u32,
    ) -> i32;
    fn CreateMutexW(
        lp_mutex_attributes: *const c_void,
        b_initial_owner: i32,
        lp_name: *const u16,
    ) -> HANDLE;
    fn OpenMutexW(dw_desired_access: u32, b_inherit_handle: i32, lp_name: *const u16) -> HANDLE;
    fn ReleaseMutex(h_mutex: HANDLE) -> i32;
    fn WaitForSingleObject(h_handle: HANDLE, dw_milliseconds: u32) -> u32;
    fn ExpandEnvironmentStringsW(lp_src: *const u16, lp_dst: *mut u16, n_size: u32) -> u32;
}

#[link(name = "advapi32")]
extern "system" {
    fn QueryServiceConfig2W(
        hservice: windows_sys::Win32::System::Services::SC_HANDLE,
        dwinfolevel: u32,
        lpbuffer: *mut u8,
        cbbufsize: u32,
        pcbbytesneeded: *mut u32,
    ) -> i32;
    fn ChangeServiceConfig2W(
        hservice: windows_sys::Win32::System::Services::SC_HANDLE,
        dwinfolevel: u32,
        lpinfo: *const c_void,
    ) -> i32;
    fn ConvertSidToStringSidW(sid: *const c_void, string_sid: *mut *mut u16) -> i32;
    fn GetUserNameW(lpbuffer: *mut u16, pcbbuffer: *mut u32) -> i32;
    fn ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string_security_descriptor: *const u16,
        string_sd_revision: u32,
        security_descriptor: *mut *mut c_void,
        security_descriptor_size: *mut u32,
    ) -> i32;
    fn GetSecurityDescriptorOwner(
        p_security_descriptor: *const c_void,
        p_owner: *mut *mut c_void,
        lpb_owner_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorDacl(
        p_security_descriptor: *const c_void,
        lpb_dacl_present: *mut i32,
        p_dacl: *mut *mut c_void,
        lpb_dacl_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorControl(
        p_security_descriptor: *const c_void,
        p_control: *mut u16,
        lpdw_revision: *mut u32,
    ) -> i32;
    fn SetNamedSecurityInfoW(
        p_object_name: *mut u16,
        object_type: u32,
        security_info: u32,
        psid_owner: *const c_void,
        psid_group: *const c_void,
        pdacl: *const c_void,
        psacl: *const c_void,
    ) -> u32;
}

const SERVICE_CONFIG_DELAYED_AUTO_START_INFO: u32 = 3;
const ERROR_FILE_NOT_FOUND: u32 = 2;
const ERROR_PATH_NOT_FOUND: u32 = 3;
const ERROR_ACCESS_DENIED: u32 = 5;
const ERROR_INSUFFICIENT_BUFFER: u32 = 122;
const ERROR_MORE_DATA: u32 = 234;
const ERROR_NO_MORE_ITEMS: u32 = 259;
const ERROR_SERVICE_ALREADY_RUNNING: u32 = 1056;
const ERROR_SERVICE_NOT_ACTIVE: u32 = 1062;
const MOVEFILE_REPLACE_EXISTING: u32 = 0x0000_0001;
const MOVEFILE_WRITE_THROUGH: u32 = 0x0000_0008;
const WAIT_OBJECT_0: u32 = 0x0000_0000;
const WAIT_ABANDONED: u32 = 0x0000_0080;
const CP_ACP: u32 = 0;
const CP_OEMCP: u32 = 1;
const MB_ERR_INVALID_CHARS: u32 = 0x0000_0008;
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const SE_FILE_OBJECT: u32 = 1;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const UNPROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x2000_0000;
const PROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x8000_0000;
const SE_DACL_PROTECTED: u16 = 0x1000;
const SDDL_REVISION_1: u32 = 1;

#[repr(C)]
struct ServiceDelayedAutoStartInfo {
    f_delayed_autostart: i32,
}

pub fn wide_ptr_to_string(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    unsafe {
        while *ptr.add(len) != 0 && len < 4096 {
            len += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(ptr, len))
    }
}

pub fn computer_name() -> String {
    let mut buf = [0u16; 256];
    let mut len = buf.len() as u32;
    if unsafe { GetComputerNameW(buf.as_mut_ptr(), &mut len) } != 0 && len > 0 {
        String::from_utf16_lossy(&buf[..len as usize])
    } else {
        std::env::var("COMPUTERNAME").unwrap_or_default()
    }
}

pub fn current_user_name() -> String {
    let mut buf = [0u16; 256];
    let mut len = buf.len() as u32;
    if unsafe { GetUserNameW(buf.as_mut_ptr(), &mut len) } != 0 && len > 1 {
        String::from_utf16_lossy(&buf[..(len - 1) as usize])
    } else {
        std::env::var("USERNAME").unwrap_or_default()
    }
}

pub fn current_user_sid_for_process(proc_handle: HANDLE) -> Option<String> {
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(proc_handle, TOKEN_QUERY, &mut token) } == 0 {
        return None;
    }
    let mut needed = 0u32;
    unsafe {
        GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed);
    }
    if needed == 0 || needed > 65536 {
        unsafe { CloseHandle(token) };
        return None;
    }
    let mut buf = vec![0u8; needed as usize];
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenUser,
            buf.as_mut_ptr() as *mut c_void,
            needed,
            &mut needed,
        )
    };
    unsafe { CloseHandle(token) };
    if ok == 0 {
        return None;
    }
    let tu = unsafe { &*(buf.as_ptr() as *const TOKEN_USER) };
    let mut str_ptr: *mut u16 = std::ptr::null_mut();
    if unsafe { ConvertSidToStringSidW(tu.User.Sid as *const c_void, &mut str_ptr) } == 0
        || str_ptr.is_null()
    {
        return None;
    }
    let sid = wide_ptr_to_string(str_ptr);
    unsafe {
        LocalFree(str_ptr as *mut c_void);
    }
    if sid.is_empty() { None } else { Some(sid) }
}

pub fn current_user_sid() -> Option<String> {
    current_user_sid_for_process(unsafe { GetCurrentProcess() })
}

pub fn machine_id_hash() -> Result<String, String> {
    let raw = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Cryptography",
        "MachineGuid",
    )
    .ok_or_else(|| "无法确认本机身份（缺少 MachineGuid）。".to_string())?;
    let parsed = uuid::Uuid::parse_str(raw.trim())
        .map_err(|_| "无法确认本机身份（MachineGuid 格式无效）。".to_string())?;
    Ok(sha256_upper(parsed.hyphenated().to_string().as_bytes()))
}

pub fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn hex_upper(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02X}");
    }
    out
}

pub fn sha256_upper(data: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(data);
    hex_upper(&h.finalize())
}

pub fn utc_now_iso() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let days = (secs / 86400) as i64;
    let rem = secs % 86400;
    let h = rem / 3600;
    let m = (rem % 3600) / 60;
    let s = rem % 60;
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = (z - era * 146097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let yr = if mo <= 2 { y + 1 } else { y };
    format!("{yr:04}-{mo:02}-{d:02}T{h:02}:{m:02}:{s:02}Z")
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

pub fn atomic_write_bytes(path: &Path, content: &[u8]) -> Result<(), String> {
    if let Some(p) = path.parent() {
        std::fs::create_dir_all(p).map_err(|e| e.to_string())?;
    }
    let tmp = path.with_extension(format!("tmp.{}", uuid::Uuid::new_v4().simple()));
    if let Err(e) = std::fs::write(&tmp, content) {
        let _ = std::fs::remove_file(&tmp);
        return Err(e.to_string());
    }
    let src_w = to_wide(&tmp.to_string_lossy());
    let dst_w = to_wide(&path.to_string_lossy());
    let ok = unsafe {
        MoveFileExW(
            src_w.as_ptr(),
            dst_w.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        let _ = std::fs::remove_file(&tmp);
        return Err(format!("原子替换文件失败（Win32 {err}）。"));
    }
    Ok(())
}

pub fn atomic_write(path: &Path, content: &str) -> Result<(), String> {
    atomic_write_bytes(path, content.as_bytes())
}

pub fn move_file_replace_atomic(src: &Path, dst: &Path) -> Result<(), String> {
    let src_w = to_wide(&src.to_string_lossy());
    let dst_w = to_wide(&dst.to_string_lossy());
    let ok = unsafe {
        MoveFileExW(
            src_w.as_ptr(),
            dst_w.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("原子移动文件失败（Win32 {err}）。"));
    }
    Ok(())
}

pub fn full_path_upper(path: &Path) -> String {
    let raw = path.to_string_lossy();
    let w = to_wide(&raw);
    let needed = unsafe { GetFullPathNameW(w.as_ptr(), 0, std::ptr::null_mut(), std::ptr::null_mut()) };
    if needed > 0 && needed < 32768 {
        let mut buf = vec![0u16; needed as usize];
        let written = unsafe {
            GetFullPathNameW(w.as_ptr(), needed, buf.as_mut_ptr(), std::ptr::null_mut())
        };
        if written > 0 && (written as usize) < buf.len() {
            return String::from_utf16_lossy(&buf[..written as usize]).to_uppercase();
        }
    }
    raw.to_uppercase()
}

pub fn expand_env_strings(s: &str) -> String {
    if !s.contains('%') {
        return s.to_string();
    }
    let src_w = to_wide(s);
    let needed = unsafe { ExpandEnvironmentStringsW(src_w.as_ptr(), std::ptr::null_mut(), 0) };
    if needed == 0 || needed > 32768 {
        return s.to_string();
    }
    let mut buf = vec![0u16; needed as usize];
    let written = unsafe { ExpandEnvironmentStringsW(src_w.as_ptr(), buf.as_mut_ptr(), needed) };
    if written == 0 || written > needed {
        return s.to_string();
    }
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

pub fn kernel_boot_id() -> String {
    let mut buf = [0u8; 48];
    let mut ret_len = 0u32;
    let status = unsafe { NtQuerySystemInformation(3, buf.as_mut_ptr(), buf.len() as u32, &mut ret_len) };
    if status != 0 || ret_len < 8 {
        return String::new();
    }
    let boot_ft = i64::from_le_bytes([
        buf[0], buf[1], buf[2], buf[3], buf[4], buf[5], buf[6], buf[7],
    ]);
    if boot_ft <= 0 {
        return String::new();
    }
    boot_ft
        .checked_add(DOTNET_FILETIME_EPOCH_TICKS)
        .filter(|&v| v > 0)
        .map(|v| v.to_string())
        .unwrap_or_default()
}

pub fn has_reparse_point_in_ancestors(path: &Path) -> Result<bool, String> {
    let full = PathBuf::from(full_path_upper(path));
    let mut cur: Option<&Path> = Some(full.as_path());
    while let Some(p) = cur {
        let s = p.to_string_lossy();
        if !s.is_empty() {
            let w = to_wide(&s);
            let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
            if attrs != INVALID_FILE_ATTRIBUTES {
                if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                    return Ok(true);
                }
            } else {
                let err = unsafe { GetLastError() };
                if err != ERROR_FILE_NOT_FOUND && err != ERROR_PATH_NOT_FOUND {
                    return Err(format!("无法核验路径重解析点（Win32 {err}）：{s}"));
                }
            }
        }
        cur = p.parent();
    }
    Ok(false)
}

pub fn apply_sddl_to_path(path: &Path, sddl: &str, set_dacl: bool) -> Result<(), String> {
    let sddl_w = to_wide(sddl);
    let mut sd_ptr: *mut c_void = std::ptr::null_mut();
    let mut sd_size = 0u32;
    let ok = unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl_w.as_ptr(),
            SDDL_REVISION_1,
            &mut sd_ptr,
            &mut sd_size,
        )
    };
    if ok == 0 || sd_ptr.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("解析安全描述符失败（Win32 {err}）。"));
    }
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let mut owner_def = 0i32;
    let mut dacl_present = 0i32;
    let mut dacl_ptr: *mut c_void = std::ptr::null_mut();
    let mut dacl_def = 0i32;
    let got_owner = unsafe { GetSecurityDescriptorOwner(sd_ptr, &mut owner_sid, &mut owner_def) };
    let got_dacl = if set_dacl {
        unsafe { GetSecurityDescriptorDacl(sd_ptr, &mut dacl_present, &mut dacl_ptr, &mut dacl_def) }
    } else {
        1
    };
    let mut control = 0u16;
    let mut revision = 0u32;
    let got_ctrl = unsafe { GetSecurityDescriptorControl(sd_ptr, &mut control, &mut revision) };
    if got_owner == 0 || got_dacl == 0 || got_ctrl == 0 {
        unsafe { LocalFree(sd_ptr) };
        return Err("提取安全描述符成员失败。".to_string());
    }
    let mut sec_info = 0u32;
    if !owner_sid.is_null() {
        sec_info |= OWNER_SECURITY_INFORMATION;
    }
    if set_dacl && dacl_present != 0 {
        sec_info |= DACL_SECURITY_INFORMATION;
        if (control & SE_DACL_PROTECTED) != 0 {
            sec_info |= PROTECTED_DACL_SECURITY_INFORMATION;
        } else {
            sec_info |= UNPROTECTED_DACL_SECURITY_INFORMATION;
        }
    }
    let mut path_w = to_wide(&path.to_string_lossy());
    let rc = unsafe {
        SetNamedSecurityInfoW(
            path_w.as_mut_ptr(),
            SE_FILE_OBJECT,
            sec_info,
            if owner_sid.is_null() { std::ptr::null() } else { owner_sid },
            std::ptr::null(),
            if set_dacl && dacl_present != 0 { dacl_ptr } else { std::ptr::null() },
            std::ptr::null(),
        )
    };
    unsafe { LocalFree(sd_ptr) };
    if rc != ERROR_SUCCESS {
        return Err(format!("设置文件/目录 ACL 失败（Win32 {rc}）。"));
    }
    Ok(())
}

pub fn ensure_admin_protected_dir(path: &Path, allow_users_read: bool) -> Result<(), String> {
    if has_reparse_point_in_ancestors(path)? {
        return Err("保护目录路径包含重解析点，已拒绝操作。".to_string());
    }
    let created = !path.exists();
    if created {
        std::fs::create_dir_all(path).map_err(|e| format!("创建保护目录失败：{e}"))?;
    }
    if created || is_elevated() {
        let sddl = if allow_users_read {
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)"
        } else {
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
        };
        let _ = apply_sddl_to_path(path, sddl, true);
    }
    Ok(())
}

pub struct NamedMutexGuard {
    handle: HANDLE,
}

impl Drop for NamedMutexGuard {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe {
                ReleaseMutex(self.handle);
                CloseHandle(self.handle);
            }
        }
    }
}

pub fn acquire_global_mutex(mutex_name: &str, timeout_ms: u32) -> Result<NamedMutexGuard, String> {
    let w = to_wide(mutex_name);
    let mut handle = unsafe { CreateMutexW(std::ptr::null(), 0, w.as_ptr()) };
    if handle.is_null() {
        let err = unsafe { GetLastError() };
        if err == ERROR_ACCESS_DENIED {
            handle = unsafe { OpenMutexW(0x0010_0001, 0, w.as_ptr()) };
        }
    }
    if handle.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("无法创建或打开跨进程互斥锁（Win32 {err}）。"));
    }
    let wait = unsafe { WaitForSingleObject(handle, timeout_ms) };
    if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
        Ok(NamedMutexGuard { handle })
    } else {
        unsafe { CloseHandle(handle) };
        Err("另一进程正在访问共享配置或备份，请稍后重试。".to_string())
    }
}

pub fn acquire_file_mutex(prefix: &str, file_path: &Path, timeout_ms: u32) -> Result<NamedMutexGuard, String> {
    let identity = full_path_upper(file_path);
    let digest = sha256_upper(identity.as_bytes());
    let name = format!("{prefix}{digest}");
    acquire_global_mutex(&name, timeout_ms)
}

pub fn app_assets_root() -> PathBuf {
    if let Ok(exe) = std::env::current_exe() {
        // Deployed under <AppRoot>\Backends\system\DeltaNFD.Backend.SystemMaintenance.exe
        for ancestor in exe.ancestors().skip(1).take(6) {
            let candidate = ancestor.join("Assets");
            if candidate.is_dir() {
                return candidate;
            }
            let src_candidate = ancestor.join("src").join("DeltaNFD").join("Assets");
            if src_candidate.is_dir() {
                return src_candidate;
            }
        }
    }
    PathBuf::from("Assets")
}

fn decode_with_codepage(bytes: &[u8], code_page: u32, flags: u32) -> Option<String> {
    if bytes.is_empty() {
        return Some(String::new());
    }
    let len: i32 = bytes.len().try_into().ok()?;
    let needed = unsafe {
        MultiByteToWideChar(
            code_page,
            flags,
            bytes.as_ptr(),
            len,
            std::ptr::null_mut(),
            0,
        )
    };
    if needed <= 0 {
        return None;
    }
    let mut wide = vec![0u16; needed as usize];
    let written = unsafe {
        MultiByteToWideChar(
            code_page,
            flags,
            bytes.as_ptr(),
            len,
            wide.as_mut_ptr(),
            needed,
        )
    };
    if written <= 0 {
        return None;
    }
    wide.truncate(written as usize);
    Some(String::from_utf16_lossy(&wide))
}

/// Decodes process stdout/stderr bytes: prefers valid UTF-8, otherwise falls back to
/// Windows OEM codepage (`CP_OEMCP`, e.g. GBK/CP936 on zh-CN) and then ANSI (`CP_ACP`).
pub fn decode_oem_or_utf8(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    if let Ok(s) = std::str::from_utf8(bytes) {
        return s.strip_prefix('\u{FEFF}').unwrap_or(s).to_string();
    }
    decode_with_codepage(bytes, CP_OEMCP, MB_ERR_INVALID_CHARS)
        .or_else(|| decode_with_codepage(bytes, CP_ACP, MB_ERR_INVALID_CHARS))
        .or_else(|| decode_with_codepage(bytes, CP_OEMCP, 0))
        .or_else(|| decode_with_codepage(bytes, CP_ACP, 0))
        .unwrap_or_else(|| String::from_utf8_lossy(bytes).into_owned())
}

pub fn run_cmd_timeout(
    exe: &str,
    args: &[&str],
    timeout_secs: u64,
) -> Result<(i32, String, String), String> {
    let mut cmd = Command::new(exe);
    cmd.args(args);
    run_command_with_timeout(exe, cmd, timeout_secs)
}

/// Runs `cmd.exe /d /c <command_line>` using `CommandExt::raw_arg` so nested quotes
/// are passed verbatim to `cmd.exe` without Rust/CRT `\"` escaping.
pub fn run_cmd_shell_timeout(
    command_line: &str,
    timeout_secs: u64,
) -> Result<(i32, String, String), String> {
    let mut cmd = Command::new("cmd.exe");
    cmd.raw_arg(format!("/d /c {command_line}"));
    run_command_with_timeout("cmd.exe", cmd, timeout_secs)
}

fn run_command_with_timeout(
    exe: &str,
    mut cmd: Command,
    timeout_secs: u64,
) -> Result<(i32, String, String), String> {
    let mut child = cmd
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|e| format!("启动 {exe} 失败：{e}"))?;
    let out_reader = child.stdout.take().map(|mut s| {
        std::thread::spawn(move || {
            let mut buf = Vec::new();
            let _ = s.read_to_end(&mut buf);
            buf
        })
    });
    let err_reader = child.stderr.take().map(|mut s| {
        std::thread::spawn(move || {
            let mut buf = Vec::new();
            let _ = s.read_to_end(&mut buf);
            buf
        })
    });
    let timeout = Duration::from_secs(timeout_secs);
    let start = Instant::now();
    let code = loop {
        match child.try_wait() {
            Ok(Some(st)) => break Ok(st.code().unwrap_or(-1)),
            Ok(None) => {
                if start.elapsed() >= timeout {
                    let _ = child.kill();
                    let _ = child.wait();
                    break Err(format!("执行 {exe} 超时（{timeout_secs}s）"));
                }
                std::thread::sleep(Duration::from_millis(20));
            }
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                break Err(format!("等待 {exe} 失败：{e}"));
            }
        }
    };
    let stdout_bytes = out_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    let stderr_bytes = err_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    let code = code?;
    let stdout = decode_oem_or_utf8(&stdout_bytes);
    let stderr = decode_oem_or_utf8(&stderr_bytes);
    Ok((code, stdout, stderr))
}

pub fn run_cmd(exe: &str, args: &[&str]) -> Result<(i32, String, String), String> {
    run_cmd_timeout(exe, args, 60)
}

pub fn run_ps_timeout(cmd: &str, timeout_secs: u64) -> Result<(i32, String, String), String> {
    let wrapped = format!(
        "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $OutputEncoding = [System.Text.UTF8Encoding]::new($false); {cmd}"
    );
    run_cmd_timeout(
        "powershell.exe",
        &[
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-Command",
            &wrapped,
        ],
        timeout_secs,
    )
}

pub fn run_ps(cmd: &str) -> Result<(i32, String, String), String> {
    run_ps_timeout(cmd, 60)
}

// ---------------- Shared C#-compatible settings.json & backups.json stores ----------------

pub fn settings_json_path() -> PathBuf {
    app_data_root().join("settings.json")
}

pub fn read_settings_json() -> Result<serde_json::Value, String> {
    let path = settings_json_path();
    match std::fs::read_to_string(&path) {
        Ok(raw) => serde_json::from_str::<serde_json::Value>(
            delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
        )
        .map_err(|e| format!("读取 settings.json 失败：{e}")),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            Ok(serde_json::Value::Object(serde_json::Map::new()))
        }
        Err(e) => Err(format!("读取 settings.json 失败：{e}")),
    }
}

pub fn update_settings_json<F>(mutate: F) -> Result<(), String>
where
    F: FnOnce(&mut serde_json::Map<String, serde_json::Value>),
{
    let path = settings_json_path();
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.Settings.", &path, 30_000)?;
    let mut map = match std::fs::read_to_string(&path) {
        Ok(raw) => match serde_json::from_str::<serde_json::Value>(
            delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
        ) {
            Ok(serde_json::Value::Object(m)) => m,
            Ok(_) => return Err("settings.json 根节点不是对象，拒绝覆盖。".to_string()),
            Err(e) => return Err(format!("settings.json 解析失败，拒绝覆盖：{e}")),
        },
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => serde_json::Map::new(),
        Err(e) => return Err(format!("读取 settings.json 失败：{e}")),
    };
    mutate(&mut map);
    let body = serde_json::to_string(&serde_json::Value::Object(map))
        .map_err(|e| format!("序列化 settings.json 失败：{e}"))?;
    atomic_write(&path, &body)
}

fn default_backup_hive() -> String {
    "HKLM".to_string()
}

fn default_backup_kind() -> String {
    "String".to_string()
}

/// Exact C# `TweakBackupStore` (`%APPDATA%\Delta NFD\backups.json`) schema.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TweakBackupEntry {
    #[serde(rename = "Id", default)]
    pub id: String,
    #[serde(rename = "Hive", default = "default_backup_hive")]
    pub hive: String,
    #[serde(rename = "KeyPath", default)]
    pub key_path: String,
    #[serde(rename = "ValueName", default)]
    pub value_name: String,
    #[serde(rename = "ValueKind", default = "default_backup_kind")]
    pub value_kind: String,
    #[serde(rename = "Data", default)]
    pub data: String,
    #[serde(rename = "StringData", default)]
    pub string_data: Option<Vec<String>>,
    #[serde(rename = "CreatedAt", default)]
    pub created_at: String,
}

pub fn tweak_backup_path() -> PathBuf {
    app_data_root().join("backups.json")
}

pub fn tweak_backup_make_id(hive: &str, key_path: &str, value_name: &str) -> String {
    format!("{}\\{}\\{}", hive, key_path.trim_start_matches('\\'), value_name).to_lowercase()
}

fn read_tweak_backups_unlocked(path: &Path) -> Result<Vec<TweakBackupEntry>, String> {
    match std::fs::symlink_metadata(path) {
        Ok(meta) => {
            if !meta.is_file() {
                return Err(format!("备份路径不是可读取的文件：{}", path.display()));
            }
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
        Err(e) => return Err(format!("无法访问备份文件：{e}")),
    }
    let raw = std::fs::read_to_string(path).map_err(|e| format!("读取 backups.json 失败：{e}"))?;
    let trimmed = delta_v1_backend_sdk::strip_utf8_bom_str(&raw);
    if trimmed.trim().is_empty() {
        return Err(format!("备份文件内容为空：{}", path.display()));
    }
    serde_json::from_str::<Vec<TweakBackupEntry>>(trimmed)
        .map_err(|e| format!("解析 backups.json 失败：{e}"))
}

pub fn tweak_backup_read_all_strict() -> Result<Vec<TweakBackupEntry>, String> {
    read_tweak_backups_unlocked(&tweak_backup_path())
}

pub fn tweak_backup_read_all() -> Vec<TweakBackupEntry> {
    tweak_backup_read_all_strict().unwrap_or_default()
}

pub fn tweak_backup_get_strict(
    hive: &str,
    key_path: &str,
    value_name: &str,
) -> Result<Option<TweakBackupEntry>, String> {
    let id = tweak_backup_make_id(hive, key_path, value_name);
    let all = tweak_backup_read_all_strict()?;
    Ok(all.into_iter().find(|e| e.id.to_lowercase() == id))
}

pub fn tweak_backup_save_once(mut entry: TweakBackupEntry) -> Result<bool, String> {
    entry.id = tweak_backup_make_id(&entry.hive, &entry.key_path, &entry.value_name);
    if entry.created_at.is_empty() {
        entry.created_at = utc_now_iso();
    }
    let path = tweak_backup_path();
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.TweakBackup.", &path, 30_000)?;
    let mut all = read_tweak_backups_unlocked(&path)?;
    if all.iter().any(|b| b.id.to_lowercase() == entry.id) {
        return Ok(false);
    }
    all.push(entry);
    let body = serde_json::to_string_pretty(&all)
        .map_err(|e| format!("序列化 backups.json 失败：{e}"))?;
    atomic_write(&path, &body)?;
    Ok(true)
}

pub fn tweak_backup_remove(hive: &str, key_path: &str, value_name: &str) -> Result<bool, String> {
    let id = tweak_backup_make_id(hive, key_path, value_name);
    let path = tweak_backup_path();
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.TweakBackup.", &path, 30_000)?;
    let mut all = read_tweak_backups_unlocked(&path)?;
    let before = all.len();
    all.retain(|b| b.id.to_lowercase() != id);
    if all.len() != before {
        let body = serde_json::to_string_pretty(&all)
            .map_err(|e| format!("序列化 backups.json 失败：{e}"))?;
        atomic_write(&path, &body)?;
        Ok(true)
    } else {
        Ok(false)
    }
}

pub fn tweak_backup_save_state_once(
    key_path: &str,
    value_name: &str,
    data: &str,
) -> Result<bool, String> {
    tweak_backup_save_once(TweakBackupEntry {
        id: tweak_backup_make_id("State", key_path, value_name),
        hive: "State".to_string(),
        key_path: key_path.to_string(),
        value_name: value_name.to_string(),
        value_kind: "String".to_string(),
        data: data.to_string(),
        string_data: None,
        created_at: utc_now_iso(),
    })
}

pub fn tweak_backup_from_reg_value(
    hive_name: &str,
    key_path: &str,
    value_name: &str,
    val: &RegReadValue,
) -> Result<TweakBackupEntry, String> {
    let (value_kind, data, string_data) = match val {
        RegReadValue::Missing => ("None".to_string(), String::new(), None),
        RegReadValue::Dword(v) => ("DWord".to_string(), (*v as i32).to_string(), None),
        RegReadValue::Qword(v) => ("QWord".to_string(), (*v as i64).to_string(), None),
        RegReadValue::String(s) => ("String".to_string(), s.clone(), None),
        RegReadValue::ExpandString(s) => ("ExpandString".to_string(), s.clone(), None),
        RegReadValue::MultiSz(arr) => ("MultiString".to_string(), arr.join(";"), Some(arr.clone())),
        RegReadValue::Binary(bytes) => ("Binary".to_string(), hex_upper(bytes), None),
        RegReadValue::Other(t) => {
            return Err(format!("不支持的注册表值类型 {t}（{hive_name}\\{key_path}\\{value_name}）。"))
        }
    };
    Ok(TweakBackupEntry {
        id: tweak_backup_make_id(hive_name, key_path, value_name),
        hive: hive_name.to_string(),
        key_path: key_path.to_string(),
        value_name: value_name.to_string(),
        value_kind,
        data,
        string_data,
        created_at: utc_now_iso(),
    })
}

pub fn parse_dword_str(s: &str) -> Option<u32> {
    let t = s.trim();
    if let Ok(v) = t.parse::<i32>() {
        Some(v as u32)
    } else if let Ok(v) = t.parse::<u32>() {
        Some(v)
    } else if let Some(hex) = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")) {
        u32::from_str_radix(hex, 16).ok()
    } else {
        None
    }
}

pub fn parse_qword_str(s: &str) -> Option<u64> {
    let t = s.trim();
    if let Ok(v) = t.parse::<i64>() {
        Some(v as u64)
    } else if let Ok(v) = t.parse::<u64>() {
        Some(v)
    } else if let Some(hex) = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")) {
        u64::from_str_radix(hex, 16).ok()
    } else {
        None
    }
}

pub fn decode_hex_bytes(s: &str) -> Option<Vec<u8>> {
    let clean: String = s.chars().filter(|c| c.is_ascii_hexdigit()).collect();
    if clean.len() % 2 != 0 {
        return None;
    }
    let mut out = Vec::with_capacity(clean.len() / 2);
    for i in (0..clean.len()).step_by(2) {
        out.push(u8::from_str_radix(&clean[i..i + 2], 16).ok()?);
    }
    Some(out)
}

pub fn tweak_backup_restore_reg(entry: &TweakBackupEntry) -> Result<(), String> {
    let hive = parse_hive(&entry.hive)
        .ok_or_else(|| format!("备份项注册表 Hive 无效：{}", entry.hive))?;
    let subkey = entry.key_path.trim_start_matches('\\');
    match entry.value_kind.as_str() {
        "None" => reg_delete_value(hive, subkey, &entry.value_name),
        "DWord" => {
            let v = parse_dword_str(&entry.data)
                .ok_or_else(|| format!("DWORD 备份值损坏：{}", entry.data))?;
            reg_write_dword(hive, subkey, &entry.value_name, v)
        }
        "QWord" => {
            let v = parse_qword_str(&entry.data)
                .ok_or_else(|| format!("QWORD 备份值损坏：{}", entry.data))?;
            reg_write_qword(hive, subkey, &entry.value_name, v)
        }
        "String" => reg_write_string(hive, subkey, &entry.value_name, &entry.data, false),
        "ExpandString" => reg_write_string(hive, subkey, &entry.value_name, &entry.data, true),
        "MultiString" => {
            let items = if let Some(ref arr) = entry.string_data {
                arr.clone()
            } else if entry.data == "System.String[]" {
                return Err("旧版 MultiString 备份已损坏，无法安全恢复。".to_string());
            } else if entry.data.is_empty() {
                Vec::new()
            } else {
                entry.data.split(';').map(|s| s.to_string()).collect()
            };
            reg_write_multi_sz(hive, subkey, &entry.value_name, &items)
        }
        "Binary" => {
            let bytes = decode_hex_bytes(&entry.data)
                .ok_or_else(|| format!("BINARY 备份值损坏：{}", entry.data))?;
            reg_write_binary(hive, subkey, &entry.value_name, &bytes)
        }
        other => Err(format!("不支持的备份值类型：{other}")),
    }
}

pub fn parse_hive(hive: &str) -> Option<HKEY> {
    match hive.trim().to_ascii_uppercase().as_str() {
        "HKLM" | "HKEY_LOCAL_MACHINE" => Some(HKEY_LOCAL_MACHINE),
        "HKCU" | "HKEY_CURRENT_USER" => Some(HKEY_CURRENT_USER),
        _ => None,
    }
}

pub fn split_reg_path(full: &str) -> Option<(HKEY, String)> {
    let trimmed = full.trim().trim_start_matches('\\');
    let (h, rest) = trimmed.split_once('\\')?;
    Some((parse_hive(h)?, rest.to_string()))
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RegReadValue {
    Missing,
    Dword(u32),
    Qword(u64),
    String(String),
    ExpandString(String),
    Binary(Vec<u8>),
    MultiSz(Vec<String>),
    Other(u32),
}

/// Checked registry read that distinguishes missing key/value (Ok(Missing)) from access/IO errors (Err)
/// and preserves exact registry value type (including REG_SZ vs REG_EXPAND_SZ vs REG_BINARY).
pub fn reg_read_value_checked_wow(
    hive: HKEY,
    subkey: &str,
    name: &str,
    wow_flag: u32,
) -> Result<RegReadValue, String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let open_st = unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | wow_flag, &mut hkey) };
    if open_st == ERROR_FILE_NOT_FOUND || open_st == ERROR_PATH_NOT_FOUND {
        return Ok(RegReadValue::Missing);
    }
    if open_st != ERROR_SUCCESS {
        return Err(format!("读取注册表键 {subkey} 失败（Win32 {open_st}）。"));
    }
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
    if st == ERROR_FILE_NOT_FOUND || st == ERROR_PATH_NOT_FOUND {
        unsafe { RegCloseKey(hkey) };
        return Ok(RegReadValue::Missing);
    }
    if st != ERROR_SUCCESS {
        unsafe { RegCloseKey(hkey) };
        return Err(format!("读取注册表值 {subkey}\\{name} 失败（Win32 {st}）。"));
    }
    if size > 1024 * 1024 {
        unsafe { RegCloseKey(hkey) };
        return Err(format!("注册表值 {subkey}\\{name} 超过 1 MiB 上限。"));
    }
    let mut buf = vec![0u8; size as usize];
    let st2 = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            if buf.is_empty() {
                std::ptr::null_mut()
            } else {
                buf.as_mut_ptr()
            },
            &mut size,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if st2 != ERROR_SUCCESS {
        return Err(format!("读取注册表值内容 {subkey}\\{name} 失败（Win32 {st2}）。"));
    }
    buf.truncate(size as usize);
    match kind {
        REG_DWORD => {
            if buf.len() < 4 {
                Err(format!("注册表值 {subkey}\\{name} 的 DWORD 长度异常。"))
            } else {
                Ok(RegReadValue::Dword(u32::from_le_bytes([
                    buf[0], buf[1], buf[2], buf[3],
                ])))
            }
        }
        REG_QWORD => {
            if buf.len() < 8 {
                Err(format!("注册表值 {subkey}\\{name} 的 QWORD 长度异常。"))
            } else {
                Ok(RegReadValue::Qword(u64::from_le_bytes([
                    buf[0], buf[1], buf[2], buf[3], buf[4], buf[5], buf[6], buf[7],
                ])))
            }
        }
        REG_SZ | REG_EXPAND_SZ => {
            let u16s: Vec<u16> = buf
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
            let s = String::from_utf16_lossy(&u16s[..end]);
            if kind == REG_EXPAND_SZ {
                Ok(RegReadValue::ExpandString(s))
            } else {
                Ok(RegReadValue::String(s))
            }
        }
        REG_BINARY => Ok(RegReadValue::Binary(buf)),
        REG_MULTI_SZ => {
            let u16s: Vec<u16> = buf
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let mut out = Vec::new();
            for part in u16s.split(|&c| c == 0) {
                if !part.is_empty() {
                    out.push(String::from_utf16_lossy(part));
                }
            }
            Ok(RegReadValue::MultiSz(out))
        }
        other => Ok(RegReadValue::Other(other)),
    }
}

pub fn reg_read_value_checked(
    hive: HKEY,
    subkey: &str,
    name: &str,
) -> Result<RegReadValue, String> {
    reg_read_value_checked_wow(hive, subkey, name, KEY_WOW64_64KEY)
}

pub fn reg_read_string_wow(
    hive: HKEY,
    subkey: &str,
    name: &str,
    wow_flag: u32,
) -> Result<Option<(String, bool)>, String> {
    match reg_read_value_checked_wow(hive, subkey, name, wow_flag)? {
        RegReadValue::Missing => Ok(None),
        RegReadValue::String(s) => Ok(Some((s, false))),
        RegReadValue::ExpandString(s) => Ok(Some((s, true))),
        _ => Err(format!("注册表值 {subkey}\\{name} 不是字符串类型。")),
    }
}

pub fn reg_write_string_wow(
    hive: HKEY,
    subkey: &str,
    name: &str,
    val: &str,
    expand: bool,
    wow_flag: u32,
) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let dw = to_wide(val);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | wow_flag,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let kind = if expand { REG_EXPAND_SZ } else { REG_SZ };
    let st2 = unsafe {
        RegSetValueExW(
            hkey,
            vw.as_ptr(),
            0,
            kind,
            dw.as_ptr() as *const u8,
            (dw.len() * 2) as u32,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入字符串失败（错误 {st2}）。"))
    }
}

pub fn reg_delete_value_wow(
    hive: HKEY,
    subkey: &str,
    name: &str,
    wow_flag: u32,
) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_WRITE | wow_flag, &mut hkey) };
    if st == ERROR_FILE_NOT_FOUND || st == ERROR_PATH_NOT_FOUND {
        return Ok(());
    }
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键删除值失败（错误 {st}）。"));
    }
    let del_st = unsafe { RegDeleteValueW(hkey, vw.as_ptr()) };
    unsafe { RegCloseKey(hkey) };
    if del_st == ERROR_SUCCESS
        || del_st == ERROR_FILE_NOT_FOUND
        || del_st == ERROR_PATH_NOT_FOUND
    {
        Ok(())
    } else {
        Err(format!("删除注册表值 {name} 失败（错误 {del_st}）。"))
    }
}

pub fn reg_read_dword(hive: HKEY, subkey: &str, name: &str) -> Option<u32> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        != ERROR_SUCCESS
    {
        return None;
    }
    let mut kind = 0u32;
    let mut val = 0u32;
    let mut size = 4u32;
    let st = unsafe {
        RegQueryValueExW(
            hkey,
            vw.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            &mut val as *mut u32 as *mut u8,
            &mut size,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st == ERROR_SUCCESS && kind == REG_DWORD {
        Some(val)
    } else {
        None
    }
}

pub fn reg_read_string(hive: HKEY, subkey: &str, name: &str) -> Option<String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        != ERROR_SUCCESS
    {
        return None;
    }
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
    if st != ERROR_SUCCESS || size == 0 {
        unsafe {
            RegCloseKey(hkey);
        }
        return None;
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
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 != ERROR_SUCCESS || (kind != REG_SZ && kind != REG_EXPAND_SZ) {
        return None;
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Some(String::from_utf16_lossy(&u16s[..end]))
}

pub fn reg_read_multi_sz(hive: HKEY, subkey: &str, name: &str) -> Option<Vec<String>> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        != ERROR_SUCCESS
    {
        return None;
    }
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
    if st != ERROR_SUCCESS || size == 0 {
        unsafe {
            RegCloseKey(hkey);
        }
        return None;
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
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 != ERROR_SUCCESS || kind != REG_MULTI_SZ {
        return None;
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let mut out = Vec::new();
    for part in u16s.split(|&c| c == 0) {
        if !part.is_empty() {
            out.push(String::from_utf16_lossy(part));
        }
    }
    Some(out)
}

pub fn reg_write_dword(hive: HKEY, subkey: &str, name: &str, val: u32) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let st2 = unsafe {
        RegSetValueExW(
            hkey,
            vw.as_ptr(),
            0,
            REG_DWORD,
            &val as *const u32 as *const u8,
            4,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 DWORD 失败（错误 {st2}）。"))
    }
}

pub fn reg_write_string(
    hive: HKEY,
    subkey: &str,
    name: &str,
    val: &str,
    expand: bool,
) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let dw = to_wide(val);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let kind = if expand { REG_EXPAND_SZ } else { REG_SZ };
    let st2 = unsafe {
        RegSetValueExW(
            hkey,
            vw.as_ptr(),
            0,
            kind,
            dw.as_ptr() as *const u8,
            (dw.len() * 2) as u32,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入字符串失败（错误 {st2}）。"))
    }
}

pub fn reg_write_multi_sz(hive: HKEY, subkey: &str, name: &str, vals: &[String]) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let mut buf: Vec<u16> = Vec::new();
    for s in vals {
        buf.extend(s.encode_utf16());
        buf.push(0);
    }
    buf.push(0);
    let st2 = unsafe {
        RegSetValueExW(
            hkey,
            vw.as_ptr(),
            0,
            REG_MULTI_SZ,
            buf.as_ptr() as *const u8,
            (buf.len() * 2) as u32,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 MULTI_SZ 失败（错误 {st2}）。"))
    }
}

pub fn reg_write_binary(hive: HKEY, subkey: &str, name: &str, data: &[u8]) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let st2 = unsafe {
        RegSetValueExW(hkey, vw.as_ptr(), 0, REG_BINARY, data.as_ptr(), data.len() as u32)
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 BINARY 失败（错误 {st2}）。"))
    }
}

pub fn reg_write_qword(hive: HKEY, subkey: &str, name: &str, val: u64) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let st = unsafe {
        RegCreateKeyExW(
            hive,
            sw.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if st != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（错误 {st}）。"));
    }
    let st2 = unsafe {
        RegSetValueExW(
            hkey,
            vw.as_ptr(),
            0,
            REG_QWORD,
            &val as *const u64 as *const u8,
            8,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 QWORD 失败（错误 {st2}）。"))
    }
}

pub fn reg_delete_value(hive: HKEY, subkey: &str, name: &str) -> Result<(), String> {
    reg_delete_value_wow(hive, subkey, name, KEY_WOW64_64KEY)
}

pub fn reg_enum_subkeys(hive: HKEY, subkey: &str) -> Vec<String> {
    let sw = to_wide(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        != ERROR_SUCCESS
    {
        return Vec::new();
    }
    let mut out = Vec::new();
    let mut idx = 0u32;
    loop {
        let mut buf = [0u16; 256];
        let mut len = buf.len() as u32;
        let st = unsafe {
            RegEnumKeyExW(
                hkey,
                idx,
                buf.as_mut_ptr(),
                &mut len,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if st != ERROR_SUCCESS {
            break;
        }
        idx += 1;
        out.push(String::from_utf16_lossy(&buf[..len as usize]));
    }
    unsafe {
        RegCloseKey(hkey);
    }
    out
}

pub fn reg_enum_string_values(hive: HKEY, subkey: &str, wow_flag: u32) -> Vec<(String, String)> {
    let sw = to_wide(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_READ | wow_flag, &mut hkey) }
        != ERROR_SUCCESS
    {
        return Vec::new();
    }
    let mut out = Vec::new();
    let mut idx = 0u32;
    let mut name_buf = vec![0u16; 256];
    let mut data_buf = vec![0u8; 2048];
    loop {
        let mut name_len = name_buf.len() as u32;
        let mut kind = 0u32;
        let mut data_len = data_buf.len() as u32;
        let st = unsafe {
            RegEnumValueW(
                hkey,
                idx,
                name_buf.as_mut_ptr(),
                &mut name_len,
                std::ptr::null_mut(),
                &mut kind,
                data_buf.as_mut_ptr(),
                &mut data_len,
            )
        };
        if st == ERROR_NO_MORE_ITEMS {
            break;
        }
        if st == ERROR_MORE_DATA {
            let mut grew = false;
            if (data_len as usize) > data_buf.len() && (data_len as usize) <= 1024 * 1024 {
                data_buf.resize(data_len as usize + 4, 0);
                grew = true;
            }
            if name_buf.len() < 16384 && (!grew || (name_len as usize) + 1 >= name_buf.len()) {
                let next_name = (name_buf.len() * 2).min(16384);
                name_buf.resize(next_name, 0);
                grew = true;
            }
            if grew {
                continue;
            }
            // Value exceeds 1 MiB cap; skip this entry and continue enumerating.
            idx += 1;
            continue;
        }
        if st != ERROR_SUCCESS {
            break;
        }
        idx += 1;
        if kind == REG_SZ || kind == REG_EXPAND_SZ {
            let name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let u16s: Vec<u16> = data_buf[..(data_len as usize).min(data_buf.len())]
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
            out.push((name, String::from_utf16_lossy(&u16s[..end])));
        }
    }
    unsafe {
        RegCloseKey(hkey);
    }
    out
}

// ---------------- SCM helpers ----------------

pub struct ServiceSnapshot {
    pub exists: bool,
    pub start_type: u32,
    pub running: bool,
    #[allow(dead_code)]
    pub current_state: u32,
    pub delayed_auto_start: bool,
    pub binary_path: String,
    pub service_start_name: String,
    pub query_error: Option<u32>,
}

pub fn query_service(name: &str) -> ServiceSnapshot {
    let empty = |err: Option<u32>| ServiceSnapshot {
        exists: false,
        start_type: 0,
        running: false,
        current_state: 0,
        delayed_auto_start: false,
        binary_path: String::new(),
        service_start_name: String::new(),
        query_error: err,
    };
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return empty(Some(unsafe { GetLastError() }));
    }
    let w = to_wide(name);
    let svc = unsafe { OpenServiceW(scm, w.as_ptr(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS) };
    if svc.is_null() {
        let err = unsafe { GetLastError() };
        unsafe { CloseServiceHandle(scm) };
        // ERROR_SERVICE_DOES_NOT_EXIST = 1060
        return empty(if err == 1060 { None } else { Some(err) });
    }
    let mut needed = 0u32;
    let probe_ok = unsafe { QueryServiceConfigW(svc, std::ptr::null_mut(), 0, &mut needed) };
    let probe_err = if probe_ok == 0 {
        unsafe { GetLastError() }
    } else {
        0
    };
    let mut start_type = 0u32;
    let mut binary_path = String::new();
    let mut service_start_name = String::new();
    let mut query_error = None;
    if needed > 0 && needed < 65536 {
        let mut buf = vec![0u8; needed as usize];
        if unsafe {
            QueryServiceConfigW(
                svc,
                buf.as_mut_ptr() as *mut QUERY_SERVICE_CONFIGW,
                needed,
                &mut needed,
            )
        } != 0
        {
            let cfg = unsafe { &*(buf.as_ptr() as *const QUERY_SERVICE_CONFIGW) };
            start_type = cfg.dwStartType;
            binary_path = wide_ptr_to_string(cfg.lpBinaryPathName);
            service_start_name = wide_ptr_to_string(cfg.lpServiceStartName);
        } else {
            query_error = Some(unsafe { GetLastError() });
        }
    } else {
        query_error = Some(if probe_err != 0 && probe_err != ERROR_INSUFFICIENT_BUFFER {
            probe_err
        } else {
            ERROR_INSUFFICIENT_BUFFER
        });
    }
    let mut delayed_auto_start = false;
    if start_type == 2 {
        let mut d_info = ServiceDelayedAutoStartInfo {
            f_delayed_autostart: 0,
        };
        let mut d_needed = 0u32;
        if unsafe {
            QueryServiceConfig2W(
                svc,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                &mut d_info as *mut _ as *mut u8,
                std::mem::size_of::<ServiceDelayedAutoStartInfo>() as u32,
                &mut d_needed,
            )
        } != 0
        {
            delayed_auto_start = d_info.f_delayed_autostart != 0;
        }
    }
    let mut status: SERVICE_STATUS = unsafe { std::mem::zeroed() };
    let status_ok = unsafe { QueryServiceStatus(svc, &mut status) != 0 };
    let current_state = if status_ok { status.dwCurrentState } else { 0 };
    let running = status_ok && current_state == SERVICE_RUNNING;
    if !status_ok && query_error.is_none() {
        query_error = Some(unsafe { GetLastError() });
    }
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    ServiceSnapshot {
        exists: true,
        start_type,
        running,
        current_state,
        delayed_auto_start,
        binary_path,
        service_start_name,
        query_error,
    }
}

pub fn set_service_start_and_state_ex(
    name: &str,
    start_type: u32,
    delayed_auto: Option<bool>,
    stop_now: bool,
    start_now: bool,
    wait_timeout_ms: u64,
    strict_state_check: bool,
) -> Result<(), String> {
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err("无法连接服务控制管理器（SCM）。".to_string());
    }
    let w = to_wide(name);
    let svc = unsafe {
        OpenServiceW(
            scm,
            w.as_ptr(),
            SERVICE_CHANGE_CONFIG | SERVICE_QUERY_STATUS | SERVICE_STOP | SERVICE_START,
        )
    };
    if svc.is_null() {
        let err = unsafe { GetLastError() };
        unsafe { CloseServiceHandle(scm) };
        return Err(format!("无法打开服务 {name}（Win32 {err}）。"));
    }
    let ok = unsafe {
        ChangeServiceConfigW(
            svc,
            SERVICE_NO_CHANGE,
            start_type,
            SERVICE_NO_CHANGE,
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null_mut(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        unsafe {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
        return Err(format!("修改服务 {name} 启动类型失败（Win32 {err}）。"));
    }
    if let Some(delayed) = delayed_auto {
        if start_type == 2 {
            let info = ServiceDelayedAutoStartInfo {
                f_delayed_autostart: i32::from(delayed),
            };
            let ok_d = unsafe {
                ChangeServiceConfig2W(
                    svc,
                    SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                    &info as *const _ as *const c_void,
                )
            };
            if ok_d == 0 && strict_state_check {
                let err = unsafe { GetLastError() };
                unsafe {
                    CloseServiceHandle(svc);
                    CloseServiceHandle(scm);
                }
                return Err(format!("恢复服务 {name} 延迟自动启动标记失败（Win32 {err}）。"));
            }
        }
    }

    let mut result = Ok(());
    if stop_now {
        let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
        let ctrl_ok = unsafe { ControlService(svc, SERVICE_CONTROL_STOP, &mut st) };
        if ctrl_ok == 0 {
            let err = unsafe { GetLastError() };
            if err != ERROR_SERVICE_NOT_ACTIVE {
                if strict_state_check {
                    result = Err(format!("请求停止服务 {name} 失败（Win32 {err}）。"));
                }
            }
        }
        if result.is_ok() && wait_timeout_ms > 0 {
            let deadline = Instant::now() + Duration::from_millis(wait_timeout_ms);
            let mut reached = false;
            while Instant::now() < deadline {
                let mut cur: SERVICE_STATUS = unsafe { std::mem::zeroed() };
                if unsafe { QueryServiceStatus(svc, &mut cur) } != 0
                    && cur.dwCurrentState == SERVICE_STOPPED
                {
                    reached = true;
                    break;
                }
                std::thread::sleep(Duration::from_millis(120));
            }
            if !reached && strict_state_check {
                result = Err(format!("等待服务 {name} 停止超时（{}ms）。", wait_timeout_ms));
            }
        }
    }
    if result.is_ok() && start_now {
        let start_ok = unsafe { StartServiceW(svc, 0, std::ptr::null()) };
        if start_ok == 0 {
            let err = unsafe { GetLastError() };
            if err != ERROR_SERVICE_ALREADY_RUNNING && strict_state_check {
                result = Err(format!("请求启动服务 {name} 失败（Win32 {err}）。"));
            }
        }
        if result.is_ok() && wait_timeout_ms > 0 {
            let deadline = Instant::now() + Duration::from_millis(wait_timeout_ms);
            let mut reached = false;
            while Instant::now() < deadline {
                let mut cur: SERVICE_STATUS = unsafe { std::mem::zeroed() };
                if unsafe { QueryServiceStatus(svc, &mut cur) } != 0
                    && cur.dwCurrentState == SERVICE_RUNNING
                {
                    reached = true;
                    break;
                }
                std::thread::sleep(Duration::from_millis(120));
            }
            if !reached && strict_state_check {
                result = Err(format!("等待服务 {name} 启动超时（{}ms）。", wait_timeout_ms));
            }
        }
    }
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    result
}

pub fn set_service_start_and_state(
    name: &str,
    start_type: u32,
    stop_now: bool,
    start_now: bool,
) -> Result<(), String> {
    set_service_start_and_state_ex(name, start_type, None, stop_now, start_now, 2000, false)
}

// ---------------- Memory Query & Standby Purge ----------------

pub struct MemorySnapshot {
    pub total_phys: u64,
    pub avail_phys: u64,
    pub load_percent: u32,
    pub avail_ratio: f64,
}

pub fn query_memory() -> Option<MemorySnapshot> {
    let mut ms: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
    ms.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
    if unsafe { GlobalMemoryStatusEx(&mut ms) } == 0 || ms.ullTotalPhys == 0 {
        return None;
    }
    Some(MemorySnapshot {
        total_phys: ms.ullTotalPhys,
        avail_phys: ms.ullAvailPhys,
        load_percent: ms.dwMemoryLoad,
        avail_ratio: (ms.ullAvailPhys as f64) / (ms.ullTotalPhys as f64),
    })
}

pub fn purge_standby_list() -> (bool, String, i64) {
    let before = query_memory().map(|m| m.avail_phys).unwrap_or(0);
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe {
        OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
            &mut token,
        )
    } == 0
    {
        return (false, "打开进程令牌失败。".to_string(), 0);
    }
    let priv_w = to_wide("SeProfileSingleProcessPrivilege");
    let mut luid = windows_sys::Win32::Foundation::LUID {
        LowPart: 0,
        HighPart: 0,
    };
    let ok_luid =
        unsafe { LookupPrivilegeValueW(std::ptr::null(), priv_w.as_ptr(), &mut luid) } != 0;
    if !ok_luid {
        unsafe {
            CloseHandle(token);
        }
        return (false, "查找 SeProfileSingleProcessPrivilege 失败。".to_string(), 0);
    }
    let next = TOKEN_PRIVILEGES {
        PrivilegeCount: 1,
        Privileges: [windows_sys::Win32::Security::LUID_AND_ATTRIBUTES {
            Luid: luid,
            Attributes: SE_PRIVILEGE_ENABLED,
        }],
    };
    let mut prev: TOKEN_PRIVILEGES = unsafe { std::mem::zeroed() };
    let mut ret_len = 0u32;
    let adj = unsafe {
        AdjustTokenPrivileges(
            token,
            0,
            &next,
            std::mem::size_of::<TOKEN_PRIVILEGES>() as u32,
            &mut prev,
            &mut ret_len,
        )
    };
    let err = unsafe { GetLastError() };
    if adj == 0 || err == 1300 {
        unsafe {
            CloseHandle(token);
        }
        return (false, "缺少清空待备内存权限，请以管理员身份运行。".to_string(), 0);
    }
    let cmd: i32 = 4; // MemoryPurgeStandbyList
    let nt = unsafe { NtSetSystemInformation(80, &cmd, 4) };
    if prev.PrivilegeCount > 0 {
        unsafe {
            AdjustTokenPrivileges(token, 0, &prev, 0, std::ptr::null_mut(), std::ptr::null_mut());
        }
    }
    unsafe {
        CloseHandle(token);
    }
    if nt < 0 {
        return (
            false,
            format!("清空待备内存失败（NTSTATUS 0x{:08X}）。", nt as u32),
            0,
        );
    }
    let after = query_memory().map(|m| m.avail_phys).unwrap_or(before);
    let freed = (after as i64) - (before as i64);
    (
        true,
        format!(
            "待备内存列表已清理（可用物理内存变化 {:+.1} MB）。",
            (freed as f64) / (1024.0 * 1024.0)
        ),
        freed,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decode_oem_or_utf8_handles_utf8_bom_and_cp936() {
        assert_eq!(decode_oem_or_utf8("模式: 已禁用".as_bytes()), "模式: 已禁用");
        let mut with_bom = vec![0xEF, 0xBB, 0xBF];
        with_bom.extend_from_slice("高性能".as_bytes());
        assert_eq!(decode_oem_or_utf8(&with_bom), "高性能");
        // GBK/CP936 bytes for "已禁用"
        let gbk_disabled = [0xD2u8, 0xD1, 0xBD, 0xFB, 0xD3, 0xC3];
        let decoded = decode_oem_or_utf8(&gbk_disabled);
        assert!(!decoded.is_empty());
        assert!(!decoded.contains('\u{FFFD}'));
    }

    #[test]
    fn parses_signed_negative_dwords_and_qwords() {
        assert_eq!(parse_dword_str("-1"), Some(u32::MAX));
        assert_eq!(parse_dword_str("-2147483648"), Some(0x8000_0000));
        assert_eq!(parse_dword_str("0x1A"), Some(0x1A));
        assert_eq!(parse_dword_str("42"), Some(42));
        assert_eq!(parse_dword_str("not_a_number"), None);
        assert_eq!(parse_qword_str("-1"), Some(u64::MAX));
        assert_eq!(parse_qword_str("0x100000000"), Some(0x1_0000_0000));
    }

    #[test]
    fn tweak_backup_entry_matches_csharp_schema() {
        let entry = tweak_backup_from_reg_value(
            "HKLM",
            r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
            "PagingFiles",
            &RegReadValue::MultiSz(vec![r"C:\pagefile.sys 16384 16384".to_string()]),
        )
        .unwrap();
        assert_eq!(
            entry.id,
            r"hklm\system\currentcontrolset\control\session manager\memory management\pagingfiles"
        );
        assert_eq!(entry.value_kind, "MultiString");
        let val = serde_json::to_value(&entry).unwrap();
        assert!(val.get("Id").is_some());
        assert!(val.get("Hive").is_some());
        assert!(val.get("KeyPath").is_some());
        assert!(val.get("ValueName").is_some());
        assert!(val.get("ValueKind").is_some());
        assert!(val.get("StringData").is_some());
        assert!(val.get("CreatedAt").is_some());
    }

    #[test]
    fn kernel_boot_id_and_atomic_move_work() {
        let boot_id = kernel_boot_id();
        let boot_ticks: i64 = boot_id.parse().expect("boot id should be integer UTC ticks");
        assert!(boot_ticks > 637_000_000_000_000_000);
        let dir = std::env::temp_dir().join(format!(
            "deltanfd-winutil-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let src = dir.join("src.tmp");
        let dst = dir.join("dst.txt");
        std::fs::write(&src, b"new-content").unwrap();
        std::fs::write(&dst, b"old-content").unwrap();
        move_file_replace_atomic(&src, &dst).unwrap();
        assert!(!src.exists());
        assert_eq!(std::fs::read_to_string(&dst).unwrap(), "new-content");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
