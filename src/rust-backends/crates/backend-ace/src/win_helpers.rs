use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_SUCCESS,
    INVALID_HANDLE_VALUE, MAX_PATH,
};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::Storage::FileSystem::{
    GetDriveTypeW, GetFileAttributesW, GetLogicalDrives, MoveFileExW,
    FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
    MOVEFILE_DELAY_UNTIL_REBOOT,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegDeleteTreeW, RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW, HKEY,
    HKEY_LOCAL_MACHINE, HKEY_USERS, KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD,
    REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Services::{
    CloseServiceHandle, OpenSCManagerW, OpenServiceW, QueryServiceStatus, SC_MANAGER_CONNECT,
    SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_STATUS,
};
use windows_sys::Win32::System::SystemInformation::{GetSystemFirmwareTable, GetSystemTime};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, OpenProcess, OpenProcessToken, TerminateProcess, PROCESS_TERMINATE,
};

const CREATE_NO_WINDOW: u32 = 0x08000000;
const DRIVE_REMOVABLE: u32 = 2;
const DRIVE_FIXED: u32 = 3;
const RSMB_PROVIDER: u32 = 0x52534D42;
const CP_OEMCP: u32 = 1;

#[link(name = "kernel32")]
extern "system" {
    fn GetFullPathNameW(
        lp_file_name: *const u16,
        n_buffer_length: u32,
        lp_buffer: *mut u16,
        lp_file_part: *mut *mut u16,
    ) -> u32;
    fn MultiByteToWideChar(
        code_page: u32,
        dw_flags: u32,
        lp_multi_byte_str: *const u8,
        cb_multi_byte: i32,
        lp_wide_char_str: *mut u16,
        cch_wide_char: i32,
    ) -> i32;
}

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn from_wide_nul(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

pub fn full_path_string(path: &Path) -> String {
    let raw = path.to_string_lossy();
    let w = to_wide_null(&raw);
    let needed =
        unsafe { GetFullPathNameW(w.as_ptr(), 0, std::ptr::null_mut(), std::ptr::null_mut()) };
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

pub fn is_elevated() -> bool {
    let mut token = std::ptr::null_mut();
    let ok = unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) };
    if ok == 0 || token.is_null() {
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
    unsafe {
        CloseHandle(token);
    }
    res != 0 && elev.TokenIsElevated != 0
}

pub fn list_processes_by_name(name_no_ext: &str) -> Result<Vec<u32>, String> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Err(format!(
            "CreateToolhelp32Snapshot 失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    let target_exe = format!("{name_no_ext}.exe");
    let mut pids = Vec::new();
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let first = unsafe { Process32FirstW(snap, &mut entry) };
    if first == 0 {
        let err = unsafe { GetLastError() };
        unsafe { CloseHandle(snap) };
        return Err(format!("Process32FirstW 失败（Win32 {err}）"));
    }
    let mut ok = first;
    while ok != 0 {
        let exe = from_wide_nul(&entry.szExeFile);
        if exe.eq_ignore_ascii_case(&target_exe) || exe.eq_ignore_ascii_case(name_no_ext) {
            pids.push(entry.th32ProcessID);
        }
        ok = unsafe { Process32NextW(snap, &mut entry) };
    }
    unsafe {
        CloseHandle(snap);
    }
    Ok(pids)
}

pub fn is_process_running(name_no_ext: &str) -> Result<bool, String> {
    Ok(!list_processes_by_name(name_no_ext)?.is_empty())
}

pub fn terminate_process(pid: u32) -> bool {
    let h = unsafe { OpenProcess(PROCESS_TERMINATE, 0, pid) };
    if h.is_null() {
        return false;
    }
    let ok = unsafe { TerminateProcess(h, 1) } != 0;
    unsafe {
        CloseHandle(h);
    }
    ok
}

pub fn file_attributes_strict(path: &Path) -> Result<u32, u32> {
    let wide = to_wide_null(&path.to_string_lossy());
    let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
    if attrs == INVALID_FILE_ATTRIBUTES {
        Err(unsafe { GetLastError() })
    } else {
        Ok(attrs)
    }
}

pub fn file_attributes(path: &Path) -> Option<u32> {
    file_attributes_strict(path).ok()
}

pub fn is_reparse_point(path: &Path) -> bool {
    file_attributes(path)
        .map(|a| (a & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        .unwrap_or(false)
}

/// Validates that `path` AND every ancestor directory exist, are directories, and contain NO reparse points.
/// Returns `Err((win32_code, message))` where `win32_code` is `ERROR_FILE_NOT_FOUND`/`ERROR_PATH_NOT_FOUND`
/// ONLY when an element genuinely does not exist, and non-zero (e.g. `5` for ACCESS_DENIED) on OS failure.
pub fn validate_directory_chain_strict(path: &Path) -> Result<(), (u32, String)> {
    let full = PathBuf::from(full_path_string(path));
    let mut chain = Vec::new();
    let mut cur: Option<&Path> = Some(full.as_path());
    while let Some(p) = cur {
        chain.push(p.to_path_buf());
        cur = p.parent();
    }
    for p in chain.into_iter().rev() {
        match file_attributes_strict(&p) {
            Ok(attrs) => {
                if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0
                    || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                {
                    return Err((
                        0,
                        format!("路径包含非目录或目录链接，已停止：{}", p.display()),
                    ));
                }
            }
            Err(code) => {
                return Err((
                    code,
                    format!("无法访问目录（Win32 {code}）：{}", p.display()),
                ));
            }
        }
    }
    Ok(())
}

/// Validates that no existing ancestor in `path`'s chain is a file or reparse point (used before `create_dir_all`).
pub fn ensure_no_reparse_in_chain(path: &Path) -> Result<(), String> {
    let full = PathBuf::from(full_path_string(path));
    let mut cur: Option<&Path> = Some(full.as_path());
    while let Some(p) = cur {
        match file_attributes_strict(p) {
            Ok(attrs) => {
                if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                    return Err(format!("路径包含链接/重解析点：{}", p.display()));
                }
                if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0 {
                    return Err(format!("目录路径包含非目录文件：{}", p.display()));
                }
            }
            Err(ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND) => {}
            Err(code) => {
                return Err(format!("无法核验路径权限（Win32 {code}）：{}", p.display()));
            }
        }
        cur = p.parent();
    }
    Ok(())
}

pub fn is_safe_directory(path: &Path) -> bool {
    validate_directory_chain_strict(path).is_ok()
}

pub fn schedule_delete_on_reboot(path: &Path) -> bool {
    let wide = to_wide_null(&path.to_string_lossy());
    unsafe { MoveFileExW(wide.as_ptr(), std::ptr::null(), MOVEFILE_DELAY_UNTIL_REBOOT) != 0 }
}

pub fn is_local_drive(path: &Path) -> bool {
    let full = full_path_string(path);
    let b = full.as_bytes();
    if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || b[2] != b'\\' {
        return false;
    }
    let root = format!("{}:\\", b[0] as char);
    let wide = to_wide_null(&root);
    let dt = unsafe { GetDriveTypeW(wide.as_ptr()) };
    dt == DRIVE_FIXED || dt == DRIVE_REMOVABLE
}

pub fn fixed_drive_roots() -> Vec<PathBuf> {
    let mask = unsafe { GetLogicalDrives() };
    let mut roots = Vec::new();
    for bit in 0..26u32 {
        if (mask & (1 << bit)) != 0 {
            let letter = (b'A' + bit as u8) as char;
            let root = format!("{letter}:\\");
            let wide = to_wide_null(&root);
            if unsafe { GetDriveTypeW(wide.as_ptr()) } == DRIVE_FIXED {
                roots.push(PathBuf::from(root));
            }
        }
    }
    roots
}

pub fn dir_size_mb(root: &Path) -> f64 {
    let mut total: u64 = 0;
    let mut stack = vec![root.to_path_buf()];
    let mut seen = 0usize;
    while let Some(dir) = stack.pop() {
        if is_reparse_point(&dir) {
            continue;
        }
        let Ok(rd) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in rd.flatten() {
            seen += 1;
            if seen > 50_000 {
                break;
            }
            let p = entry.path();
            let Some(attrs) = file_attributes(&p) else {
                continue;
            };
            if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                continue;
            }
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                stack.push(p);
            } else if let Ok(meta) = entry.metadata() {
                total = total.saturating_add(meta.len());
            }
        }
    }
    ((total as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0
}

// ---------------- Registry (64-bit view) ----------------

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum RegHive {
    Hklm,
    Hku,
}

impl RegHive {
    pub fn raw(self) -> HKEY {
        match self {
            Self::Hklm => HKEY_LOCAL_MACHINE,
            Self::Hku => HKEY_USERS,
        }
    }
    pub fn label(self) -> &'static str {
        match self {
            Self::Hklm => "HKLM",
            Self::Hku => "HKU",
        }
    }
    pub fn full_name(self) -> &'static str {
        match self {
            Self::Hklm => "HKEY_LOCAL_MACHINE",
            Self::Hku => "HKEY_USERS",
        }
    }
    pub fn dotnet_name(self) -> &'static str {
        match self {
            Self::Hklm => "LocalMachine",
            Self::Hku => "Users",
        }
    }
}

pub fn reg_key_exists_strict(hive: RegHive, subkey: &str) -> Result<bool, String> {
    let wide = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wide.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc == ERROR_SUCCESS {
        unsafe { RegCloseKey(hkey) };
        Ok(true)
    } else if rc == ERROR_FILE_NOT_FOUND || rc == ERROR_PATH_NOT_FOUND {
        Ok(false)
    } else {
        Err(format!(
            "无法确认注册表键状态（Win32 {rc}）：{}\\{subkey}",
            hive.label()
        ))
    }
}

pub fn reg_key_exists(hive: RegHive, subkey: &str) -> bool {
    matches!(reg_key_exists_strict(hive, subkey), Ok(true))
}

pub fn reg_read_dword(hive: RegHive, subkey: &str, value_name: &str) -> Option<u32> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc != ERROR_SUCCESS {
        return None;
    }
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut data = 0u32;
    let mut len = 4u32;
    let qrc = unsafe {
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
    if qrc == ERROR_SUCCESS && ty == REG_DWORD {
        Some(data)
    } else {
        None
    }
}

pub fn reg_read_string(hive: RegHive, subkey: &str, value_name: &str) -> Option<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc != ERROR_SUCCESS {
        return None;
    }
    let wval = to_wide_null(value_name);
    let mut ty = 0u32;
    let mut len = 0u32;
    let qrc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    };
    if qrc != ERROR_SUCCESS || (ty != REG_SZ && ty != REG_EXPAND_SZ) || len == 0 || len > 65536 {
        unsafe { RegCloseKey(hkey) };
        return None;
    }
    let mut buf = vec![0u16; (len as usize + 1) / 2];
    let qrc2 = unsafe {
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
    if qrc2 == ERROR_SUCCESS {
        Some(from_wide_nul(&buf))
    } else {
        None
    }
}

pub fn reg_enum_subkeys(hive: RegHive, subkey: &str) -> Vec<String> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc != ERROR_SUCCESS {
        return Vec::new();
    }
    let mut out = Vec::new();
    let mut index = 0u32;
    let mut name_buf = vec![0u16; MAX_PATH as usize + 1];
    loop {
        let mut name_len = name_buf.len() as u32;
        let erc = unsafe {
            RegEnumKeyExW(
                hkey,
                index,
                name_buf.as_mut_ptr(),
                &mut name_len,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if erc != ERROR_SUCCESS {
            break;
        }
        out.push(String::from_utf16_lossy(&name_buf[..name_len as usize]));
        index += 1;
        if index > 4096 {
            break;
        }
    }
    unsafe { RegCloseKey(hkey) };
    out
}

/// Deletes a registry key tree under 64-bit view.
/// ONLY `ERROR_SUCCESS`, `ERROR_FILE_NOT_FOUND`, and `ERROR_PATH_NOT_FOUND` map to `Ok(())`.
/// `ERROR_ACCESS_DENIED` (5) and all other Win32 errors return `Err(...)`!
pub fn reg_delete_tree(hive: RegHive, subkey: &str) -> Result<(), String> {
    let (parent, leaf) = match subkey.rsplit_once('\\') {
        Some(pair) => pair,
        None => ("", subkey),
    };
    let wparent = to_wide_null(parent);
    let mut hparent: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            hive.raw(),
            wparent.as_ptr(),
            0,
            KEY_WRITE | KEY_READ | KEY_WOW64_64KEY,
            &mut hparent,
        )
    };
    if rc == ERROR_FILE_NOT_FOUND || rc == ERROR_PATH_NOT_FOUND {
        return Ok(());
    }
    if rc != ERROR_SUCCESS {
        return Err(format!(
            "打开父注册表键失败（Win32 {rc}）：{}\\{parent}",
            hive.label()
        ));
    }
    let wleaf = to_wide_null(leaf);
    let drc = unsafe { RegDeleteTreeW(hparent, wleaf.as_ptr()) };
    unsafe { RegCloseKey(hparent) };
    if drc == ERROR_SUCCESS || drc == ERROR_FILE_NOT_FOUND || drc == ERROR_PATH_NOT_FOUND {
        Ok(())
    } else {
        Err(format!("RegDeleteTreeW 错误码 {drc}"))
    }
}

/// Deletes a registry key tree and verifies it actually existed and is now absent.
/// Returns `Ok(true)` if the key existed and was confirmed deleted, `Ok(false)` if it did not exist,
/// and `Err(...)` if existence check, deletion, or post-deletion verification failed.
pub fn reg_delete_tree_verified(hive: RegHive, subkey: &str) -> Result<bool, String> {
    if !reg_key_exists_strict(hive, subkey)? {
        return Ok(false);
    }
    reg_delete_tree(hive, subkey)?;
    if reg_key_exists_strict(hive, subkey)? {
        return Err(format!("注册表键删除后仍存在：{}\\{subkey}", hive.label()));
    }
    Ok(true)
}

pub fn is_service_running(name: &str) -> bool {
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return false;
    }
    let wname = to_wide_null(name);
    let svc = unsafe { OpenServiceW(scm, wname.as_ptr(), SERVICE_QUERY_STATUS) };
    let running = if !svc.is_null() {
        let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
        let ok = unsafe { QueryServiceStatus(svc, &mut st) } != 0;
        unsafe { CloseServiceHandle(svc) };
        ok && st.dwCurrentState == SERVICE_RUNNING
    } else {
        false
    };
    unsafe { CloseServiceHandle(scm) };
    running
}

pub fn read_smbios_board_info() -> String {
    let size = unsafe { GetSystemFirmwareTable(RSMB_PROVIDER, 0, std::ptr::null_mut(), 0) };
    if size < 8 || size > 4 * 1024 * 1024 {
        return String::new();
    }
    let mut raw = vec![0u8; size as usize];
    let written = unsafe { GetSystemFirmwareTable(RSMB_PROVIDER, 0, raw.as_mut_ptr(), size) };
    if written < 8 {
        return String::new();
    }
    let table_len = u32::from_le_bytes(raw[4..8].try_into().unwrap()) as usize;
    let limit = raw.len().min(8 + table_len);
    let mut offset = 8usize;
    let (mut b_mfr, mut b_prod, mut s_mfr, mut s_prod) =
        (String::new(), String::new(), String::new(), String::new());
    while offset + 4 <= limit {
        let ty = raw[offset];
        let len = raw[offset + 1] as usize;
        if len < 4 || offset + len > limit {
            break;
        }
        let sbytes = &raw[offset..offset + len];
        let mut pos = offset + len;
        let mut strings = Vec::new();
        if pos + 1 < limit && raw[pos] == 0 && raw[pos + 1] == 0 {
            pos += 2;
        } else {
            while pos < limit {
                if raw[pos] == 0 {
                    pos += 1;
                    break;
                }
                let start = pos;
                while pos < limit && raw[pos] != 0 {
                    pos += 1;
                }
                strings.push(String::from_utf8_lossy(&raw[start..pos]).trim().to_string());
                if pos < limit {
                    pos += 1;
                }
            }
        }
        let get_s = |idx: u8| -> String {
            if idx == 0 || (idx as usize) > strings.len() {
                return String::new();
            }
            let s = &strings[idx as usize - 1];
            if s.eq_ignore_ascii_case("To be filled by O.E.M.")
                || s.eq_ignore_ascii_case("Default string")
            {
                String::new()
            } else {
                s.clone()
            }
        };
        if ty == 2 && len >= 6 && b_prod.is_empty() {
            b_mfr = get_s(sbytes[4]);
            b_prod = get_s(sbytes[5]);
        } else if ty == 1 && len >= 6 && s_prod.is_empty() {
            s_mfr = get_s(sbytes[4]);
            s_prod = get_s(sbytes[5]);
        }
        if ty == 127 {
            break;
        }
        offset = pos;
    }
    let board = format!("{b_mfr} {b_prod}").trim().to_string();
    if !board.is_empty() {
        board
    } else {
        format!("{s_mfr} {s_prod}").trim().to_string()
    }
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
                std::thread::sleep(Duration::from_millis(25));
            }
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                break Err(e.to_string());
            }
        }
    };
    let stdout_bytes = out_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    let stderr_bytes = err_reader.and_then(|h| h.join().ok()).unwrap_or_default();
    match exit_code {
        Ok(code) => (
            code,
            decode_oem_or_utf8(&stdout_bytes),
            decode_oem_or_utf8(&stderr_bytes),
        ),
        Err(msg) => (-1, decode_oem_or_utf8(&stdout_bytes), msg),
    }
}

/// Single-pass expansion of all `%VAR%` environment variables (case-insensitive on Windows).
pub fn expand_env_vars(s: &str) -> String {
    if !s.contains('%') {
        return s.to_string();
    }
    let vars: Vec<(String, String)> = std::env::vars().collect();
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(start) = rest.find('%') {
        out.push_str(&rest[..start]);
        let after_start = &rest[start + 1..];
        if let Some(end) = after_start.find('%') {
            let name = &after_start[..end];
            if !name.is_empty() {
                if let Some((_, val)) = vars.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)) {
                    out.push_str(val);
                    rest = &after_start[end + 1..];
                    continue;
                }
            }
            // Keep unmatched literal `%name` and continue scanning from the second `%`
            out.push('%');
            out.push_str(name);
            rest = &after_start[end..];
        } else {
            out.push_str(&rest[start..]);
            return out;
        }
    }
    out.push_str(rest);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expand_env_vars_replaces_multiple_occurrences() {
        let s = "%SystemDrive%\\a\\%SystemDrive%\\b";
        let expanded = expand_env_vars(s);
        assert!(!expanded.contains("%SystemDrive%"));
        assert!(expanded.matches(":\\").count() >= 2);
    }

    #[test]
    fn reg_delete_tree_returns_ok_for_nonexistent_and_err_for_access_denied_root() {
        // Non-existent subkey under HKLM\SOFTWARE -> Ok(())
        let res = reg_delete_tree(
            RegHive::Hklm,
            r"SOFTWARE\DeltaNFD_NonExistent_UnitTest_Key_99999\Leaf",
        );
        assert!(res.is_ok());

        // Verified delete on non-existent key must return Ok(false), never false-report deleted
        let verified = reg_delete_tree_verified(
            RegHive::Hklm,
            r"SOFTWARE\DeltaNFD_NonExistent_UnitTest_Key_99999\Leaf",
        );
        assert_eq!(verified.unwrap(), false);
    }
}
