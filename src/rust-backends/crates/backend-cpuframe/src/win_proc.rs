use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Command, Stdio};
use std::sync::OnceLock;
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{
    CloseHandle, LocalFree, ERROR_SUCCESS, FILETIME, HANDLE, INVALID_HANDLE_VALUE, MAX_PATH,
    SYSTEMTIME,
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
    PROCESS_POWER_THROTTLING_STATE, PROCESS_QUERY_INFORMATION, PROCESS_QUERY_LIMITED_INFORMATION,
    PROCESS_SET_INFORMATION, PROCESS_TERMINATE,
};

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

pub fn same_path(a: &str, b: &str) -> bool {
    if a.is_empty() && b.is_empty() {
        return true;
    }
    let na = a.trim().trim_end_matches(['\\', '/']);
    let nb = b.trim().trim_end_matches(['\\', '/']);
    na.eq_ignore_ascii_case(nb)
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
pub fn read_cpu_set_id_map() -> &'static [(u16, u8, u32)] {
    static MAP: OnceLock<Vec<(u16, u8, u32)>> = OnceLock::new();
    MAP.get_or_init(|| {
        let mut len: u32 = 0;
        unsafe {
            GetSystemCpuSetInformation(std::ptr::null_mut(), 0, &mut len, std::ptr::null_mut(), 0);
        }
        if len == 0 || len > 16 * 1024 * 1024 {
            return Vec::new();
        }
        let mut buf = vec![0u8; len as usize];
        if unsafe {
            GetSystemCpuSetInformation(buf.as_mut_ptr(), len, &mut len, std::ptr::null_mut(), 0)
        } == 0
        {
            return Vec::new();
        }
        buf.truncate(len as usize);
        let mut out = Vec::new();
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
        out
    })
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
    if ok == 0 && unsafe { GetLastError() } != 122 {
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

/// Apply soft core-pinning (Windows CPU Sets) after verifying process identity. Returns original CPU Set IDs.
pub fn set_process_cpu_sets_verified(id: &ProcIdentity, mask: u64) -> Result<Vec<u32>, String> {
    let target_ids = mask_to_group0_cpu_set_ids(mask);
    if target_ids.is_empty() {
        return Err("目标软锁核掩码未匹配到有效 CPU 集合核心".to_string());
    }
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_INFORMATION | PROCESS_SET_INFORMATION,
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
        if orig != target_ids
            && unsafe { SetProcessDefaultCpuSets(h, target_ids.as_ptr(), target_ids.len() as u32) }
                == 0
        {
            return Err(format!(
                "SetProcessDefaultCpuSets 失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(orig)
    })();
    unsafe { CloseHandle(h) };
    res
}

pub fn restore_process_cpu_sets_verified(id: &ProcIdentity, orig_ids: &[u32]) -> Result<(), String> {
    let h = unsafe {
        OpenProcess(
            PROCESS_QUERY_INFORMATION | PROCESS_SET_INFORMATION,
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
        Ok(())
    })();
    unsafe { CloseHandle(h) };
    res
}

pub fn clear_process_default_cpu_sets(pid: u32) -> Result<(), String> {
    let h = unsafe { OpenProcess(PROCESS_SET_INFORMATION, 0, pid) };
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

pub fn read_write_power_throttling(
    id: &ProcIdentity,
    mutate: impl FnOnce(u32, u32) -> Option<(u32, u32)>,
) -> Result<(u32, u32, u32, u32), String> {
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
    let res = (|| {
        let cur_id = query_process_identity_handle(h, id.pid)
            .ok_or_else(|| "进程已退出或身份变化，未写入".to_string())?;
        if cur_id.start_time_utc_ticks != id.start_time_utc_ticks
            || (!id.executable_path.is_empty()
                && !same_path(&cur_id.executable_path, &id.executable_path))
        {
            return Err("进程已退出或身份变化，未写入".to_string());
        }
        let mut st = PROCESS_POWER_THROTTLING_STATE {
            Version: 1,
            ControlMask: 0,
            StateMask: 0,
        };
        let sz = std::mem::size_of::<PROCESS_POWER_THROTTLING_STATE>() as u32;
        if unsafe { GetProcessInformation(h, ProcessPowerThrottling, &mut st as *mut _ as *mut _, sz) } == 0 {
            return Err(format!(
                "读取进程节能状态失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        let orig_c = st.ControlMask;
        let orig_s = st.StateMask;
        if let Some((new_c, new_s)) = mutate(orig_c, orig_s) {
            let mut wr = PROCESS_POWER_THROTTLING_STATE {
                Version: 1,
                ControlMask: new_c,
                StateMask: new_s & new_c,
            };
            if unsafe { SetProcessInformation(h, ProcessPowerThrottling, &mut wr as *mut _ as *mut _, sz) } == 0 {
                return Err(format!(
                    "写入进程节能状态失败：{}",
                    std::io::Error::last_os_error()
                ));
            }
            let mut verify = PROCESS_POWER_THROTTLING_STATE {
                Version: 1,
                ControlMask: 0,
                StateMask: 0,
            };
            if unsafe { GetProcessInformation(h, ProcessPowerThrottling, &mut verify as *mut _ as *mut _, sz) } == 0 {
                return Err("回读进程节能状态失败".to_string());
            }
            return Ok((orig_c, orig_s, verify.ControlMask, verify.StateMask));
        }
        Ok((orig_c, orig_s, orig_c, orig_s))
    })();
    unsafe { CloseHandle(h) };
    res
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
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return None;
    }
    let wval = to_wide_null(value);
    let mut ty = 0u32;
    let mut data = 0u32;
    let mut len = 4u32;
    let rc = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, &mut data as *mut u32 as *mut u8, &mut len) };
    unsafe { RegCloseKey(hkey) };
    if rc == ERROR_SUCCESS && ty == REG_DWORD { Some(data) } else { None }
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

pub fn reg_delete_value(hive: RegHive, subkey: &str, value: &str) -> Result<(), String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_WRITE | KEY_WOW64_64KEY, &mut hkey) };
    if rc != ERROR_SUCCESS {
        return Ok(());
    }
    let wval = to_wide_null(value);
    let drc = unsafe { RegDeleteValueW(hkey, wval.as_ptr()) };
    unsafe { RegCloseKey(hkey) };
    if drc == ERROR_SUCCESS || drc == 2 { Ok(()) } else { Err(format!("删除注册表值失败（{drc}）")) }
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
            String::from_utf8_lossy(&stdout_bytes).into_owned(),
            String::from_utf8_lossy(&stderr_bytes).into_owned(),
        ),
        Err(msg) => (-1, String::from_utf8_lossy(&stdout_bytes).into_owned(), msg),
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
}
