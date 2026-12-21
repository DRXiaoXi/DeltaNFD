use serde::{Deserialize, Serialize};
use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Command, Stdio};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{
    CloseHandle, LocalFree, ERROR_ACCESS_DENIED, ERROR_FILE_NOT_FOUND, ERROR_INSUFFICIENT_BUFFER,
    ERROR_NO_MORE_ITEMS, ERROR_PATH_NOT_FOUND, ERROR_SUCCESS, FILETIME, HANDLE,
    INVALID_HANDLE_VALUE, MAX_PATH, SYSTEMTIME,
};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::Power::{
    PowerGetActiveScheme, PowerReadACValueIndex, PowerReadDCValueIndex, PowerSetActiveScheme,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW,
    RegSetValueExW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY,
    KEY_WRITE, REG_DWORD, REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::SystemInformation::GetSystemTime;
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetCurrentProcessId, GetPriorityClass,
    GetProcessInformation, GetProcessTimes, OpenProcess, OpenProcessToken,
    ProcessPowerThrottling, QueryFullProcessImageNameW, SetPriorityClass,
    SetProcessDefaultCpuSets, SetProcessInformation, TerminateProcess, HIGH_PRIORITY_CLASS,
    PROCESS_POWER_THROTTLING_STATE, PROCESS_QUERY_LIMITED_INFORMATION,
    PROCESS_SET_INFORMATION, PROCESS_TERMINATE,
};

const PROCESS_SET_LIMITED_INFORMATION: u32 = 0x2000;
const WAIT_OBJECT_0: u32 = 0x0000_0000;
const WAIT_ABANDONED: u32 = 0x0000_0080;

#[link(name = "kernel32")]
extern "system" {
    fn ProcessIdToSessionId(dw_process_id: u32, p_session_id: *mut u32) -> i32;
    fn GetSystemCpuSetInformation(
        information: *mut u8,
        buffer_length: u32,
        returned_length: *mut u32,
        process: HANDLE,
        flags: u32,
    ) -> i32;
    fn GetProcessDefaultCpuSets(
        process: HANDLE,
        cpu_set_ids: *mut u32,
        cpu_set_id_count: u32,
        required_id_count: *mut u32,
    ) -> i32;
    fn GetLastError() -> u32;
    fn GetModuleHandleW(module_name: *const u16) -> isize;
    fn GetProcAddress(module: isize, proc_name: *const u8) -> *const core::ffi::c_void;
    fn CreateMutexW(
        mutex_attributes: *const core::ffi::c_void,
        initial_owner: i32,
        name: *const u16,
    ) -> HANDLE;
    fn OpenMutexW(desired_access: u32, inherit_handle: i32, name: *const u16) -> HANDLE;
    fn GetExitCodeProcess(process: HANDLE, exit_code: *mut u32) -> i32;
    fn WaitForSingleObject(handle: HANDLE, milliseconds: u32) -> u32;
    fn ReleaseMutex(handle: HANDLE) -> i32;
    fn MultiByteToWideChar(
        code_page: u32,
        dw_flags: u32,
        lp_multi_byte_str: *const u8,
        cb_multi_byte: i32,
        lp_wide_char_str: *mut u16,
        cch_wide_char: i32,
    ) -> i32;
}

#[link(name = "powrprof")]
extern "system" {
    fn PowerEnumerate(
        root_power_key: HKEY,
        scheme_guid: *const GUID,
        sub_group_of_power_settings_guid: *const GUID,
        access_flags: u32,
        index: u32,
        buffer: *mut u8,
        buffer_size: *mut u32,
    ) -> u32;
}

const CREATE_NO_WINDOW: u32 = 0x08000000;
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
pub const NOT_ELEVATED_MESSAGE: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn from_wide_nul(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

pub fn utc_now_iso8601() -> String {
    let mut st: SYSTEMTIME = unsafe { std::mem::zeroed() };
    unsafe { GetSystemTime(&mut st) };
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}0000+00:00",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds
    )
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

pub fn is_reparse_point(path: &Path) -> bool {
    let wide = to_wide_null(&path.to_string_lossy());
    let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
    attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProcIdentity {
    pub pid: u32,
    pub start_time_utc_ticks: i64,
    pub executable_path: String,
    pub session_id: u32,
}

pub fn current_session_id() -> u32 {
    let mut sid = 0u32;
    unsafe {
        ProcessIdToSessionId(GetCurrentProcessId(), &mut sid);
    }
    sid
}

fn filetime_to_u64(ft: FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

pub fn query_process_identity_handle(h: HANDLE, pid: u32) -> Option<ProcIdentity> {
    let mut creation = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut exit = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut kernel = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut user = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    if unsafe { GetProcessTimes(h, &mut creation, &mut exit, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let start_ticks = (filetime_to_u64(creation) as i64) + DOTNET_FILETIME_EPOCH_TICKS;
    let mut buf = vec![0u16; 1024];
    let mut len = buf.len() as u32;
    let exe = if unsafe { QueryFullProcessImageNameW(h, 0, buf.as_mut_ptr(), &mut len) } != 0 {
        String::from_utf16_lossy(&buf[..len as usize])
    } else {
        String::new()
    };
    let mut sid = 0u32;
    unsafe { ProcessIdToSessionId(pid, &mut sid) };
    Some(ProcIdentity {
        pid,
        start_time_utc_ticks: start_ticks,
        executable_path: exe,
        session_id: sid,
    })
}

pub fn query_process_identity(pid: u32) -> Option<ProcIdentity> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return None;
    }
    let id = query_process_identity_handle(h, pid);
    unsafe { CloseHandle(h) };
    id
}

/// Distinguishes confirmed exited (`Ok(None)`) from running (`Ok(Some(id))`) and
/// permission/handle errors (`Err(...)`) so callers never treat `ERROR_ACCESS_DENIED` as exited.
pub fn query_process_identity_checked(pid: u32) -> Result<Option<ProcIdentity>, String> {
    const STILL_ACTIVE: u32 = 259;
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        let err = unsafe { GetLastError() };
        if err == 87 {
            return Ok(None);
        }
        return Err(format!("打开进程 PID {pid} 失败（Win32 {err}）"));
    }
    let mut exit_code: u32 = STILL_ACTIVE;
    let got_exit = unsafe { GetExitCodeProcess(h, &mut exit_code) } != 0;
    if got_exit && exit_code != STILL_ACTIVE {
        unsafe { CloseHandle(h) };
        return Ok(None);
    }
    let id = query_process_identity_handle(h, pid);
    unsafe { CloseHandle(h) };
    match id {
        Some(v) => Ok(Some(v)),
        None => Err(format!("无法读取在运进程 PID {pid} 的启动时间与身份")),
    }
}

pub fn query_process_cpu_and_ws(pid: u32) -> Option<(ProcIdentity, f64, Option<f64>)> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return None;
    }
    let mut creation = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut exit = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut kernel = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut user = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    if unsafe { GetProcessTimes(h, &mut creation, &mut exit, &mut kernel, &mut user) } == 0 {
        unsafe { CloseHandle(h) };
        return None;
    }
    let id = query_process_identity_handle(h, pid);
    let cpu_secs = (filetime_to_u64(kernel) + filetime_to_u64(user)) as f64 / 10_000_000.0;
    let mut pmc: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
    pmc.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
    let ws = if unsafe { K32GetProcessMemoryInfo(h, &mut pmc, pmc.cb) } != 0 {
        Some(pmc.WorkingSetSize as f64 / (1024.0 * 1024.0))
    } else {
        None
    };
    unsafe { CloseHandle(h) };
    id.map(|i| (i, cpu_secs, ws))
}

pub fn find_processes_matching(name_no_ext: &str, exact_exe_path: Option<&str>) -> Result<Vec<ProcIdentity>, String> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Err(format!(
            "CreateToolhelp32Snapshot 失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    let target_exe = format!("{name_no_ext}.exe");
    let mut out = Vec::new();
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let mut ok = unsafe { Process32FirstW(snap, &mut entry) };
    while ok != 0 {
        let exe = from_wide_nul(&entry.szExeFile);
        if exe.eq_ignore_ascii_case(&target_exe) || exe.eq_ignore_ascii_case(name_no_ext) {
            if let Some(id) = query_process_identity(entry.th32ProcessID) {
                let path_ok = match exact_exe_path {
                    Some(req) if !req.is_empty() => same_path(&id.executable_path, req),
                    _ => true,
                };
                if path_ok {
                    out.push(id);
                }
            }
        }
        ok = unsafe { Process32NextW(snap, &mut entry) };
    }
    unsafe { CloseHandle(snap) };
    Ok(out)
}

pub fn normalize_windows_path(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    let mut s = trimmed.replace('/', "\\");
    if let Some(rest) = s.strip_prefix(r"\\?\UNC\") {
        s = format!(r"\\{rest}");
    } else if let Some(rest) = s.strip_prefix(r"\\?\") {
        let bytes = rest.as_bytes();
        if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
            s = rest.to_string();
        }
    }
    let is_unc = s.starts_with(r"\\");
    let body = if is_unc { &s[2..] } else { &s[..] };
    let mut collapsed = String::with_capacity(s.len());
    if is_unc {
        collapsed.push_str(r"\\");
    }
    let mut prev_slash = false;
    for ch in body.chars() {
        if ch == '\\' {
            if !prev_slash {
                collapsed.push(ch);
            }
            prev_slash = true;
        } else {
            collapsed.push(ch);
            prev_slash = false;
        }
    }
    while collapsed.len() > 3 && collapsed.ends_with('\\') {
        collapsed.pop();
    }
    if collapsed.len() > 1 && collapsed.ends_with('\\') && !is_unc {
        let b = collapsed.as_bytes();
        if !(b.len() == 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && b[2] == b'\\') {
            collapsed.pop();
        }
    }
    collapsed
}

pub fn same_path(a: &str, b: &str) -> bool {
    let na = normalize_windows_path(a);
    let nb = normalize_windows_path(b);
    if na.is_empty() && nb.is_empty() {
        return true;
    }
    na.eq_ignore_ascii_case(&nb)
}

pub fn get_priority_class(pid: u32) -> Option<u32> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return None;
    }
    let p = unsafe { GetPriorityClass(h) };
    unsafe { CloseHandle(h) };
    if p == 0 { None } else { Some(p) }
}

pub fn set_priority_class_verified(id: &ProcIdentity, new_class: u32) -> Result<u32, String> {
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION,
            0,
            id.pid,
        )
    };
    if h.is_null() {
        return Err(format!("OpenProcess 失败：{}", std::io::Error::last_os_error()));
    }
    let res = (|| {
        let cur_id = query_process_identity_handle(h, id.pid)
            .ok_or_else(|| "无法读取进程身份".to_string())?;
        if cur_id.start_time_utc_ticks != id.start_time_utc_ticks {
            return Err("进程身份已变化".to_string());
        }
        let orig = unsafe { GetPriorityClass(h) };
        if orig == 0 {
            return Err("无法读取原优先级".to_string());
        }
        if orig != new_class && unsafe { SetPriorityClass(h, new_class) } == 0 {
            return Err(format!("SetPriorityClass 失败：{}", std::io::Error::last_os_error()));
        }
        Ok(orig)
    })();
    unsafe { CloseHandle(h) };
    res
}

pub fn is_high_priority(class: u32) -> bool {
    class == HIGH_PRIORITY_CLASS
}

/// Cached mapping of (group, logical_processor_index, cpu_set_id) from GetSystemCpuSetInformation (Win10 1809+ / Win11).
/// Only caches non-empty results so transient failures can recover on subsequent calls.
pub fn read_cpu_set_id_map() -> Vec<(u16, u8, u32)> {
    static MAP: Mutex<Option<Vec<(u16, u8, u32)>>> = Mutex::new(None);
    {
        let guard = MAP.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(cached) = guard.as_ref() {
            return cached.clone();
        }
    }

    let mut out = Vec::new();
    for _ in 0..3 {
        let mut len: u32 = 0;
        let first_ok = unsafe {
            GetSystemCpuSetInformation(std::ptr::null_mut(), 0, &mut len, std::ptr::null_mut(), 0)
        };
        let first_err = unsafe { GetLastError() };
        if len == 0 || len > 16 * 1024 * 1024 || (first_ok == 0 && first_err != ERROR_INSUFFICIENT_BUFFER && first_err != 234) {
            return Vec::new();
        }
        let mut buf = vec![0u8; len as usize];
        let ok = unsafe {
            GetSystemCpuSetInformation(buf.as_mut_ptr(), len, &mut len, std::ptr::null_mut(), 0)
        };
        if ok == 0 {
            if unsafe { GetLastError() } == ERROR_INSUFFICIENT_BUFFER {
                continue;
            }
            return Vec::new();
        }
        buf.truncate((len as usize).min(buf.len()));
        let mut off = 0usize;
        while off + 8 <= buf.len() {
            let size = u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]]) as usize;
            if size < 8 || off + size > buf.len() {
                break;
            }
            let kind = u32::from_le_bytes([buf[off + 4], buf[off + 5], buf[off + 6], buf[off + 7]]);
            if kind == 0 && size >= 32 {
                let id = u32::from_le_bytes([buf[off + 8], buf[off + 9], buf[off + 10], buf[off + 11]]);
                let group = u16::from_le_bytes([buf[off + 12], buf[off + 13]]);
                let lp = buf[off + 14];
                if lp < 64 {
                    out.push((group, lp, id));
                }
            }
            off += size;
        }
        out.sort_unstable();
        out.dedup();
        break;
    }

    if !out.is_empty() {
        let mut guard = MAP.lock().unwrap_or_else(|e| e.into_inner());
        *guard = Some(out.clone());
    }
    out
}

pub fn mask_to_group0_cpu_set_ids(mask: u64) -> Vec<u32> {
    let map = read_cpu_set_id_map();
    let mut ids = Vec::new();
    for lp in 0..64u8 {
        if (mask & (1u64 << (lp as u32))) != 0 {
            if let Some(&(_, _, cid)) = map.iter().find(|&&(g, idx, _)| g == 0 && idx == lp) {
                ids.push(cid);
            }
        }
    }
    ids.sort_unstable();
    ids.dedup();
    ids
}

fn read_process_cpu_set_ids_handle(h: HANDLE) -> Result<Vec<u32>, String> {
    let mut required: u32 = 0;
    let ok = unsafe { GetProcessDefaultCpuSets(h, std::ptr::null_mut(), 0, &mut required) };
    if ok == 0 && unsafe { GetLastError() } != ERROR_INSUFFICIENT_BUFFER {
        return Err(format!(
            "GetProcessDefaultCpuSets 失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    if required == 0 {
        return Ok(Vec::new());
    }
    if required > 4096 {
        return Err("CPU 集合 ID 数量异常".to_string());
    }
    let mut ids = vec![0u32; required as usize];
    let mut written: u32 = 0;
    if unsafe { GetProcessDefaultCpuSets(h, ids.as_mut_ptr(), required, &mut written) } == 0 {
        return Err(format!(
            "GetProcessDefaultCpuSets 读取失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    ids.truncate(written as usize);
    ids.sort_unstable();
    ids.dedup();
    Ok(ids)
}

pub fn get_process_cpu_set_ids(pid: u32) -> Result<Vec<u32>, String> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return Err(format!("OpenProcess 失败：{}", std::io::Error::last_os_error()));
    }
    let res = read_process_cpu_set_ids_handle(h);
    unsafe { CloseHandle(h) };
    res
}

/// Apply soft core-pinning (Windows CPU Sets) after verifying process identity.
/// Returns `(original_ids, changed)` where `changed` is `false` when the process already
/// had `target_ids` (so callers do not claim externally pre-pinned values as original backups).
pub fn set_process_cpu_sets_verified(id: &ProcIdentity, mask: u64) -> Result<(Vec<u32>, bool), String> {
    let target_ids = mask_to_group0_cpu_set_ids(mask);
    if target_ids.is_empty() {
        return Err("目标软锁核掩码未匹配到有效 CPU 集合核心".to_string());
    }
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION,
            0,
            id.pid,
        )
    };
    if h.is_null() {
        return Err(format!("OpenProcess 失败：{}", std::io::Error::last_os_error()));
    }
    let res = (|| {
        let cur_id = query_process_identity_handle(h, id.pid)
            .ok_or_else(|| "无法读取进程身份".to_string())?;
        if cur_id.start_time_utc_ticks != id.start_time_utc_ticks {
            return Err("进程身份已变化".to_string());
        }
        let orig = read_process_cpu_set_ids_handle(h)?;
        let changed = orig != target_ids;
        if changed {
            if unsafe { SetProcessDefaultCpuSets(h, target_ids.as_ptr(), target_ids.len() as u32) }
                == 0
            {
                return Err(format!(
                    "SetProcessDefaultCpuSets 失败：{}",
                    std::io::Error::last_os_error()
                ));
            }
            let after = read_process_cpu_set_ids_handle(h)?;
            if after != target_ids {
                return Err("SetProcessDefaultCpuSets 写后复核不一致".to_string());
            }
        }
        Ok((orig, changed))
    })();
    unsafe { CloseHandle(h) };
    res
}

pub fn restore_process_cpu_sets_verified(id: &ProcIdentity, orig_ids: &[u32]) -> Result<(), String> {
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION,
            0,
            id.pid,
        )
    };
    if h.is_null() {
        return Err(format!("OpenProcess 失败：{}", std::io::Error::last_os_error()));
    }
    let res = (|| {
        let cur_id = query_process_identity_handle(h, id.pid)
            .ok_or_else(|| "无法读取进程身份".to_string())?;
        if cur_id.start_time_utc_ticks != id.start_time_utc_ticks {
            return Err("进程身份已变化".to_string());
        }
        let ptr = if orig_ids.is_empty() {
            std::ptr::null()
        } else {
            orig_ids.as_ptr()
        };
        if unsafe { SetProcessDefaultCpuSets(h, ptr, orig_ids.len() as u32) } == 0 {
            return Err(format!(
                "SetProcessDefaultCpuSets 还原失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        let mut expected = orig_ids.to_vec();
        expected.sort_unstable();
        expected.dedup();
        let after = read_process_cpu_set_ids_handle(h)?;
        if after != expected {
            return Err("SetProcessDefaultCpuSets 还原后复核不一致".to_string());
        }
        Ok(())
    })();
    unsafe { CloseHandle(h) };
    res
}

#[allow(dead_code)]
pub fn clear_process_default_cpu_sets(pid: u32) -> Result<(), String> {
    let h = unsafe { OpenProcess(PROCESS_SET_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return Err(format!("OpenProcess 失败：{}", std::io::Error::last_os_error()));
    }
    let ok = unsafe { SetProcessDefaultCpuSets(h, std::ptr::null(), 0) };
    unsafe { CloseHandle(h) };
    if ok == 0 {
        Err(format!(
            "SetProcessDefaultCpuSets 失败：{}",
            std::io::Error::last_os_error()
        ))
    } else {
        Ok(())
    }
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct WinGroupAffinity {
    mask: usize,
    group: u16,
    reserved: [u16; 3],
}

type GetProcessDefaultCpuSetMasksFn = unsafe extern "system" fn(
    process: HANDLE,
    cpu_set_masks: *mut WinGroupAffinity,
    cpu_set_mask_count: u16,
    required_mask_count: *mut u16,
) -> i32;

type SetProcessDefaultCpuSetMasksFn = unsafe extern "system" fn(
    process: HANDLE,
    cpu_set_masks: *const WinGroupAffinity,
    cpu_set_mask_count: u16,
) -> i32;

fn resolve_win11_cpuset_mask_apis() -> Option<(GetProcessDefaultCpuSetMasksFn, SetProcessDefaultCpuSetMasksFn)> {
    let k32 = to_wide_null("kernel32.dll");
    let hmod = unsafe { GetModuleHandleW(k32.as_ptr()) };
    if hmod == 0 {
        return None;
    }
    let get_ptr = unsafe { GetProcAddress(hmod, b"GetProcessDefaultCpuSetMasks\0".as_ptr()) };
    let set_ptr = unsafe { GetProcAddress(hmod, b"SetProcessDefaultCpuSetMasks\0".as_ptr()) };
    if get_ptr.is_null() || set_ptr.is_null() {
        return None;
    }
    unsafe {
        Some((
            std::mem::transmute::<*const core::ffi::c_void, GetProcessDefaultCpuSetMasksFn>(get_ptr),
            std::mem::transmute::<*const core::ffi::c_void, SetProcessDefaultCpuSetMasksFn>(set_ptr),
        ))
    }
}

fn read_process_cpu_set_masks_handle(
    h: HANDLE,
    get_fn: GetProcessDefaultCpuSetMasksFn,
) -> Result<Vec<(u16, u64)>, String> {
    let mut required: u16 = 0;
    let ok = unsafe { get_fn(h, std::ptr::null_mut(), 0, &mut required) };
    if ok == 0 && unsafe { GetLastError() } != ERROR_INSUFFICIENT_BUFFER {
        return Err(format!(
            "GetProcessDefaultCpuSetMasks 失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    if required == 0 {
        return Ok(Vec::new());
    }
    let mut buf = vec![WinGroupAffinity::default(); required as usize];
    let mut written: u16 = 0;
    if unsafe { get_fn(h, buf.as_mut_ptr(), required, &mut written) } == 0 {
        return Err(format!(
            "GetProcessDefaultCpuSetMasks 读取失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    let mut out: Vec<(u16, u64)> = buf[..(written as usize).min(buf.len())]
        .iter()
        .filter(|g| g.mask != 0)
        .map(|g| (g.group, g.mask as u64))
        .collect();
    out.sort_unstable();
    out.dedup();
    Ok(out)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OfflineRestoreOutcome {
    Restored,
    ProcessExitedOrReused,
    AlreadyOriginal,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum OfflineIdentityMatch {
    Matched,
    GoneOrReused,
    Unverifiable(String),
}

pub(crate) fn evaluate_offline_identity(
    expected_start_ticks: i64,
    expected_exe: &str,
    cur_start_ticks: i64,
    cur_exe: &str,
) -> OfflineIdentityMatch {
    if cur_start_ticks != expected_start_ticks {
        return OfflineIdentityMatch::GoneOrReused;
    }
    if !expected_exe.trim().is_empty() {
        if cur_exe.trim().is_empty() {
            return OfflineIdentityMatch::Unverifiable(
                "进程身份无法可靠读取（无法获取在运进程路径），保留原值记录，未当作已退出。"
                    .to_string(),
            );
        }
        if !same_path(cur_exe, expected_exe) {
            return OfflineIdentityMatch::Unverifiable(
                "进程启动时间一致但映像路径无法核验一致，保留原值记录，未当作已退出。".to_string(),
            );
        }
    }
    OfflineIdentityMatch::Matched
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum OfflineConflictCheck {
    AlreadyOriginal,
    RestoreToOriginal,
    ThirdPartyModified,
}

pub(crate) fn evaluate_offline_conflict<T: Eq>(
    current: &[T],
    original: &[T],
    applied: &[T],
) -> OfflineConflictCheck {
    if current == original {
        OfflineConflictCheck::AlreadyOriginal
    } else if current == applied {
        OfflineConflictCheck::RestoreToOriginal
    } else {
        OfflineConflictCheck::ThirdPartyModified
    }
}

/// Restores a single offline CPU Set record while holding a single process handle across identity check,
/// conflict check against third-party changes, restore write, and readback verification.
pub fn restore_offline_cpu_set_record(
    pid: u32,
    expected_start_ticks: i64,
    expected_exe: &str,
    is_win11_masks: bool,
    original_ids: &[u32],
    applied_ids: &[u32],
    original_masks: &[(u16, u64)],
    applied_masks: &[(u16, u64)],
) -> Result<OfflineRestoreOutcome, String> {
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION,
            0,
            pid,
        )
    };
    if h.is_null() {
        let err = unsafe { GetLastError() };
        if err == 87 {
            // ERROR_INVALID_PARAMETER: process no longer exists
            return Ok(OfflineRestoreOutcome::ProcessExitedOrReused);
        }
        return Err(format!("打开进程 PID {pid} 失败（Win32 {err}）"));
    }
    let res = (|| {
        const STILL_ACTIVE: u32 = 259;
        let mut exit_code: u32 = STILL_ACTIVE;
        if unsafe { GetExitCodeProcess(h, &mut exit_code) } != 0 && exit_code != STILL_ACTIVE {
            return Ok(OfflineRestoreOutcome::ProcessExitedOrReused);
        }
        let Some(cur_id) = query_process_identity_handle(h, pid) else {
            return Err(format!("无法读取在运进程 PID {pid} 的身份信息"));
        };
        match evaluate_offline_identity(
            expected_start_ticks,
            expected_exe,
            cur_id.start_time_utc_ticks,
            &cur_id.executable_path,
        ) {
            OfflineIdentityMatch::GoneOrReused => {
                return Ok(OfflineRestoreOutcome::ProcessExitedOrReused);
            }
            OfflineIdentityMatch::Unverifiable(reason) => {
                return Err(format!("PID {pid} {reason}"));
            }
            OfflineIdentityMatch::Matched => {}
        }

        if is_win11_masks {
            let (get_fn, set_fn) = resolve_win11_cpuset_mask_apis()
                .ok_or_else(|| "当前系统缺少 Windows 11 CPU Set Masks API，无法安全恢复。".to_string())?;
            let cur = read_process_cpu_set_masks_handle(h, get_fn)?;
            let mut orig: Vec<(u16, u64)> = original_masks.to_vec();
            orig.sort_unstable();
            orig.dedup();
            let mut applied: Vec<(u16, u64)> = applied_masks.to_vec();
            applied.sort_unstable();
            applied.dedup();

            match evaluate_offline_conflict(&cur, &orig, &applied) {
                OfflineConflictCheck::AlreadyOriginal => {
                    return Ok(OfflineRestoreOutcome::AlreadyOriginal);
                }
                OfflineConflictCheck::ThirdPartyModified => {
                    return Err(format!(
                        "PID {pid} 当前 CPU Sets 已被外部修改，未覆盖外部设置。"
                    ));
                }
                OfflineConflictCheck::RestoreToOriginal => {}
            }
            let win_orig: Vec<WinGroupAffinity> = orig
                .iter()
                .map(|&(group, mask)| WinGroupAffinity {
                    mask: mask as usize,
                    group,
                    reserved: [0; 3],
                })
                .collect();
            let ptr = if win_orig.is_empty() {
                std::ptr::null()
            } else {
                win_orig.as_ptr()
            };
            if unsafe { set_fn(h, ptr, win_orig.len() as u16) } == 0 {
                return Err(format!(
                    "SetProcessDefaultCpuSetMasks 恢复失败：{}",
                    std::io::Error::last_os_error()
                ));
            }
            let after = read_process_cpu_set_masks_handle(h, get_fn)?;
            if after != orig {
                return Err("SetProcessDefaultCpuSetMasks 恢复后复核不一致".to_string());
            }
            Ok(OfflineRestoreOutcome::Restored)
        } else {
            let cur = read_process_cpu_set_ids_handle(h)?;
            let mut orig = original_ids.to_vec();
            orig.sort_unstable();
            orig.dedup();
            let mut applied = applied_ids.to_vec();
            applied.sort_unstable();
            applied.dedup();

            match evaluate_offline_conflict(&cur, &orig, &applied) {
                OfflineConflictCheck::AlreadyOriginal => {
                    return Ok(OfflineRestoreOutcome::AlreadyOriginal);
                }
                OfflineConflictCheck::ThirdPartyModified => {
                    return Err(format!(
                        "PID {pid} 当前 CPU Sets 已被外部修改，未覆盖外部设置。"
                    ));
                }
                OfflineConflictCheck::RestoreToOriginal => {}
            }
            let ptr = if orig.is_empty() {
                std::ptr::null()
            } else {
                orig.as_ptr()
            };
            if unsafe { SetProcessDefaultCpuSets(h, ptr, orig.len() as u32) } == 0 {
                return Err(format!(
                    "SetProcessDefaultCpuSets 恢复失败：{}",
                    std::io::Error::last_os_error()
                ));
            }
            let after = read_process_cpu_set_ids_handle(h)?;
            if after != orig {
                return Err("SetProcessDefaultCpuSets 恢复后复核不一致".to_string());
            }
            Ok(OfflineRestoreOutcome::Restored)
        }
    })();
    unsafe { CloseHandle(h) };
    res
}

pub struct NamedMutexGuard {
    handle: HANDLE,
}

impl NamedMutexGuard {
    pub fn acquire(name: &str, timeout_ms: u32) -> Result<Self, String> {
        let local_fallback = name
            .strip_prefix("Global\\")
            .map(|rest| format!("Local\\{rest}"));
        Self::acquire_with_fallback(name, local_fallback.as_deref(), timeout_ms, "脱机状态锁")
    }

    pub fn acquire_with_fallback(
        primary_name: &str,
        fallback_name: Option<&str>,
        timeout_ms: u32,
        label: &str,
    ) -> Result<Self, String> {
        const SYNCHRONIZE: u32 = 0x0010_0000;
        let wide = to_wide_null(primary_name);
        let mut h = unsafe { CreateMutexW(std::ptr::null(), 0, wide.as_ptr()) };
        if h.is_null() {
            let err = unsafe { GetLastError() };
            if err == ERROR_ACCESS_DENIED {
                h = unsafe { OpenMutexW(SYNCHRONIZE, 0, wide.as_ptr()) };
                if h.is_null() {
                    if let Some(fb) = fallback_name {
                        let fb_wide = to_wide_null(fb);
                        h = unsafe { CreateMutexW(std::ptr::null(), 0, fb_wide.as_ptr()) };
                    }
                }
            }
        }
        if h.is_null() {
            return Err(format!("无法创建{label}：{}", std::io::Error::last_os_error()));
        }
        let rc = unsafe { WaitForSingleObject(h, timeout_ms) };
        if rc == WAIT_OBJECT_0 || rc == WAIT_ABANDONED {
            Ok(Self { handle: h })
        } else {
            unsafe { CloseHandle(h) };
            Err(format!("等待{label}超时（{rc}）"))
        }
    }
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

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct GamePowerState {
    pub control: u32,
    pub state: u32,
}

impl GamePowerState {
    /// `SetProcessInformation(ProcessPowerThrottling)` requires `(StateMask & ~ControlMask) == 0`.
    pub fn for_write(self) -> Self {
        Self {
            control: self.control,
            state: self.state & self.control,
        }
    }

    /// Disables `PROCESS_POWER_THROTTLING_EXECUTION_SPEED` (bit 0) while preserving other controlled bits.
    pub fn disable(self) -> Self {
        Self {
            control: self.control | 1u32,
            state: self.state & !1u32,
        }
        .for_write()
    }

    /// Restores bit 0 from `original` while preserving all other bits from `self`.
    pub fn restore(self, original: Self) -> Self {
        Self {
            control: (self.control & !1u32) | (original.control & 1u32),
            state: (self.state & !1u32) | (original.state & 1u32),
        }
        .for_write()
    }

    /// Compares only bit 0 (`EXECUTION_SPEED`) semantics, matching C# `GamePowerState.SameExecution`.
    pub fn same_execution(self, other: Self) -> bool {
        ((self.control ^ other.control) & 1u32) == 0
            && ((self.control & 1u32) == 0 || ((self.state ^ other.state) & 1u32) == 0)
    }
}

/// Single verified process handle spanning identity check, read, backup persistence, write, and readback.
pub struct GamePowerHandle {
    handle: HANDLE,
}

impl GamePowerHandle {
    pub fn open_verified(id: &ProcIdentity) -> Result<Self, String> {
        let h = unsafe {
            OpenProcess(
                PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION,
                0,
                id.pid,
            )
        };
        if h.is_null() {
            return Err(format!("打开游戏节能句柄失败：{}", std::io::Error::last_os_error()));
        }
        let Some(cur_id) = query_process_identity_handle(h, id.pid) else {
            unsafe { CloseHandle(h) };
            return Err("进程已退出或身份变化，未写入".to_string());
        };
        if cur_id.start_time_utc_ticks != id.start_time_utc_ticks
            || (!id.executable_path.trim().is_empty()
                && (cur_id.executable_path.trim().is_empty()
                    || !same_path(&cur_id.executable_path, &id.executable_path)))
        {
            unsafe { CloseHandle(h) };
            return Err("进程已退出或身份变化，未写入".to_string());
        }
        Ok(Self { handle: h })
    }

    pub fn read(&self) -> Result<GamePowerState, String> {
        let mut st = PROCESS_POWER_THROTTLING_STATE {
            Version: 1,
            ControlMask: 0,
            StateMask: 0,
        };
        let sz = std::mem::size_of::<PROCESS_POWER_THROTTLING_STATE>() as u32;
        if unsafe {
            GetProcessInformation(
                self.handle,
                ProcessPowerThrottling,
                &mut st as *mut _ as *mut _,
                sz,
            )
        } == 0
        {
            return Err(format!(
                "读取进程节能状态失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(GamePowerState {
            control: st.ControlMask,
            state: st.StateMask,
        })
    }

    pub fn write(&self, state: GamePowerState) -> Result<(), String> {
        let writable = state.for_write();
        let mut wr = PROCESS_POWER_THROTTLING_STATE {
            Version: 1,
            ControlMask: writable.control,
            StateMask: writable.state,
        };
        let sz = std::mem::size_of::<PROCESS_POWER_THROTTLING_STATE>() as u32;
        if unsafe {
            SetProcessInformation(
                self.handle,
                ProcessPowerThrottling,
                &mut wr as *mut _ as *mut _,
                sz,
            )
        } == 0
        {
            return Err(format!(
                "写入进程节能状态失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(())
    }
}

impl Drop for GamePowerHandle {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe { CloseHandle(self.handle) };
        }
    }
}

pub fn terminate_verified_dwm(expected: &ProcIdentity, expected_image: &str, expected_session: u32) -> Result<(), String> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE, 0, expected.pid) };
    if h.is_null() {
        return Err(format!("打开 DWM 失败：{}", std::io::Error::last_os_error()));
    }
    let res = (|| {
        let actual = query_process_identity_handle(h, expected.pid)
            .ok_or_else(|| "无法复核 DWM 身份".to_string())?;
        if actual.pid != expected.pid
            || actual.start_time_utc_ticks != expected.start_time_utc_ticks
            || actual.session_id != expected_session
            || !same_path(&actual.executable_path, expected_image)
        {
            return Err("DWM 身份已变化，已取消终止。".to_string());
        }
        if unsafe { TerminateProcess(h, 0) } == 0 {
            return Err(format!("TerminateProcess 失败：{}", std::io::Error::last_os_error()));
        }
        Ok(())
    })();
    unsafe { CloseHandle(h) };
    res
}

// ---------------- Registry (64-bit) ----------------

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum RegHive {
    Hklm,
    Hkcu,
}

impl RegHive {
    fn raw(self) -> HKEY {
        match self {
            Self::Hklm => HKEY_LOCAL_MACHINE,
            Self::Hkcu => HKEY_CURRENT_USER,
        }
    }
}

pub fn reg_read_string(hive: RegHive, subkey: &str, value: &str) -> Option<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return None;
    }
    let wval = to_wide_null(value);
    let mut ty = 0u32;
    let mut len = 0u32;
    let rc = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, std::ptr::null_mut(), &mut len) };
    if rc != ERROR_SUCCESS || (ty != REG_SZ && ty != REG_EXPAND_SZ) || len == 0 || len > 65536 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let rc2 = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, buf.as_mut_ptr() as *mut u8, &mut len) };
    unsafe { RegCloseKey(hkey) };
    if rc2 == ERROR_SUCCESS { Some(from_wide_nul(&buf)) } else { None }
}

pub fn reg_read_dword(hive: RegHive, subkey: &str, value: &str) -> Option<u32> {
    reg_read_dword_checked(hive, subkey, value).ok().flatten()
}

/// Reads a REG_DWORD distinguishing true ERROR_FILE_NOT_FOUND (`Ok(None)`) from access/type errors (`Err`).
pub fn reg_read_dword_checked(
    hive: RegHive,
    subkey: &str,
    value: &str,
) -> Result<Option<u32>, String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let open_rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if open_rc == ERROR_FILE_NOT_FOUND || open_rc == ERROR_PATH_NOT_FOUND {
        return Ok(None);
    }
    if open_rc != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（Win32 {open_rc}）"));
    }
    let wval = to_wide_null(value);
    let mut ty = 0u32;
    let mut data = 0u32;
    let mut len = 4u32;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            &mut data as *mut u32 as *mut u8,
            &mut len,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc == ERROR_FILE_NOT_FOUND {
        Ok(None)
    } else if rc != ERROR_SUCCESS {
        Err(format!("读取注册表值失败（Win32 {rc}）"))
    } else if ty != REG_DWORD {
        Err(format!("注册表值类型不是 REG_DWORD（实际类型 {ty}）"))
    } else {
        Ok(Some(data))
    }
}

pub fn reg_write_dword(hive: RegHive, subkey: &str, value: &str, data: u32) -> Result<(), String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegCreateKeyExW(
            hive.raw(),
            wsub.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_WRITE | KEY_READ | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            std::ptr::null_mut(),
        )
    };
    if rc != ERROR_SUCCESS {
        return Err(format!("打开注册表键失败（{rc}）"));
    }
    let wval = to_wide_null(value);
    let wrc = unsafe { RegSetValueExW(hkey, wval.as_ptr(), 0, REG_DWORD, &data as *const u32 as *const u8, 4) };
    unsafe { RegCloseKey(hkey) };
    if wrc == ERROR_SUCCESS { Ok(()) } else { Err(format!("写入注册表值失败（{wrc}）")) }
}

pub(crate) fn classify_reg_open_for_delete(rc: u32) -> Result<bool, String> {
    if rc == ERROR_SUCCESS {
        Ok(true)
    } else if rc == ERROR_FILE_NOT_FOUND || rc == ERROR_PATH_NOT_FOUND {
        Ok(false)
    } else {
        Err(format!("打开注册表键失败（Win32 {rc}）"))
    }
}

pub(crate) fn classify_reg_delete_value(rc: u32) -> Result<(), String> {
    if rc == ERROR_SUCCESS || rc == ERROR_FILE_NOT_FOUND {
        Ok(())
    } else {
        Err(format!("删除注册表值失败（Win32 {rc}）"))
    }
}

pub fn reg_delete_value(hive: RegHive, subkey: &str, value: &str) -> Result<(), String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_WRITE | KEY_WOW64_64KEY, &mut hkey) };
    if !classify_reg_open_for_delete(rc)? {
        return Ok(());
    }
    let wval = to_wide_null(value);
    let drc = unsafe { RegDeleteValueW(hkey, wval.as_ptr()) };
    unsafe { RegCloseKey(hkey) };
    classify_reg_delete_value(drc)
}

pub fn reg_enum_subkeys(hive: RegHive, subkey: &str) -> Vec<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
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
        if idx > 1024 { break; }
    }
    unsafe { RegCloseKey(hkey) };
    out
}

// ---------------- Native Power APIs (powrprof.dll) ----------------

pub fn uuid_to_win_guid(u: Uuid) -> GUID {
    let (d1, d2, d3, d4) = u.as_fields();
    GUID {
        data1: d1,
        data2: d2,
        data3: d3,
        data4: *d4,
    }
}

pub fn win_guid_to_uuid(g: GUID) -> Uuid {
    Uuid::from_fields(g.data1, g.data2, g.data3, &g.data4)
}

pub fn read_active_power_scheme() -> Option<String> {
    let mut ptr: *mut GUID = std::ptr::null_mut();
    let rc = unsafe { PowerGetActiveScheme(std::ptr::null_mut(), &mut ptr) };
    if rc == 0 && !ptr.is_null() {
        let g = unsafe { *ptr };
        unsafe { LocalFree(ptr as *mut _) };
        return Some(win_guid_to_uuid(g).hyphenated().to_string());
    }
    reg_read_string(
        RegHive::Hklm,
        r"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes",
        "ActivePowerScheme",
    )
    .filter(|s| Uuid::try_parse(s).is_ok())
}

pub fn set_active_power_scheme_native(scheme_guid: &str) -> Result<(), String> {
    let u = Uuid::try_parse(scheme_guid).map_err(|_| "电源计划 GUID 无效".to_string())?;
    let g = uuid_to_win_guid(u);
    let rc = unsafe { PowerSetActiveScheme(std::ptr::null_mut(), &g) };
    if rc == 0 {
        Ok(())
    } else {
        Err(format!("PowerSetActiveScheme 失败（Win32 {rc}）"))
    }
}

pub fn read_power_ac_dc_native(scheme: &str, subgroup: &str, setting: &str) -> Result<(u32, u32), String> {
    let sg = uuid_to_win_guid(Uuid::try_parse(scheme).map_err(|_| "计划 GUID 无效".to_string())?);
    let subg = uuid_to_win_guid(Uuid::try_parse(subgroup).map_err(|_| "子组 GUID 无效".to_string())?);
    let setg = uuid_to_win_guid(Uuid::try_parse(setting).map_err(|_| "设置 GUID 无效".to_string())?);
    let mut ac = 0u32;
    let mut dc = 0u32;
    let ac_rc = unsafe { PowerReadACValueIndex(std::ptr::null_mut(), &sg, &subg, &setg, &mut ac) };
    let dc_rc = unsafe { PowerReadDCValueIndex(std::ptr::null_mut(), &sg, &subg, &setg, &mut dc) };
    if ac_rc != 0 || dc_rc != 0 {
        return Err(format!("读取电源设置失败（AC={ac_rc}, DC={dc_rc}）"));
    }
    Ok((ac, dc))
}

/// Enumerates all (subgroup_guid, setting_guid, ac, dc) entries in a power scheme via powrprof PowerEnumerate.
pub fn enumerate_power_scheme_settings(scheme: &str) -> Result<Vec<(String, String, u32, u32)>, String> {
    const ACCESS_SUBGROUP: u32 = 17;
    const ACCESS_INDIVIDUAL_SETTING: u32 = 18;
    let sg = uuid_to_win_guid(Uuid::try_parse(scheme).map_err(|_| "计划 GUID 无效".to_string())?);
    let mut subgroups: Vec<GUID> = Vec::new();
    let mut idx = 0u32;
    loop {
        let mut g: GUID = unsafe { std::mem::zeroed() };
        let mut sz = std::mem::size_of::<GUID>() as u32;
        let rc = unsafe {
            PowerEnumerate(
                std::ptr::null_mut(),
                &sg,
                std::ptr::null(),
                ACCESS_SUBGROUP,
                idx,
                &mut g as *mut GUID as *mut u8,
                &mut sz,
            )
        };
        if rc == ERROR_NO_MORE_ITEMS {
            break;
        }
        if rc != ERROR_SUCCESS {
            return Err(format!("PowerEnumerate 子组失败（Win32 {rc}）"));
        }
        subgroups.push(g);
        idx += 1;
        if idx > 256 {
            break;
        }
    }

    let mut out = Vec::new();
    for sub in subgroups {
        let sub_str = win_guid_to_uuid(sub).hyphenated().to_string();
        let mut sidx = 0u32;
        loop {
            let mut setg: GUID = unsafe { std::mem::zeroed() };
            let mut sz = std::mem::size_of::<GUID>() as u32;
            let rc = unsafe {
                PowerEnumerate(
                    std::ptr::null_mut(),
                    &sg,
                    &sub,
                    ACCESS_INDIVIDUAL_SETTING,
                    sidx,
                    &mut setg as *mut GUID as *mut u8,
                    &mut sz,
                )
            };
            if rc == ERROR_NO_MORE_ITEMS {
                break;
            }
            if rc != ERROR_SUCCESS {
                break;
            }
            let mut ac = 0u32;
            let mut dc = 0u32;
            let ac_rc = unsafe { PowerReadACValueIndex(std::ptr::null_mut(), &sg, &sub, &setg, &mut ac) };
            let dc_rc = unsafe { PowerReadDCValueIndex(std::ptr::null_mut(), &sg, &sub, &setg, &mut dc) };
            if ac_rc == 0 && dc_rc == 0 {
                let set_str = win_guid_to_uuid(setg).hyphenated().to_string();
                out.push((sub_str.clone(), set_str, ac, dc));
            }
            sidx += 1;
            if sidx > 512 {
                break;
            }
        }
    }
    Ok(out)
}

#[derive(Debug, Clone)]
pub struct PowerSchemeEntry {
    pub guid: String,
    pub is_active: bool,
}

pub fn list_power_schemes() -> Vec<PowerSchemeEntry> {
    let active = read_active_power_scheme().unwrap_or_default();
    let subkeys = reg_enum_subkeys(
        RegHive::Hklm,
        r"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes",
    );
    let mut out = Vec::new();
    for k in subkeys {
        if let Ok(u) = Uuid::try_parse(&k) {
            let g = u.hyphenated().to_string();
            out.push(PowerSchemeEntry {
                is_active: g.eq_ignore_ascii_case(&active),
                guid: g,
            });
        }
    }
    if out.is_empty() && !active.is_empty() {
        out.push(PowerSchemeEntry {
            guid: active,
            is_active: true,
        });
    }
    out
}

const CP_ACP: u32 = 0;
const CP_OEMCP: u32 = 1;
const MB_ERR_INVALID_CHARS: u32 = 0x0000_0008;

fn decode_with_codepage(bytes: &[u8], code_page: u32, flags: u32) -> Option<String> {
    let len = bytes.len().min(i32::MAX as usize) as i32;
    if len == 0 {
        return Some(String::new());
    }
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

/// Decodes Windows CLI stdout/stderr bytes: prefers valid UTF-8 (stripping leading UTF-8 BOM),
/// otherwise falls back to Windows OEM code page (`CP_OEMCP`, e.g. CP936/GBK on zh-CN) and ANSI (`CP_ACP`).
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

pub fn run_hidden_command(exe: &str, args: &[&str], timeout: Duration) -> (i32, String, String) {
    let mut cmd = Command::new(exe);
    cmd.args(args)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW);
    let Ok(mut child) = cmd.spawn() else {
        return (-1, String::new(), format!("无法启动 {exe}"));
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
    let exit_code = loop {
        match child.try_wait() {
            Ok(Some(st)) => break Ok(st.code().unwrap_or(-1)),
            Ok(None) => {
                if start.elapsed() >= timeout {
                    let _ = child.kill();
                    let _ = child.wait();
                    break Err("执行超时".to_string());
                }
                std::thread::sleep(Duration::from_millis(20));
            }
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                break Err(e.to_string());
            }
        }
    };
    let stdout_bytes = out_reader
        .and_then(|h| h.join().ok())
        .unwrap_or_default();
    let stderr_bytes = err_reader
        .and_then(|h| h.join().ok())
        .unwrap_or_default();
    match exit_code {
        Ok(code) => (
            code,
            decode_oem_or_utf8(&stdout_bytes),
            decode_oem_or_utf8(&stderr_bytes),
        ),
        Err(msg) => (-1, decode_oem_or_utf8(&stdout_bytes), msg),
    }
}

#[cfg(test)]
mod soft_cpuset_tests {
    use super::*;

    #[test]
    fn cpu_set_id_map_and_self_query_work_without_hard_affinity() {
        let map = read_cpu_set_id_map();
        assert!(!map.is_empty(), "GetSystemCpuSetInformation must return logical CPU Set IDs");
        let ids = mask_to_group0_cpu_set_ids(1u64);
        assert_eq!(ids.len(), 1, "group 0 bit 0 must map to one CPU Set ID");
        let cur = get_process_cpu_set_ids(std::process::id());
        assert!(cur.is_ok(), "get_process_cpu_set_ids(self) failed: {:?}", cur.err());
    }

    #[test]
    fn h17_reg_delete_value_classification_rejects_access_denied() {
        assert_eq!(classify_reg_open_for_delete(ERROR_SUCCESS), Ok(true));
        assert_eq!(classify_reg_open_for_delete(ERROR_FILE_NOT_FOUND), Ok(false));
        assert_eq!(classify_reg_open_for_delete(ERROR_PATH_NOT_FOUND), Ok(false));
        assert!(
            classify_reg_open_for_delete(ERROR_ACCESS_DENIED).is_err(),
            "ERROR_ACCESS_DENIED must return Err, not Ok"
        );
        assert!(
            classify_reg_open_for_delete(1018).is_err(),
            "arbitrary Win32 error must return Err"
        );

        assert_eq!(classify_reg_delete_value(ERROR_SUCCESS), Ok(()));
        assert_eq!(classify_reg_delete_value(ERROR_FILE_NOT_FOUND), Ok(()));
        assert!(classify_reg_delete_value(ERROR_ACCESS_DENIED).is_err());
    }

    #[test]
    fn h18_game_power_state_bit_math_matches_csharp() {
        // System-managed auto-EcoQoS: control=0, state=1
        let auto_eco = GamePowerState { control: 0, state: 1 };
        let disabled = auto_eco.disable();
        assert_eq!(disabled, GamePowerState { control: 1, state: 0 });
        assert!(!auto_eco.same_execution(disabled));

        // Preserve bit 2 (IGNORE_TIMER_RESOLUTION) while disabling/restoring bit 0
        let with_timer = GamePowerState { control: 4, state: 4 };
        let dis_timer = with_timer.disable();
        assert_eq!(dis_timer, GamePowerState { control: 5, state: 4 });
        assert!(dis_timer.same_execution(disabled));

        let restored = dis_timer.restore(auto_eco);
        // Bit 0 returns to control=0, state=0 (masked by for_write); bit 2 stays control=1, state=1
        assert_eq!(restored, GamePowerState { control: 4, state: 4 });
        assert!(restored.same_execution(auto_eco));

        // Third-party changed bit 0 to control=1, state=1 -> no longer matches disabled
        let third_party = GamePowerState { control: 1, state: 1 };
        assert!(!third_party.same_execution(auto_eco.disable()));
    }

    #[test]
    fn h19_same_path_normalizes_slashes_extended_prefix_and_case() {
        assert!(same_path(
            r"C:/Games/DeltaForce/DeltaForceClient-Win64-Shipping.exe",
            r"c:\games\deltaforce\DeltaForceClient-Win64-Shipping.exe"
        ));
        assert!(same_path(
            r"\\?\C:\Games\DeltaForce\game.exe",
            r"C:\Games\\DeltaForce/game.exe"
        ));
        assert!(same_path(
            r"\\?\UNC\server\share\game.exe",
            r"\\SERVER\share/game.exe"
        ));
        assert!(!same_path("", r"C:\Games\game.exe"));
    }

    #[test]
    fn h19_offline_identity_unverifiable_when_start_matches_but_path_empty_or_different() {
        let ticks = 639_000_000_000_000_000i64;
        // Different start ticks -> PID reused -> GoneOrReused
        assert_eq!(
            evaluate_offline_identity(ticks, r"C:\Games\game.exe", ticks + 1, r"C:\Windows\notepad.exe"),
            OfflineIdentityMatch::GoneOrReused
        );
        // Same start ticks, empty path (QueryFullProcessImageNameW failed) -> Unverifiable, NOT GoneOrReused
        assert!(matches!(
            evaluate_offline_identity(ticks, r"C:\Games\game.exe", ticks, ""),
            OfflineIdentityMatch::Unverifiable(_)
        ));
        // Same start ticks, different path -> Unverifiable, NOT GoneOrReused
        assert!(matches!(
            evaluate_offline_identity(ticks, r"C:\Games\game.exe", ticks, r"C:\Other\other.exe"),
            OfflineIdentityMatch::Unverifiable(_)
        ));
        // Same start ticks, slash-variant path -> Matched
        assert_eq!(
            evaluate_offline_identity(ticks, r"C:\Games\game.exe", ticks, "c:/Games/game.exe"),
            OfflineIdentityMatch::Matched
        );
    }

    #[test]
    fn h19_offline_conflict_check_detects_third_party_changes() {
        // IDs (Windows 10)
        assert_eq!(
            evaluate_offline_conflict(&[256u32, 257], &[256, 257], &[258, 259]),
            OfflineConflictCheck::AlreadyOriginal
        );
        assert_eq!(
            evaluate_offline_conflict(&[258u32, 259], &[256, 257], &[258, 259]),
            OfflineConflictCheck::RestoreToOriginal
        );
        assert_eq!(
            evaluate_offline_conflict(&[260u32, 261], &[256, 257], &[258, 259]),
            OfflineConflictCheck::ThirdPartyModified
        );
        // Masks (Windows 11)
        assert_eq!(
            evaluate_offline_conflict(&[(0u16, 0xF0u64)], &[(0, 0xFF)], &[(0, 0x0F)]),
            OfflineConflictCheck::ThirdPartyModified
        );
    }

    #[test]
    fn m31_decode_oem_or_utf8_decodes_utf8_bom_and_cp936() {
        assert_eq!(decode_oem_or_utf8("电源方案: 高性能".as_bytes()), "电源方案: 高性能");
        let mut with_bom = vec![0xEF, 0xBB, 0xBF];
        with_bom.extend_from_slice("卓越性能".as_bytes());
        assert_eq!(decode_oem_or_utf8(&with_bom), "卓越性能");

        // GBK/CP936 bytes for "已禁用"
        let gbk_bytes = [0xD2u8, 0xD1, 0xBD, 0xFB, 0xD3, 0xC3];
        let decoded = decode_oem_or_utf8(&gbk_bytes);
        assert!(!decoded.is_empty());
        assert!(
            !decoded.contains('\u{FFFD}'),
            "OEM/CP936 decoding must not produce UTF-8 replacement mojibake: {decoded:?}"
        );
    }
}
