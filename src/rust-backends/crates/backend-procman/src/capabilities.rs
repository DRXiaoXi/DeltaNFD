use crate::topology::{
    cpu_set_id_map, cpu_set_masks_supported, system_group_masks, win11_cpu_set_masks_supported,
    ProcmanGroupMask,
};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::c_void;
use std::path::Path;
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, FILETIME, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY,
    HKEY_CURRENT_USER, KEY_READ, KEY_WRITE, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    GetExitCodeProcess, GetPriorityClass, GetProcessTimes, OpenProcess, QueryFullProcessImageNameW,
    SetPriorityClass, PROCESS_QUERY_LIMITED_INFORMATION,
};

const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
pub const ACCESS_READ: u32 = 0x1400; // QUERY_INFORMATION | QUERY_LIMITED_INFORMATION
pub const ACCESS_WRITE: u32 = 0x3700;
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

pub fn open_process(pid: i32, access: u32) -> Option<OwnedHandle> {
    if pid <= 0 {
        return None;
    }
    let h = unsafe { OpenProcess(access, 0, pid as u32) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        None
    } else {
        Some(OwnedHandle(h))
    }
}

pub fn can_open_write(pid: i32) -> bool {
    open_process(pid, ACCESS_WRITE).is_some()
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
    if id.pid <= 0 || id.start_time_utc_ticks <= 0 || id.executable_path.is_empty() {
        return false;
    }
    match try_identify(id.pid) {
        Some(cur) => {
            cur.start_time_utc_ticks == id.start_time_utc_ticks
                && cur
                    .executable_path
                    .eq_ignore_ascii_case(&id.executable_path)
        }
        None => false,
    }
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

pub fn set_priority(pid: i32, raw_class: u32) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("设置优先级失败：无法打开进程。");
    };
    if unsafe { SetPriorityClass(h.0, raw_class) } == 0 {
        return CapResult::err(format!("设置优先级失败：{}", unsafe { GetLastError() }));
    }
    let actual = unsafe { GetPriorityClass(h.0) };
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
    let mut disable_boost: i32 = 0;
    if unsafe { GetProcessPriorityBoost(h.0, &mut disable_boost) } != 0 {
        let enabled = disable_boost == 0;
        CapResult::ok(if enabled { "True" } else { "False" })
    } else {
        CapResult::err(format!(
            "读取动态优先级提升失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ))
    }
}

pub fn set_priority_boost(pid: i32, enable_boost: bool) -> CapResult {
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    if unsafe { SetProcessPriorityBoost(h.0, if enable_boost { 0 } else { 1 }) } == 0 {
        return CapResult::err(format!(
            "设置动态优先级提升失败：Win32 错误 {}",
            unsafe { GetLastError() }
        ));
    }
    let verify = read_priority_boost(pid);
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
    let mut groups = [0u16; 16];
    let mut count = groups.len() as u16;
    if unsafe { GetProcessGroupAffinity(h.0, &mut count, groups.as_mut_ptr()) } == 0 || count == 0 {
        return CapResult::err(format!("读取处理器组失败：{}", unsafe { GetLastError() }));
    }
    let mut proc_mask: usize = 0;
    let mut sys_mask: usize = 0;
    if unsafe { GetProcessAffinityMask(h.0, &mut proc_mask, &mut sys_mask) } == 0 {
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

pub fn set_affinity(pid: i32, masks: &[ProcmanGroupMask]) -> CapResult {
    if masks.is_empty() {
        return clear_affinity(pid);
    }
    if masks.len() != 1 {
        return CapResult::err("硬亲和性仅开放当前单处理器组；跨组请使用 CPU 集合。");
    }
    if masks[0].mask == 0 {
        return CapResult::err("亲和性掩码不能包含 0。");
    }
    let current = read_affinity(pid);
    let prefix = format!("g{}:", masks[0].group);
    if !current.ok || !current.value.as_deref().unwrap_or("").starts_with(&prefix) {
        return CapResult::err("目标组与当前组不同或无法读取，未修改。");
    }
    let desired = format!("g{}:0x{:X}", masks[0].group, masks[0].mask);
    if current.value.as_deref() == Some(desired.as_str()) {
        return current;
    }
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
    if unsafe { SetProcessAffinityMask(h.0, masks[0].mask as usize) } == 0 {
        return CapResult::err(format!(
            "设置组 {} 亲和性失败：Win32 错误 {}",
            masks[0].group,
            unsafe { GetLastError() }
        ));
    }
    let mut actual: usize = 0;
    let mut sys: usize = 0;
    if unsafe { GetProcessAffinityMask(h.0, &mut actual, &mut sys) } == 0 || actual == 0 {
        return CapResult::err("回读亲和性失败。");
    }
    let actual_str = format!("g{}:0x{:X}", masks[0].group, actual as u64);
    if actual_str == desired {
        CapResult::ok(actual_str)
    } else {
        CapResult::err(format!("回读不一致：请求 {desired}，实际 {actual_str}。"))
    }
}

pub fn clear_affinity(pid: i32) -> CapResult {
    let system = system_group_masks();
    let original = read_affinity(pid);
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
    set_affinity(pid, &matching)
}

pub fn read_cpu_set(pid: i32) -> CapResult {
    if !cpu_set_masks_supported() {
        return CapResult::err("当前系统不支持 CPU 软锁核（CPU Sets）。");
    }
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
    };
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
            let ok = unsafe { get_masks(h.0, std::ptr::null_mut(), 0, &mut required) };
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
            if unsafe { get_masks(h.0, buf.as_mut_ptr(), required, &mut written) } == 0 || written == 0 {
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
    let ok = unsafe { get_ids(h.0, std::ptr::null_mut(), 0, &mut required) };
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
    if unsafe { get_ids(h.0, ids.as_mut_ptr(), required, &mut written) } == 0 {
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

pub fn set_cpu_set(pid: i32, masks: &[ProcmanGroupMask]) -> CapResult {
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
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("打开进程失败（权限不足或进程已退出）。");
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

    let verify = read_cpu_set(pid);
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
    let mut state = ProcessPowerThrottlingState {
        version: 1,
        control_mask: 0,
        state_mask: 0,
    };
    if unsafe {
        GetProcessInformation(
            h.0,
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

pub fn write_eco_qos_raw(pid: i32, raw: &str) -> CapResult {
    let Some((tc, ts)) = parse_eco_qos(raw) else {
        return CapResult::err("原 EcoQoS 状态不可确认，保留恢复记录。");
    };
    let cur = read_eco_qos(pid);
    let Some((mut ctrl, mut st)) = cur.value.as_deref().and_then(parse_eco_qos) else {
        return CapResult::err(format!("无法读取原 EcoQoS，未修改。{}", cur.error));
    };
    ctrl = (ctrl & !1) | (tc & 1);
    st = ((st & !1) | (ts & tc & 1)) & ctrl;
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("无法打开 EcoQoS 修改句柄。");
    };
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
    let after = read_eco_qos(pid);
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
    let mut val: u32 = 0;
    if unsafe { GetProcessInformation(h.0, 0, &mut val as *mut _ as *mut c_void, 4) } != 0 {
        CapResult::ok(val.to_string())
    } else {
        CapResult::err(format!("内存优先级不可读取：{}", unsafe { GetLastError() }))
    }
}

pub fn set_memory_priority(pid: i32, value: i32) -> CapResult {
    if !(1..=5).contains(&value) {
        return CapResult::err("内存优先级仅允许 1–5。");
    }
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("内存优先级写入失败：无法打开进程。");
    };
    let native = value as u32;
    if unsafe { SetProcessInformation(h.0, 0, &native as *const _ as *const c_void, 4) } == 0 {
        return CapResult::err(format!("内存优先级写入失败：{}", unsafe { GetLastError() }));
    }
    let verify = read_memory_priority(pid);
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
    let mut val: i32 = 0;
    let status = unsafe { D3DKMTGetProcessSchedulingPriorityClass(h.0, &mut val) };
    if status == 0 {
        CapResult::ok(val.to_string())
    } else {
        CapResult::err(format!("GPU 调度不支持/不可读：0x{:08X}", status as u32))
    }
}

pub fn set_gpu_priority(pid: i32, value: i32) -> CapResult {
    if !(0..=4).contains(&value) {
        return CapResult::err("GPU 实时调度档位不开放。");
    }
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("GPU 调度写入权限不可用。");
    };
    let status = unsafe { D3DKMTSetProcessSchedulingPriorityClass(h.0, value) };
    if status != 0 {
        return CapResult::err(format!("GPU 调度写入失败：0x{:08X}", status as u32));
    }
    let verify = read_gpu_priority(pid);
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
    let mut val: i32 = 0;
    let mut ret_len: i32 = 0;
    let status = unsafe {
        NtQueryInformationProcess(h.0, PROCESS_IO_PRIORITY_CLASS, &mut val, 4, &mut ret_len)
    };
    if status == 0 {
        CapResult::ok(io_priority_name(val))
    } else {
        CapResult::err(format!("读取 I/O 优先级失败：NTSTATUS 0x{:08X}", status as u32))
    }
}

pub fn set_io_priority(pid: i32, value: i32) -> CapResult {
    if !(0..=3).contains(&value) {
        return CapResult::err("I/O 优先级档位不开放（只支持 VeryLow/Low/Normal/High）。");
    }
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return CapResult::err("打开进程失败（权限不足：I/O 优先级写入需要完全访问权）。");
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
    let verify = read_io_priority(pid);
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

fn read_reg_sz_hkcu(subkey: &str, value_name: &str) -> Option<String> {
    let sub_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let status = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, sub_w.as_ptr(), 0, KEY_READ, &mut hkey) };
    if status != ERROR_SUCCESS {
        return None;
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

pub fn gpu_preference_name(val: i32) -> &'static str {
    match val {
        1 => "省电",
        2 => "高性能",
        _ => "Windows 默认",
    }
}

pub fn parse_gpu_preference_name(name: &str) -> Option<i32> {
    match name.trim() {
        "省电" => Some(1),
        "高性能" => Some(2),
        "Windows 默认" | "默认" => Some(0),
        _ => None,
    }
}

pub fn read_gpu_preference(exe_path: &str) -> CapResult {
    let Some(raw) = read_reg_sz_hkcu(GPU_PREF_KEY, exe_path) else {
        return CapResult::ok("Windows 默认");
    };
    for seg in raw.split(';').map(str::trim).filter(|s| !s.is_empty()) {
        if let Some(rest) = seg
            .strip_prefix("GpuPreference=")
            .or_else(|| seg.strip_prefix("gpupreference="))
        {
            if let Ok(v) = rest.parse::<i32>() {
                return CapResult::ok(gpu_preference_name(v));
            }
        }
    }
    CapResult::ok("Windows 默认（设置行无法解析，已保留原样）")
}

pub fn set_gpu_preference(exe_path: &str, value: i32) -> CapResult {
    if !(0..=2).contains(&value) {
        return CapResult::err("GPU 首选项只支持 默认(0)/省电(1)/高性能(2)。");
    }
    let original = read_reg_sz_hkcu(GPU_PREF_KEY, exe_path).unwrap_or_default();
    let mut kept: Vec<String> = Vec::new();
    let mut replaced = false;
    for seg in original.split(';').map(str::trim).filter(|s| !s.is_empty()) {
        if seg.to_ascii_lowercase().starts_with("gpupreference=") {
            kept.push(format!("GpuPreference={value};"));
            replaced = true;
        } else {
            kept.push(format!("{seg};"));
        }
    }
    if !replaced {
        kept.insert(0, format!("GpuPreference={value};"));
    }
    let updated = kept.concat();

    let sub_w = to_wide(GPU_PREF_KEY);
    let val_w = to_wide(exe_path);
    let data_w = to_wide(&updated);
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
        return CapResult::err("打开注册表项失败。");
    }
    let set_status = unsafe {
        RegSetValueExW(
            hkey,
            val_w.as_ptr(),
            0,
            REG_SZ,
            data_w.as_ptr() as *const u8,
            (data_w.len() * 2) as u32,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if set_status != ERROR_SUCCESS {
        return CapResult::err(format!("设置 GPU 首选项失败：{set_status}"));
    }
    if read_reg_sz_hkcu(GPU_PREF_KEY, exe_path).as_deref() == Some(updated.as_str()) {
        CapResult::ok(gpu_preference_name(value))
    } else {
        CapResult::err("回读不一致，未确认生效。")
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

pub fn read_power_throttling(pid: i32) -> Result<(u32, u32), String> {
    let Some(h) = open_process(pid, ACCESS_READ) else {
        return Err("无法打开进程读取电源节流策略。".to_string());
    };
    let mut state = ProcessPowerThrottlingState {
        version: 1,
        control_mask: 0,
        state_mask: 0,
    };
    if unsafe {
        GetProcessInformation(
            h.0,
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

pub fn write_timer_ignore_bit(pid: i32, ctrl_bit: bool, state_bit: bool) -> Result<(u32, u32), String> {
    let (mut ctrl, mut st) = read_power_throttling(pid)?;
    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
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
    let Some(h) = open_process(pid, ACCESS_WRITE) else {
        return Err("无法打开进程写入定时器忽略策略。".to_string());
    };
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
    read_power_throttling(pid)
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
}
