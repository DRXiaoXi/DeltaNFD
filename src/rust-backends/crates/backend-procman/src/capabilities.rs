use crate::topology::{
    cpu_set_id_map, cpu_set_masks_supported, system_group_masks, win11_cpu_set_masks_supported,
    ProcmanGroupMask,
};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::c_void;
use std::path::Path;
use windows_sys::Win32::Foundation::{
    CloseHandle, ERROR_ACCESS_DENIED, ERROR_FILE_NOT_FOUND, ERROR_INVALID_PARAMETER, ERROR_SUCCESS,
    FILETIME, HANDLE, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
    HKEY, HKEY_CURRENT_USER, KEY_READ, KEY_WRITE, REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    GetExitCodeProcess, GetPriorityClass, GetProcessTimes, OpenProcess, QueryFullProcessImageNameW,
    SetPriorityClass, PROCESS_QUERY_LIMITED_INFORMATION,
};

const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
pub const ACCESS_READ: u32 = 0x1400; // QUERY_INFORMATION | QUERY_LIMITED_INFORMATION
pub const ACCESS_WRITE: u32 = 0x3700;
const ACCESS_CPU_SET_READ: u32 = 0x1000; // PROCESS_QUERY_LIMITED_INFORMATION
pub const ACCESS_CPU_SET_WRITE: u32 = 0x3000; // PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION
const PROCESS_IO_PRIORITY_CLASS: i32 = 0x21;
const GPU_PREF_KEY: &str = r"SOFTWARE\Microsoft\DirectX\UserGpuPreferences";

pub const CAP_PRIORITY: &str = "priority";
pub const CAP_AFFINITY: &str = "affinity";
pub const CAP_CPU_SET: &str = "cpuSet";
pub const CAP_MEMORY_PRIORITY: &str = "memoryPriority";
pub const CAP_GPU_PRIORITY: &str = "gpuPriority";
pub const CAP_IO_PRIORITY: &str = "ioPriority";
pub const CAP_GPU_PREFERENCE: &str = "gpuPreference";
pub const CAP_ECO_QOS: &str = "ecoQos";
pub const CAP_PRIORITY_BOOST: &str = "priorityBoost";

pub const ACE_REASON: &str = "反作弊 (ACE) 相关进程受保护，禁止对其进行进程控制修改。";

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct ProcessIdentityArgs {
    #[serde(default)]
    pub pid: i32,
    #[serde(default)]
    pub start_time_utc_ticks: i64,
    #[serde(default)]
    pub executable_path: String,
}

#[derive(Debug, Clone)]
pub struct CapResult {
    pub ok: bool,
    pub value: Option<String>,
    pub error: String,
}

impl CapResult {
    pub fn ok(value: impl Into<String>) -> Self {
        Self {
            ok: true,
            value: Some(value.into()),
            error: String::new(),
        }
    }
    pub fn err(error: impl Into<String>) -> Self {
        Self {
            ok: false,
            value: None,
            error: error.into(),
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct GroupAffinity {
    mask: usize,
    group: u16,
    reserved: [u16; 3],
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ProcessPowerThrottlingState {
    version: u32,
    control_mask: u32,
    state_mask: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetProcessPriorityBoost(process: HANDLE, disable_boost: *mut i32) -> i32;
    fn SetProcessPriorityBoost(process: HANDLE, disable_boost: i32) -> i32;
    fn GetProcessAffinityMask(
        process: HANDLE,
        process_affinity_mask: *mut usize,
        system_affinity_mask: *mut usize,
    ) -> i32;
    fn SetProcessAffinityMask(process: HANDLE, process_affinity_mask: usize) -> i32;
    fn GetProcessGroupAffinity(
        process: HANDLE,
        group_count: *mut u16,
        group_array: *mut u16,
    ) -> i32;
    fn GetProcessInformation(
        process: HANDLE,
        info_class: i32,
        info: *mut c_void,
        info_size: u32,
    ) -> i32;
    fn SetProcessInformation(
        process: HANDLE,
        info_class: i32,
        info: *const c_void,
        info_size: u32,
    ) -> i32;
    fn GetModuleHandleW(module_name: *const u16) -> isize;
    fn GetProcAddress(module: isize, proc_name: *const u8) -> *const c_void;
    fn GetLastError() -> u32;
}

#[link(name = "ntdll")]
extern "system" {
    fn NtQueryInformationProcess(
        process: HANDLE,
        info_class: i32,
        info: *mut i32,
        info_len: i32,
        return_len: *mut i32,
    ) -> i32;
    fn NtSetInformationProcess(
        process: HANDLE,
        info_class: i32,
        info: *const i32,
        info_len: i32,
    ) -> i32;
}

#[link(name = "gdi32")]
extern "system" {
    fn D3DKMTGetProcessSchedulingPriorityClass(process: HANDLE, priority: *mut i32) -> i32;
    fn D3DKMTSetProcessSchedulingPriorityClass(process: HANDLE, priority: i32) -> i32;
}

#[link(name = "user32")]
extern "system" {
    fn GetForegroundWindow() -> isize;
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
}

pub struct OwnedHandle(pub HANDLE);
impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

pub fn filetime_to_dotnet_ticks(ft: FILETIME) -> i64 {
    let raw = ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64);
    (raw as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS)
}

pub fn open_process_with_err(pid: i32, access: u32) -> Result<OwnedHandle, u32> {
    if pid <= 0 {
        return Err(ERROR_INVALID_PARAMETER);
    }
    let h = unsafe { OpenProcess(access, 0, pid as u32) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        Err(unsafe { GetLastError() })
    } else {
        Ok(OwnedHandle(h))
    }
}

pub fn open_process(pid: i32, access: u32) -> Option<OwnedHandle> {
    open_process_with_err(pid, access).ok()
}

pub fn can_open_write(pid: i32) -> bool {
    open_process(pid, ACCESS_WRITE).is_some()
}

pub fn can_open_cpu_set_write(pid: i32) -> bool {
    open_process(pid, ACCESS_CPU_SET_WRITE).is_some()
}

fn same_process_path(a: &str, b: &str) -> bool {
    let norm = |s: &str| s.trim().replace('/', "\\");
    norm(a).eq_ignore_ascii_case(&norm(b))
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ProcessIdentityCheck {
    Match(ProcessIdentityArgs),
    ExitedOrReused,
    Inaccessible(u32),
}

pub fn query_process_path(handle: HANDLE) -> Option<String> {
    let mut buf = vec![0u16; 4096];
    let mut len = buf.len() as u32;
    let ok = unsafe { QueryFullProcessImageNameW(handle, 0, buf.as_mut_ptr(), &mut len) };
    if ok == 0 || len == 0 {
        return None;
    }
    Some(String::from_utf16_lossy(&buf[..len as usize]))
}

pub fn verify_handle_identity(
    handle: HANDLE,
    expected: &ProcessIdentityArgs,
) -> ProcessIdentityCheck {
    if expected.pid <= 0 || expected.start_time_utc_ticks <= 0 || expected.executable_path.is_empty()
    {
        return ProcessIdentityCheck::ExitedOrReused;
    }
    let mut exit_code: u32 = 0;
    if unsafe { GetExitCodeProcess(handle, &mut exit_code) } == 0 {
        return ProcessIdentityCheck::Inaccessible(unsafe { GetLastError() });
    }
    if exit_code != 259 {
        return ProcessIdentityCheck::ExitedOrReused;
    }
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut exit = creation;
    let mut kernel = creation;
    let mut user = creation;
    if unsafe { GetProcessTimes(handle, &mut creation, &mut exit, &mut kernel, &mut user) } == 0 {
        return ProcessIdentityCheck::Inaccessible(unsafe { GetLastError() });
    }
    let ticks = filetime_to_dotnet_ticks(creation);
    if ticks != expected.start_time_utc_ticks {
        return ProcessIdentityCheck::ExitedOrReused;
    }
    match query_process_path(handle) {
        Some(path) if !path.is_empty() => {
            if same_process_path(&path, &expected.executable_path) {
                ProcessIdentityCheck::Match(ProcessIdentityArgs {
                    pid: expected.pid,
                    start_time_utc_ticks: ticks,
                    executable_path: path,
                })
            } else {
                ProcessIdentityCheck::ExitedOrReused
            }
        }
        _ => ProcessIdentityCheck::Inaccessible(unsafe { GetLastError() }),
    }
}

pub fn check_identity(id: &ProcessIdentityArgs) -> ProcessIdentityCheck {
    if id.pid <= 0 || id.start_time_utc_ticks <= 0 || id.executable_path.is_empty() {
        return ProcessIdentityCheck::ExitedOrReused;
    }
    match open_process_with_err(id.pid, PROCESS_QUERY_LIMITED_INFORMATION) {
        Ok(h) => verify_handle_identity(h.0, id),
        Err(ERROR_ACCESS_DENIED) => ProcessIdentityCheck::Inaccessible(ERROR_ACCESS_DENIED),
        Err(ERROR_INVALID_PARAMETER) => ProcessIdentityCheck::ExitedOrReused,
        Err(err) => {
            if enumerate_pids().contains(&id.pid) {
                ProcessIdentityCheck::Inaccessible(err)
            } else {
                ProcessIdentityCheck::ExitedOrReused
            }
        }
    }
}

pub fn open_pinned_process(id: &ProcessIdentityArgs, access: u32) -> Result<OwnedHandle, String> {
    let h = open_process_with_err(id.pid, access | PROCESS_QUERY_LIMITED_INFORMATION).map_err(
        |err| {
            if err == ERROR_ACCESS_DENIED {
                "打开进程失败：权限不足（ERROR_ACCESS_DENIED）。".to_string()
            } else {
                format!("打开进程失败（Win32 错误 {err}，进程可能已退出）。")
            }
        },
    )?;
    match verify_handle_identity(h.0, id) {
        ProcessIdentityCheck::Match(_) => Ok(h),
        ProcessIdentityCheck::ExitedOrReused => {
            Err("进程身份复核失败（已退出/PID 复用/路径不符），已拒绝修改。".to_string())
        }
        ProcessIdentityCheck::Inaccessible(err) => {
            Err(format!("无法确认进程身份（Win32 错误 {err}），已拒绝修改。"))
        }
    }
}

pub fn try_identify(pid: i32) -> Option<ProcessIdentityArgs> {
    let h = open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION)?;
    let mut exit_code: u32 = 0;
    if unsafe { GetExitCodeProcess(h.0, &mut exit_code) } == 0 || exit_code != 259 {
        return None;
    }
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut exit = creation;
    let mut kernel = creation;
    let mut user = creation;
    if unsafe { GetProcessTimes(h.0, &mut creation, &mut exit, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let path = query_process_path(h.0)?;
    if path.is_empty() {
        return None;
    }
    Some(ProcessIdentityArgs {
        pid,
        start_time_utc_ticks: filetime_to_dotnet_ticks(creation),
        executable_path: path,
    })
}

pub fn verify_identity(id: &ProcessIdentityArgs) -> bool {
    matches!(check_identity(id), ProcessIdentityCheck::Match(_))
}

pub fn read_working_set_bytes(pid: i32) -> Option<u64> {
    let h = open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION)?;
    let mut counters: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
    counters.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
    if unsafe { K32GetProcessMemoryInfo(h.0, &mut counters, counters.cb) } != 0 {
        Some(counters.WorkingSetSize as u64)
    } else {
        None
    }
}

pub fn enumerate_pids() -> Vec<i32> {
    let mut pids = Vec::new();
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return pids;
    }
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    if unsafe { Process32FirstW(snap, &mut entry) } != 0 {
        loop {
            if entry.th32ProcessID > 0 {
                pids.push(entry.th32ProcessID as i32);
            }
            if unsafe { Process32NextW(snap, &mut entry) } == 0 {
                break;
            }
        }
    }
    unsafe {
        CloseHandle(snap);
    }
    pids
}

pub fn foreground_pid() -> i32 {
    unsafe {
        let hwnd = GetForegroundWindow();
        if hwnd == 0 {
            return 0;
        }
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut pid);
        pid as i32
    }
}

pub fn is_ace_protected(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    let file_name = Path::new(&lower)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    lower.contains("\\anticheatexpert\\")
        || matches!(
            file_name,
            "sguard64.exe"
                | "sguardsvc64.exe"
                | "sguardupdate64.exe"
                | "acetray.exe"
                | "ace-tray.exe"
                | "ace-guard.exe"
                | "ace-service64.exe"
        )
        || file_name.starts_with("ace-")
}

pub fn is_protected_path(path: &str) -> bool {
    if is_ace_protected(path) {
        return true;
    }
    let lower = path.to_ascii_lowercase();
    let file_name = Path::new(&lower)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    matches!(
        file_name,
        "csrss.exe"
            | "smss.exe"
            | "wininit.exe"
            | "winlogon.exe"
            | "services.exe"
            | "lsass.exe"
            | "lsaiso.exe"
            | "svchost.exe"
            | "dwm.exe"
            | "system"
            | "registry"
            | "memory compression"
            | "msmpeng.exe"
            | "nissrv.exe"
            | "securityhealthservice.exe"
            | "audiodg.exe"
            | "fontdrvhost.exe"
            | "sihost.exe"
            | "ctfmon.exe"
    )
}

pub fn priority_class_name(raw: u32) -> &'static str {
    match raw {
        0x0000_0040 => "Idle",
        0x0000_4000 => "BelowNormal",
        0x0000_0020 => "Normal",
        0x0000_8000 => "AboveNormal",
        0x0000_0080 => "High",
        0x0000_0100 => "RealTime",
        _ => "Normal",
    }
}

pub fn parse_priority_class(name: &str) -> Option<u32> {
    match name.trim() {
        "Idle" => Some(0x0000_0040),
        "BelowNormal" => Some(0x0000_4000),
        "Normal" => Some(0x0000_0020),
        "AboveNormal" => Some(0x0000_8000),
        "High" => Some(0x0000_0080),
        _ => None,
    }
}

/// Restoration-only parser: allows restoring a process whose original priority before DeltaNFD
/// touched it was already RealTime, while keeping RealTime blocked for all new set/rule requests.
pub fn parse_priority_class_for_restore(name: &str) -> Option<u32> {
    match name.trim() {
        "RealTime" => Some(0x0000_0100),
        other => parse_priority_class(other),
    }
}

pub fn read_priority(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("读取优先级失败：无法打开进程。");
    };
    let val = unsafe { GetPriorityClass(h.0) };
    if val == 0 {
        CapResult::err(format!("读取优先级失败：{}", unsafe { GetLastError() }))
    } else {
        CapResult::ok(priority_class_name(val))
    }
}

pub fn set_priority_pinned(id: &ProcessIdentityArgs, raw_class: u32) -> CapResult {
    if raw_class == 0x0000_0100 {
        return CapResult::err("不允许设置实时（RealTime）优先级。");
    }
    set_priority_for_restore_pinned(id, raw_class)
}

pub fn set_priority_for_restore_pinned(id: &ProcessIdentityArgs, raw_class: u32) -> CapResult {
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(format!("设置优先级失败：{e}")),
    };
    set_priority_on_handle(h.0, raw_class)
}

fn set_priority_on_handle(handle: HANDLE, raw_class: u32) -> CapResult {
    if unsafe { SetPriorityClass(handle, raw_class) } == 0 {
        return CapResult::err(format!("设置优先级失败：{}", unsafe { GetLastError() }));
    }
    let actual = unsafe { GetPriorityClass(handle) };
    if actual == raw_class {
        CapResult::ok(priority_class_name(actual))
    } else {
        CapResult::err(format!(
            "回读不一致：请求 {}，实际 {}。",
            priority_class_name(raw_class),
            priority_class_name(actual)
        ))
    }
}

pub fn read_priority_boost(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    read_priority_boost_on_handle(h.0)
}

fn read_priority_boost_on_handle(handle: HANDLE) -> CapResult {
    let mut disable_boost: i32 = 0;
    if unsafe { GetProcessPriorityBoost(handle, &mut disable_boost) } != 0 {
        let enabled = disable_boost == 0;
        CapResult::ok(if enabled { "True" } else { "False" })
    } else {
        CapResult::err(format!(
            "读取动态优先级提升失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ))
    }
}

pub fn set_priority_boost_pinned(id: &ProcessIdentityArgs, enable_boost: bool) -> CapResult {
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(e),
    };
    set_priority_boost_on_handle(h.0, enable_boost)
}

fn set_priority_boost_on_handle(handle: HANDLE, enable_boost: bool) -> CapResult {
    if unsafe { SetProcessPriorityBoost(handle, if enable_boost { 0 } else { 1 }) } == 0 {
        return CapResult::err(format!(
            "设置动态优先级提升失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ));
    }
    let verify = read_priority_boost_on_handle(handle);
    let expected = if enable_boost { "True" } else { "False" };
    if verify.ok && verify.value.as_deref() == Some(expected) {
        verify
    } else {
        CapResult::err("回读不一致，动态优先级提升未确认生效。")
    }
}

pub fn read_affinity(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    read_affinity_on_handle(h.0)
}

fn read_affinity_on_handle(handle: HANDLE) -> CapResult {
    let mut groups = [0u16; 16];
    let mut count = groups.len() as u16;
    if unsafe { GetProcessGroupAffinity(handle, &mut count, groups.as_mut_ptr()) } == 0
        || count == 0
    {
        return CapResult::err(format!("读取处理器组失败：{}", unsafe { GetLastError() }));
    }
    let mut proc_mask: usize = 0;
    let mut sys_mask: usize = 0;
    if unsafe { GetProcessAffinityMask(handle, &mut proc_mask, &mut sys_mask) } == 0 {
        return CapResult::err(format!(
            "读取亲和性掩码失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ));
    }
    if count != 1 || proc_mask == 0 {
        return CapResult::err("多组硬亲和性无法完整回读/还原，请使用多组 CPU 集合。");
    }
    CapResult::ok(format!("g{}:0x{:X}", groups[0], proc_mask as u64))
}

pub fn set_affinity_pinned(id: &ProcessIdentityArgs, masks: &[ProcmanGroupMask]) -> CapResult {
    if masks.is_empty() {
        return clear_affinity_pinned(id);
    }
    if masks.len() != 1 {
        return CapResult::err("硬亲和性仅开放当前单处理器组；跨组请使用 CPU 集合。");
    }
    if masks[0].mask == 0 {
        return CapResult::err("亲和性掩码不能包含 0。");
    }
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(e),
    };
    set_affinity_on_handle(h.0, masks)
}

fn set_affinity_on_handle(handle: HANDLE, masks: &[ProcmanGroupMask]) -> CapResult {
    let current = read_affinity_on_handle(handle);
    let prefix = format!("g{}:", masks[0].group);
    if !current.ok || !current.value.as_deref().unwrap_or("").starts_with(&prefix) {
        return CapResult::err("目标组与当前组不同或无法读取，未修改。");
    }
    let desired = format!("g{}:0x{:X}", masks[0].group, masks[0].mask);
    if current.value.as_deref() == Some(desired.as_str()) {
        return current;
    }
    if unsafe { SetProcessAffinityMask(handle, masks[0].mask as usize) } == 0 {
        return CapResult::err(format!(
            "设置组 {} 亲和性失败：Win32 错误 {}",
            masks[0].group,
            unsafe { GetLastError() }
        ));
    }
    let mut actual: usize = 0;
    let mut sys: usize = 0;
    if unsafe { GetProcessAffinityMask(handle, &mut actual, &mut sys) } == 0 || actual == 0 {
        return CapResult::err("回读亲和性失败。");
    }
    let actual_str = format!("g{}:0x{:X}", masks[0].group, actual as u64);
    if actual_str == desired {
        CapResult::ok(actual_str)
    } else {
        CapResult::err(format!("回读不一致：请求 {desired}，实际 {actual_str}。"))
    }
}

pub fn clear_affinity_pinned(id: &ProcessIdentityArgs) -> CapResult {
    let system = system_group_masks();
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(e),
    };
    let original = read_affinity_on_handle(h.0);
    if !original.ok {
        return original;
    }
    let val = original.value.as_deref().unwrap_or("");
    let matching: Vec<ProcmanGroupMask> = system
        .into_iter()
        .filter(|g| val.starts_with(&format!("g{}:", g.group)))
        .collect();
    if matching.is_empty() {
        return CapResult::err("读取系统处理器组失败。");
    }
    set_affinity_on_handle(h.0, &matching)
}

pub fn read_cpu_set(pid: i32) -> CapResult {
    if !cpu_set_masks_supported() {
        return CapResult::err("当前系统不支持 CPU 软锁核（CPU Sets）。");
    }
    let Some(h) = open_process(pid, ACCESS_CPU_SET_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    read_cpu_set_on_handle(h.0)
}

fn read_cpu_set_on_handle(handle: HANDLE) -> CapResult {
    if win11_cpu_set_masks_supported() {
        type GetMasksFn = unsafe extern "system" fn(HANDLE, *mut GroupAffinity, u16, *mut u16) -> i32;
        let func: Option<GetMasksFn> = unsafe {
            let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
            let m = GetModuleHandleW(name.as_ptr());
            let p = GetProcAddress(m, b"GetProcessDefaultCpuSetMasks\0".as_ptr());
            if p.is_null() { None } else { Some(std::mem::transmute(p)) }
        };
        if let Some(get_masks) = func {
            let mut required: u16 = 0;
            let ok = unsafe { get_masks(handle, std::ptr::null_mut(), 0, &mut required) };
            if ok == 0 && unsafe { GetLastError() } != 122 {
                return CapResult::err(format!(
                    "读取 CPU 集合失败：Win32 错误 {}",
                    unsafe { GetLastError() }
                ));
            }
            if required == 0 {
                return CapResult::ok("(系统默认)");
            }
            if required > 64 {
                return CapResult::err("CPU 集合组数异常（>64）。");
            }
            let mut buf = vec![GroupAffinity::default(); required as usize];
            let mut written: u16 = 0;
            if unsafe { get_masks(handle, buf.as_mut_ptr(), required, &mut written) } == 0
                || written == 0
            {
                return CapResult::err("读取 CPU 集合组掩码失败。");
            }
            buf.truncate(written as usize);
            buf.sort_by_key(|m| m.group);
            let formatted: Vec<String> = buf
                .iter()
                .map(|m| format!("g{}:0x{:X}", m.group, m.mask as u64))
                .collect();
            return CapResult::ok(formatted.join(";"));
        }
    }

    // Universal Windows 10 1809+ fallback via GetProcessDefaultCpuSets (ID-based)
    type GetIdsFn = unsafe extern "system" fn(HANDLE, *mut u32, u32, *mut u32) -> i32;
    let func: Option<GetIdsFn> = unsafe {
        let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
        let m = GetModuleHandleW(name.as_ptr());
        let p = GetProcAddress(m, b"GetProcessDefaultCpuSets\0".as_ptr());
        if p.is_null() { None } else { Some(std::mem::transmute(p)) }
    };
    let Some(get_ids) = func else {
        return CapResult::err("当前系统不支持 CPU 软锁核（CPU Sets）。");
    };
    let mut required: u32 = 0;
    let ok = unsafe { get_ids(handle, std::ptr::null_mut(), 0, &mut required) };
    if ok == 0 && unsafe { GetLastError() } != 122 {
        return CapResult::err(format!(
            "读取 CPU 集合失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ));
    }
    if required == 0 {
        return CapResult::ok("(系统默认)");
    }
    if required > 4096 {
        return CapResult::err("CPU 集合 ID 数量异常（>4096）。");
    }
    let mut ids = vec![0u32; required as usize];
    let mut written: u32 = 0;
    if unsafe { get_ids(handle, ids.as_mut_ptr(), required, &mut written) } == 0 {
        return CapResult::err("读取 CPU 集合 ID 失败。");
    }
    ids.truncate(written as usize);
    if ids.is_empty() {
        return CapResult::ok("(系统默认)");
    }
    let id_map = cpu_set_id_map();
    let mut by_group: BTreeMap<u16, u64> = BTreeMap::new();
    for id in ids {
        if let Some(&(grp, lp, _)) = id_map.iter().find(|&&(_, _, cid)| cid == id) {
            if lp < 64 {
                *by_group.entry(grp).or_insert(0) |= 1u64 << (lp as u32);
            }
        }
    }
    if by_group.is_empty() {
        return CapResult::err("无法将 CPU 集合 ID 映射到逻辑处理器组掩码。");
    }
    let formatted: Vec<String> = by_group
        .into_iter()
        .map(|(g, m)| format!("g{g}:0x{m:X}"))
        .collect();
    CapResult::ok(formatted.join(";"))
}

pub fn set_cpu_set_pinned(id: &ProcessIdentityArgs, masks: &[ProcmanGroupMask]) -> CapResult {
    if !cpu_set_masks_supported() {
        return CapResult::err("当前系统不支持 CPU 软锁核（CPU Sets）。");
    }
    if masks.len() > 64 {
        return CapResult::err("CPU 集合组数异常。");
    }
    if masks.iter().any(|m| m.mask == 0) {
        return CapResult::err("CPU 集合掩码不能包含 0。");
    }
    let uniq: BTreeSet<u16> = masks.iter().map(|m| m.group).collect();
    if uniq.len() != masks.len() {
        return CapResult::err("CPU 集合存在重复的处理器组。");
    }
    let sys = system_group_masks();
    for m in masks {
        if !sys
            .iter()
            .any(|g| g.group == m.group && (m.mask & !g.mask) == 0)
        {
            return CapResult::err("CPU 集合包含不存在的组/逻辑处理器。");
        }
    }
    let h = match open_pinned_process(id, ACCESS_CPU_SET_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(e),
    };
    let mut sorted: Vec<ProcmanGroupMask> = masks.to_vec();
    sorted.sort_by_key(|m| m.group);

    let mut applied_via_masks = false;
    if win11_cpu_set_masks_supported() {
        type SetMasksFn = unsafe extern "system" fn(HANDLE, *const GroupAffinity, u16) -> i32;
        let func: Option<SetMasksFn> = unsafe {
            let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
            let m = GetModuleHandleW(name.as_ptr());
            let p = GetProcAddress(m, b"SetProcessDefaultCpuSetMasks\0".as_ptr());
            if p.is_null() { None } else { Some(std::mem::transmute(p)) }
        };
        if let Some(set_masks) = func {
            let native: Vec<GroupAffinity> = sorted
                .iter()
                .map(|m| GroupAffinity {
                    mask: m.mask as usize,
                    group: m.group,
                    reserved: [0; 3],
                })
                .collect();
            let ptr = if native.is_empty() {
                std::ptr::null()
            } else {
                native.as_ptr()
            };
            if unsafe { set_masks(h.0, ptr, native.len() as u16) } == 0 {
                return CapResult::err(format!(
                    "设置 CPU 集合失败：Win32 错误 {}",
                    unsafe { GetLastError() }
                ));
            }
            applied_via_masks = true;
        }
    }

    if !applied_via_masks {
        type SetIdsFn = unsafe extern "system" fn(HANDLE, *const u32, u32) -> i32;
        let func: Option<SetIdsFn> = unsafe {
            let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
            let m = GetModuleHandleW(name.as_ptr());
            let p = GetProcAddress(m, b"SetProcessDefaultCpuSets\0".as_ptr());
            if p.is_null() { None } else { Some(std::mem::transmute(p)) }
        };
        let Some(set_ids) = func else {
            return CapResult::err("当前系统不支持 CPU 软锁核（CPU Sets）。");
        };
        let mut ids: Vec<u32> = Vec::new();
        if !sorted.is_empty() {
            let id_map = cpu_set_id_map();
            for m in &sorted {
                for lp in 0..64u8 {
                    if (m.mask & (1u64 << (lp as u32))) != 0 {
                        if let Some(&(_, _, cid)) =
                            id_map.iter().find(|&&(g, idx, _)| g == m.group && idx == lp)
                        {
                            ids.push(cid);
                        }
                    }
                }
            }
            if ids.is_empty() {
                return CapResult::err("未能在系统 CPU 集合表中找到所选逻辑核心。");
            }
        }
        let ptr = if ids.is_empty() {
            std::ptr::null()
        } else {
            ids.as_ptr()
        };
        if unsafe { set_ids(h.0, ptr, ids.len() as u32) } == 0 {
            return CapResult::err(format!(
                "设置 CPU 软锁核（CPU Sets）失败：Win32 错误 {}",
                unsafe { GetLastError() }
            ));
        }
    }

    let verify = read_cpu_set_on_handle(h.0);
    let expected = if sorted.is_empty() {
        "(系统默认)".to_string()
    } else {
        sorted
            .iter()
            .map(|m| format!("g{}:0x{:X}", m.group, m.mask))
            .collect::<Vec<_>>()
            .join(";")
    };
    if verify.ok && verify.value.as_deref() == Some(expected.as_str()) {
        verify
    } else {
        CapResult::err(format!(
            "回读不一致：请求 {expected}，实际 {}。",
            verify.value.as_deref().unwrap_or("未知")
        ))
    }
}

pub fn read_eco_qos(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    read_eco_qos_on_handle(h.0)
}

fn read_eco_qos_on_handle(handle: HANDLE) -> CapResult {
    let mut state = ProcessPowerThrottlingState {
        version: 1,
        control_mask: 0,
        state_mask: 0,
    };
    if unsafe {
        GetProcessInformation(
            handle,
            4,
            &mut state as *mut _ as *mut c_void,
            std::mem::size_of::<ProcessPowerThrottlingState>() as u32,
        )
    } != 0
    {
        CapResult::ok(format!("eco:{}:{}", state.control_mask, state.state_mask))
    } else {
        CapResult::err(format!("读取 EcoQoS 失败：{}", unsafe { GetLastError() }))
    }
}

pub fn parse_eco_qos(raw: &str) -> Option<(u32, u32)> {
    let parts: Vec<&str> = raw.split(':').collect();
    if parts.len() == 3 && parts[0] == "eco" {
        let c = parts[1].parse::<u32>().ok()?;
        let s = parts[2].parse::<u32>().ok()?;
        Some((c, s))
    } else {
        None
    }
}

pub fn write_eco_qos_raw_pinned(id: &ProcessIdentityArgs, raw: &str) -> CapResult {
    let Some((tc, ts)) = parse_eco_qos(raw) else {
        return CapResult::err("原 EcoQoS 状态不可确认，保留恢复记录。");
    };
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(format!("无法打开 EcoQoS 修改句柄：{e}")),
    };
    let cur = read_eco_qos_on_handle(h.0);
    let Some((mut ctrl, mut st)) = cur.value.as_deref().and_then(parse_eco_qos) else {
        return CapResult::err(format!("无法读取原 EcoQoS，未修改。{}", cur.error));
    };
    ctrl = (ctrl & !1) | (tc & 1);
    st = ((st & !1) | (ts & tc & 1)) & ctrl;
    let state = ProcessPowerThrottlingState {
        version: 1,
        control_mask: ctrl,
        state_mask: st,
    };
    if unsafe {
        SetProcessInformation(
            h.0,
            4,
            &state as *const _ as *const c_void,
            std::mem::size_of::<ProcessPowerThrottlingState>() as u32,
        )
    } == 0
    {
        return CapResult::err(format!("设置 EcoQoS 失败：{}", unsafe { GetLastError() }));
    }
    let after = read_eco_qos_on_handle(h.0);
    if let Some((ac, ast)) = after.value.as_deref().and_then(parse_eco_qos) {
        if ac == ctrl && ((ast ^ st) & ctrl) == 0 {
            return after;
        }
    }
    CapResult::err("EcoQoS 回读未确认，保留恢复记录。")
}

pub fn read_memory_priority(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("内存优先级不可读取：无法打开进程。");
    };
    read_memory_priority_on_handle(h.0)
}

fn read_memory_priority_on_handle(handle: HANDLE) -> CapResult {
    let mut val: u32 = 0;
    if unsafe { GetProcessInformation(handle, 0, &mut val as *mut _ as *mut c_void, 4) } != 0 {
        CapResult::ok(val.to_string())
    } else {
        CapResult::err(format!("内存优先级不可读取：{}", unsafe { GetLastError() }))
    }
}

pub fn set_memory_priority_pinned(id: &ProcessIdentityArgs, value: i32) -> CapResult {
    if !(1..=5).contains(&value) {
        return CapResult::err("内存优先级仅允许 1–5。");
    }
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(format!("内存优先级写入失败：{e}")),
    };
    let native = value as u32;
    if unsafe { SetProcessInformation(h.0, 0, &native as *const _ as *const c_void, 4) } == 0 {
        return CapResult::err(format!("内存优先级写入失败：{}", unsafe { GetLastError() }));
    }
    let verify = read_memory_priority_on_handle(h.0);
    if verify.ok && verify.value.as_deref() == Some(&value.to_string()) {
        verify
    } else {
        CapResult::err("内存优先级回读不一致。")
    }
}

pub fn read_gpu_priority(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("无法读取 GPU 进程句柄。");
    };
    read_gpu_priority_on_handle(h.0)
}

fn read_gpu_priority_on_handle(handle: HANDLE) -> CapResult {
    let mut val: i32 = 0;
    let status = unsafe { D3DKMTGetProcessSchedulingPriorityClass(handle, &mut val) };
    if status == 0 {
        CapResult::ok(val.to_string())
    } else {
        CapResult::err(format!("GPU 调度不支持/不可读：0x{:08X}", status as u32))
    }
}

pub fn set_gpu_priority_pinned(id: &ProcessIdentityArgs, value: i32) -> CapResult {
    if !(0..=4).contains(&value) {
        return CapResult::err("GPU 实时调度档位不开放。");
    }
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(format!("GPU 调度写入权限不可用：{e}")),
    };
    let status = unsafe { D3DKMTSetProcessSchedulingPriorityClass(h.0, value) };
    if status != 0 {
        return CapResult::err(format!("GPU 调度写入失败：0x{:08X}", status as u32));
    }
    let verify = read_gpu_priority_on_handle(h.0);
    if verify.ok && verify.value.as_deref() == Some(&value.to_string()) {
        verify
    } else {
        CapResult::err("GPU 调度回读不一致。")
    }
}

pub fn io_priority_name(val: i32) -> String {
    match val {
        0 => "VeryLow".to_string(),
        1 => "Low".to_string(),
        2 => "Normal".to_string(),
        3 => "High".to_string(),
        4 => "Critical".to_string(),
        _ => format!("Unknown({val})"),
    }
}

pub fn parse_io_priority(name: &str) -> Option<i32> {
    match name.trim() {
        "VeryLow" => Some(0),
        "Low" => Some(1),
        "Normal" => Some(2),
        "High" => Some(3),
        _ => None,
    }
}

pub fn read_io_priority(pid: i32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    read_io_priority_on_handle(h.0)
}

fn read_io_priority_on_handle(handle: HANDLE) -> CapResult {
    let mut val: i32 = 0;
    let mut ret_len: i32 = 0;
    let status = unsafe {
        NtQueryInformationProcess(handle, PROCESS_IO_PRIORITY_CLASS, &mut val, 4, &mut ret_len)
    };
    if status == 0 {
        CapResult::ok(io_priority_name(val))
    } else {
        CapResult::err(format!("读取 I/O 优先级失败：NTSTATUS 0x{:08X}", status as u32))
    }
}

pub fn set_io_priority_pinned(id: &ProcessIdentityArgs, value: i32) -> CapResult {
    if !(0..=3).contains(&value) {
        return CapResult::err("I/O 优先级档位不开放（只支持 VeryLow/Low/Normal/High）。");
    }
    let h = match open_pinned_process(id, ACCESS_WRITE) {
        Ok(h) => h,
        Err(e) => return CapResult::err(e),
    };
    let status = unsafe { NtSetInformationProcess(h.0, PROCESS_IO_PRIORITY_CLASS, &value, 4) };
    if status != 0 {
        let extra = if (status as u32) == 0xC000_0022 {
            "（STATUS_ACCESS_DENIED：目标进程权限更高，如实呈现）"
        } else {
            ""
        };
        return CapResult::err(format!(
            "设置 I/O 优先级失败：NTSTATUS 0x{:08X}{extra}",
            status as u32
        ));
    }
    let verify = read_io_priority_on_handle(h.0);
    let expected = io_priority_name(value);
    if verify.ok && verify.value.as_deref() == Some(expected.as_str()) {
        verify
    } else {
        CapResult::err(format!(
            "回读不一致（请求 {expected}，实际 {}）。",
            verify.value.as_deref().unwrap_or("未知")
        ))
    }
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct GpuPreferenceBackup {
    pub exists: bool,
    pub kind: String,
    pub raw: String,
}

impl GpuPreferenceBackup {
    pub fn encode(&self) -> String {
        format!(
            "gpu2:{}",
            serde_json::to_string(self).unwrap_or_else(|_| {
                r#"{"Exists":false,"Kind":"String","Raw":""}"#.to_string()
            })
        )
    }

    pub fn decode(raw: &str) -> Result<Self, String> {
        let trimmed = raw.trim();
        if let Some(rest) = trimmed.strip_prefix("gpu2:") {
            serde_json::from_str::<GpuPreferenceBackup>(rest)
                .map_err(|e| format!("GPU 原值备份解析失败：{e}"))
        } else if trimmed == "(未设置)" || trimmed.is_empty() {
            Ok(Self {
                exists: false,
                kind: "String".to_string(),
                raw: String::new(),
            })
        } else if let Some(val) = parse_gpu_preference_name(trimmed) {
            if val == 0 {
                Ok(Self {
                    exists: false,
                    kind: "String".to_string(),
                    raw: String::new(),
                })
            } else {
                Ok(Self {
                    exists: true,
                    kind: "String".to_string(),
                    raw: format!("GpuPreference={val};"),
                })
            }
        } else if trimmed.contains('=') {
            Ok(Self {
                exists: true,
                kind: "String".to_string(),
                raw: trimmed.to_string(),
            })
        } else {
            Err("原 GPU 首选项格式无效。".to_string())
        }
    }
}

fn read_reg_gpu_pref_hkcu(subkey: &str, value_name: &str) -> Result<GpuPreferenceBackup, String> {
    let sub_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let status = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, sub_w.as_ptr(), 0, KEY_READ, &mut hkey) };
    if status == ERROR_FILE_NOT_FOUND {
        return Ok(GpuPreferenceBackup {
            exists: false,
            kind: "String".to_string(),
            raw: String::new(),
        });
    }
    if status != ERROR_SUCCESS {
        return Err(format!("读取 GPU 首选项注册表键失败：Win32 {status}"));
    }
    let mut kind: u32 = 0;
    let mut size: u32 = 0;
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
    if r == ERROR_FILE_NOT_FOUND {
        unsafe {
            RegCloseKey(hkey);
        }
        return Ok(GpuPreferenceBackup {
            exists: false,
            kind: "String".to_string(),
            raw: String::new(),
        });
    }
    if r != ERROR_SUCCESS {
        unsafe {
            RegCloseKey(hkey);
        }
        return Err(format!("读取 GPU 首选项注册表值失败：Win32 {r}"));
    }
    if kind != REG_SZ && kind != REG_EXPAND_SZ {
        unsafe {
            RegCloseKey(hkey);
        }
        return Err("GPU 首选项不是字符串，未修改。".to_string());
    }
    let kind_str = if kind == REG_EXPAND_SZ {
        "ExpandString"
    } else {
        "String"
    }
    .to_string();
    if size == 0 {
        unsafe {
            RegCloseKey(hkey);
        }
        return Ok(GpuPreferenceBackup {
            exists: true,
            kind: kind_str,
            raw: String::new(),
        });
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
        return Err(format!("读取 GPU 首选项注册表内容失败：Win32 {r2}"));
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Ok(GpuPreferenceBackup {
        exists: true,
        kind: kind_str,
        raw: String::from_utf16_lossy(&u16s[..end]),
    })
}

fn write_gpu_pref_backup_hkcu(
    subkey: &str,
    exe_path: &str,
    target: &GpuPreferenceBackup,
) -> Result<(), String> {
    let sub_w = to_wide(subkey);
    let val_w = to_wide(exe_path);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp: u32 = 0;
    let status = unsafe {
        RegCreateKeyExW(
            HKEY_CURRENT_USER,
            sub_w.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if status != ERROR_SUCCESS {
        return Err(format!("打开注册表项失败：Win32 {status}"));
    }
    let op_status = if !target.exists {
        let rc = unsafe { RegDeleteValueW(hkey, val_w.as_ptr()) };
        if rc == ERROR_FILE_NOT_FOUND {
            ERROR_SUCCESS
        } else {
            rc
        }
    } else {
        let reg_kind = if target.kind.eq_ignore_ascii_case("ExpandString") {
            REG_EXPAND_SZ
        } else {
            REG_SZ
        };
        let data_w = to_wide(&target.raw);
        unsafe {
            RegSetValueExW(
                hkey,
                val_w.as_ptr(),
                0,
                reg_kind,
                data_w.as_ptr() as *const u8,
                (data_w.len() * 2) as u32,
            )
        }
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if op_status != ERROR_SUCCESS {
        return Err(format!("写入 GPU 首选项注册表失败：Win32 {op_status}"));
    }
    let readback = read_reg_gpu_pref_hkcu(subkey, exe_path)?;
    if readback != *target {
        return Err("GPU 首选项写入后回读不一致，未确认生效。".to_string());
    }
    Ok(())
}

fn build_updated_gpu_pref_entry(original: &GpuPreferenceBackup, value: i32) -> GpuPreferenceBackup {
    let other_segs: Vec<String> = original
        .raw
        .split(';')
        .map(str::trim)
        .filter(|s| !s.is_empty() && !s.to_ascii_lowercase().starts_with("gpupreference="))
        .map(|s| format!("{s};"))
        .collect();
    if value == 0 {
        if other_segs.is_empty() {
            GpuPreferenceBackup {
                exists: false,
                kind: "String".to_string(),
                raw: String::new(),
            }
        } else {
            GpuPreferenceBackup {
                exists: true,
                kind: if original.exists {
                    original.kind.clone()
                } else {
                    "String".to_string()
                },
                raw: other_segs.concat(),
            }
        }
    } else {
        let mut out = other_segs;
        out.push(format!("GpuPreference={value};"));
        GpuPreferenceBackup {
            exists: true,
            kind: if original.exists {
                original.kind.clone()
            } else {
                "String".to_string()
            },
            raw: out.concat(),
        }
    }
}

pub fn gpu_preference_name(val: i32) -> &'static str {
    match val {
        1 => "省电",
        2 => "高性能",
        _ => "Windows 默认",
    }
}

pub fn parse_gpu_preference_name(name: &str) -> Option<i32> {
    let trimmed = name.trim();
    match trimmed {
        "省电" => return Some(1),
        "高性能" => return Some(2),
        "Windows 默认" | "默认" | "(未设置)" => return Some(0),
        _ => {}
    }
    match trimmed.to_ascii_lowercase().as_str() {
        "0" | "default" | "windows default" | "system" => Some(0),
        "1" | "powersaving" | "power_saving" | "power-saving" | "low" => Some(1),
        "2" | "highperformance" | "high_performance" | "high-performance" | "high" => Some(2),
        _ => None,
    }
}

fn display_gpu_preference_from_backup(bak: &GpuPreferenceBackup) -> CapResult {
    if !bak.exists || bak.raw.trim().is_empty() {
        return CapResult::ok("Windows 默认");
    }
    let mut all_kv = true;
    for seg in bak.raw.split(';').map(str::trim).filter(|s| !s.is_empty()) {
        if let Some((k, v)) = seg.split_once('=') {
            if k.trim().eq_ignore_ascii_case("GpuPreference") {
                if let Ok(parsed) = v.trim().parse::<i32>() {
                    return CapResult::ok(gpu_preference_name(parsed));
                }
                return CapResult::err("GPU 首选项注册表行无法解析，已拒绝覆盖原值。");
            }
        } else {
            all_kv = false;
        }
    }
    if all_kv {
        CapResult::ok("Windows 默认")
    } else {
        CapResult::err("GPU 首选项注册表行无法解析，已拒绝覆盖原值。")
    }
}

pub fn read_gpu_preference(exe_path: &str) -> CapResult {
    match read_reg_gpu_pref_hkcu(GPU_PREF_KEY, exe_path) {
        Ok(bak) => display_gpu_preference_from_backup(&bak),
        Err(e) => CapResult::err(e),
    }
}

pub fn read_gpu_preference_backup(exe_path: &str) -> CapResult {
    match read_reg_gpu_pref_hkcu(GPU_PREF_KEY, exe_path) {
        Ok(bak) => {
            let check = display_gpu_preference_from_backup(&bak);
            if !check.ok {
                return check;
            }
            CapResult::ok(bak.encode())
        }
        Err(e) => CapResult::err(e),
    }
}

pub fn set_gpu_preference(exe_path: &str, value: i32) -> CapResult {
    if !(0..=2).contains(&value) {
        return CapResult::err("GPU 首选项只支持 默认(0)/省电(1)/高性能(2)。");
    }
    let original = match read_reg_gpu_pref_hkcu(GPU_PREF_KEY, exe_path) {
        Ok(b) => b,
        Err(e) => return CapResult::err(e),
    };
    let check = display_gpu_preference_from_backup(&original);
    if !check.ok {
        return check;
    }
    let target = build_updated_gpu_pref_entry(&original, value);
    match write_gpu_pref_backup_hkcu(GPU_PREF_KEY, exe_path, &target) {
        Ok(()) => CapResult::ok(gpu_preference_name(value)),
        Err(e) => CapResult::err(e),
    }
}

pub fn restore_gpu_preference(exe_path: &str, encoded_or_name: &str) -> CapResult {
    let target = match GpuPreferenceBackup::decode(encoded_or_name) {
        Ok(b) => b,
        Err(e) => return CapResult::err(e),
    };
    match write_gpu_pref_backup_hkcu(GPU_PREF_KEY, exe_path, &target) {
        Ok(()) => display_gpu_preference_from_backup(&target),
        Err(e) => CapResult::err(e),
    }
}

pub fn parse_group_masks_str(raw: &str) -> Option<Vec<ProcmanGroupMask>> {
    if raw == "(系统默认)" || raw.trim().is_empty() {
        return Some(Vec::new());
    }
    let mut out = Vec::new();
    for part in raw.split(';').map(str::trim).filter(|s| !s.is_empty()) {
        let rest = part.strip_prefix('g')?;
        let (g_str, m_str) = rest.split_once(':')?;
        let group = g_str.parse::<u16>().ok()?;
        let hex = m_str
            .strip_prefix("0x")
            .or_else(|| m_str.strip_prefix("0X"))
            .unwrap_or(m_str);
        let mask = u64::from_str_radix(hex, 16).ok()?;
        out.push(ProcmanGroupMask { group, mask });
    }
    Some(out)
}

pub const POWER_THROTTLING_IGNORE_TIMER_RESOLUTION: u32 = 0x4;

pub fn compute_timer_ignore_masks(
    cur_ctrl: u32,
    cur_state: u32,
    ctrl_bit: bool,
    state_bit: bool,
) -> (u32, u32) {
    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
    let mut ctrl = cur_ctrl;
    let mut st = cur_state;
    if ctrl_bit {
        ctrl |= bit;
        if state_bit {
            st |= bit;
        } else {
            st &= !bit;
        }
    } else {
        ctrl &= !bit;
        st &= !bit;
    }
    // Windows requires (state_mask & ~control_mask) == 0; clear unmanaged bits (e.g., auto-EcoQoS).
    (ctrl, st & ctrl)
}

fn read_power_throttling_on_handle(handle: HANDLE) -> Result<(u32, u32), String> {
    let mut state = ProcessPowerThrottlingState {
        version: 1,
        control_mask: 0,
        state_mask: 0,
    };
    if unsafe {
        GetProcessInformation(
            handle,
            4,
            &mut state as *mut _ as *mut c_void,
            std::mem::size_of::<ProcessPowerThrottlingState>() as u32,
        )
    } == 0
    {
        return Err(format!("读取电源节流策略失败：Win32 {}", unsafe {
            GetLastError()
        }));
    }
    Ok((state.control_mask, state.state_mask))
}

pub fn read_power_throttling(pid: i32) -> Result<(u32, u32), String> {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return Err("无法打开进程读取电源节流策略。".to_string());
    };
    read_power_throttling_on_handle(h.0)
}

pub fn write_timer_ignore_bit_pinned(
    id: &ProcessIdentityArgs,
    ctrl_bit: bool,
    state_bit: bool,
) -> Result<(u32, u32), String> {
    let h = open_pinned_process(id, ACCESS_WRITE)?;
    let (cur_ctrl, cur_state) = read_power_throttling_on_handle(h.0)?;
    let (ctrl, st) = compute_timer_ignore_masks(cur_ctrl, cur_state, ctrl_bit, state_bit);
    let payload = ProcessPowerThrottlingState {
        version: 1,
        control_mask: ctrl,
        state_mask: st,
    };
    if unsafe {
        SetProcessInformation(
            h.0,
            4,
            &payload as *const _ as *const c_void,
            std::mem::size_of::<ProcessPowerThrottlingState>() as u32,
        )
    } == 0
    {
        return Err(format!("写入定时器忽略策略失败：Win32 {}", unsafe {
            GetLastError()
        }));
    }
    read_power_throttling_on_handle(h.0)
}

#[link(name = "kernel32")]
extern "system" {
    fn GetSystemTimes(idle: *mut FILETIME, kernel: *mut FILETIME, user: *mut FILETIME) -> i32;
}

pub fn read_system_time_100ns() -> Option<u64> {
    let mut idle = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut kernel = idle;
    let mut user = idle;
    if unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let k = ((kernel.dwHighDateTime as u64) << 32) | (kernel.dwLowDateTime as u64);
    let u = ((user.dwHighDateTime as u64) << 32) | (user.dwLowDateTime as u64);
    Some(k.saturating_add(u))
}

pub fn read_process_cpu_time_100ns(pid: i32) -> Option<u64> {
    let h = open_process(pid, ACCESS_READ)?;
    let mut creation = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let mut exit = creation;
    let mut kernel = creation;
    let mut user = creation;
    if unsafe { GetProcessTimes(h.0, &mut creation, &mut exit, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let k = ((kernel.dwHighDateTime as u64) << 32) | (kernel.dwLowDateTime as u64);
    let u = ((user.dwHighDateTime as u64) << 32) | (user.dwLowDateTime as u64);
    Some(k.saturating_add(u))
}

#[cfg(test)]
mod soft_cpuset_tests {
    use super::*;
    use crate::topology::{cpu_set_id_map, cpu_set_masks_supported};

    #[test]
    fn realtime_priority_is_rejected_for_set_but_allowed_for_restore() {
        assert_eq!(parse_priority_class("RealTime"), None);
        assert_eq!(parse_priority_class("High"), Some(0x0000_0080));
        assert_eq!(parse_priority_class_for_restore("RealTime"), Some(0x0000_0100));
    }

    #[test]
    fn soft_cpu_sets_available_and_readable_on_current_process() {
        assert!(cpu_set_masks_supported(), "Windows 10/11 must support soft CPU Sets");
        assert!(!cpu_set_id_map().is_empty(), "GetSystemCpuSetInformation must return at least one CPU Set ID");
        let res = read_cpu_set(std::process::id() as i32);
        assert!(res.ok, "read_cpu_set(self) failed: {}", res.error);
    }

    #[test]
    fn timer_ignore_masks_clear_uncontrolled_auto_eco_qos_bits() {
        // System-managed EcoQoS: control_mask=0, state_mask=1 -> applying bit 2 must mask state_mask & ctrl
        let (c, s) = compute_timer_ignore_masks(0, 1, true, true);
        assert_eq!(c, POWER_THROTTLING_IGNORE_TIMER_RESOLUTION);
        assert_eq!(s, POWER_THROTTLING_IGNORE_TIMER_RESOLUTION);
        assert_eq!(s & !c, 0);

        // Restoring bit 2 on auto-EcoQoS process: must yield (0, 0), NOT (0, 1)
        let (rc, rs) = compute_timer_ignore_masks(4, 5, false, false);
        assert_eq!(rc, 0);
        assert_eq!(rs, 0);
        assert_eq!(rs & !rc, 0);

        // Explicit EcoQoS (ctrl=1, state=1) preserved when toggling bit 2
        let (c2, s2) = compute_timer_ignore_masks(1, 1, true, true);
        assert_eq!(c2, 5);
        assert_eq!(s2, 5);
    }

    #[test]
    fn gpu_preference_backup_roundtrips_csharp_gpu2_and_unset_and_deletes_default() {
        let unset = GpuPreferenceBackup::decode("(未设置)").unwrap();
        assert!(!unset.exists);

        let gpu2_absent = GpuPreferenceBackup::decode(r#"gpu2:{"Exists":false,"Kind":"String","Raw":""}"#).unwrap();
        assert!(!gpu2_absent.exists);

        let gpu2_expand = GpuPreferenceBackup::decode(
            r#"gpu2:{"Exists":true,"Kind":"ExpandString","Raw":"SwapEffectUpgradeEnable=1;GpuPreference=2;"}"#,
        )
        .unwrap();
        assert!(gpu2_expand.exists);
        assert_eq!(gpu2_expand.kind, "ExpandString");
        assert_eq!(gpu2_expand.raw, "SwapEffectUpgradeEnable=1;GpuPreference=2;");
        assert_eq!(
            display_gpu_preference_from_backup(&gpu2_expand).value.as_deref(),
            Some("高性能")
        );

        // Setting value=0 on an entry with no other segments produces Exists=false (delete value)
        let updated_del = build_updated_gpu_pref_entry(
            &GpuPreferenceBackup {
                exists: true,
                kind: "String".to_string(),
                raw: "GpuPreference=2;".to_string(),
            },
            0,
        );
        assert!(!updated_del.exists);

        // Setting value=0 on an entry with other segments strips GpuPreference and preserves other segments
        let updated_keep = build_updated_gpu_pref_entry(&gpu2_expand, 0);
        assert!(updated_keep.exists);
        assert_eq!(updated_keep.raw, "SwapEffectUpgradeEnable=1;");
        assert_eq!(
            display_gpu_preference_from_backup(&updated_keep).value.as_deref(),
            Some("Windows 默认")
        );
    }

    #[test]
    fn access_write_includes_process_set_information_and_self_pinning_works() {
        assert_ne!(ACCESS_WRITE & 0x0200, 0, "ACCESS_WRITE must include PROCESS_SET_INFORMATION");
        let self_pid = std::process::id() as i32;
        let id = try_identify(self_pid).expect("must identify self");
        assert!(matches!(check_identity(&id), ProcessIdentityCheck::Match(_)));
        let wrong_ticks = ProcessIdentityArgs {
            start_time_utc_ticks: id.start_time_utc_ticks + 1,
            ..id.clone()
        };
        assert_eq!(check_identity(&wrong_ticks), ProcessIdentityCheck::ExitedOrReused);
        assert!(open_pinned_process(&wrong_ticks, ACCESS_WRITE).is_err());
        assert!(open_pinned_process(&id, ACCESS_WRITE).is_ok());
    }
}
