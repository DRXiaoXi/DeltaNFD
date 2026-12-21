use crate::guard::installer_busy;
use delta_v1_backend_sdk::{app_data_root, has_reparse_point_in_chain};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Security::{EqualSid, GetTokenInformation, TokenUser, TOKEN_QUERY, TOKEN_USER};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetExitCodeProcess, GetProcessTimes, OpenProcess, OpenProcessToken,
    QueryFullProcessImageNameW, TerminateProcess, WaitForSingleObject,
    PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, PROCESS_TERMINATE,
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
    fn IsProcessCritical(h_process: HANDLE, critical: *mut i32) -> i32;
}

#[link(name = "user32")]
extern "system" {
    fn EnumWindows(
        lp_enum_func: unsafe extern "system" fn(isize, isize) -> i32,
        l_param: isize,
    ) -> i32;
    fn GetWindowThreadProcessId(h_wnd: isize, lpdw_process_id: *mut u32) -> u32;
    fn IsWindowVisible(h_wnd: isize) -> i32;
    fn GetWindow(h_wnd: isize, u_cmd: u32) -> isize;
    fn PostMessageW(h_wnd: isize, msg: u32, w_param: usize, l_param: isize) -> i32;
}

const WM_CLOSE: u32 = 0x0010;
const GW_OWNER: u32 = 4;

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

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn path_is_reparse_point(path: &Path) -> bool {
    let w = to_wide(&path.to_string_lossy());
    let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
    attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
}

fn filetime_i64(ft: FILETIME) -> i64 {
    (((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)) as i64
}

fn same_identity(a: &RuntimeFileUseProcess, b: &RuntimeFileUseProcess) -> bool {
    a.pid == b.pid
        && a.start_file_time > 0
        && a.start_file_time == b.start_file_time
        && !a.image_path.is_empty()
        && a.image_path.eq_ignore_ascii_case(&b.image_path)
}

fn read_process_identity_handle(h: HANDLE) -> Option<(String, i64)> {
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    let times_ok = unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } != 0;
    let mut buf = vec![0u16; 4096];
    let mut len = buf.len() as u32;
    let path_ok = unsafe { QueryFullProcessImageNameW(h, 0, buf.as_mut_ptr(), &mut len) } != 0;
    if times_ok && path_ok && len > 0 {
        Some((
            String::from_utf16_lossy(&buf[..len as usize]),
            filetime_i64(creation),
        ))
    } else {
        None
    }
}

/// Fail-closed: returns `true` (treat as critical / refuse to terminate) whenever
/// `IsProcessCritical` fails OR reports the process is critical.
fn is_handle_critical_or_unknown(h: HANDLE) -> bool {
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return true;
    }
    let mut crit: i32 = 0;
    let ok = unsafe { IsProcessCritical(h, &mut crit) };
    ok == 0 || crit != 0
}

fn read_token_user_buf(h_proc: HANDLE) -> Option<Vec<u8>> {
    let mut tok: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(h_proc, TOKEN_QUERY, &mut tok) } == 0 || tok.is_null() {
        return None;
    }
    let mut needed = 0u32;
    unsafe { GetTokenInformation(tok, TokenUser, std::ptr::null_mut(), 0, &mut needed) };
    if needed == 0 || needed > 4096 {
        unsafe { CloseHandle(tok) };
        return None;
    }
    let mut buf = vec![0u8; needed as usize];
    let ok = unsafe {
        GetTokenInformation(
            tok,
            TokenUser,
            buf.as_mut_ptr() as *mut c_void,
            needed,
            &mut needed,
        ) != 0
    };
    unsafe { CloseHandle(tok) };
    if ok {
        Some(buf)
    } else {
        None
    }
}

fn same_user_sid_as_current(h_target: HANDLE) -> bool {
    let Some(my_buf) = read_token_user_buf(unsafe { GetCurrentProcess() }) else {
        return false;
    };
    let Some(tgt_buf) = read_token_user_buf(h_target) else {
        return false;
    };
    let my_tu = unsafe { &*(my_buf.as_ptr() as *const TOKEN_USER) };
    let tgt_tu = unsafe { &*(tgt_buf.as_ptr() as *const TOKEN_USER) };
    if my_tu.User.Sid.is_null() || tgt_tu.User.Sid.is_null() {
        return false;
    }
    unsafe { EqualSid(my_tu.User.Sid, tgt_tu.User.Sid) != 0 }
}

fn post_wm_close_to_pid(pid: u32) -> bool {
    struct Ctx {
        pid: u32,
        sent: bool,
    }
    unsafe extern "system" fn enum_cb(hwnd: isize, lparam: isize) -> i32 {
        let ctx = &mut *(lparam as *mut Ctx);
        let mut win_pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut win_pid);
        if win_pid == ctx.pid
            && IsWindowVisible(hwnd) != 0
            && GetWindow(hwnd, GW_OWNER) == 0
            && PostMessageW(hwnd, WM_CLOSE, 0, 0) != 0
        {
            ctx.sent = true;
        }
        1
    }
    let mut ctx = Ctx { pid, sent: false };
    unsafe {
        EnumWindows(enum_cb, &mut ctx as *mut Ctx as isize);
    }
    ctx.sent
}

fn read_custom_game_exe_from_settings() -> Option<String> {
    let settings_path = app_data_root().join("settings.json");
    let map = delta_v1_backend_sdk::read_settings_json_object(&settings_path)
        .ok()
        .flatten()?;
    if !map
        .get("CustomGameModeEnabled")
        .and_then(|v| v.as_bool())
        .unwrap_or(false)
    {
        return None;
    }
    let raw = map
        .get("CustomGameExecutablePath")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())?;
    Some(delta_v1_backend_sdk::full_windows_path(Path::new(raw)))
}

fn matches_custom_game_target(image: &str, custom_exe: Option<&str>) -> bool {
    let Some(target) = custom_exe else {
        return false;
    };
    if target.trim().is_empty() || image.trim().is_empty() {
        return false;
    }
    let norm_img = delta_v1_backend_sdk::full_windows_path(Path::new(image));
    let norm_target = delta_v1_backend_sdk::full_windows_path(Path::new(target));
    norm_img.eq_ignore_ascii_case(&norm_target)
}

fn looks_like_installer_metadata(text: &str) -> bool {
    let low = text.to_ascii_lowercase();
    if low.contains("installer")
        || low.contains("redistributable")
        || low.contains("安装程序")
        || low.contains("安装器")
        || low.contains("安装包")
    {
        return true;
    }
    // Word-boundary check for "setup"
    for tok in low.split(|c: char| !c.is_ascii_alphanumeric()) {
        if tok == "setup" {
            return true;
        }
    }
    false
}

/// Evaluates protection rules using the ALREADY-HELD process handle (no second `OpenProcess` by PID,
/// eliminating PID-reuse TOCTOU inside `inspect_once`).
fn protection_reason_with_handle(
    pid: i32,
    h: HANDLE,
    image: &str,
    session: u32,
    cur_session: u32,
    app_type: u32,
) -> String {
    if pid <= 4 || pid == std::process::id() as i32 {
        return "系统或当前工具进程，不能在此结束。".to_string();
    }
    if is_handle_critical_or_unknown(h) {
        return "关键进程或无法确认关键状态，不能在此结束。".to_string();
    }
    let same_sid = same_user_sid_as_current(h);
    if session == 0 || session != cur_session || !same_sid {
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
        .trim_end_matches('\\')
        .to_ascii_lowercase();
    if lower.starts_with(&format!("{win_dir}\\")) {
        return "Windows 组件，不能在此结束。".to_string();
    }
    if let Ok(self_exe) = std::env::current_exe() {
        if let Some(app_root) = self_exe.parent().and_then(|p| {
            // If running from Backends\, protect the whole app root too.
            if p.file_name()
                .and_then(|s| s.to_str())
                .is_some_and(|n| n.eq_ignore_ascii_case("Backends"))
            {
                p.parent()
            } else {
                Some(p)
            }
        }) {
            let root_low = app_root
                .to_string_lossy()
                .trim_end_matches('\\')
                .to_ascii_lowercase();
            if !root_low.is_empty() && lower.starts_with(&format!("{root_low}\\")) {
                return "本工具或官方后端，不能在此结束。".to_string();
            }
        }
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
    let custom_game_exe = read_custom_game_exe_from_settings();
    if lower.contains("\\anticheatexpert\\")
        || stem.starts_with("ace-")
        || matches_custom_game_target(image, custom_game_exe.as_deref())
        || matches!(
            stem,
            "sguard64"
                | "sguardsvc64"
                | "sguardupdate64"
                | "acetray"
                | "deltaforceclient-win64-shipping"
        )
    {
        return "游戏本体或反作弊（ACE）进程，不能在此结束。".to_string();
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
    if let Ok(details) = delta_v1_backend_sdk::read_pe_version_details(Path::new(image)) {
        if looks_like_installer_metadata(&details.product_name)
            || looks_like_installer_metadata(&details.file_description)
            || looks_like_installer_metadata(&details.original_filename)
        {
            return "文件身份属于安装器，不能在此结束。".to_string();
        }
    }
    String::new()
}

fn legacy_dll_names() -> Vec<String> {
    let mut names = Vec::new();
    for ver in ["80", "90", "100", "110", "120"] {
        for pfx in ["msvcr", "msvcp", "mfc", "mfcm", "vcomp", "atl"] {
            names.push(format!("{pfx}{ver}.dll"));
        }
        names.push(format!("mfc{ver}u.dll"));
        names.push(format!("mfcm{ver}u.dll"));
        names.push(format!("mfc{ver}enu.dll"));
    }
    names
}

fn is_vc80_or_vc90_sxs_dir_name(dname: &str) -> bool {
    let low = dname.to_ascii_lowercase();
    let rest = if let Some(r) = low.strip_prefix("amd64_microsoft.vc") {
        r
    } else if let Some(r) = low.strip_prefix("x86_microsoft.vc") {
        r
    } else {
        return false;
    };
    let after_ver = if let Some(r) = rest.strip_prefix("80.") {
        r
    } else if let Some(r) = rest.strip_prefix("90.") {
        r
    } else {
        return false;
    };
    after_ver.starts_with("crt_")
        || after_ver.starts_with("mfc_")
        || after_ver.starts_with("mfcloc_")
        || after_ver.starts_with("atl_")
        || after_ver.starts_with("openmp_")
}

fn collect_target_files_in(scope: i32, system_dirs: &[PathBuf], win_root: &Path) -> Result<Vec<PathBuf>, String> {
    if scope != 0 && scope != 1 {
        return Err("占用检测范围无效，未检测或结束进程。".to_string());
    }
    let legacy = legacy_dll_names();
    let mut names: Vec<String> = V14_DLLS.iter().map(|s| (*s).to_string()).collect();
    if scope == 1 {
        names.extend(legacy.iter().cloned());
    }

    let mut files = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();

    for d in system_dirs {
        if !d.exists() {
            continue;
        }
        if path_is_reparse_point(d) || has_reparse_point_in_chain(d) {
            return Err("共享 C++ 系统目录包含重解析点，未继续检测。".to_string());
        }
        if !d.is_dir() {
            continue;
        }
        for n in &names {
            let p = d.join(n);
            if !p.exists() {
                continue;
            }
            if path_is_reparse_point(&p) {
                return Err("共享 C++ 文件路径异常，未继续检测。".to_string());
            }
            if p.is_file() && seen.insert(p.to_string_lossy().to_ascii_lowercase()) {
                files.push(p);
            }
        }
    }

    if scope == 1 {
        // Scan ALL matching WinSxS VC80 / VC90 side-by-side assemblies (NO 128-entry cap!).
        let winsxs = win_root.join("WinSxS");
        if winsxs.exists() {
            if path_is_reparse_point(&winsxs) || has_reparse_point_in_chain(&winsxs) {
                return Err("WinSxS 路径异常，未返回不完整的占用名单。".to_string());
            }
            if winsxs.is_dir() {
                let rd = std::fs::read_dir(&winsxs)
                    .map_err(|e| format!("无法枚举 WinSxS 目录：{e}"))?;
                for entry in rd.flatten() {
                    let dname = entry.file_name().to_string_lossy().into_owned();
                    if !is_vc80_or_vc90_sxs_dir_name(&dname) {
                        continue;
                    }
                    let sub = entry.path();
                    if path_is_reparse_point(&sub) {
                        return Err("C++ 并行程序集路径异常，未继续检测。".to_string());
                    }
                    if !sub.is_dir() {
                        continue;
                    }
                    for n in &legacy {
                        let fp = sub.join(n);
                        if !fp.exists() {
                            continue;
                        }
                        if path_is_reparse_point(&fp) {
                            return Err("共享 C++ 文件路径异常，未继续检测。".to_string());
                        }
                        if fp.is_file() && seen.insert(fp.to_string_lossy().to_ascii_lowercase()) {
                            files.push(fp);
                        }
                    }
                }
            }
        }
    }

    if files.len() > 1024 {
        return Err("共享 C++ 文件过多，未返回不完整的占用名单。".to_string());
    }
    Ok(files)
}

fn collect_target_files(scope: i32) -> Result<Vec<PathBuf>, String> {
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let win_root = PathBuf::from(&win);
    let dirs = [win_root.join("System32"), win_root.join("SysWOW64")];
    collect_target_files_in(scope, &dirs, &win_root)
}

fn active_installer_blocker() -> Option<String> {
    if installer_busy() || app_data_root().join("runtime-repair-active.json").exists() {
        Some("安装事务正在运行或待核对，请先等待并核对；不会在安装过程中结束进程。".to_string())
    } else {
        None
    }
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
    let files = match collect_target_files(scope) {
        Ok(f) => f,
        Err(msg) => {
            return RuntimeFileUseScan {
                success: false,
                message: format!("Windows 文件占用检测未完成：{msg}"),
                processes: Vec::new(),
                snapshot_id: String::new(),
                scope,
            };
        }
    };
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
        let rm_start_ft = filetime_i64(info.process.process_start_time);

        // Hold ONE process handle across identity read + RM start-time verification + critical/SID checks
        // to eliminate PID reuse race in inspect_once.
        let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid as u32) };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            processes.push(RuntimeFileUseProcess {
                pid,
                start_file_time: rm_start_ft,
                name: app_name,
                image_path: String::new(),
                can_close: false,
                protection_reason: "无法读取完整进程身份，只能手动处理。".to_string(),
            });
            continue;
        }
        let ident = read_process_identity_handle(h);
        let Some((image_path, actual_start_ft)) = ident else {
            unsafe {
                CloseHandle(h);
            }
            processes.push(RuntimeFileUseProcess {
                pid,
                start_file_time: rm_start_ft,
                name: app_name,
                image_path: String::new(),
                can_close: false,
                protection_reason: "无法读取完整进程身份，只能手动处理。".to_string(),
            });
            continue;
        };

        let mut proc_session = info.ts_session_id;
        unsafe {
            let _ = ProcessIdToSessionId(pid as u32, &mut proc_session);
        }

        let reason = if rm_start_ft <= 0 || actual_start_ft != rm_start_ft {
            "检测期间进程身份变化，请重新检测。".to_string()
        } else {
            protection_reason_with_handle(
                pid,
                h,
                &image_path,
                proc_session,
                cur_session,
                info.application_type,
            )
        };
        unsafe {
            CloseHandle(h);
        }

        let name = if !app_name.trim().is_empty() {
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
            start_file_time: actual_start_ft,
            name,
            image_path,
            can_close: reason.is_empty(),
            protection_reason: reason,
        });
    }
    if processes.len() > 256 {
        return RuntimeFileUseScan {
            success: false,
            message: "占用进程列表不完整或身份冲突，请重新检测。".to_string(),
            processes: Vec::new(),
            snapshot_id: String::new(),
            scope,
        };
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
    while map.len() >= 4 {
        if let Some(oldest_key) = map
            .iter()
            .min_by_key(|(_, (t, _))| *t)
            .map(|(k, _)| k.clone())
        {
            map.remove(&oldest_key);
        } else {
            break;
        }
    }
    map.insert(id, (now, res.clone()));
    res
}

pub fn close_file_use(args: &RuntimeFileUseCloseArgs) -> RuntimeFileUseCloseResult {
    close_file_use_with_cancel(args, &|| false)
}

pub fn close_file_use_with_cancel(
    args: &RuntimeFileUseCloseArgs,
    is_cancelled: &dyn Fn() -> bool,
) -> RuntimeFileUseCloseResult {
    let refuse = |msg: &str| RuntimeFileUseCloseResult {
        success: false,
        message: msg.to_string(),
        actions: Vec::new(),
    };
    if !args.confirmed || (args.force && !args.force_confirmed) {
        return refuse("尚未确认结束这些进程，未操作。强制结束需要单独确认。");
    }
    if args.process_ids.is_empty()
        || args.process_ids.len() > 16
        || args.process_ids.iter().any(|&p| p <= 0)
    {
        return refuse("每次只能选择 1–16 个不重复的已核验进程。");
    }
    let mut unique_pids = HashSet::new();
    for &pid in &args.process_ids {
        if !unique_pids.insert(pid) {
            return refuse("每次只能选择 1–16 个不重复的已核验进程。");
        }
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
        if !p.can_close || p.start_file_time <= 0 || p.image_path.is_empty() {
            return refuse("选择包含未确认或受保护进程，未操作。");
        }
        selected.push(p.clone());
    }

    if let Some(blocker) = active_installer_blocker() {
        return refuse(&blocker);
    }

    // Live rescan right before closing any process (matches RuntimeFileUse.cs:77-92).
    let current = inspect_once(approved.scope);
    if !current.success {
        return refuse(&format!(
            "无法重新确认文件占用，未结束进程：{}",
            current.message
        ));
    }

    let mut cur_session = 0u32;
    unsafe {
        ProcessIdToSessionId(std::process::id(), &mut cur_session);
    }

    let mut actions = Vec::new();
    for expected in &selected {
        if is_cancelled() {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "cancelled".to_string(),
                message: "操作已取消，未继续处理剩余进程。".to_string(),
            });
            break;
        }
        if let Some(changed) = active_installer_blocker() {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "blocked".to_string(),
                message: changed,
            });
            break;
        }
        let Some(live) = current.processes.iter().find(|p| p.pid == expected.pid) else {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "skipped".to_string(),
                message: "原进程已退出、不再占用或身份已变化，未操作。".to_string(),
            });
            continue;
        };
        if !same_identity(expected, live) {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "skipped".to_string(),
                message: "原进程已退出、不再占用或身份已变化，未操作。".to_string(),
            });
            continue;
        }
        if !live.can_close {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "blocked".to_string(),
                message: live.protection_reason.clone(),
            });
            continue;
        }

        // Hold a single process handle across identity verification, fail-closed safety checks,
        // and close/terminate to eliminate PID reuse TOCTOU completely.
        let desired_access = if args.force {
            PROCESS_TERMINATE | PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        } else {
            PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        };
        let h: HANDLE = unsafe { OpenProcess(desired_access, 0, expected.pid as u32) };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            actions.push(RuntimeFileUseAction {
                pid: expected.pid,
                status: "skipped".to_string(),
                message: "原进程已退出或无法打开句柄，未操作。".to_string(),
            });
            continue;
        }
        let outcome = (|| -> RuntimeFileUseAction {
            let Some((cur_path, cur_ft)) = read_process_identity_handle(h) else {
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "skipped".to_string(),
                    message: "原进程已退出或身份无法核验，未操作。".to_string(),
                };
            };
            if cur_ft <= 0
                || cur_ft != expected.start_file_time
                || !cur_path.eq_ignore_ascii_case(&expected.image_path)
            {
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "skipped".to_string(),
                    message: "原进程身份已变化，未操作。".to_string(),
                };
            }
            let mut proc_session = 0u32;
            let got_session = unsafe { ProcessIdToSessionId(expected.pid as u32, &mut proc_session) } != 0;
            if !got_session
                || is_handle_critical_or_unknown(h)
                || !same_user_sid_as_current(h)
                || proc_session == 0
                || proc_session != cur_session
            {
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "blocked".to_string(),
                    message: "关键进程状态已变化、无法确认或不属于当前用户会话，已拒绝结束。".to_string(),
                };
            }
            if !args.force {
                let sent = post_wm_close_to_pid(expected.pid as u32);
                if sent {
                    let deadline = Instant::now() + Duration::from_secs(4);
                    while Instant::now() < deadline {
                        if unsafe { WaitForSingleObject(h, 100) } == 0 {
                            return RuntimeFileUseAction {
                                pid: expected.pid,
                                status: "exited".to_string(),
                                message: "已发送关闭消息，进程已正常退出。".to_string(),
                            };
                        }
                        if is_cancelled() {
                            return RuntimeFileUseAction {
                                pid: expected.pid,
                                status: "cancelled".to_string(),
                                message: "已发送关闭消息后操作被取消，未继续等待。".to_string(),
                            };
                        }
                    }
                }
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "still-running".to_string(),
                    message: if sent {
                        "已发送关闭消息但进程未在 4 秒内退出，可手动退出或另行确认强制结束。"
                    } else {
                        "目标进程没有可响应关闭消息的窗口，可手动退出或另行确认强制结束。"
                    }
                    .to_string(),
                };
            }
            // Final fail-closed critical re-check immediately before TerminateProcess.
            if is_handle_critical_or_unknown(h) {
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "blocked".to_string(),
                    message: "关键进程状态已变化或无法确认，未结束进程。".to_string(),
                };
            }
            if unsafe { WaitForSingleObject(h, 0) } == 0 {
                return RuntimeFileUseAction {
                    pid: expected.pid,
                    status: "exited".to_string(),
                    message: "进程已退出。".to_string(),
                };
            }
            let mut exit_code = 0u32;
            let terminated = unsafe { TerminateProcess(h, 1) } != 0;
            let wait_ms = if terminated { 2000 } else { 200 };
            let mut exited = unsafe { WaitForSingleObject(h, wait_ms) } == 0;
            if !exited && unsafe { GetExitCodeProcess(h, &mut exit_code) } != 0 && exit_code != 259 {
                exited = true;
            }
            RuntimeFileUseAction {
                pid: expected.pid,
                status: if exited { "exited" } else { "still-running" }.to_string(),
                message: if exited {
                    "进程已退出。".to_string()
                } else {
                    "进程尚未退出。".to_string()
                },
            }
        })();
        unsafe {
            CloseHandle(h);
        }
        actions.push(outcome);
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

#[cfg(test)]
mod file_use_tests {
    use super::*;

    #[test]
    fn is_handle_critical_is_fail_closed_on_invalid_or_null_handle() {
        assert!(is_handle_critical_or_unknown(std::ptr::null_mut()));
        assert!(is_handle_critical_or_unknown(INVALID_HANDLE_VALUE));
    }

    #[test]
    fn close_file_use_rejects_duplicate_pids() {
        let res = close_file_use(&RuntimeFileUseCloseArgs {
            snapshot_id: "nonexistent".to_string(),
            process_ids: vec![1234, 1234],
            confirmed: true,
            force: false,
            force_confirmed: false,
        });
        assert!(!res.success);
        assert!(res.message.contains("不重复"));
    }

    #[test]
    fn winsxs_collection_has_no_128_entry_cap_and_filters_vc80_vc90() {
        let tmp = std::env::temp_dir().join(format!("deltanfd-sxs-test-{}", uuid::Uuid::new_v4().simple()));
        let sys32 = tmp.join("System32");
        let sxs = tmp.join("WinSxS");
        std::fs::create_dir_all(&sys32).unwrap();
        std::fs::create_dir_all(&sxs).unwrap();

        // Create 150 matching VC80/VC90 assemblies (> old 128 cap) with 1 DLL each, plus 1 unrelated assembly.
        for i in 0..150usize {
            let dir = sxs.join(format!(
                "amd64_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.30729.{i:04}_none_abcd"
            ));
            std::fs::create_dir_all(&dir).unwrap();
            std::fs::write(dir.join("msvcr90.dll"), b"MZ").unwrap();
        }
        let unrelated = sxs.join("amd64_microsoft.windows.common-controls_1234");
        std::fs::create_dir_all(&unrelated).unwrap();
        std::fs::write(unrelated.join("msvcr90.dll"), b"MZ").unwrap();

        let files = collect_target_files_in(1, &[sys32], &tmp).expect("collect files");
        assert_eq!(files.len(), 150, "must return all 150 VC90 WinSxS DLLs without 128-entry cap");

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn sxs_dir_matcher_matches_vc80_vc90_families_only() {
        assert!(is_vc80_or_vc90_sxs_dir_name(
            "amd64_microsoft.vc80.crt_1fc8b3b9a1e18e3b_8.0.50727.6195_none"
        ));
        assert!(is_vc80_or_vc90_sxs_dir_name(
            "x86_microsoft.vc90.mfc_1fc8b3b9a1e18e3b_9.0.30729.6161_none"
        ));
        assert!(is_vc80_or_vc90_sxs_dir_name(
            "amd64_microsoft.vc90.openmp_1fc8b3b9a1e18e3b_9.0.30729.6161_none"
        ));
        assert!(!is_vc80_or_vc90_sxs_dir_name(
            "amd64_microsoft.vc100.crt_1fc8b3b9a1e18e3b_10.0_none"
        ));
        assert!(!is_vc80_or_vc90_sxs_dir_name(
            "arm64_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0_none"
        ));
    }
}
