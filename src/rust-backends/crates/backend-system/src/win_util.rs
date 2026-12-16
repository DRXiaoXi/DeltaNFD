use sha2::{Digest, Sha256};
use std::ffi::c_void;
use std::io::Read;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, HANDLE};
use windows_sys::Win32::Security::{
    AdjustTokenPrivileges, GetTokenInformation, LookupPrivilegeValueW, TokenElevation,
    SE_PRIVILEGE_ENABLED, TOKEN_ADJUST_PRIVILEGES, TOKEN_ELEVATION, TOKEN_PRIVILEGES, TOKEN_QUERY,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegEnumKeyExW, RegEnumValueW, RegOpenKeyExW,
    RegQueryValueExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ,
    KEY_WOW64_64KEY, KEY_WRITE, REG_BINARY, REG_DWORD, REG_EXPAND_SZ, REG_MULTI_SZ, REG_SZ,
};
use windows_sys::Win32::System::Services::{
    ChangeServiceConfigW, CloseServiceHandle, ControlService, OpenSCManagerW, OpenServiceW,
    QueryServiceConfigW, QueryServiceStatus, StartServiceW, QUERY_SERVICE_CONFIGW,
    SC_MANAGER_CONNECT, SERVICE_CHANGE_CONFIG, SERVICE_CONTROL_STOP, SERVICE_NO_CHANGE,
    SERVICE_QUERY_CONFIG, SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START, SERVICE_STATUS,
    SERVICE_STOP,
};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

pub const CREATE_NO_WINDOW: u32 = 0x0800_0000;
pub const NOT_ELEVATED_MSG: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

#[link(name = "ntdll")]
extern "system" {
    fn NtSetSystemInformation(info_class: i32, info: *const i32, info_len: u32) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    pub fn GetLastError() -> u32;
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

pub fn atomic_write(path: &Path, content: &str) -> Result<(), String> {
    if let Some(p) = path.parent() {
        std::fs::create_dir_all(p).map_err(|e| e.to_string())?;
    }
    let tmp = path.with_extension(format!("tmp.{}", uuid::Uuid::new_v4().simple()));
    std::fs::write(&tmp, content.as_bytes()).map_err(|e| e.to_string())?;
    if std::fs::rename(&tmp, path).is_err() {
        let _ = std::fs::remove_file(path);
        std::fs::rename(&tmp, path).map_err(|e| e.to_string())?;
    }
    Ok(())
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

pub fn run_cmd(exe: &str, args: &[&str]) -> Result<(i32, String, String), String> {
    let mut child = Command::new(exe)
        .args(args)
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
    let timeout = Duration::from_secs(60);
    let start = Instant::now();
    let code = loop {
        match child.try_wait() {
            Ok(Some(st)) => break Ok(st.code().unwrap_or(-1)),
            Ok(None) => {
                if start.elapsed() >= timeout {
                    let _ = child.kill();
                    let _ = child.wait();
                    break Err(format!("执行 {exe} 超时（60s）"));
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
    let stdout = String::from_utf8_lossy(&stdout_bytes).into_owned();
    let stderr = String::from_utf8_lossy(&stderr_bytes).into_owned();
    Ok((code, stdout, stderr))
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

pub fn reg_delete_value(hive: HKEY, subkey: &str, name: &str) -> Result<(), String> {
    let sw = to_wide(subkey);
    let vw = to_wide(name);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe { RegOpenKeyExW(hive, sw.as_ptr(), 0, KEY_WRITE | KEY_WOW64_64KEY, &mut hkey) };
    if st != ERROR_SUCCESS {
        return Ok(());
    }
    let _ = unsafe { RegDeleteValueW(hkey, vw.as_ptr()) };
    unsafe {
        RegCloseKey(hkey);
    }
    Ok(())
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
    loop {
        let mut name_buf = [0u16; 256];
        let mut name_len = name_buf.len() as u32;
        let mut kind = 0u32;
        let mut data_buf = [0u8; 2048];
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
        if st != ERROR_SUCCESS {
            break;
        }
        idx += 1;
        if kind == REG_SZ || kind == REG_EXPAND_SZ {
            let name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let u16s: Vec<u16> = data_buf[..data_len as usize]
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
}

pub fn query_service(name: &str) -> ServiceSnapshot {
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return ServiceSnapshot {
            exists: false,
            start_type: 0,
            running: false,
        };
    }
    let w = to_wide(name);
    let svc = unsafe { OpenServiceW(scm, w.as_ptr(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS) };
    if svc.is_null() {
        unsafe {
            CloseServiceHandle(scm);
        }
        return ServiceSnapshot {
            exists: false,
            start_type: 0,
            running: false,
        };
    }
    let mut needed = 0u32;
    unsafe {
        QueryServiceConfigW(svc, std::ptr::null_mut(), 0, &mut needed);
    }
    let mut start_type = 0u32;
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
        }
    }
    let mut status: SERVICE_STATUS = unsafe { std::mem::zeroed() };
    let running = unsafe { QueryServiceStatus(svc, &mut status) != 0 && status.dwCurrentState == SERVICE_RUNNING };
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    ServiceSnapshot {
        exists: true,
        start_type,
        running,
    }
}

pub fn set_service_start_and_state(name: &str, start_type: u32, stop_now: bool, start_now: bool) -> Result<(), String> {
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
        unsafe {
            CloseServiceHandle(scm);
        }
        return Err(format!("无法打开服务 {name}（Win32 {}）。", unsafe {
            GetLastError()
        }));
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
    if stop_now {
        let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
        unsafe {
            ControlService(svc, SERVICE_CONTROL_STOP, &mut st);
        }
    }
    if start_now {
        unsafe {
            StartServiceW(svc, 0, std::ptr::null());
        }
    }
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    Ok(())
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
