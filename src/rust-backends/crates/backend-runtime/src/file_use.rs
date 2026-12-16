use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Threading::{
    GetExitCodeProcess, GetProcessTimes, OpenProcess, QueryFullProcessImageNameW,
    TerminateProcess, WaitForSingleObject, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
    PROCESS_TERMINATE,
};

#[repr(C)]
#[derive(Clone, Copy)]
struct RmUniqueProcess {
    dw_process_id: u32,
    process_start_time: FILETIME,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct RmProcessInfo {
    process: RmUniqueProcess,
    str_app_name: [u16; 256],
    str_service_short_name: [u16; 64],
    application_type: u32,
    app_status: u32,
    ts_session_id: u32,
    b_restartable: i32,
}

#[link(name = "rstrtmgr")]
extern "system" {
    fn RmStartSession(session_handle: *mut u32, session_flags: u32, session_key: *mut u16) -> u32;
    fn RmRegisterResources(
        session_handle: u32,
        n_files: u32,
        rgs_file_names: *const *const u16,
        n_applications: u32,
        rg_applications: *const RmUniqueProcess,
        n_services: u32,
        rgs_service_names: *const *const u16,
    ) -> u32;
    fn RmGetList(
        session_handle: u32,
        pn_proc_info_needed: *mut u32,
        pn_proc_info: *mut u32,
        rg_affected_apps: *mut RmProcessInfo,
        lpdw_reboot_reasons: *mut u32,
    ) -> u32;
    fn RmEndSession(session_handle: u32) -> u32;
}

#[link(name = "kernel32")]
extern "system" {
    fn ProcessIdToSessionId(pid: u32, session_id: *mut u32) -> i32;
}

const V14_DLLS: &[&str] = &[
    "msvcp140.dll",
    "msvcp140_1.dll",
    "msvcp140_2.dll",
    "msvcp140_atomic_wait.dll",
    "msvcp140_codecvt_ids.dll",
    "vcruntime140.dll",
    "vcruntime140_1.dll",
    "vcruntime140_threads.dll",
    "concrt140.dll",
    "vcomp140.dll",
];

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeFileUseProcess {
    pub pid: i32,
    pub start_file_time: i64,
    pub name: String,
    pub image_path: String,
    pub can_close: bool,
    pub protection_reason: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeFileUseScan {
    pub success: bool,
    pub message: String,
    pub processes: Vec<RuntimeFileUseProcess>,
    pub snapshot_id: String,
    pub scope: i32,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeFileUseCloseArgs {
    #[serde(default)]
    pub snapshot_id: String,
    #[serde(default)]
    pub process_ids: Vec<i32>,
    #[serde(default)]
    pub confirmed: bool,
    #[serde(default)]
    pub force: bool,
    #[serde(default)]
    pub force_confirmed: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeFileUseAction {
    pub pid: i32,
    pub status: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeFileUseCloseResult {
    pub success: bool,
    pub message: String,
    pub actions: Vec<RuntimeFileUseAction>,
}

fn snapshots() -> &'static Mutex<HashMap<String, (Instant, RuntimeFileUseScan)>> {
    static MAP: OnceLock<Mutex<HashMap<String, (Instant, RuntimeFileUseScan)>>> = OnceLock::new();
    MAP.get_or_init(|| Mutex::new(HashMap::new()))
}

fn filetime_i64(ft: FILETIME) -> i64 {
    (((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)) as i64
}

fn read_process_image(pid: u32) -> Option<(String, i64)> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return None;
    }
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    let times_ok = unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } != 0;
    let mut buf = vec![0u16; 4096];
    let mut len = buf.len() as u32;
    let path_ok = unsafe { QueryFullProcessImageNameW(h, 0, buf.as_mut_ptr(), &mut len) } != 0;
    unsafe {
        CloseHandle(h);
    }
    if times_ok && path_ok && len > 0 {
        Some((
            String::from_utf16_lossy(&buf[..len as usize]),
            filetime_i64(creation),
        ))
    } else {
        None
    }
}

fn protection_reason(pid: i32, image: &str, session: u32, cur_session: u32, app_type: u32) -> String {
    if pid <= 4 || pid == std::process::id() as i32 {
        return "系统或当前工具进程，不能在此结束。".to_string();
    }
    if session == 0 || session != cur_session {
        return "服务、其他会话或其他用户进程，不能在此结束。".to_string();
    }
    if !matches!(app_type, 1 | 2 | 5) {
        return "系统、服务或应用类型未确认，不能在此结束。".to_string();
    }
    if image.is_empty() || !Path::new(image).is_absolute() {
        return "无法确认进程路径，不能在此结束。".to_string();
    }
    let lower = image.to_ascii_lowercase();
    let win_dir = std::env::var("SystemRoot")
        .unwrap_or_else(|_| r"C:\Windows".to_string())
        .to_ascii_lowercase();
    if lower.starts_with(&format!("{win_dir}\\")) {
        return "Windows 组件，不能在此结束。".to_string();
    }
    let stem = Path::new(&lower)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("");
    if stem.starts_with("deltanfd")
        || stem.starts_with("delta-backend-")
        || stem == "deltaoptimizer"
    {
        return "本工具或官方后端，不能在此结束。".to_string();
    }
    if stem.starts_with("setup")
        || stem.starts_with("install")
        || stem.starts_with("vc_redist")
        || stem.starts_with("vcredist")
        || matches!(stem, "msiexec" | "dism" | "sfc" | "tiworker" | "trustedinstaller")
    {
        return "安装器或系统维护进程，不能在此结束。".to_string();
    }
    if lower.contains("\\package cache\\") || lower.contains("\\packagecache\\") {
        return "安装包缓存中的执行进程，不能在此结束。".to_string();
    }
    String::new()
}

fn collect_target_files(scope: i32) -> Vec<PathBuf> {
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let dirs = [
        PathBuf::from(&win).join("System32"),
        PathBuf::from(&win).join("SysWOW64"),
    ];
    let mut names: Vec<String> = V14_DLLS.iter().map(|s| (*s).to_string()).collect();
    if scope == 1 {
        for ver in ["80", "90", "100", "110", "120"] {
            for pfx in ["msvcr", "msvcp", "mfc", "mfcm", "vcomp", "atl"] {
                names.push(format!("{pfx}{ver}.dll"));
            }
        }
    }
    let mut files = Vec::new();
    for d in dirs {
        if !d.is_dir() {
            continue;
        }
        for n in &names {
            let p = d.join(n);
            if p.is_file() {
                files.push(p);
            }
        }
    }
    files
}

fn inspect_once(scope: i32) -> RuntimeFileUseScan {
    if scope != 0 && scope != 1 {
        return RuntimeFileUseScan {
            success: false,
            message: "占用检测范围无效，未检测或结束进程。".to_string(),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
    }
    let files = collect_target_files(scope);
    if files.is_empty() {
        return RuntimeFileUseScan {
            success: true,
            message: "未发现正在占用目标运行库 DLL 的进程。".to_string(),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
    }

    let mut session_handle: u32 = 0;
    let mut key_buf = [0u16; 64];
    let st = unsafe { RmStartSession(&mut session_handle, 0, key_buf.as_mut_ptr()) };
    if st != 0 {
        return RuntimeFileUseScan {
            success: false,
            message: format!("启动 Restart Manager 会话失败（错误 {st}）。"),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
    }

    let wide_files: Vec<Vec<u16>> = files
        .iter()
        .map(|p| {
            p.to_string_lossy()
                .encode_utf16()
                .chain(std::iter::once(0))
                .collect()
        })
        .collect();
    let ptrs: Vec<*const u16> = wide_files.iter().map(|v| v.as_ptr()).collect();

    let reg_st = unsafe {
        RmRegisterResources(
            session_handle,
            ptrs.len() as u32,
            ptrs.as_ptr(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
        )
    };
    if reg_st != 0 {
        unsafe {
            RmEndSession(session_handle);
        }
        return RuntimeFileUseScan {
            success: false,
            message: format!("注册占用检测文件失败（错误 {reg_st}）。"),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
    }

    let mut needed = 0u32;
    let mut count = 0u32;
    let mut reboot = 0u32;
    let mut procs_raw: Vec<RmProcessInfo> = Vec::new();
    let mut list_st = unsafe {
        RmGetList(
            session_handle,
            &mut needed,
            &mut count,
            std::ptr::null_mut(),
            &mut reboot,
        )
    };
    for _ in 0..6 {
        if list_st != 234 /* ERROR_MORE_DATA */ || needed == 0 {
            break;
        }
        if needed > 512 {
            unsafe {
                RmEndSession(session_handle);
            }
            return RuntimeFileUseScan {
                success: false,
                message: "文件占用进程过多，未返回不完整名单。".to_string(),
                processes: Vec::new(),
                snapshot_id: String::new(),
                scope,
            };
        }
        let alloc = (needed as usize).saturating_add(16).min(576);
        procs_raw = vec![unsafe { std::mem::zeroed() }; alloc];
        count = alloc as u32;
        list_st = unsafe {
            RmGetList(
                session_handle,
                &mut needed,
                &mut count,
                procs_raw.as_mut_ptr(),
                &mut reboot,
            )
        };
        if list_st == 0 {
            procs_raw.truncate(count as usize);
            break;
        }
    }
    unsafe {
        RmEndSession(session_handle);
    }
    if list_st != 0 {
        return RuntimeFileUseScan {
            success: false,
            message: format!("查询文件占用列表失败（错误 {list_st}）。"),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
    }

    let mut cur_session = 0u32;
    unsafe {
        ProcessIdToSessionId(std::process::id(), &mut cur_session);
    }

    let mut seen_pids = HashSet::new();
    let mut processes = Vec::new();
    for info in procs_raw {
        let pid = info.process.dw_process_id as i32;
        if pid <= 0 || !seen_pids.insert(pid) {
            continue;
        }
        let app_end = info
            .str_app_name
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(info.str_app_name.len());
        let app_name = String::from_utf16_lossy(&info.str_app_name[..app_end]);
        let (image_path, start_ft) = read_process_image(pid as u32)
            .unwrap_or_else(|| (String::new(), filetime_i64(info.process.process_start_time)));
        let reason = protection_reason(
            pid,
            &image_path,
            info.ts_session_id,
            cur_session,
            info.application_type,
        );
        let name = if !app_name.is_empty() {
            app_name
        } else {
            Path::new(&image_path)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("")
                .to_string()
        };
        processes.push(RuntimeFileUseProcess {
            pid,
            start_file_time: start_ft,
            name,
            image_path,
            can_close: reason.is_empty(),
            protection_reason: reason,
        });
    }
    let msg = if processes.is_empty() {
        "未发现正在占用目标运行库 DLL 的进程。".to_string()
    } else {
        format!("检测到 {} 个进程正在使用目标运行库文件。", processes.len())
    };
    RuntimeFileUseScan {
        success: true,
        message: msg,
        processes,
        snapshot_id: String::new(),
        scope,
    }
}

pub fn scan_file_use(scope: i32) -> RuntimeFileUseScan {
    let mut res = inspect_once(scope);
    if !res.success {
        return res;
    }
    let id = uuid::Uuid::new_v4().simple().to_string();
    res.snapshot_id = id.clone();
    let mut map = snapshots().lock().unwrap();
    let now = Instant::now();
    map.retain(|_, (t, _)| now.duration_since(*t) <= Duration::from_secs(300));
    map.insert(id, (now, res.clone()));
    res
}

pub fn close_file_use(args: &RuntimeFileUseCloseArgs) -> RuntimeFileUseCloseResult {
    let refuse = |msg: &str| RuntimeFileUseCloseResult {
        success: false,
        message: msg.to_string(),
        actions: Vec::new(),
    };
    if !args.confirmed || (args.force && !args.force_confirmed) {
        return refuse("尚未确认结束这些进程，未操作。强制结束需要单独确认。");
    }
    if args.process_ids.is_empty() || args.process_ids.len() > 16 || args.process_ids.iter().any(|&p| p <= 0) {
        return refuse("每次只能选择 1–16 个不重复的已核验进程。");
    }
    let approved = {
        let mut map = snapshots().lock().unwrap();
        match map.remove(&args.snapshot_id) {
            Some((t, scan)) if Instant::now().duration_since(t) <= Duration::from_secs(300) => scan,
            _ => return refuse("占用列表已过期或已使用，请重新检测并确认。"),
        }
    };
    let mut selected = Vec::new();
    for &pid in &args.process_ids {
        let Some(p) = approved.processes.iter().find(|x| x.pid == pid) else {
            return refuse("选择包含未确认或受保护进程，未操作。");
        };
        if !p.can_close {
            return refuse("选择包含未确认或受保护进程，未操作。");
        }
        selected.push(p.clone());
    }
    let mut actions = Vec::new();
    for expected in &selected {
        let Some((cur_path, cur_ft)) = read_process_image(expected.pid as u32) else {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "skipped".to_string(),
                message: "原进程已退出或身份已变化，未操作。".to_string(),
            });
            continue;
        };
        if cur_ft != expected.start_file_time || !cur_path.eq_ignore_ascii_case(&expected.image_path) {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "skipped".to_string(),
                message: "原进程身份已变化，未操作。".to_string(),
            });
            continue;
        }
        if !args.force {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "still-running".to_string(),
                message: "无法请求正常退出，可手动退出或另行确认强制结束。".to_string(),
            });
            continue;
        }
        let h: HANDLE = unsafe {
            OpenProcess(
                PROCESS_TERMINATE | PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
                0,
                expected.pid as u32,
            )
        };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "failed".to_string(),
                message: "无法打开目标进程句柄。".to_string(),
            });
            continue;
        }
        let mut exit_code = 0u32;
        let terminated = unsafe { TerminateProcess(h, 1) } != 0;
        let waited = if terminated {
            unsafe { WaitForSingleObject(h, 2000) == 0 }
        } else {
            false
        };
        let _ = unsafe { GetExitCodeProcess(h, &mut exit_code) };
        unsafe {
            CloseHandle(h);
        }
        actions.push(RuntimeFileUseAction {
            pid: expected.pid,
            status: if waited { "exited" } else { "still-running" }.to_string(),
            message: if waited {
                "进程已退出。".to_string()
            } else {
                "进程尚未退出。".to_string()
            },
        });
    }
    let success = actions.len() == selected.len()
        && actions
            .iter()
            .all(|a| a.status == "exited" || a.status == "skipped");
    let msg = actions
        .iter()
        .map(|a| format!("PID {}：{}", a.pid, a.message))
        .collect::<Vec<_>>()
        .join("\n");
    RuntimeFileUseCloseResult {
        success,
        message: msg,
        actions,
    }
}
