use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    CloseHandle, ERROR_SUCCESS, INVALID_HANDLE_VALUE, MAX_PATH,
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
    RegCloseKey, RegDeleteTreeW, RegEnumKeyExW, RegEnumValueW, RegOpenKeyExW, RegQueryValueExW,
    HKEY, HKEY_LOCAL_MACHINE, HKEY_USERS, KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD,
    REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Services::{
    CloseServiceHandle, OpenSCManagerW, OpenServiceW, QueryServiceStatus, SC_MANAGER_CONNECT,
    SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_STATUS,
};
use windows_sys::Win32::System::SystemInformation::GetSystemFirmwareTable;
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, OpenProcess, OpenProcessToken, TerminateProcess, PROCESS_TERMINATE,
};

const CREATE_NO_WINDOW: u32 = 0x08000000;
const DRIVE_FIXED: u32 = 3;
const RSMB_PROVIDER: u32 = 0x52534D42;

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn from_wide_nul(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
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
    let mut ok = unsafe { Process32FirstW(snap, &mut entry) };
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

pub fn file_attributes(path: &Path) -> Option<u32> {
    let wide = to_wide_null(&path.to_string_lossy());
    let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
    if attrs == INVALID_FILE_ATTRIBUTES {
        None
    } else {
        Some(attrs)
    }
}

pub fn is_reparse_point(path: &Path) -> bool {
    file_attributes(path)
        .map(|a| (a & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        .unwrap_or(false)
}

pub fn is_safe_directory(path: &Path) -> bool {
    let mut cur: Option<&Path> = Some(path);
    let mut first = true;
    while let Some(p) = cur {
        let Some(attrs) = file_attributes(p) else {
            return false;
        };
        if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0 || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
            return false;
        }
        if first {
            first = false;
        }
        cur = p.parent();
    }
    true
}

pub fn schedule_delete_on_reboot(path: &Path) -> bool {
    let wide = to_wide_null(&path.to_string_lossy());
    unsafe { MoveFileExW(wide.as_ptr(), std::ptr::null(), MOVEFILE_DELAY_UNTIL_REBOOT) != 0 }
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

pub fn reg_key_exists(hive: RegHive, subkey: &str) -> bool {
    let wide = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wide.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) };
    if rc == ERROR_SUCCESS {
        unsafe { RegCloseKey(hkey) };
        true
    } else {
        false
    }
}

pub fn reg_read_dword(hive: RegHive, subkey: &str, value_name: &str) -> Option<u32> {
    let wsub = to_wide_null(subkey);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) };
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
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) };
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
    let rc = unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) };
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

pub fn reg_collect_string_values_shallow(hive: RegHive, subkey: &str, max_depth: usize) -> Vec<String> {
    let mut out = Vec::new();
    let mut stack = vec![(subkey.to_string(), 0usize)];
    let mut visited = 0usize;
    while let Some((path, depth)) = stack.pop() {
        visited += 1;
        if visited > 64 {
            break;
        }
        let wsub = to_wide_null(&path);
        let mut hkey: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hive.raw(), wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
            continue;
        }
        let mut idx = 0u32;
        let mut name_buf = vec![0u16; 256];
        let mut data_buf = vec![0u8; 4096];
        loop {
            let mut nlen = name_buf.len() as u32;
            let mut dlen = data_buf.len() as u32;
            let mut ty = 0u32;
            let rc = unsafe {
                RegEnumValueW(
                    hkey,
                    idx,
                    name_buf.as_mut_ptr(),
                    &mut nlen,
                    std::ptr::null_mut(),
                    &mut ty,
                    data_buf.as_mut_ptr(),
                    &mut dlen,
                )
            };
            if rc != ERROR_SUCCESS {
                break;
            }
            if (ty == REG_SZ || ty == REG_EXPAND_SZ) && dlen >= 2 {
                let u16s: Vec<u16> = data_buf[..dlen as usize]
                    .chunks_exact(2)
                    .map(|c| u16::from_le_bytes([c[0], c[1]]))
                    .collect();
                out.push(from_wide_nul(&u16s));
            }
            idx += 1;
            if idx > 128 {
                break;
            }
        }
        unsafe { RegCloseKey(hkey) };
        if depth < max_depth {
            for child in reg_enum_subkeys(hive, &path).into_iter().take(16) {
                stack.push((format!("{path}\\{child}"), depth + 1));
            }
        }
    }
    out
}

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
    if rc != ERROR_SUCCESS {
        return Ok(());
    }
    let wleaf = to_wide_null(leaf);
    let drc = unsafe { RegDeleteTreeW(hparent, wleaf.as_ptr()) };
    unsafe { RegCloseKey(hparent) };
    if drc == ERROR_SUCCESS || drc == 2 {
        Ok(())
    } else {
        Err(format!("RegDeleteTreeW 错误码 {drc}"))
    }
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
            if s.eq_ignore_ascii_case("To be filled by O.E.M.") || s.eq_ignore_ascii_case("Default string") {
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

pub fn expand_env_vars(s: &str) -> String {
    let mut out = s.to_string();
    for (k, v) in std::env::vars() {
        let pat = format!("%{k}%");
        let lower_pat = pat.to_ascii_lowercase();
        let lower_out = out.to_ascii_lowercase();
        if let Some(idx) = lower_out.find(&lower_pat) {
            let end = idx + lower_pat.len();
            if out.is_char_boundary(idx) && out.is_char_boundary(end) {
                out.replace_range(idx..end, &v);
            }
        }
    }
    out
}
