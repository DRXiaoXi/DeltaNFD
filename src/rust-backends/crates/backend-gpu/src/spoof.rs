use delta_v1_backend_sdk::{app_data_root, has_reparse_point_in_chain, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use sha2::{Digest, Sha256};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::ffi::c_void;
use std::io::{Read, Write};
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_ACCESS_DENIED, ERROR_LOCK_VIOLATION,
    ERROR_NO_MORE_ITEMS, ERROR_SHARING_VIOLATION, ERROR_SUCCESS, HANDLE, INVALID_HANDLE_VALUE,
    LUID, MAX_PATH, WAIT_ABANDONED, WAIT_OBJECT_0,
};
use windows_sys::Win32::Security::{
    AdjustTokenPrivileges, GetTokenInformation, LookupPrivilegeValueW, TokenElevation,
    LUID_AND_ATTRIBUTES, SE_PRIVILEGE_ENABLED, TOKEN_ADJUST_PRIVILEGES, TOKEN_ELEVATION,
    TOKEN_PRIVILEGES, TOKEN_QUERY,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegDeleteValueW, RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
    HKEY, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD, REG_EXPAND_SZ,
    REG_MULTI_SZ, REG_SZ,
};
use windows_sys::Win32::System::SystemInformation::GetSystemTime;
use windows_sys::Win32::System::Threading::{
    CreateMutexW, GetCurrentProcess, OpenMutexW, OpenProcessToken, ReleaseMutex,
    WaitForSingleObject,
};

const SE_REGISTRY_KEY: u32 = 4;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const UNPROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x2000_0000;
const PROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x8000_0000;
const SE_DACL_PROTECTED: u16 = 0x1000;
const SYNCHRONIZE: u32 = 0x0010_0000;
const SET_ACCESS: u32 = 2;
const NO_INHERITANCE: u32 = 0;
const TRUSTEE_IS_SID: u32 = 0;
const TRUSTEE_IS_WELL_KNOWN_GROUP: u32 = 5;
const KEY_ALL_ACCESS_MASK: u32 = 0x000F_003F;
const CP_OEMCP: u32 = 1;
const MOVEFILE_REPLACE_EXISTING: u32 = 1;
const MOVEFILE_WRITE_THROUGH: u32 = 8;
const INF_STYLE_WIN4: u32 = 2;
const SHADER_MAINTENANCE_NOTICE: &str =
    " 请在型号生效后前往「着色器维护」，清除旧缓存并完成完整预热。";

#[repr(C)]
struct TrusteeW {
    p_multiple_trustee: *mut c_void,
    multiple_trustee_operation: u32,
    trustee_form: u32,
    trustee_type: u32,
    ptstr_name: *mut c_void,
}

#[repr(C)]
struct ExplicitAccessW {
    grf_access_permissions: u32,
    grf_access_mode: u32,
    grf_inheritance: u32,
    trustee: TrusteeW,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct InfContext {
    inf: *mut c_void,
    current_inf: *mut c_void,
    section: u32,
    line: u32,
}

#[link(name = "kernel32")]
extern "system" {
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
    fn MultiByteToWideChar(
        code_page: u32,
        dw_flags: u32,
        lp_multi_byte_str: *const u8,
        cb_multi_byte: i32,
        lp_wide_char_str: *mut u16,
        cch_wide_char: i32,
    ) -> i32;
    fn GetSystemDirectoryW(lp_buffer: *mut u16, u_size: u32) -> u32;
}

#[link(name = "setupapi")]
extern "system" {
    fn SetupOpenInfFileW(
        file_name: *const u16,
        inf_class: *const u16,
        inf_style: u32,
        error_line: *mut u32,
    ) -> *mut c_void;
    fn SetupCloseInfFile(inf_handle: *mut c_void);
    fn SetupFindFirstLineW(
        inf_handle: *mut c_void,
        section: *const u16,
        key: *const u16,
        context: *mut InfContext,
    ) -> i32;
    fn SetupFindNextLine(context_in: *mut InfContext, context_out: *mut InfContext) -> i32;
    fn SetupGetFieldCount(context: *mut InfContext) -> u32;
    fn SetupGetStringFieldW(
        context: *mut InfContext,
        field_index: u32,
        return_buffer: *mut u16,
        return_buffer_size: u32,
        required_size: *mut u32,
    ) -> i32;
    fn SetupEnumInfSectionsW(
        inf_handle: *mut c_void,
        section_index: u32,
        buffer: *mut u16,
        size: u32,
        size_needed: *mut u32,
    ) -> i32;
}

#[link(name = "advapi32")]
extern "system" {
    fn ConvertStringSidToSidW(string_sid: *const u16, sid: *mut *mut c_void) -> i32;
    fn GetNamedSecurityInfoW(
        p_object_name: *const u16,
        object_type: u32,
        security_info: u32,
        ppsid_owner: *mut *mut c_void,
        ppsid_group: *mut *mut c_void,
        pp_dacl: *mut *mut c_void,
        pp_sacl: *mut *mut c_void,
        pp_security_descriptor: *mut *mut c_void,
    ) -> u32;
    fn SetNamedSecurityInfoW(
        p_object_name: *mut u16,
        object_type: u32,
        security_info: u32,
        psid_owner: *mut c_void,
        psid_group: *mut c_void,
        p_dacl: *mut c_void,
        p_sacl: *mut c_void,
    ) -> u32;
    fn SetEntriesInAclW(
        c_count_of_explicit_entries: u32,
        p_list_of_explicit_entries: *const ExplicitAccessW,
        old_acl: *mut c_void,
        new_acl: *mut *mut c_void,
    ) -> u32;
    fn GetSecurityDescriptorControl(
        p_security_descriptor: *const c_void,
        p_control: *mut u16,
        lpdw_revision: *mut u32,
    ) -> i32;
}

pub const DISPLAY_CLASS_GUID: &str = "{4d36e968-e325-11ce-bfc1-08002be10318}";
const ENUM_PCI_PATH: &str = r"SYSTEM\CurrentControlSet\Enum\PCI";
const DISPLAY_CLASS_PATH: &str =
    r"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
pub const NOT_ELEVATED_MESSAGE: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";
pub const DELTA_GAME_PROCESS_EXE: &str = "DeltaForceClient-Win64-Shipping.exe";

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

pub fn sha256_hex_upper(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut s = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut s, "{b:02X}");
    }
    s
}

pub fn full_path_string(path: &Path) -> String {
    let raw = path.to_string_lossy();
    let w = to_wide_null(&raw);
    let needed = unsafe { GetFullPathNameW(w.as_ptr(), 0, std::ptr::null_mut(), std::ptr::null_mut()) };
    if needed == 0 {
        return raw.into_owned();
    }
    let mut buf = vec![0u16; needed as usize + 1];
    let len = unsafe {
        GetFullPathNameW(
            w.as_ptr(),
            buf.len() as u32,
            buf.as_mut_ptr(),
            std::ptr::null_mut(),
        )
    };
    if len == 0 || len as usize >= buf.len() {
        return raw.into_owned();
    }
    String::from_utf16_lossy(&buf[..len as usize])
}

pub fn utc_iso8601_now() -> String {
    let mut st = unsafe { std::mem::zeroed() };
    unsafe { GetSystemTime(&mut st) };
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}Z",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond
    )
}

pub fn utc_filename_stamp() -> String {
    let mut st = unsafe { std::mem::zeroed() };
    unsafe { GetSystemTime(&mut st) };
    format!(
        "{:04}{:02}{:02}-{:02}{:02}{:02}",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond
    )
}

pub fn decode_oem_or_utf8(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    if let Ok(s) = std::str::from_utf8(bytes) {
        return s.to_string();
    }
    let len = bytes.len().min(i32::MAX as usize) as i32;
    let needed = unsafe {
        MultiByteToWideChar(CP_OEMCP, 0, bytes.as_ptr(), len, std::ptr::null_mut(), 0)
    };
    if needed > 0 {
        let mut wide = vec![0u16; needed as usize];
        let written = unsafe {
            MultiByteToWideChar(
                CP_OEMCP,
                0,
                bytes.as_ptr(),
                len,
                wide.as_mut_ptr(),
                needed,
            )
        };
        if written > 0 {
            return String::from_utf16_lossy(&wide[..written as usize]);
        }
    }
    String::from_utf8_lossy(bytes).into_owned()
}

pub struct NamedMutexGuard {
    handle: HANDLE,
}

impl Drop for NamedMutexGuard {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe {
                let _ = ReleaseMutex(self.handle);
                let _ = CloseHandle(self.handle);
            }
        }
    }
}

pub fn acquire_named_mutex(
    name: &str,
    timeout_ms: u32,
    busy_message: &str,
) -> Result<NamedMutexGuard, String> {
    let wname = to_wide_null(name);
    let mut handle = unsafe { CreateMutexW(std::ptr::null(), 0, wname.as_ptr()) };
    if handle.is_null() {
        let err = unsafe { GetLastError() };
        if err == ERROR_ACCESS_DENIED {
            handle = unsafe { OpenMutexW(SYNCHRONIZE, 0, wname.as_ptr()) };
            if handle.is_null() {
                if let Some(rest) = name
                    .get(..7)
                    .filter(|p| p.eq_ignore_ascii_case("Global\\"))
                    .map(|_| &name[7..])
                {
                    let local_name = format!("Local\\{rest}");
                    let local_w = to_wide_null(&local_name);
                    handle = unsafe { CreateMutexW(std::ptr::null(), 0, local_w.as_ptr()) };
                    if handle.is_null() && unsafe { GetLastError() } == ERROR_ACCESS_DENIED {
                        handle = unsafe { OpenMutexW(SYNCHRONIZE, 0, local_w.as_ptr()) };
                    }
                }
            }
        }
    }
    if handle.is_null() {
        return Err(format!(
            "无法创建或打开进程互斥锁（{}）：{}",
            name,
            std::io::Error::last_os_error()
        ));
    }
    let wait = unsafe { WaitForSingleObject(handle, timeout_ms) };
    if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
        Ok(NamedMutexGuard { handle })
    } else {
        unsafe { CloseHandle(handle) };
        Err(busy_message.to_string())
    }
}

fn is_transient_file_lock_os_error(code: u32) -> bool {
    code == ERROR_ACCESS_DENIED || code == ERROR_SHARING_VIOLATION || code == ERROR_LOCK_VIOLATION
}

fn read_bytes_retry(path: &Path) -> Result<Vec<u8>, std::io::Error> {
    let mut attempt = 0u32;
    loop {
        match std::fs::read(path) {
            Ok(bytes) => return Ok(bytes),
            Err(e)
                if attempt < 10
                    && e.raw_os_error()
                        .map(|c| is_transient_file_lock_os_error(c as u32))
                        .unwrap_or(false) =>
            {
                attempt += 1;
                std::thread::sleep(Duration::from_millis(20 * u64::from(attempt.min(5))));
            }
            Err(e) => return Err(e),
        }
    }
}

pub fn settings_mutex_name(path: &Path) -> String {
    let identity = full_path_string(path).to_uppercase();
    format!("Global\\DeltaNFD.Settings.{}", sha256_hex_upper(identity.as_bytes()))
}

pub fn tweak_backup_mutex_name(path: &Path) -> String {
    let identity = full_path_string(path).to_uppercase();
    format!("Global\\DeltaNFD.TweakBackup.{}", sha256_hex_upper(identity.as_bytes()))
}

pub fn atomic_write_durable(path: &Path, bytes: &[u8]) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("创建目录失败：{e}"))?;
    }
    let tmp = PathBuf::from(format!("{}.{}.tmp", path.display(), Uuid::new_v4().simple()));
    let write_res = (|| -> Result<(), String> {
        let mut f = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&tmp)
            .map_err(|e| format!("创建临时文件失败：{e}"))?;
        f.write_all(bytes)
            .map_err(|e| format!("写入临时文件失败：{e}"))?;
        f.sync_all()
            .map_err(|e| format!("刷盘临时文件失败：{e}"))?;
        drop(f);
        let wtmp = to_wide_null(&tmp.to_string_lossy());
        let wdst = to_wide_null(&path.to_string_lossy());
        let ok = unsafe {
            MoveFileExW(
                wtmp.as_ptr(),
                wdst.as_ptr(),
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
            )
        };
        if ok == 0 {
            return Err(format!(
                "原子替换目标文件失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(())
    })();
    if write_res.is_err() {
        let _ = std::fs::remove_file(&tmp);
    }
    write_res
}

pub fn is_process_running_strict(exe_name: &str) -> Result<bool, String> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Err(format!(
            "无法枚举系统进程（Win32 {}）。",
            unsafe { GetLastError() }
        ));
    }
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let first = unsafe { Process32FirstW(snap, &mut entry) };
    if first == 0 {
        let err = unsafe { GetLastError() };
        unsafe { CloseHandle(snap) };
        return Err(format!("读取进程列表失败（Win32 {err}）。"));
    }
    let mut found = false;
    loop {
        let name = from_wide_nul(&entry.szExeFile);
        if name.eq_ignore_ascii_case(exe_name) {
            found = true;
            break;
        }
        if unsafe { Process32NextW(snap, &mut entry) } == 0 {
            break;
        }
    }
    unsafe { CloseHandle(snap) };
    Ok(found)
}

pub fn is_delta_force_running() -> Result<bool, String> {
    is_process_running_strict(DELTA_GAME_PROCESS_EXE)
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
        } != ERROR_SUCCESS
        {
            break;
        }
        out.push(String::from_utf16_lossy(&buf[..len as usize]));
        idx += 1;
        if idx > 4096 {
            break;
        }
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
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    };
    if rc != ERROR_SUCCESS || len == 0 || len > 65536 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    if ty != REG_SZ && ty != REG_EXPAND_SZ && ty != REG_MULTI_SZ {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr() as *mut u8,
            &mut len,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc2 == ERROR_SUCCESS {
        Some(from_wide_nul(&buf))
    } else {
        None
    }
}

fn reg_read_reg_sz_strict_hklm(subkey: &str, value_name: &str) -> Result<String, String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return Err("所选显卡实例已不存在或无法读取。".to_string());
    }
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut len = 0u32;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    };
    if rc != ERROR_SUCCESS {
        unsafe { RegCloseKey(hkey) };
        return Err(format!("当前 {value_name} 不存在或无法读取。"));
    }
    if ty != REG_SZ {
        unsafe { RegCloseKey(hkey) };
        return Err("显卡描述类型无法核验。".to_string());
    }
    if len == 0 || len > 16384 {
        unsafe { RegCloseKey(hkey) };
        return Err("当前显卡描述过长或无效，未继续核验。".to_string());
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr() as *mut u8,
            &mut len,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc2 != ERROR_SUCCESS || ty != REG_SZ {
        return Err("当前显卡描述读取失败。".to_string());
    }
    let count = (len as usize) / 2;
    let slice = &buf[..count.min(buf.len())];
    // Trim a single trailing NUL terminator, then reject embedded NULs.
    let trimmed = if slice.last() == Some(&0) {
        &slice[..slice.len() - 1]
    } else {
        slice
    };
    if trimmed.contains(&0) {
        return Err("当前显卡描述包含非法空字符，未继续核验。".to_string());
    }
    let s = String::from_utf16_lossy(trimmed);
    if s.chars().count() > 4096 {
        return Err("当前显卡描述过长或无效，未继续核验。".to_string());
    }
    Ok(s)
}

fn reg_read_multi_sz_hklm(subkey: &str, value_name: &str) -> Vec<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return Vec::new();
    }
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut len = 0u32;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    };
    if rc != ERROR_SUCCESS || len == 0 || len > 65536 || ty != REG_MULTI_SZ {
        unsafe { RegCloseKey(hkey) };
        return Vec::new();
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr() as *mut u8,
            &mut len,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc2 != ERROR_SUCCESS {
        return Vec::new();
    }
    let count = (len as usize) / 2;
    let slice = &buf[..count.min(buf.len())];
    let mut out = Vec::new();
    for part in slice.split(|&c| c == 0) {
        if part.is_empty() {
            break;
        }
        out.push(String::from_utf16_lossy(part));
    }
    out
}

fn enable_process_privilege(name: &str) -> bool {
    let mut token = std::ptr::null_mut();
    if unsafe {
        OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
            &mut token,
        )
    } == 0
        || token.is_null()
    {
        return false;
    }
    let wname = to_wide_null(name);
    let mut luid = LUID {
        LowPart: 0,
        HighPart: 0,
    };
    let ok = if unsafe { LookupPrivilegeValueW(std::ptr::null(), wname.as_ptr(), &mut luid) } != 0 {
        let mut tp = TOKEN_PRIVILEGES {
            PrivilegeCount: 1,
            Privileges: [LUID_AND_ATTRIBUTES {
                Luid: luid,
                Attributes: SE_PRIVILEGE_ENABLED,
            }],
        };
        unsafe {
            AdjustTokenPrivileges(
                token,
                0,
                &mut tp,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ) != 0
        }
    } else {
        false
    };
    unsafe { CloseHandle(token) };
    ok
}

fn dacl_security_info_for_control(control: u16) -> u32 {
    if (control & SE_DACL_PROTECTED) != 0 {
        DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION
    } else {
        DACL_SECURITY_INFORMATION | UNPROTECTED_DACL_SECURITY_INFORMATION
    }
}

pub(crate) struct RegistryAclRestoreGuard {
    obj_name: Vec<u16>,
    orig_sd: *mut c_void,
    orig_owner: *mut c_void,
    orig_dacl: *mut c_void,
    dacl_sec_info: u32,
    owner_changed: bool,
    dacl_changed: bool,
}

impl Drop for RegistryAclRestoreGuard {
    fn drop(&mut self) {
        if !self.orig_sd.is_null() {
            unsafe {
                // Restore original DACL first (while still owner) preserving SE_DACL_PROTECTED, then original Owner
                if self.dacl_changed && !self.orig_dacl.is_null() {
                    let _ = SetNamedSecurityInfoW(
                        self.obj_name.as_mut_ptr(),
                        SE_REGISTRY_KEY,
                        self.dacl_sec_info,
                        std::ptr::null_mut(),
                        std::ptr::null_mut(),
                        self.orig_dacl,
                        std::ptr::null_mut(),
                    );
                }
                if self.owner_changed && !self.orig_owner.is_null() {
                    let _ = enable_process_privilege("SeRestorePrivilege");
                    let _ = SetNamedSecurityInfoW(
                        self.obj_name.as_mut_ptr(),
                        SE_REGISTRY_KEY,
                        OWNER_SECURITY_INFORMATION,
                        self.orig_owner,
                        std::ptr::null_mut(),
                        std::ptr::null_mut(),
                        std::ptr::null_mut(),
                    );
                }
                LocalFree(self.orig_sd);
            }
        }
    }
}

fn temporarily_elevate_hklm_key(subkey: &str) -> Result<RegistryAclRestoreGuard, String> {
    let _ = enable_process_privilege("SeTakeOwnershipPrivilege");
    let _ = enable_process_privilege("SeRestorePrivilege");

    let mut obj_name = to_wide_null(&format!("MACHINE\\{subkey}"));
    let mut orig_owner: *mut c_void = std::ptr::null_mut();
    let mut orig_dacl: *mut c_void = std::ptr::null_mut();
    let mut orig_sd: *mut c_void = std::ptr::null_mut();
    let rc_get = unsafe {
        GetNamedSecurityInfoW(
            obj_name.as_ptr(),
            SE_REGISTRY_KEY,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut orig_owner,
            std::ptr::null_mut(),
            &mut orig_dacl,
            std::ptr::null_mut(),
            &mut orig_sd,
        )
    };
    if rc_get != ERROR_SUCCESS || orig_sd.is_null() {
        return Err(format!("读取注册表键原始权限失败（Win32 {rc_get}）"));
    }

    let mut sd_control = 0u16;
    let mut sd_revision = 0u32;
    if unsafe { GetSecurityDescriptorControl(orig_sd, &mut sd_control, &mut sd_revision) } == 0 {
        let err = unsafe { GetLastError() };
        unsafe { LocalFree(orig_sd) };
        return Err(format!("读取注册表键安全描述符控制标志失败（Win32 {err}）"));
    }
    let dacl_sec_info = dacl_security_info_for_control(sd_control);

    let admin_sid_w = to_wide_null("S-1-5-32-544");
    let mut admin_sid: *mut c_void = std::ptr::null_mut();
    if unsafe { ConvertStringSidToSidW(admin_sid_w.as_ptr(), &mut admin_sid) } == 0
        || admin_sid.is_null()
    {
        unsafe { LocalFree(orig_sd) };
        return Err("构造 Administrators SID 失败".to_string());
    }

    let mut guard = RegistryAclRestoreGuard {
        obj_name: obj_name.clone(),
        orig_sd,
        orig_owner,
        orig_dacl,
        dacl_sec_info,
        owner_changed: false,
        dacl_changed: false,
    };

    // 1. Take temporary ownership so we can update DACL
    let rc_owner = unsafe {
        SetNamedSecurityInfoW(
            obj_name.as_mut_ptr(),
            SE_REGISTRY_KEY,
            OWNER_SECURITY_INFORMATION,
            admin_sid,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    if rc_owner != ERROR_SUCCESS {
        unsafe { LocalFree(admin_sid) };
        return Err(format!("临时接管注册表键所有权失败（Win32 {rc_owner}）"));
    }
    guard.owner_changed = true;

    // 2. Grant Administrators KEY_ALL_ACCESS on top of existing DACL while preserving SE_DACL_PROTECTED
    let ea = ExplicitAccessW {
        grf_access_permissions: KEY_ALL_ACCESS_MASK,
        grf_access_mode: SET_ACCESS,
        grf_inheritance: NO_INHERITANCE,
        trustee: TrusteeW {
            p_multiple_trustee: std::ptr::null_mut(),
            multiple_trustee_operation: 0,
            trustee_form: TRUSTEE_IS_SID,
            trustee_type: TRUSTEE_IS_WELL_KNOWN_GROUP,
            ptstr_name: admin_sid,
        },
    };
    let mut new_dacl: *mut c_void = std::ptr::null_mut();
    let rc_acl = unsafe { SetEntriesInAclW(1, &ea, orig_dacl, &mut new_dacl) };
    unsafe { LocalFree(admin_sid) };
    if rc_acl != ERROR_SUCCESS || new_dacl.is_null() {
        return Err(format!("构造临时注册表 DACL 失败（Win32 {rc_acl}）"));
    }
    let rc_set = unsafe {
        SetNamedSecurityInfoW(
            obj_name.as_mut_ptr(),
            SE_REGISTRY_KEY,
            dacl_sec_info,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            new_dacl,
            std::ptr::null_mut(),
        )
    };
    unsafe { LocalFree(new_dacl) };
    if rc_set != ERROR_SUCCESS {
        return Err(format!("设置临时注册表写入权限失败（Win32 {rc_set}）"));
    }
    guard.dacl_changed = true;
    Ok(guard)
}

pub(crate) struct OwnedHkey(pub(crate) HKEY);

impl Drop for OwnedHkey {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { RegCloseKey(self.0) };
        }
    }
}

pub(crate) fn open_hklm_key_writable(
    subkey: &str,
) -> Result<(OwnedHkey, Option<RegistryAclRestoreGuard>), String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut rc = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            KEY_WRITE | KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    let acl_guard = if rc == ERROR_ACCESS_DENIED {
        let g = temporarily_elevate_hklm_key(subkey)?;
        rc = unsafe {
            RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                wsub.as_ptr(),
                0,
                KEY_WRITE | KEY_READ | KEY_WOW64_64KEY,
                &mut hkey,
            )
        };
        Some(g)
    } else {
        None
    };
    if rc != ERROR_SUCCESS || hkey.is_null() {
        return Err(format!("打开注册表键失败（Win32 {rc}）：HKLM\\{subkey}"));
    }
    Ok((OwnedHkey(hkey), acl_guard))
}

fn reg_read_string_from_hkey(hkey: HKEY, value_name: &str) -> Option<String> {
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut len = 0u32;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    };
    if rc != ERROR_SUCCESS || len == 0 || len > 65536 {
        return None;
    }
    if ty != REG_SZ && ty != REG_EXPAND_SZ && ty != REG_MULTI_SZ {
        return None;
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr() as *mut u8,
            &mut len,
        )
    };
    if rc2 == ERROR_SUCCESS {
        Some(from_wide_nul(&buf))
    } else {
        None
    }
}

fn reg_write_string_to_hkey(hkey: HKEY, value_name: &str, data: &str) -> Result<(), String> {
    let wval = to_wide_null(value_name);
    let wdata = to_wide_null(data);
    let byte_len = (wdata.len() * 2) as u32;
    let wrc = unsafe {
        RegSetValueExW(
            hkey,
            wval.as_ptr(),
            0,
            REG_SZ,
            wdata.as_ptr() as *const u8,
            byte_len,
        )
    };
    if wrc == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入注册表值失败（Win32 {wrc}）"))
    }
}

pub fn reg_write_string_hklm(subkey: &str, value_name: &str, data: &str) -> Result<(), String> {
    let (hkey, _acl_guard) = open_hklm_key_writable(subkey)?;
    reg_write_string_to_hkey(hkey.0, value_name, data)
}

pub(crate) fn reg_write_dword_hklm(
    subkey: &str,
    value_name: &str,
    data: u32,
) -> Result<(), String> {
    let (hkey, _acl_guard) = open_hklm_key_writable(subkey)?;
    let wval = to_wide_null(value_name);
    let bytes = data.to_le_bytes();
    let rc = unsafe {
        RegSetValueExW(
            hkey.0,
            wval.as_ptr(),
            0,
            REG_DWORD,
            bytes.as_ptr(),
            bytes.len() as u32,
        )
    };
    if rc == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入注册表 DWORD 值失败（Win32 {rc}）。"))
    }
}

pub(crate) fn reg_delete_value_hklm(subkey: &str, value_name: &str) -> Result<(), String> {
    let (hkey, _acl_guard) = open_hklm_key_writable(subkey)?;
    let wval = to_wide_null(value_name);
    let rc = unsafe { RegDeleteValueW(hkey.0, wval.as_ptr()) };
    if rc == ERROR_SUCCESS || rc == 2 {
        Ok(())
    } else {
        Err(format!("删除注册表值失败（Win32 {rc}）。"))
    }
}

fn is_valid_pci_hardware_segment(seg: &str) -> bool {
    // Matches: ^VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}(?:&[0-9A-Z_]+)*$ (case-insensitive)
    let up = seg.to_ascii_uppercase();
    let b = up.as_bytes();
    if b.len() < 17 || !up.starts_with("VEN_") || up.get(8..13) != Some("&DEV_") {
        return false;
    }
    if !b[4..8].iter().all(|c| c.is_ascii_hexdigit())
        || !b[13..17].iter().all(|c| c.is_ascii_hexdigit())
    {
        return false;
    }
    let rest = &up[17..];
    if rest.is_empty() {
        return true;
    }
    if !rest.starts_with('&') {
        return false;
    }
    rest[1..].split('&').all(|part| {
        !part.is_empty()
            && part
                .bytes()
                .all(|c| c.is_ascii_uppercase() || c.is_ascii_digit() || c == b'_')
    })
}

pub fn is_valid_pci_path_syntax(registry_path: &str) -> bool {
    let p = registry_path.trim();
    if p.is_empty()
        || p.len() > 512
        || p.contains("..")
        || p.contains('/')
        || p.contains('\0')
        || p.starts_with('\\')
        || p.ends_with('\\')
    {
        return false;
    }
    let segs: Vec<&str> = p.split('\\').collect();
    if segs.len() != 6
        || !segs[0].eq_ignore_ascii_case("SYSTEM")
        || !segs[1].eq_ignore_ascii_case("CurrentControlSet")
        || !segs[2].eq_ignore_ascii_case("Enum")
        || !segs[3].eq_ignore_ascii_case("PCI")
    {
        return false;
    }
    if !is_valid_pci_hardware_segment(segs[4]) {
        return false;
    }
    !segs[5].is_empty()
        && segs[5]
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '&' | '_' | '.' | '-'))
}

pub fn validate_pci_display_path(registry_path: &str) -> Result<(), String> {
    if !is_valid_pci_path_syntax(registry_path) {
        return Err("仅支持所选 PCI 显示适配器，设备注册表路径无效。".to_string());
    }
    let p = registry_path.trim();
    let cls = reg_read_string_hklm(p, "ClassGUID")
        .ok_or_else(|| "无法读取目标设备的 ClassGUID，已拒绝操作。".to_string())?;
    if !cls.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
        return Err("目标设备不是显示适配器，已拒绝修改。".to_string());
    }
    Ok(())
}

pub(crate) fn is_valid_driver_class_rel(driver_rel: &str) -> bool {
    let prefix = format!("{DISPLAY_CLASS_GUID}\\");
    if driver_rel.len() != prefix.len() + 4 {
        return false;
    }
    driver_rel
        .get(..prefix.len())
        .is_some_and(|p| p.eq_ignore_ascii_case(&prefix))
        && driver_rel
            .get(prefix.len()..)
            .is_some_and(|tail| tail.bytes().all(|b| b.is_ascii_digit()))
}

fn is_native_description(value: &str) -> bool {
    if value.is_empty() || value.chars().count() >= 4096 || value.contains('\r') || value.contains('\n') {
        return false;
    }
    let Some(rest) = value.strip_prefix('@') else {
        return false;
    };
    let Some((inf, after_comma)) = rest.split_once(",%") else {
        return false;
    };
    let inf_low = inf.to_ascii_lowercase();
    if !inf_low.starts_with("oem")
        || !inf_low.ends_with(".inf")
        || inf_low.len() <= 7
        || !inf_low[3..inf_low.len() - 4].bytes().all(|b| b.is_ascii_digit())
    {
        return false;
    }
    let Some((token, name)) = after_comma.split_once("%;") else {
        return false;
    };
    !token.is_empty()
        && !token.contains(';')
        && !token.contains('\\')
        && !name.is_empty()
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

/// Wire format returned by `gpu.watch.evaluate` (camelCase, matching BackendJson).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuSpoofWatchEntry {
    pub registry_path: String,
    pub expected_name: String,
    pub driver_stamp: String,
}

/// Disk format inside `settings.json -> GpuSpoofWatchJson` (PascalCase, matching
/// C# `InspectionJsonContext.Default.ListGpuSpoofWatchEntry` & `GpuSpoofWatch.cs`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct StoredWatchEntry {
    #[serde(alias = "registryPath")]
    registry_path: String,
    #[serde(alias = "expectedName")]
    expected_name: String,
    #[serde(alias = "driverStamp")]
    driver_stamp: String,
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

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct PendingSpoofSnapshot {
    pending: bool,
    path: String,
    id: String,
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    value_kind: Option<Value>,
    #[serde(default)]
    data: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    created_at: Option<String>,
    #[serde(flatten)]
    extra: HashMap<String, Value>,
}

fn make_backup_id(hive: &str, key_path: &str, value_name: &str) -> String {
    format!(
        "{}\\{}\\{}",
        hive,
        key_path.trim_start_matches('\\'),
        value_name
    )
    .to_lowercase()
}

fn matches_device_desc_backup(b: &BackupItem, registry_path: &str) -> bool {
    let expected = make_backup_id("HKLM", registry_path, "DeviceDesc");
    if !b.id.is_empty() && b.id.eq_ignore_ascii_case(&expected) {
        return true;
    }
    (b.hive.is_empty() || b.hive.eq_ignore_ascii_case("HKLM"))
        && b.key_path.eq_ignore_ascii_case(registry_path)
        && b.value_name.eq_ignore_ascii_case("DeviceDesc")
}

fn primary_backup_store_path() -> PathBuf {
    app_data_root().join("backups.json")
}

fn legacy_backup_store_path() -> PathBuf {
    app_data_root().join("tweak_backups.json")
}

fn load_backups_from_paths(primary: &Path, legacy: &Path) -> Result<Vec<BackupItem>, String> {
    let target = match std::fs::metadata(primary) {
        Ok(m) => {
            if !m.is_file() {
                return Err(format!("备份路径不是可读取的文件：{}", primary.display()));
            }
            Some(primary)
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => match std::fs::metadata(legacy) {
            Ok(m) if m.is_file() => Some(legacy),
            Ok(_) => return Err(format!("旧备份路径不是可读取的文件：{}", legacy.display())),
            Err(le) if le.kind() == std::io::ErrorKind::NotFound => None,
            Err(le) => return Err(format!("无法访问旧备份文件（{}）：{le}", legacy.display())),
        },
        Err(e) => return Err(format!("无法访问备份文件（{}）：{e}", primary.display())),
    };
    let Some(path) = target else {
        return Ok(Vec::new());
    };
    let bytes = read_bytes_retry(path).map_err(|e| format!("读取备份文件失败（{}）：{e}", path.display()))?;
    let items: Vec<BackupItem> =
        serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
            .map_err(|e| format!("解析备份文件失败（{}）：{e}", path.display()))?;
    Ok(items)
}

/// Lock-free read of backup store (writers use atomic replace; read-only commands must not
/// acquire `Global\DeltaNFD.TweakBackup.*` write mutexes so non-admin reads never fail with Error 5).
fn load_backups() -> Result<Vec<BackupItem>, String> {
    let primary = primary_backup_store_path();
    load_backups_from_paths(&primary, &legacy_backup_store_path())
}

fn save_backups_locked(primary: &Path, items: &[BackupItem]) -> Result<(), String> {
    let bytes = serde_json::to_vec_pretty(items).map_err(|e| format!("序列化备份记录失败：{e}"))?;
    atomic_write_durable(primary, &bytes)
}

fn find_device_desc_backup(registry_path: &str) -> Result<Option<BackupItem>, String> {
    let items = load_backups()?;
    Ok(items
        .into_iter()
        .find(|b| matches_device_desc_backup(b, registry_path)))
}

fn save_device_desc_backup_if_absent(
    primary: &Path,
    legacy: &Path,
    registry_path: &str,
    current_desc: &str,
) -> Result<(), String> {
    let _lock = acquire_named_mutex(
        &tweak_backup_mutex_name(primary),
        30_000,
        "另一进程正在保存恢复记录，请稍后重试。",
    )?;
    let mut all = load_backups_from_paths(primary, legacy)?;
    if all.iter().any(|b| matches_device_desc_backup(b, registry_path)) {
        return Ok(());
    }
    all.push(BackupItem {
        id: make_backup_id("HKLM", registry_path, "DeviceDesc"),
        hive: "HKLM".to_string(),
        key_path: registry_path.to_string(),
        value_name: "DeviceDesc".to_string(),
        value_kind: Some(Value::String("String".to_string())),
        data: current_desc.to_string(),
        created_at: Some(utc_iso8601_now()),
        extra: HashMap::new(),
    });
    save_backups_locked(primary, &all)?;
    // Verify backup persisted cleanly before mutating registry
    let verify = load_backups_from_paths(primary, legacy)?;
    if !verify
        .iter()
        .any(|b| matches_device_desc_backup(b, registry_path))
    {
        return Err("原始显卡型号备份写后复核失败，未写入伪装。".to_string());
    }
    Ok(())
}

fn remove_device_desc_backup(
    primary: &Path,
    legacy: &Path,
    registry_path: &str,
) -> Result<(), String> {
    let _lock = acquire_named_mutex(
        &tweak_backup_mutex_name(primary),
        30_000,
        "另一进程正在保存恢复记录，请稍后重试。",
    )?;
    let mut all = load_backups_from_paths(primary, legacy)?;
    let before = all.len();
    all.retain(|b| !matches_device_desc_backup(b, registry_path));
    if all.len() != before {
        save_backups_locked(primary, &all)?;
    }
    Ok(())
}

// ---- Settings.json fail-closed RMW under Global\DeltaNFD.Settings.<SHA256> ----

fn settings_file_path() -> PathBuf {
    app_data_root().join("settings.json")
}

fn read_settings_object_from_path(path: &Path) -> Result<(bool, Map<String, Value>), String> {
    match std::fs::metadata(path) {
        Ok(m) if m.is_file() => {}
        Ok(_) => return Err(format!("设置路径不是普通文件：{}", path.display())),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok((false, Map::new())),
        Err(e) => return Err(format!("无法访问设置文件：{}", e)),
    }
    let bytes = read_bytes_retry(path).map_err(|e| format!("读取设置文件失败：{e}"))?;
    let val: Value = serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
        .map_err(|e| format!("设置文件损坏或无法解析，未覆盖原配置：{e}"))?;
    let obj = val
        .as_object()
        .cloned()
        .ok_or_else(|| "设置文件根节点不是 JSON 对象，未覆盖原配置。".to_string())?;
    Ok((true, obj))
}

fn update_settings_required_at<F>(path: &Path, mutate: F) -> Result<(), String>
where
    F: FnOnce(&mut Map<String, Value>) -> Result<bool, String>,
{
    let _lock = acquire_named_mutex(
        &settings_mutex_name(path),
        30_000,
        "另一进程正在保存设置，请稍后重试。",
    )?;
    let (_, mut map) = read_settings_object_from_path(path)?;
    let changed = mutate(&mut map)?;
    if !changed {
        return Ok(());
    }
    let expected = Value::Object(map);
    let bytes = serde_json::to_vec_pretty(&expected).map_err(|e| format!("序列化设置失败：{e}"))?;
    atomic_write_durable(path, &bytes)?;
    let (_, readback) = read_settings_object_from_path(path)?;
    if Value::Object(readback) != expected {
        return Err("设置保存后的回读核验失败，请保留恢复记录。".to_string());
    }
    Ok(())
}

fn read_settings_bool(map: &Map<String, Value>, pascal: &str, camel: &str) -> bool {
    map.get(pascal)
        .or_else(|| map.get(camel))
        .and_then(Value::as_bool)
        .unwrap_or(false)
}

fn read_settings_str(map: &Map<String, Value>, pascal: &str, camel: &str) -> String {
    map.get(pascal)
        .or_else(|| map.get(camel))
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string()
}

/// Lock-free snapshot read of pending spoof restore flags (write paths re-verify under mutex
/// inside `complete_pending_spoof_state_at`).
fn capture_pending_spoof_state_at(path: &Path) -> Result<(PendingSpoofSnapshot, bool), String> {
    let (_, map) = read_settings_object_from_path(path)?;
    let snap = PendingSpoofSnapshot {
        pending: read_settings_bool(&map, "TempSpoofRestorePending", "tempSpoofRestorePending"),
        path: read_settings_str(&map, "TempSpoofRestorePath", "tempSpoofRestorePath"),
        id: read_settings_str(&map, "TempSpoofRestoreId", "tempSpoofRestoreId"),
    };
    let frame_active = read_settings_bool(&map, "FrameModeActive", "frameModeActive");
    Ok((snap, frame_active))
}

fn complete_pending_spoof_state_at(
    settings_path: &Path,
    expected: &PendingSpoofSnapshot,
    restored_path: &str,
) -> Result<(), String> {
    update_settings_required_at(settings_path, |map| {
        let current = PendingSpoofSnapshot {
            pending: read_settings_bool(map, "TempSpoofRestorePending", "tempSpoofRestorePending"),
            path: read_settings_str(map, "TempSpoofRestorePath", "tempSpoofRestorePath"),
            id: read_settings_str(map, "TempSpoofRestoreId", "tempSpoofRestoreId"),
        };
        let gpu_enabled = read_settings_bool(map, "GpuSpoofEnabled", "gpuSpoofEnabled");
        let gpu_path = read_settings_str(map, "GpuSpoofRegistryPath", "gpuSpoofRegistryPath");
        let clear_gpu_enabled = gpu_enabled
            && (gpu_path.trim().is_empty() || gpu_path.eq_ignore_ascii_case(restored_path));

        if !current.pending {
            if clear_gpu_enabled {
                map.insert("GpuSpoofEnabled".to_string(), Value::Bool(false));
                map.remove("gpuSpoofEnabled");
                return Ok(true);
            }
            return Ok(false);
        }

        if !current.path.eq_ignore_ascii_case(restored_path) {
            if expected.pending && expected.path.eq_ignore_ascii_case(restored_path) {
                return Err("待还原目标已经变化，原记录保留，未完成收尾。".to_string());
            }
            // Restoring another adapter must not clear a pending task targeting a different adapter.
            if clear_gpu_enabled {
                map.insert("GpuSpoofEnabled".to_string(), Value::Bool(false));
                map.remove("gpuSpoofEnabled");
                return Ok(true);
            }
            return Ok(false);
        }

        if !expected.pending
            || !expected.path.eq_ignore_ascii_case(&current.path)
            || expected.id != current.id
        {
            return Err("待还原任务已经变化，备份保留，请重新核对。".to_string());
        }

        map.insert("TempSpoofRestorePending".to_string(), Value::Bool(false));
        map.insert(
            "TempSpoofRestorePath".to_string(),
            Value::String(String::new()),
        );
        map.insert(
            "TempSpoofRestoreId".to_string(),
            Value::String(String::new()),
        );
        map.insert("GpuSpoofEnabled".to_string(), Value::Bool(false));
        map.remove("tempSpoofRestorePending");
        map.remove("tempSpoofRestorePath");
        map.remove("tempSpoofRestoreId");
        map.remove("gpuSpoofEnabled");
        Ok(true)
    })
}

fn parse_watch_json(json_str: &str) -> Result<Vec<StoredWatchEntry>, String> {
    let trimmed = json_str.trim();
    if trimmed.is_empty() {
        return Ok(Vec::new());
    }
    serde_json::from_str::<Vec<StoredWatchEntry>>(trimmed)
        .map_err(|e| format!("伪装监测记录解析失败：{e}"))
}

/// Lock-free read of spoof watch entries for read-only evaluation (`gpu.watch.evaluate`).
fn load_watch_from_settings_at(settings_path: &Path) -> Result<Vec<StoredWatchEntry>, String> {
    let (_, map) = read_settings_object_from_path(settings_path)?;
    let raw = read_settings_str(&map, "GpuSpoofWatchJson", "gpuSpoofWatchJson");
    if raw.trim().is_empty() {
        return Ok(Vec::new());
    }
    parse_watch_json(&raw)
}

fn record_watch_at(
    settings_path: &Path,
    registry_path: &str,
    expected_name: &str,
    driver_stamp: &str,
) -> Result<(), String> {
    update_settings_required_at(settings_path, |map| {
        let raw = read_settings_str(map, "GpuSpoofWatchJson", "gpuSpoofWatchJson");
        let mut entries = if raw.trim().is_empty() {
            Vec::new()
        } else {
            parse_watch_json(&raw)?
        };
        entries.retain(|e| !e.registry_path.eq_ignore_ascii_case(registry_path));
        entries.push(StoredWatchEntry {
            registry_path: registry_path.to_string(),
            expected_name: expected_name.to_string(),
            driver_stamp: driver_stamp.to_string(),
        });
        let encoded = serde_json::to_string(&entries)
            .map_err(|e| format!("序列化伪装监测记录失败：{e}"))?;
        map.insert("GpuSpoofWatchJson".to_string(), Value::String(encoded));
        map.remove("gpuSpoofWatchJson");
        Ok(true)
    })
}

fn remove_watch_at(settings_path: &Path, registry_path: &str) -> Result<(), String> {
    let res = update_settings_required_at(settings_path, |map| {
        let raw = read_settings_str(map, "GpuSpoofWatchJson", "gpuSpoofWatchJson");
        if raw.trim().is_empty() {
            return Ok(false);
        }
        let mut entries = parse_watch_json(&raw)?;
        let before = entries.len();
        entries.retain(|e| !e.registry_path.eq_ignore_ascii_case(registry_path));
        if entries.len() == before {
            return Ok(false);
        }
        let encoded = serde_json::to_string(&entries)
            .map_err(|e| format!("序列化伪装监测记录失败：{e}"))?;
        map.insert("GpuSpoofWatchJson".to_string(), Value::String(encoded));
        map.remove("gpuSpoofWatchJson");
        Ok(true)
    });
    // Clean up any legacy sidecar watch file written by older builds.
    let legacy_watch = app_data_root().join("gpu_spoof_watch.json");
    if legacy_watch.is_file() {
        let _ = std::fs::remove_file(&legacy_watch);
    }
    res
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

pub fn get_adapters() -> Result<Vec<DisplayAdapterInfo>, String> {
    let mut out = Vec::new();
    let backups = load_backups()?;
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
            let has_backup = backups.iter().any(|b| matches_device_desc_backup(b, &rel));
            out.push(DisplayAdapterInfo {
                display_name: parse_visible_name(&desc),
                is_masked: is_masked_desc(&desc),
                has_backup,
                registry_path: rel,
                device_desc: desc,
            });
        }
    }
    out.sort_by(|a, b| {
        a.registry_path
            .to_ascii_lowercase()
            .cmp(&b.registry_path.to_ascii_lowercase())
    });
    Ok(out)
}

fn driver_stamp_for(registry_path: &str) -> Option<String> {
    let driver_rel = reg_read_string_hklm(registry_path, "Driver")?;
    if !is_valid_driver_class_rel(&driver_rel) {
        return None;
    }
    let class_key = format!(r"SYSTEM\CurrentControlSet\Control\Class\{driver_rel}");
    let ver = reg_read_string_hklm(&class_key, "DriverVersion")?;
    if ver.trim().is_empty() {
        return None;
    }
    let inf = reg_read_string_hklm(&class_key, "InfPath").unwrap_or_default();
    let date = reg_read_string_hklm(&class_key, "DriverDate").unwrap_or_default();
    Some(format!("{ver} | {inf} | {date}"))
}

fn is_watch_invalidated(entry_stamp: &str, current_stamp: Option<&str>, current_name: Option<&str>) -> bool {
    let Some(cur_stamp) = current_stamp else {
        return false;
    };
    !cur_stamp.trim().is_empty()
        && !entry_stamp.trim().is_empty()
        && current_name.is_some()
        && cur_stamp != entry_stamp
}

pub fn check_invalidation() -> Result<Vec<GpuSpoofInvalidation>, String> {
    let mut out = Vec::new();
    let entries = load_watch_from_settings_at(&settings_file_path())?;
    for entry in entries {
        let Some(cls) = reg_read_string_hklm(&entry.registry_path, "ClassGUID") else {
            continue;
        };
        if !cls.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
            continue;
        }
        let cur_stamp = driver_stamp_for(&entry.registry_path);
        let cur_desc = reg_read_string_hklm(&entry.registry_path, "DeviceDesc");
        if is_watch_invalidated(&entry.driver_stamp, cur_stamp.as_deref(), cur_desc.as_deref()) {
            out.push(GpuSpoofInvalidation {
                entry: GpuSpoofWatchEntry {
                    registry_path: entry.registry_path,
                    expected_name: entry.expected_name,
                    driver_stamp: entry.driver_stamp,
                },
                current_driver_stamp: cur_stamp.unwrap_or_default(),
                current_name: cur_desc.unwrap_or_default(),
            });
        }
    }
    Ok(out)
}

pub fn spoof_by_path(registry_path: &str, fake_name: &str) -> OperationResult {
    if fake_name.trim().is_empty() {
        return OperationResult::fail("伪装型号不能为空。");
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    if let Err(e) = validate_pci_display_path(registry_path) {
        return OperationResult::fail(e);
    }
    // Verify writable key access FIRST (matching GpuSpoofService.cs) so an open/ACL failure
    // never leaves an orphan backup entry in backups.json.
    let (hkey, _acl_guard) = match open_hklm_key_writable(registry_path) {
        Ok(pair) => pair,
        Err(e) => return OperationResult::fail(e),
    };
    let Some(current) = reg_read_string_from_hkey(hkey.0, "DeviceDesc") else {
        return OperationResult::fail(format!("读取 DeviceDesc 失败：HKLM\\{registry_path}"));
    };
    if let Err(e) = save_device_desc_backup_if_absent(
        &primary_backup_store_path(),
        &legacy_backup_store_path(),
        registry_path,
        &current,
    ) {
        return OperationResult::fail(format!("无法保存原始显卡型号备份，未写入伪装：{e}"));
    }
    if let Err(e) = reg_write_string_to_hkey(hkey.0, "DeviceDesc", fake_name) {
        return OperationResult::fail(e);
    }
    if reg_read_string_from_hkey(hkey.0, "DeviceDesc").as_deref() != Some(fake_name) {
        return OperationResult::fail("伪装名称写后复核失败。");
    }
    drop(hkey);
    drop(_acl_guard);
    let changed = current != fake_name;
    let shader_guide = if changed { SHADER_MAINTENANCE_NOTICE } else { "" };
    let stamp = driver_stamp_for(registry_path).unwrap_or_default();
    if let Err(e) = record_watch_at(&settings_file_path(), registry_path, fake_name, &stamp) {
        return OperationResult {
            success: true,
            requires_reboot: true,
            suggest_shader_maintenance: changed,
            message: format!(
                "伪装已写入，重启后生效；但监测登记失败（{e}），暂不能提醒驱动更新后的失效。原始型号备份仍保留。{shader_guide}"
            ),
            ..Default::default()
        };
    }
    OperationResult {
        success: true,
        requires_reboot: true,
        suggest_shader_maintenance: changed,
        message: format!(
            "已伪装为「{fake_name}」。重启电脑后生效（设备管理器与游戏读取到的名称将改变）。{shader_guide}"
        ),
        ..Default::default()
    }
}

pub fn restore_by_path(registry_path: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    if let Err(e) = validate_pci_display_path(registry_path) {
        return OperationResult::fail(e);
    }
    let backup = match find_device_desc_backup(registry_path) {
        Ok(Some(b)) => b,
        Ok(None) => {
            return OperationResult::fail(
                "没有本工具记录的原始型号备份，无法恢复。（如果是用其他脚本伪装的，请用该脚本恢复）",
            );
        }
        Err(e) => {
            return OperationResult::fail(format!("读取原始显卡型号备份失败，已停止恢复：{e}"));
        }
    };
    let settings_path = settings_file_path();
    let (pending, _) = match capture_pending_spoof_state_at(&settings_path) {
        Ok(s) => s,
        Err(e) => {
            return OperationResult::fail(format!("读取待还原配置状态失败，备份保留：{e}"));
        }
    };
    let current = reg_read_string_hklm(registry_path, "DeviceDesc").unwrap_or_default();
    // GpuSpoofRestoreState.Finish order:
    // 1. Restore & verify DeviceDesc
    if let Err(e) = reg_write_string_hklm(registry_path, "DeviceDesc", &backup.data) {
        return OperationResult::fail(e);
    }
    if reg_read_string_hklm(registry_path, "DeviceDesc").as_deref() != Some(backup.data.as_str()) {
        return OperationResult::fail("原始型号恢复复核失败，备份保留。");
    }
    let changed = current != backup.data;
    let shader_guide = if changed { SHADER_MAINTENANCE_NOTICE } else { "" };

    // 2. Complete & verify pending restore state in settings.json BEFORE deleting backup!
    if let Err(e) = complete_pending_spoof_state_at(&settings_path, &pending, registry_path) {
        return OperationResult::fail(format!("原始型号已写回，但收尾清理待还原登记失败，备份保留：{e}"));
    }

    // 3. Remove watch entry & backup entry
    let watch_err = remove_watch_at(&settings_path, registry_path).err();
    if let Err(e) = remove_device_desc_backup(
        &primary_backup_store_path(),
        &legacy_backup_store_path(),
        registry_path,
    ) {
        return OperationResult::fail(format!("原始型号已恢复，但移除备份记录失败：{e}"));
    }

    let mut msg = format!("已恢复原始显卡型号，重启电脑后生效。{shader_guide}");
    if let Some(we) = watch_err {
        msg.push_str(&format!("（旧伪装监测清理未完成：{we}）"));
    }
    OperationResult {
        success: true,
        requires_reboot: true,
        suggest_shader_maintenance: changed,
        message: msg,
        ..Default::default()
    }
}

// ---- Driver-name reconstruction from installed INF ----

fn valid_driver_display_name(name: &str) -> bool {
    let trimmed = name.trim();
    !trimmed.is_empty()
        && name.chars().count() <= 512
        && !name
            .chars()
            .any(|c| c.is_control() || matches!(c, ';' | '%' | '@'))
        && !name.to_ascii_lowercase().contains("basic display")
}

fn valid_inf_name(inf: &str) -> bool {
    let low = inf.trim().to_ascii_lowercase();
    if !low.starts_with("oem") || !low.ends_with(".inf") {
        return false;
    }
    let digits = &low[3..low.len() - 4];
    (1..=5).contains(&digits.len()) && digits.bytes().all(|b| b.is_ascii_digit())
}

fn valid_inf_token_or_section(s: &str) -> bool {
    (1..=200).contains(&s.len())
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'.' | b'-'))
}

fn matches_hardware(registry_path: &str, matching: &str, hw_ids: &[String]) -> bool {
    if !is_valid_pci_path_syntax(registry_path) {
        return false;
    }
    let m = matching.trim();
    let Some(m_rest) = m.get(0..4).and_then(|p| {
        if p.eq_ignore_ascii_case("PCI\\") {
            Some(&m[4..])
        } else {
            None
        }
    }) else {
        return false;
    };
    if !is_valid_pci_hardware_segment(m_rest) {
        return false;
    }
    if !hw_ids.iter().any(|id| id.eq_ignore_ascii_case(m)) {
        return false;
    }
    let seg4 = registry_path.trim().split('\\').nth(4).unwrap_or("");
    let ven_dev = &m_rest[..17];
    seg4.get(..17)
        .is_some_and(|p| p.eq_ignore_ascii_case(ven_dev))
}

/// Strip inline `;` comments outside double-quoted strings (matching Windows INF syntax).
pub fn strip_inf_inline_comment(line: &str) -> &str {
    let mut in_quotes = false;
    let bytes = line.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        match bytes[i] {
            b'"' => {
                // Escaped "" inside quoted string stays in quotes
                if in_quotes && i + 1 < bytes.len() && bytes[i + 1] == b'"' {
                    i += 2;
                    continue;
                }
                in_quotes = !in_quotes;
            }
            b';' if !in_quotes => return &line[..i],
            _ => {}
        }
        i += 1;
    }
    line
}

fn unquote_inf_value(raw: &str) -> String {
    let s = strip_inf_inline_comment(raw).trim();
    if s.len() >= 2 && s.starts_with('"') && s.ends_with('"') {
        s[1..s.len() - 1].replace("\"\"", "\"")
    } else {
        s.to_string()
    }
}

/// Pure-Rust INF parser (handles quote-aware `;` comments & `[Strings]`/`[Strings.xxxx]`)
/// used as fallback and for deterministic unit tests.
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) fn resolve_inf_string_token_from_text(
    text: &str,
    inf_name: &str,
    expected_name: &str,
) -> Result<String, String> {
    let mut in_strings = false;
    let mut tokens: BTreeSet<String> = BTreeSet::new();
    for raw_line in text.lines() {
        let stripped = strip_inf_inline_comment(raw_line).trim();
        if stripped.is_empty() {
            continue;
        }
        if stripped.starts_with('[') && stripped.ends_with(']') {
            let sec = stripped[1..stripped.len() - 1].trim();
            in_strings = sec.eq_ignore_ascii_case("Strings")
                || (sec.len() == 12
                    && sec.get(..8).is_some_and(|p| p.eq_ignore_ascii_case("Strings."))
                    && sec.get(8..).is_some_and(|s| s.bytes().all(|b| b.is_ascii_hexdigit())));
            continue;
        }
        if !in_strings {
            continue;
        }
        if let Some((lhs, rhs)) = stripped.split_once('=') {
            let tok = lhs.trim();
            let val = unquote_inf_value(rhs);
            if val == expected_name && valid_inf_token_or_section(tok) {
                tokens.insert(tok.to_string());
            }
        }
    }
    let mut sorted: Vec<String> = tokens.into_iter().collect();
    sorted.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
    let Some(tok) = sorted.into_iter().next() else {
        return Err("无法从驱动 INF [Strings] 段取得可验证的型号字符串标识，未写入。".to_string());
    };
    let value = format!("@{},%{}%;{}", inf_name.trim(), tok, expected_name);
    if !is_native_description(&value) {
        return Err("重建描述不符合驱动描述格式。".to_string());
    }
    Ok(value)
}

fn setup_get_string_field(ctx: &mut InfContext, index: u32) -> Result<String, String> {
    let mut buf = vec![0u16; 4096];
    let mut required = 0u32;
    let ok = unsafe {
        SetupGetStringFieldW(
            ctx as *mut _,
            index,
            buf.as_mut_ptr(),
            buf.len() as u32,
            &mut required,
        )
    };
    if ok == 0 || required > 4096 {
        return Err("INF 字段无法完整读取。".to_string());
    }
    Ok(from_wide_nul(&buf))
}

/// Resolves the authoritative indirect DeviceDesc via Windows SetupAPI (matching
/// `GpuDriverNameSource.ResolveInf` 1:1 — handles `;` comments, quotes, line continuations,
/// `[Version] ClassGuid`, `[Manufacturer]`/`InfSection`/`MatchingDeviceId` uniqueness, and `[Strings]`).
fn resolve_inf_via_setupapi(
    inf_path: &Path,
    section: &str,
    matching: &str,
    expected_name: &str,
) -> Result<String, String> {
    let wpath = to_wide_null(&inf_path.to_string_lossy());
    let mut err_line = 0u32;
    let hinf = unsafe {
        SetupOpenInfFileW(
            wpath.as_ptr(),
            std::ptr::null(),
            INF_STYLE_WIN4,
            &mut err_line,
        )
    };
    if hinf.is_null() || hinf == INVALID_HANDLE_VALUE {
        return Err(format!(
            "无法只读打开已安装 INF（Win32 {}）。",
            unsafe { GetLastError() }
        ));
    }
    struct InfGuard(*mut c_void);
    impl Drop for InfGuard {
        fn drop(&mut self) {
            unsafe { SetupCloseInfFile(self.0) };
        }
    }
    let _guard = InfGuard(hinf);

    let start = std::time::Instant::now();
    let mut budget: i32 = 200_000;
    let check_budget = |b: &mut i32| -> Result<(), String> {
        *b -= 1;
        if *b < 0 || start.elapsed() > std::time::Duration::from_secs(10) {
            Err("INF 核验超出预算。".to_string())
        } else {
            Ok(())
        }
    };

    let read_section_lines = |sec_name: &str, b: &mut i32| -> Result<Vec<InfContext>, String> {
        let wsec = to_wide_null(sec_name);
        let mut ctx = InfContext {
            inf: std::ptr::null_mut(),
            current_inf: std::ptr::null_mut(),
            section: 0,
            line: 0,
        };
        if unsafe { SetupFindFirstLineW(hinf, wsec.as_ptr(), std::ptr::null(), &mut ctx) } == 0 {
            return Ok(Vec::new());
        }
        let mut out = Vec::new();
        loop {
            check_budget(b)?;
            out.push(ctx);
            let mut next = ctx;
            if unsafe { SetupFindNextLine(&mut ctx, &mut next) } == 0 {
                break;
            }
            ctx = next;
        }
        Ok(out)
    };

    // 1. Verify [Version] ClassGuid == DisplayClassGuid
    let mut has_display_class = false;
    for mut line in read_section_lines("Version", &mut budget)? {
        let k = setup_get_string_field(&mut line, 0)?;
        if k.eq_ignore_ascii_case("ClassGuid") {
            let v = setup_get_string_field(&mut line, 1)?;
            if v.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
                has_display_class = true;
                break;
            }
        }
    }
    if !has_display_class {
        return Err("INF 不属于显示设备类。".to_string());
    }

    // 2. Collect model sections from [Manufacturer]
    let mut model_sections: Vec<String> = Vec::new();
    let mut seen_sections: HashSet<String> = HashSet::new();
    for mut line in read_section_lines("Manufacturer", &mut budget)? {
        let count = unsafe { SetupGetFieldCount(&mut line) };
        if count == 0 {
            continue;
        }
        let model = setup_get_string_field(&mut line, 1)?;
        if count == 1 {
            if seen_sections.insert(model.to_ascii_lowercase()) {
                model_sections.push(model);
            }
        } else {
            for i in 2..=count.min(31) {
                let ext = setup_get_string_field(&mut line, i)?;
                let full = format!("{model}.{ext}");
                if seen_sections.insert(full.to_ascii_lowercase()) {
                    model_sections.push(full);
                }
            }
        }
    }

    // 3. Match InfSection + MatchingDeviceId across model sections -> unique model name
    let mut names: HashSet<String> = HashSet::new();
    for model in &model_sections {
        for mut line in read_section_lines(model, &mut budget)? {
            check_budget(&mut budget)?;
            let sec_field = setup_get_string_field(&mut line, 1)?;
            if !sec_field.eq_ignore_ascii_case(section) {
                continue;
            }
            let count = unsafe { SetupGetFieldCount(&mut line) };
            for i in 2..=count.min(31) {
                let id_field = setup_get_string_field(&mut line, i)?;
                if id_field.eq_ignore_ascii_case(matching) {
                    names.insert(setup_get_string_field(&mut line, 0)?);
                }
            }
        }
    }
    if names.len() != 1 || !names.contains(expected_name) {
        return Err("INF 型号与当前驱动/硬件绑定不一致或存在歧义，未猜测名称。".to_string());
    }

    // 4. Enumerate [Strings] and [Strings.xxxx] sections -> deterministic smallest token
    let mut tokens: Vec<String> = Vec::new();
    let mut seen_tokens: HashSet<String> = HashSet::new();
    let mut sec_buf = vec![0u16; 4096];
    for idx in 0u32..4096 {
        check_budget(&mut budget)?;
        let mut needed = 0u32;
        let ok = unsafe {
            SetupEnumInfSectionsW(hinf, idx, sec_buf.as_mut_ptr(), sec_buf.len() as u32, &mut needed)
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err == ERROR_NO_MORE_ITEMS {
                break;
            }
            return Err(format!("枚举 INF 段失败（Win32 {err}）。"));
        }
        let sec_name = from_wide_nul(&sec_buf);
        let is_strings = sec_name.eq_ignore_ascii_case("Strings")
            || (sec_name.len() == 12
                && sec_name.get(..8).is_some_and(|p| p.eq_ignore_ascii_case("Strings."))
                && sec_name.get(8..).is_some_and(|s| s.bytes().all(|b| b.is_ascii_hexdigit())));
        if !is_strings {
            continue;
        }
        for mut line in read_section_lines(&sec_name, &mut budget)? {
            let val = setup_get_string_field(&mut line, 1)?;
            if val == expected_name {
                let tok = setup_get_string_field(&mut line, 0)?;
                if valid_inf_token_or_section(&tok) && seen_tokens.insert(tok.to_ascii_lowercase()) {
                    tokens.push(tok);
                }
            }
        }
    }
    tokens.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
    let Some(best_token) = tokens.into_iter().next() else {
        return Err("无法取得 INF 中可验证的型号字符串标识。".to_string());
    };
    let file_name = inf_path
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or_else(|| "INF 文件名无效。".to_string())?;
    let value = format!("@{file_name},%{best_token}%;{expected_name}");
    if !is_native_description(&value) {
        return Err("重建描述不符合驱动描述格式。".to_string());
    }
    Ok(value)
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct DriverNameEvidence {
    registry_path: String,
    current_description: String,
    driver_key: String,
    inf_name: String,
    inf_section: String,
    matching_id: String,
    driver_description: String,
    driver_version: String,
    inf_sha256: String,
    description: String,
    pending: PendingSpoofSnapshot,
}

impl DriverNameEvidence {
    fn fingerprint(&self) -> String {
        let bytes = serde_json::to_vec(self).unwrap_or_default();
        sha256_hex_upper(&bytes)
    }

    fn into_preview(self) -> GpuDriverNamePreview {
        let fp = self.fingerprint();
        GpuDriverNamePreview {
            registry_path: self.registry_path,
            current_description: self.current_description,
            driver_name: self.driver_description,
            inf_name: self.inf_name,
            hardware_id: self.matching_id,
            fingerprint: fp,
        }
    }
}

fn read_driver_name_evidence(registry_path: &str) -> Result<DriverNameEvidence, String> {
    if !is_valid_pci_path_syntax(registry_path) {
        return Err("仅支持核验所选 PCI 显示适配器，设备路径无效。".to_string());
    }
    let p = registry_path.trim();
    if find_device_desc_backup(p)?.is_some() {
        return Err("原始型号备份已存在，请使用正常恢复，不覆盖该备份。".to_string());
    }
    let cls = reg_read_string_hklm(p, "ClassGUID")
        .ok_or_else(|| "所选显卡实例已不存在或缺少 ClassGUID。".to_string())?;
    if !cls.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
        return Err("目标不是显示适配器。".to_string());
    }
    let current = reg_read_reg_sz_strict_hklm(p, "DeviceDesc")?;
    let drv_rel = reg_read_string_hklm(p, "Driver").unwrap_or_default();
    if !is_valid_driver_class_rel(&drv_rel) {
        return Err("设备没有可核验的已安装显示驱动绑定。".to_string());
    }
    let class_key = format!(r"SYSTEM\CurrentControlSet\Control\Class\{drv_rel}");
    let inf_name = reg_read_string_hklm(&class_key, "InfPath").unwrap_or_default();
    let inf_section = reg_read_string_hklm(&class_key, "InfSection").unwrap_or_default();
    let matching_id = reg_read_string_hklm(&class_key, "MatchingDeviceId").unwrap_or_default();
    let driver_name = reg_read_string_hklm(&class_key, "DriverDesc").unwrap_or_default();
    let driver_version = reg_read_string_hklm(&class_key, "DriverVersion").unwrap_or_default();
    let hw_ids = reg_read_multi_sz_hklm(p, "HardwareID");

    if !valid_inf_name(&inf_name)
        || !valid_inf_token_or_section(&inf_section)
        || !valid_driver_display_name(&driver_name)
        || !matches_hardware(p, &matching_id, &hw_ids)
    {
        return Err("驱动 INF、型号或硬件 ID 无法相互核验；请安装对应厂商驱动后重试。".to_string());
    }

    let sys_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let inf_path = PathBuf::from(sys_root).join("INF").join(inf_name.trim());
    if has_reparse_point_in_chain(&inf_path) {
        return Err("核验路径包含重解析点，未继续。".to_string());
    }
    let bytes = std::fs::read(&inf_path).map_err(|e| format!("无法读取驱动 INF：{e}"))?;
    if bytes.is_empty() || bytes.len() > 16 * 1024 * 1024 {
        return Err("驱动 INF 大小不在核验范围内。".to_string());
    }
    let inf_sha256 = sha256_hex_upper(&bytes);
    let description = resolve_inf_via_setupapi(&inf_path, &inf_section, &matching_id, &driver_name)?;

    let (pending, frame_active) = capture_pending_spoof_state_at(&settings_file_path())?;
    if frame_active {
        return Err("请先退出帧格模式，避免自动伪装再次覆盖恢复名称。".to_string());
    }
    Ok(DriverNameEvidence {
        registry_path: p.to_string(),
        current_description: current,
        driver_key: drv_rel,
        inf_name,
        inf_section,
        matching_id,
        driver_description: driver_name,
        driver_version,
        inf_sha256,
        description,
        pending,
    })
}

pub fn preview_driver_name(registry_path: &str) -> Result<GpuDriverNamePreview, String> {
    read_driver_name_evidence(registry_path).map(DriverNameEvidence::into_preview)
}

fn save_driver_name_recovery_evidence(evidence: &DriverNameEvidence) -> Result<PathBuf, String> {
    let dir = app_data_root()
        .join("GpuDriverNameRecovery")
        .join(Uuid::new_v4().simple().to_string());
    if has_reparse_point_in_chain(&dir) {
        return Err("恢复证据目录路径包含重解析点，未继续。".to_string());
    }
    std::fs::create_dir_all(&dir).map_err(|e| format!("创建恢复证据目录失败：{e}"))?;
    if has_reparse_point_in_chain(&dir) {
        return Err("恢复证据目录创建后检测到重解析点，未继续。".to_string());
    }
    let before_path = dir.join("before.json");
    let payload = json!({
        "schemaVersion": 1,
        "purpose": "按当前驱动重建；CurrentDescription不是历史原型号备份",
        "createdUtc": utc_iso8601_now(),
        "evidence": evidence,
    });
    let bytes = serde_json::to_vec_pretty(&payload).map_err(|e| format!("序列化证据失败：{e}"))?;
    let mut f = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&before_path)
        .map_err(|e| format!("创建写前证据文件失败：{e}"))?;
    f.write_all(&bytes)
        .map_err(|e| format!("写入写前证据失败：{e}"))?;
    f.sync_all()
        .map_err(|e| format!("刷盘写前证据失败：{e}"))?;
    Ok(dir)
}

pub fn restore_driver_name(registry_path: &str, fingerprint: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    if !is_valid_pci_path_syntax(registry_path)
        || fingerprint.len() != 64
        || !fingerprint.bytes().all(|b| b.is_ascii_hexdigit())
    {
        return OperationResult::fail("恢复确认无效，请重新读取当前驱动名称。");
    }
    let current = match read_driver_name_evidence(registry_path) {
        Ok(e) => e,
        Err(e) => return OperationResult::fail(format!("无法核验驱动提供的真实型号，未写入：{e}")),
    };
    if !current.registry_path.eq_ignore_ascii_case(registry_path.trim())
        || !current.fingerprint().eq_ignore_ascii_case(fingerprint)
    {
        return OperationResult::fail(
            "显卡、驱动、当前名称或待还原任务已变化，请重新预览确认；未写入。",
        );
    }
    let evidence_dir = match save_driver_name_recovery_evidence(&current) {
        Ok(d) => d,
        Err(e) => return OperationResult::fail(format!("无法保存写前恢复证据，未写入：{e}")),
    };
    match read_driver_name_evidence(registry_path) {
        Ok(recheck) if recheck.fingerprint().eq_ignore_ascii_case(fingerprint) => {}
        Ok(_) => {
            return OperationResult::fail("保存恢复证据期间目标已变化，未写入；证据保留。");
        }
        Err(e) => {
            return OperationResult::fail(format!("保存恢复证据后复核失败，未写入；证据保留：{e}"));
        }
    }
    match is_delta_force_running() {
        Ok(true) => {
            return OperationResult::fail("执行前检查已停止恢复，未改写名称或权限：三角洲正在运行。");
        }
        Err(e) => {
            return OperationResult::fail(format!(
                "执行前检查已停止恢复，未改写名称或权限：无法确认三角洲运行状态：{e}"
            ));
        }
        Ok(false) => {}
    }

    // Write boundary — any error after this point produces OutcomeUnknown so user reviews carefully.
    if let Err(e) = reg_write_string_hklm(&current.registry_path, "DeviceDesc", &current.description)
    {
        return OperationResult {
            success: false,
            is_partial: true,
            outcome_unknown: true,
            diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
            message: format!("按驱动恢复未完整确认，写前证据保留，请核对当前名称和待还原记录：{e}"),
            ..Default::default()
        };
    }
    if reg_read_string_hklm(&current.registry_path, "DeviceDesc").as_deref()
        != Some(current.description.as_str())
    {
        return OperationResult {
            success: false,
            is_partial: true,
            outcome_unknown: true,
            diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
            message: "按驱动恢复未完整确认，写前证据保留，请核对当前名称和待还原记录：名称写后复读不一致。".to_string(),
            ..Default::default()
        };
    }
    match read_driver_name_evidence(&current.registry_path) {
        Ok(mut after) => {
            after.current_description = current.current_description.clone();
            if after != current {
                return OperationResult {
                    success: false,
                    is_partial: true,
                    outcome_unknown: true,
                    diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
                    message: "按驱动恢复未完整确认，写前证据保留，请核对当前名称和待还原记录：名称写入期间设备、驱动或待还原任务已变化。".to_string(),
                    ..Default::default()
                };
            }
        }
        Err(e) => {
            return OperationResult {
                success: false,
                is_partial: true,
                outcome_unknown: true,
                diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
                message: format!("按驱动恢复未完整确认，写前证据保留，请核对当前名称和待还原记录：{e}"),
                ..Default::default()
            };
        }
    }

    let settings_path = settings_file_path();
    if let Err(e) =
        complete_pending_spoof_state_at(&settings_path, &current.pending, &current.registry_path)
    {
        return OperationResult {
            success: false,
            is_partial: true,
            outcome_unknown: true,
            diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
            message: format!(
                "按驱动恢复未完整确认，写前证据保留，请核对当前名称和待还原记录：{e}"
            ),
            ..Default::default()
        };
    }
    let _ = remove_watch_at(&settings_path, &current.registry_path);

    let changed = current.current_description != current.description;
    let shader_guide = if changed { SHADER_MAINTENANCE_NOTICE } else { "" };
    OperationResult {
        success: true,
        requires_reboot: true,
        suggest_shader_maintenance: changed,
        diagnostics_directory: Some(evidence_dir.to_string_lossy().into_owned()),
        message: format!(
            "已按当前驱动重建为「{}」。这不是找回旧备份，名称可能与旧驱动时期不同；重启电脑后生效。{shader_guide}",
            current.driver_description
        ),
        ..Default::default()
    }
}

pub fn resolve_system32_exe(exe_name: &str) -> PathBuf {
    let mut buf = vec![0u16; MAX_PATH as usize + 1];
    let len = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) };
    if len > 0 && (len as usize) < buf.len() {
        let sys_dir = String::from_utf16_lossy(&buf[..len as usize]);
        return PathBuf::from(sys_dir).join(exe_name);
    }
    let root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    PathBuf::from(root).join("System32").join(exe_name)
}

#[derive(Debug)]
enum ProcessRunOutcome {
    Exited {
        success: bool,
        code: Option<i32>,
        stdout: String,
        stderr: String,
    },
    Cancelled,
    TimedOut,
    SpawnFailed(String),
}

fn run_process_with_timeout_and_cancel(
    cmd: &mut Command,
    timeout: Duration,
    is_cancelled: &dyn Fn() -> bool,
) -> ProcessRunOutcome {
    if is_cancelled() {
        return ProcessRunOutcome::Cancelled;
    }
    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => return ProcessRunOutcome::SpawnFailed(e.to_string()),
    };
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
    let start = Instant::now();
    enum WaitState {
        Exited(bool, Option<i32>),
        Cancelled,
        TimedOut,
        WaitErr(String),
    }
    let state = loop {
        if is_cancelled() {
            let _ = child.kill();
            let _ = child.wait();
            break WaitState::Cancelled;
        }
        match child.try_wait() {
            Ok(Some(st)) => break WaitState::Exited(st.success(), st.code()),
            Ok(None) => {
                if start.elapsed() >= timeout {
                    let _ = child.kill();
                    let _ = child.wait();
                    break WaitState::TimedOut;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                break WaitState::WaitErr(e.to_string());
            }
        }
    };
    // A grandchild may keep the pipe open after the direct child exits.
    // Do not synchronously join a blocked reader beyond the command deadline.
    while out_reader.as_ref().is_some_and(|h| !h.is_finished())
        || err_reader.as_ref().is_some_and(|h| !h.is_finished())
    {
        if matches!(state, WaitState::Cancelled) || is_cancelled() {
            return ProcessRunOutcome::Cancelled;
        }
        if start.elapsed() >= timeout { return ProcessRunOutcome::TimedOut; }
        std::thread::sleep(Duration::from_millis(5));
    }
    let stdout_bytes = out_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    let stderr_bytes = err_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    match state {
        WaitState::Exited(success, code) => ProcessRunOutcome::Exited {
            success,
            code,
            stdout: decode_oem_or_utf8(&stdout_bytes),
            stderr: decode_oem_or_utf8(&stderr_bytes),
        },
        WaitState::Cancelled => ProcessRunOutcome::Cancelled,
        WaitState::TimedOut => ProcessRunOutcome::TimedOut,
        WaitState::WaitErr(e) => ProcessRunOutcome::SpawnFailed(e),
    }
}

/// Native CfgMgr32 PnP device disable+enable (zero PowerShell!), falling back to full-path
/// `System32\pnputil.exe` with bounded timeout and cancellation polling.
/// If `CM_Disable_DevNode` succeeded and `CM_Enable_DevNode` failed, the GPU is ALREADY disabled:
/// skip `/restart-device` and call `/enable-device` instead.
pub fn reload_device_native(instance_id: &str, is_cancelled: impl Fn() -> bool) -> OperationResult {
    let trimmed = instance_id.trim();
    if trimmed.is_empty() {
        return OperationResult::fail("无法解析设备实例 ID。");
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    if is_cancelled() {
        return OperationResult::fail("已取消重载显卡设备。");
    }
    let wide = to_wide_null(trimmed);
    let mut dev_inst: u32 = 0;
    let loc = unsafe { CM_Locate_DevNodeW(&mut dev_inst, wide.as_ptr(), 0) };
    let mut disabled_and_needs_enable = false;
    if loc == 0 && dev_inst != 0 {
        let dis = unsafe { CM_Disable_DevNode(dev_inst, 0) };
        let ena = unsafe { CM_Enable_DevNode(dev_inst, 0) };
        if dis == 0 && ena == 0 {
            return OperationResult::ok("显卡已禁用并重新启用。");
        }
        if dis == 0 && ena != 0 {
            disabled_and_needs_enable = true;
        }
    }
    let pnp_verb = if disabled_and_needs_enable {
        "/enable-device"
    } else {
        "/restart-device"
    };
    let pnputil_path = resolve_system32_exe("pnputil.exe");
    let mut cmd = Command::new(&pnputil_path);
    cmd.args([pnp_verb, trimmed])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(0x08000000);
    match run_process_with_timeout_and_cancel(&mut cmd, Duration::from_secs(30), &is_cancelled) {
        ProcessRunOutcome::Exited { success: true, .. } => {
            OperationResult::ok("显卡已禁用并重新启用。")
        }
        ProcessRunOutcome::Exited {
            success: false,
            code,
            stdout,
            stderr,
        } => {
            let detail = match (stderr.trim(), stdout.trim()) {
                ("", "") => format!("pnputil {pnp_verb} 退出码 {code:?}"),
                (e, "") => e.to_string(),
                ("", s) => s.to_string(),
                (e, s) => format!("{e} | {s}"),
            };
            OperationResult::fail(format!("重载显卡失败：{detail}"))
        }
        ProcessRunOutcome::Cancelled => OperationResult::fail("已取消重载显卡设备。"),
        ProcessRunOutcome::TimedOut => OperationResult::unknown(format!(
            "重载显卡超时（pnputil {pnp_verb} 超过 30 秒），请检查设备管理器中的显卡状态。"
        )),
        ProcessRunOutcome::SpawnFailed(e) => OperationResult::fail(format!("重载显卡失败：{e}")),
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backup_id_is_lowercase_and_matches_case_insensitively() {
        let id = make_backup_id(
            "HKLM",
            r"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1234&0&0008",
            "DeviceDesc",
        );
        assert_eq!(
            id,
            r"hklm\system\currentcontrolset\enum\pci\ven_10de&dev_2684\4&1234&0&0008\devicedesc"
        );
        let legacy_item = BackupItem {
            id: r"HKLM\SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1234&0&0008\DeviceDesc"
                .to_string(),
            hive: "HKLM".to_string(),
            key_path: r"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1234&0&0008"
                .to_string(),
            value_name: "DeviceDesc".to_string(),
            value_kind: Some(Value::String("String".to_string())),
            data: "@oem12.inf,%tok%;RTX 4090".to_string(),
            created_at: None,
            extra: HashMap::new(),
        };
        assert!(matches_device_desc_backup(
            &legacy_item,
            r"system\currentcontrolset\enum\pci\ven_10de&dev_2684\4&1234&0&0008"
        ));
    }

    #[test]
    fn load_backups_aborts_on_corrupt_json_instead_of_wiping() {
        let dir = std::env::temp_dir().join(format!("dnfd-gpu-test-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let primary = dir.join("backups.json");
        let legacy = dir.join("tweak_backups.json");
        std::fs::write(&primary, b"{ not valid json").unwrap();

        let err = save_device_desc_backup_if_absent(
            &primary,
            &legacy,
            r"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1&0&0008",
            "@oem1.inf,%a%;RTX",
        );
        assert!(err.is_err());
        // Original corrupt file must NOT be wiped!
        assert_eq!(std::fs::read(&primary).unwrap(), b"{ not valid json");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn complete_pending_spoof_clears_flags_and_preserves_other_settings() {
        let dir = std::env::temp_dir().join(format!("dnfd-gpu-set-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let sp = dir.join("settings.json");
        let reg_path = r"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1&0&0008";
        let initial = json!({
            "TempSpoofRestorePending": true,
            "TempSpoofRestorePath": reg_path,
            "TempSpoofRestoreId": "11111111-1111-1111-1111-111111111111",
            "GpuSpoofEnabled": true,
            "GpuSpoofRegistryPath": reg_path,
            "CustomKey": "keep-me"
        });
        std::fs::write(&sp, serde_json::to_vec_pretty(&initial).unwrap()).unwrap();

        let (snap, _) = capture_pending_spoof_state_at(&sp).unwrap();
        assert!(snap.pending);
        complete_pending_spoof_state_at(&sp, &snap, reg_path).unwrap();

        let after: Value = serde_json::from_slice(&std::fs::read(&sp).unwrap()).unwrap();
        assert_eq!(after["TempSpoofRestorePending"], Value::Bool(false));
        assert_eq!(after["TempSpoofRestorePath"], Value::String(String::new()));
        assert_eq!(after["TempSpoofRestoreId"], Value::String(String::new()));
        assert_eq!(after["GpuSpoofEnabled"], Value::Bool(false));
        assert_eq!(after["CustomKey"], Value::String("keep-me".to_string()));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn watch_persists_pascal_case_in_settings_json() {
        let dir = std::env::temp_dir().join(format!("dnfd-gpu-watch-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let sp = dir.join("settings.json");
        let reg_path = r"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1&0&0008";
        record_watch_at(&sp, reg_path, "Fake GPU", "32.0.15.6603 | oem12.inf | 10-15-2024").unwrap();
        let raw: Value = serde_json::from_slice(&std::fs::read(&sp).unwrap()).unwrap();
        let watch_json = raw["GpuSpoofWatchJson"].as_str().unwrap();
        assert!(watch_json.contains("\"RegistryPath\""));
        assert!(watch_json.contains("\"ExpectedName\""));
        assert!(watch_json.contains("\"DriverStamp\""));
        let loaded = load_watch_from_settings_at(&sp).unwrap();
        assert_eq!(loaded.len(), 1);
        assert_eq!(loaded[0].driver_stamp, "32.0.15.6603 | oem12.inf | 10-15-2024");
        assert!(is_watch_invalidated(
            &loaded[0].driver_stamp,
            Some("32.0.15.7000 | oem13.inf | 11-01-2024"),
            Some("Fake GPU")
        ));
        remove_watch_at(&sp, reg_path).unwrap();
        assert!(load_watch_from_settings_at(&sp).unwrap().is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn inf_parser_handles_inline_semicolon_comments_and_quotes() {
        let inf = r#"
[Version] ; header comment
ClassGuid = {4d36e968-e325-11ce-bfc1-08002be10318}

[Strings] ; localized strings
NVIDIA_DEV.2684 = "NVIDIA GeForce RTX 4090" ; trailing comment
NVIDIA_DEV.OTHER = "Semi;Colon Inside" ; comment after quoted semicolon
"#;
        let resolved =
            resolve_inf_string_token_from_text(inf, "oem12.inf", "NVIDIA GeForce RTX 4090")
                .unwrap();
        assert_eq!(resolved, "@oem12.inf,%NVIDIA_DEV.2684%;NVIDIA GeForce RTX 4090");
        assert_eq!(
            unquote_inf_value(r#""Semi;Colon Inside" ; comment"#),
            "Semi;Colon Inside"
        );

        // Non-ASCII section headers / driver class paths / PCI hardware segments must not panic
        let multibyte_inf = "[aaaaaaa中aa]\n[中中中中]\n[Strings.0409]\nGPU = \"Test\"\n";
        assert_eq!(
            resolve_inf_string_token_from_text(multibyte_inf, "oem1.inf", "Test").unwrap(),
            "@oem1.inf,%GPU%;Test"
        );
        assert!(!is_valid_driver_class_rel(&format!("{DISPLAY_CLASS_GUID}\\中a")));
        assert!(!is_valid_pci_hardware_segment("VEN_00中DEV_000000"));
    }

    #[test]
    fn dacl_security_info_preserves_se_dacl_protected_flag() {
        let protected = dacl_security_info_for_control(SE_DACL_PROTECTED);
        assert_eq!(
            protected,
            DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION
        );
        let unprotected = dacl_security_info_for_control(0);
        assert_eq!(
            unprotected,
            DACL_SECURITY_INFORMATION | UNPROTECTED_DACL_SECURITY_INFORMATION
        );
    }

    #[test]
    fn read_only_spoof_helpers_do_not_block_on_held_write_mutexes() {
        let dir = std::env::temp_dir().join(format!("dnfd-gpu-ro-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let sp = dir.join("settings.json");
        let bp = dir.join("backups.json");
        let legacy = dir.join("tweak_backups.json");
        std::fs::write(
            &sp,
            br#"{"TempSpoofRestorePending":false,"GpuSpoofWatchJson":"[]"}"#,
        )
        .unwrap();
        std::fs::write(&bp, b"[]").unwrap();

        // Hold both write mutexes on a separate OS thread while read-only helpers run
        let s_name = settings_mutex_name(&sp);
        let b_name = tweak_backup_mutex_name(&bp);
        let (tx_ready, rx_ready) = std::sync::mpsc::channel();
        let (tx_done, rx_done) = std::sync::mpsc::channel();
        let holder = std::thread::spawn(move || {
            let _g1 = acquire_named_mutex(&s_name, 5_000, "busy").unwrap();
            let _g2 = acquire_named_mutex(&b_name, 5_000, "busy").unwrap();
            let _ = tx_ready.send(());
            let _ = rx_done.recv();
        });
        rx_ready.recv().unwrap();

        let (snap, frame_active) = capture_pending_spoof_state_at(&sp).unwrap();
        assert!(!snap.pending);
        assert!(!frame_active);
        let watches = load_watch_from_settings_at(&sp).unwrap();
        assert!(watches.is_empty());
        let backups = load_backups_from_paths(&bp, &legacy).unwrap();
        assert!(backups.is_empty());

        let _ = tx_done.send(());
        holder.join().unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn resolve_system32_pnputil_and_process_cancel_timeout() {
        let pnputil = resolve_system32_exe("pnputil.exe");
        assert!(pnputil.is_absolute());
        assert!(pnputil
            .to_string_lossy()
            .to_ascii_lowercase()
            .ends_with(r"\system32\pnputil.exe"));

        // Immediate cancel skips spawn cleanly
        let cmd_exe = resolve_system32_exe("cmd.exe");
        let mut c1 = Command::new(&cmd_exe);
        c1.args(["/C", "echo", "hi"])
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .creation_flags(0x08000000);
        assert!(matches!(
            run_process_with_timeout_and_cancel(&mut c1, Duration::from_secs(5), &|| true),
            ProcessRunOutcome::Cancelled
        ));

        // Short timeout terminates a sleeping child cleanly
        let mut c2 = Command::new(&cmd_exe);
        let started = Instant::now();
        c2.args(["/D", "/C"]).arg(resolve_system32_exe("ping.exe")).args(["-n", "4", "127.0.0.1"])
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .creation_flags(0x08000000);
        assert!(matches!(
            run_process_with_timeout_and_cancel(&mut c2, Duration::from_millis(150), &|| false),
            ProcessRunOutcome::TimedOut
        ));
        assert!(started.elapsed() < Duration::from_secs(2), "pipe readers exceeded deadline");
    }
}
