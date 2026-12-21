use crate::spoof::{
    acquire_named_mutex, atomic_write_durable, from_wide_nul, is_delta_force_running, is_elevated,
    is_process_running_strict, reg_read_string_hklm, sha256_hex_upper, to_wide_null,
    NOT_ELEVATED_MESSAGE,
};
use delta_v1_backend_sdk::{
    app_data_root, ensure_admin_only_directory, has_reparse_point_in_chain,
    verify_authenticode_signer, verify_path_admin_protected, OperationResult,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::Win32::Foundation::{
    ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_SERVICE_ALREADY_RUNNING,
    ERROR_SERVICE_NOT_ACTIVE, ERROR_SUCCESS,
};
use windows_sys::Win32::System::Services::{
    ChangeServiceConfig2W, ChangeServiceConfigW, CloseServiceHandle, ControlService, OpenSCManagerW,
    OpenServiceW, QueryServiceConfig2W, QueryServiceConfigW, QueryServiceStatusEx, StartServiceW,
    QUERY_SERVICE_CONFIGW, SC_HANDLE, SC_MANAGER_CONNECT, SC_STATUS_PROCESS_INFO,
    SERVICE_AUTO_START, SERVICE_CHANGE_CONFIG, SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
    SERVICE_CONTROL_STOP, SERVICE_DELAYED_AUTO_START_INFO, SERVICE_DEMAND_START, SERVICE_DISABLED,
    SERVICE_NO_CHANGE, SERVICE_QUERY_CONFIG, SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START,
    SERVICE_STATUS, SERVICE_STATUS_PROCESS, SERVICE_STOP, SERVICE_STOPPED,
};

const SERVICE_NAME: &str = "NVDisplay.ContainerLocalSystem";
const CONTAINER_MUTEX_NAME: &str = r"Global\DeltaNFD.NVIDIA-Display-Container-Switch";
const SERVICE_WIN32_OWN_PROCESS_U32: u32 = 0x10;
const REG_OPTION_OPEN_LINK: u32 = 0x0000_0008;
const FILE_SHARE_READ_ONLY: u32 = 1;

struct ScmHandleGuard(SC_HANDLE);

impl Drop for ScmHandleGuard {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { CloseServiceHandle(self.0) };
        }
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NvDisplayContainerStatus {
    pub detail: String,
    pub fingerprint: Option<String>,
    pub restore: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct NvContainerBackup {
    image: String,
    mode: u32,
    #[serde(default)]
    delayed: bool,
    was_running: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    account: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct NvContainerFileRecord {
    schema: i32,
    machine: String,
    backup: NvContainerBackup,
    restored: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct ScmState {
    image: String,
    mode: u32,
    delayed: bool,
    run: u32,
}

/// SHA-256 uppercase hex of canonical hyphenated MachineGuid (`ClockEnvironmentStore.MachineId()`).
fn machine_id() -> Result<String, String> {
    let raw = reg_read_string_hklm(r"SOFTWARE\Microsoft\Cryptography", "MachineGuid")
        .ok_or_else(|| "无法读取本机 MachineGuid。".to_string())?;
    let guid = Uuid::try_parse(raw.trim()).map_err(|_| "本机 MachineGuid 格式无效。".to_string())?;
    // C# Guid.ToString("D") is lowercase hyphenated, hashed as UTF-8 to UPPERCASE 64-hex
    Ok(sha256_hex_upper(guid.hyphenated().to_string().as_bytes()))
}

fn canonical_backup_dir() -> PathBuf {
    let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(pd).join("DeltaNFD NVIDIA Display Container")
}

fn canonical_backup_path() -> PathBuf {
    canonical_backup_dir().join("display-container.json")
}

fn is_local_system_account(name: &str) -> bool {
    name.eq_ignore_ascii_case("LocalSystem") || name.eq_ignore_ascii_case(r"NT AUTHORITY\SYSTEM")
}

/// Parses and validates an NVIDIA Display Container SCM ImagePath.
/// Expands `\SystemRoot\`, `%SystemRoot%\`, and `%windir%\` ONLY on the executable portion,
/// enforces `DriverStore\FileRepository\nv*.inf_amd64_*\Display.NvContainer\NVDisplay.Container.exe`,
/// and validates optional `-arg <ExeDir>\arguments.txt` arguments (matching `NvDisplayContainerService.ParseImage`).
fn parse_display_image(raw: &str) -> Result<PathBuf, String> {
    if raw.is_empty() || raw.len() > 1024 {
        return Err("服务映像路径不是受支持的 NVIDIA DriverStore 路径。".to_string());
    }
    let trimmed_start = raw.trim_start_matches([' ', '\t']);
    let (exe_raw, tail) = if let Some(rest) = trimmed_start.strip_prefix('"') {
        let Some(end) = rest.find('"') else {
            return Err("服务映像路径引号不完整。".to_string());
        };
        let exe_part = &rest[..end];
        if exe_part.contains('\r') || exe_part.contains('\n') {
            return Err("服务映像路径包含非法换行。".to_string());
        }
        (&rest[..end], &rest[end + 1..])
    } else {
        let end = trimmed_start
            .find([' ', '\t', '\r', '\n'])
            .unwrap_or(trimmed_start.len());
        let exe_part = &trimmed_start[..end];
        if exe_part.contains('"') {
            return Err("服务映像路径格式无效。".to_string());
        }
        (exe_part, &trimmed_start[end..])
    };
    if !exe_raw.to_ascii_lowercase().ends_with(".exe") {
        return Err("服务映像路径不是可执行文件。".to_string());
    }
    if !tail.is_empty() && !tail.starts_with([' ', '\t']) {
        return Err("服务映像路径与启动参数格式无效。".to_string());
    }

    // Expand Windows root aliases on executable portion only
    let win_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let win_root_trimmed = win_root.trim_end_matches('\\');
    let expanded = {
        let low = exe_raw.to_ascii_lowercase();
        if low.starts_with(r"\systemroot\") {
            format!("{win_root_trimmed}\\{}", &exe_raw[r"\systemroot\".len()..])
        } else if low.starts_with(r"%systemroot%\") {
            format!("{win_root_trimmed}\\{}", &exe_raw[r"%systemroot%\".len()..])
        } else if low.starts_with(r"%windir%\") {
            format!("{win_root_trimmed}\\{}", &exe_raw[r"%windir%\".len()..])
        } else {
            exe_raw.to_string()
        }
    };

    let base_prefix = format!("{win_root_trimmed}\\System32\\DriverStore\\FileRepository\\");
    let Some(rel) = expanded
        .get(..base_prefix.len())
        .filter(|p| p.eq_ignore_ascii_case(&base_prefix))
        .and_then(|_| expanded.get(base_prefix.len()..))
        .filter(|r| !r.is_empty())
    else {
        return Err("服务映像路径不是受支持的 NVIDIA DriverStore 路径。".to_string());
    };
    // Expected: nv[a-z0-9_.-]+\.inf_amd64_[0-9a-f]+\Display.NvContainer\NVDisplay.Container.exe
    let parts: Vec<&str> = rel.split('\\').collect();
    if parts.len() != 3
        || !parts[1].eq_ignore_ascii_case("Display.NvContainer")
        || !parts[2].eq_ignore_ascii_case("NVDisplay.Container.exe")
    {
        return Err("服务映像路径不是受支持的 NVIDIA DriverStore 路径。".to_string());
    }
    let pkg = parts[0].to_ascii_lowercase();
    let pkg_ok = if let Some((prefix, hash)) = pkg.split_once(".inf_amd64_") {
        prefix.starts_with("nv")
            && prefix.len() > 2
            && prefix
                .bytes()
                .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || matches!(b, b'_' | b'.' | b'-'))
            && !hash.is_empty()
            && hash.bytes().all(|b| b.is_ascii_hexdigit())
    } else {
        false
    };
    if !pkg_ok {
        return Err("服务映像路径不是受支持的 NVIDIA DriverStore 路径。".to_string());
    }

    // Validate optional arguments: empty OR `-arg "<ExeDir>\arguments.txt"` / `-arg <ExeDir>\arguments.txt`
    let args_trimmed = tail.trim_matches([' ', '\t']);
    if !args_trimmed.is_empty() {
        let mut iter = args_trimmed.splitn(2, [' ', '\t']);
        let flag = iter.next().unwrap_or("");
        let arg_val = iter.next().unwrap_or("").trim_matches([' ', '\t']);
        let arg_ok = flag.eq_ignore_ascii_case("-arg")
            && (arg_val.eq_ignore_ascii_case(r#""<ExeDir>\arguments.txt""#)
                || arg_val.eq_ignore_ascii_case(r"<ExeDir>\arguments.txt"));
        if !arg_ok {
            return Err("显示容器的启动参数不是受支持的格式。".to_string());
        }
    }

    Ok(PathBuf::from(expanded))
}

fn pin_supported_nv_display_image(raw: &str) -> Result<std::fs::File, String> {
    use std::os::windows::fs::OpenOptionsExt;
    let exe = parse_display_image(raw)?;
    if has_reparse_point_in_chain(&exe) {
        return Err("服务映像路径含重解析点，未操作。".to_string());
    }
    let meta = std::fs::symlink_metadata(&exe).map_err(|_| "服务映像文件不存在。".to_string())?;
    if !meta.is_file() {
        return Err("服务映像文件不存在。".to_string());
    }
    let pin = std::fs::OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ_ONLY)
        .open(&exe)
        .map_err(|e| format!("无法锁定并打开服务映像文件：{e}"))?;
    let signer = verify_authenticode_signer(&exe)
        .map_err(|e| format!("服务映像未通过 NVIDIA Authenticode 签名核验：{e}"))?;
    if !signer.to_ascii_lowercase().contains("nvidia") {
        return Err(format!("服务映像签名者不是 NVIDIA：{signer}"));
    }
    Ok(pin)
}

fn decode_legacy_nds1_backup(buf: &[u8]) -> Result<NvContainerBackup, String> {
    if buf.len() < 7 || buf.len() > 4096 {
        return Err("旧版显示容器备份长度异常，未继续。".to_string());
    }
    if u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]) != 0x3153_444E {
        return Err("无法识别旧版显示容器备份格式，未继续。".to_string());
    }
    let mode = match buf[4] {
        2 => SERVICE_AUTO_START,
        3 => SERVICE_DEMAND_START,
        _ => return Err("旧版显示容器备份中的启动类型不受支持。".to_string()),
    };
    let flags = buf[5];
    if flags > 3 {
        return Err("旧版显示容器备份标记无效，未继续。".to_string());
    }
    // 7-bit encoded length UTF-8 string (matching .NET BinaryWriter.Write(string))
    let mut idx = 6usize;
    let mut str_len = 0usize;
    let mut shift = 0u32;
    let mut terminated = false;
    while idx < buf.len() && shift <= 28 {
        let b = buf[idx];
        idx += 1;
        str_len |= ((b & 0x7F) as usize) << shift;
        if (b & 0x80) == 0 {
            terminated = true;
            break;
        }
        shift += 7;
    }
    if !terminated || idx.checked_add(str_len) != Some(buf.len()) {
        return Err("旧版显示容器备份字符串长度无效或含多余数据，未继续。".to_string());
    }
    let image = std::str::from_utf8(&buf[idx..])
        .map_err(|_| "旧版显示容器备份路径不是有效的 UTF-8 编码。".to_string())?
        .to_string();
    parse_display_image(&image)?;
    Ok(NvContainerBackup {
        image,
        mode,
        delayed: (flags & 1) != 0,
        was_running: (flags & 2) != 0,
        account: None,
    })
}

fn read_legacy_registry_backup() -> Result<Option<NvContainerBackup>, String> {
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryInfoKeyW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE,
        KEY_READ, KEY_WOW64_64KEY, REG_BINARY,
    };
    let sub = to_wide_null(r"SOFTWARE\DeltaNFD.NVIDIA-Display-Container-Switch");
    let val = to_wide_null("OriginalServiceState-v1");
    let mut hkey: HKEY = std::ptr::null_mut();
    let open_rc = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub.as_ptr(),
            REG_OPTION_OPEN_LINK,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if open_rc == ERROR_FILE_NOT_FOUND || open_rc == ERROR_PATH_NOT_FOUND {
        return Ok(None);
    }
    if open_rc != ERROR_SUCCESS {
        return Err(format!(
            "打开旧版显示容器恢复备份键失败（Win32 {open_rc}），已保留原记录。"
        ));
    }

    let res = (|| -> Result<Option<NvContainerBackup>, String> {
        let mut subkey_count = 0u32;
        let mut value_count = 0u32;
        let info_rc = unsafe {
            RegQueryInfoKeyW(
                hkey,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut subkey_count,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut value_count,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if info_rc != ERROR_SUCCESS {
            return Err(format!("查询旧版显示容器备份键信息失败（Win32 {info_rc}）。"));
        }
        // RC5 could leave an empty key with inherited permissions. No values can be imported from it.
        if subkey_count == 0 && value_count == 0 {
            return Ok(None);
        }
        if subkey_count != 0 || value_count > 1 {
            return Err("旧版显示容器恢复备份键含有其他子键或数据，保留原状。".to_string());
        }

        let mut ty = 0u32;
        let mut len = 0u32;
        let rc1 = unsafe {
            RegQueryValueExW(
                hkey,
                val.as_ptr(),
                std::ptr::null_mut(),
                &mut ty,
                std::ptr::null_mut(),
                &mut len,
            )
        };
        if rc1 == ERROR_FILE_NOT_FOUND {
            // value_count == 1 but OriginalServiceState-v1 is missing (e.g. SymbolicLinkValue or unknown value)
            return Err("旧版显示容器恢复备份键含有未知数据或注册表链接，保留原状。".to_string());
        }
        if rc1 != ERROR_SUCCESS {
            return Err(format!("读取旧版显示容器恢复备份失败（Win32 {rc1}）。"));
        }
        if ty != REG_BINARY {
            return Err("旧版显示容器恢复备份类型不正确，已保留原记录。".to_string());
        }
        if !(7..=4096).contains(&len) {
            return Err("旧版显示容器恢复备份长度异常，未继续。".to_string());
        }
        let mut buf = vec![0u8; len as usize];
        let rc2 = unsafe {
            RegQueryValueExW(
                hkey,
                val.as_ptr(),
                std::ptr::null_mut(),
                &mut ty,
                buf.as_mut_ptr(),
                &mut len,
            )
        };
        if rc2 != ERROR_SUCCESS || ty != REG_BINARY {
            return Err(format!("读取旧版显示容器恢复备份数据失败（Win32 {rc2}）。"));
        }
        buf.truncate(len as usize);
        decode_legacy_nds1_backup(&buf).map(Some)
    })();

    unsafe { RegCloseKey(hkey) };
    res
}

fn validate_record(rec: &NvContainerFileRecord, expected_machine: &str) -> Result<(), String> {
    if rec.schema != 1
        || expected_machine.is_empty()
        || rec.machine != expected_machine
        || (rec.backup.mode != SERVICE_AUTO_START && rec.backup.mode != SERVICE_DEMAND_START)
        || rec.backup.account.is_some()
        || parse_display_image(&rec.backup.image).is_err()
    {
        return Err("显示容器备份格式、本机身份或服务配置未通过核对。".to_string());
    }
    Ok(())
}

fn read_canonical_record() -> Result<Option<NvContainerFileRecord>, String> {
    let dir = canonical_backup_dir();
    match std::fs::symlink_metadata(&dir) {
        Ok(m) if m.is_dir() => {}
        Ok(_) => return Err("显示容器备份目录路径不是普通目录。".to_string()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("无法访问显示容器备份目录：{e}")),
    }
    if has_reparse_point_in_chain(&dir) {
        return Err("显示容器备份目录包含链接或非目录项。".to_string());
    }
    verify_path_admin_protected(&dir)?;

    let p = canonical_backup_path();
    match std::fs::symlink_metadata(&p) {
        Ok(m) if m.is_file() => {
            if !(2..=16384).contains(&m.len()) {
                return Err("显示容器备份长度异常。".to_string());
            }
        }
        Ok(_) => return Err("显示容器备份路径不是普通文件。".to_string()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("无法访问显示容器备份：{e}")),
    }
    if has_reparse_point_in_chain(&p) {
        return Err("显示容器备份路径为重解析点。".to_string());
    }
    verify_path_admin_protected(&p)?;
    let bytes = std::fs::read(&p).map_err(|e| format!("读取显示容器备份失败：{e}"))?;
    if !(2..=16384).contains(&bytes.len()) {
        return Err("显示容器备份长度异常。".to_string());
    }
    let rec: NvContainerFileRecord =
        serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
            .map_err(|e| format!("解析显示容器备份失败：{e}"))?;
    let expected_machine = machine_id()?;
    validate_record(&rec, &expected_machine)?;
    Ok(Some(rec))
}

fn read_backup_strict() -> Result<Option<NvContainerBackup>, String> {
    match read_canonical_record()? {
        Some(rec) => Ok(if rec.restored { None } else { Some(rec.backup) }),
        None => read_legacy_registry_backup(),
    }
}

fn write_canonical_record(backup: &NvContainerBackup, restored: bool) -> Result<(), String> {
    let machine = machine_id()?;
    let rec = NvContainerFileRecord {
        schema: 1,
        machine: machine.clone(),
        backup: backup.clone(),
        restored,
    };
    validate_record(&rec, &machine)?;
    let dir = canonical_backup_dir();
    ensure_admin_only_directory(&dir)?;
    let path = canonical_backup_path();
    let bytes = serde_json::to_vec_pretty(&rec).map_err(|e| e.to_string())?;
    atomic_write_durable(&path, &bytes)?;
    verify_path_admin_protected(&path)?;
    match read_canonical_record()? {
        Some(readback) if readback == rec => Ok(()),
        _ => Err("显示容器备份写后核对失败。".to_string()),
    }
}

fn read_wide_ptr(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    while unsafe { *ptr.add(len) } != 0 && len < 1024 {
        len += 1;
    }
    let slice = unsafe { std::slice::from_raw_parts(ptr, len) };
    from_wide_nul(slice)
}

fn query_scm_state() -> Result<ScmState, String> {
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err("无法连接服务控制管理器（SCM）。".to_string());
    }
    let wname = to_wide_null(SERVICE_NAME);
    let svc = unsafe {
        OpenServiceW(
            scm,
            wname.as_ptr(),
            SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS,
        )
    };
    if svc.is_null() {
        unsafe { CloseServiceHandle(scm) };
        return Err("未安装 NVIDIA 显示容器服务（NVDisplay.ContainerLocalSystem）。".to_string());
    }

    let res = (|| -> Result<ScmState, String> {
        let mut needed = 0u32;
        unsafe { QueryServiceConfigW(svc, std::ptr::null_mut(), 0, &mut needed) };
        if needed < std::mem::size_of::<QUERY_SERVICE_CONFIGW>() as u32 || needed > 8192 {
            return Err("读取显示容器服务配置长度失败。".to_string());
        }
        let mut buf = vec![0u8; needed as usize];
        let ok_cfg = unsafe {
            QueryServiceConfigW(
                svc,
                buf.as_mut_ptr() as *mut QUERY_SERVICE_CONFIGW,
                buf.len() as u32,
                &mut needed,
            )
        };
        if ok_cfg == 0 {
            return Err(format!(
                "读取显示容器服务配置失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        let cfg = unsafe { &*(buf.as_ptr() as *const QUERY_SERVICE_CONFIGW) };
        if cfg.dwServiceType != SERVICE_WIN32_OWN_PROCESS_U32 {
            return Err(format!(
                "服务类型不是独立 Win32 服务（0x{:X}）。",
                cfg.dwServiceType
            ));
        }
        let account = read_wide_ptr(cfg.lpServiceStartName);
        if !is_local_system_account(&account) {
            return Err("服务登录账号不是 LocalSystem。".to_string());
        }
        if !cfg.lpDependencies.is_null() && unsafe { *cfg.lpDependencies } != 0 {
            return Err("目标服务声明了依赖项；为避免停启其他服务，不提供切换。".to_string());
        }
        if !matches!(
            cfg.dwStartType,
            SERVICE_AUTO_START | SERVICE_DEMAND_START | SERVICE_DISABLED
        ) {
            return Err("服务的启动类型不受支持。".to_string());
        }
        let image = read_wide_ptr(cfg.lpBinaryPathName);
        parse_display_image(&image)?;

        let mut delayed_info = SERVICE_DELAYED_AUTO_START_INFO {
            fDelayedAutostart: 0,
        };
        let mut delayed_needed = 0u32;
        if unsafe {
            QueryServiceConfig2W(
                svc,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                &mut delayed_info as *mut _ as *mut u8,
                std::mem::size_of::<SERVICE_DELAYED_AUTO_START_INFO>() as u32,
                &mut delayed_needed,
            )
        } == 0
        {
            return Err("读取延迟自动启动标记失败。".to_string());
        }

        let mut ssp: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
        let mut bytes_needed = 0u32;
        if unsafe {
            QueryServiceStatusEx(
                svc,
                SC_STATUS_PROCESS_INFO,
                &mut ssp as *mut _ as *mut u8,
                std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
                &mut bytes_needed,
            )
        } == 0
        {
            return Err("读取显示容器运行状态失败。".to_string());
        }

        Ok(ScmState {
            image,
            mode: cfg.dwStartType,
            delayed: delayed_info.fDelayedAutostart != 0,
            run: ssp.dwCurrentState,
        })
    })();

    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    res
}

fn custom_game_exe_from_settings_path(path: &Path) -> Result<Option<String>, String> {
    let bytes = match std::fs::read(path) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("无法读取游戏目标配置：{e}")),
    };
    let val: Value = serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes))
        .map_err(|e| format!("无法解析游戏目标配置：{e}"))?;
    let custom = val
        .get("CustomGameModeEnabled")
        .or_else(|| val.get("customGameModeEnabled"))
        .and_then(Value::as_bool)
        .unwrap_or_else(|| {
            val.get("GameTargetMode")
                .or_else(|| val.get("gameTargetMode"))
                .and_then(Value::as_str)
                .is_some_and(|m| m.eq_ignore_ascii_case("Custom"))
        });
    if !custom {
        return Ok(None);
    }
    let exe = val
        .get("CustomGameExecutablePath")
        .or_else(|| val.get("customGameExecutablePath"))
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if exe.is_empty() {
        return Ok(None);
    }
    let Some(fname) = Path::new(exe).file_name().and_then(|s| s.to_str()) else {
        return Err("自定义游戏目标路径格式无效，无法核验进程状态。".to_string());
    };
    Ok(Some(fname.to_string()))
}

fn game_exited_strict() -> Result<bool, String> {
    if is_delta_force_running()? {
        return Ok(false);
    }
    let p = app_data_root().join("settings.json");
    if let Some(fname) = custom_game_exe_from_settings_path(&p)? {
        if is_process_running_strict(&fname)? {
            return Ok(false);
        }
        if !fname.to_ascii_lowercase().ends_with(".exe")
            && is_process_running_strict(&format!("{fname}.exe"))?
        {
            return Ok(false);
        }
    }
    Ok(true)
}

fn compute_fingerprint(state: &ScmState, backup: Option<&NvContainerBackup>, restore: bool) -> String {
    let backup_desc = match backup {
        Some(b) => format!(
            "1|{}|{}|{}|{}",
            b.image.to_ascii_lowercase(),
            b.mode,
            b.delayed,
            b.was_running
        ),
        None => "0||||".to_string(),
    };
    let payload = format!(
        "nv-container-v2|{}|{}|{}|{}|{}|{}|{}|{}",
        SERVICE_NAME,
        true,
        state.mode,
        state.run,
        state.delayed,
        state.image.to_ascii_lowercase(),
        backup_desc,
        restore
    );
    sha256_hex_upper(payload.as_bytes())
}

fn describe_runtime(st: &ScmState) -> String {
    let mode_text = match st.mode {
        SERVICE_AUTO_START if st.delayed => "自动（延迟启动）",
        SERVICE_AUTO_START => "自动",
        SERVICE_DEMAND_START => "手动",
        _ => "禁用",
    };
    let run_text = match st.run {
        SERVICE_RUNNING => "运行中".to_string(),
        SERVICE_STOPPED => "已停止".to_string(),
        other => format!("状态切换中或不受支持（SCM {other}）"),
    };
    format!("当前：{mode_text} · {run_text}")
}

fn describe_differences(st: &ScmState, backup: &NvContainerBackup) -> Vec<&'static str> {
    let mut diffs = Vec::new();
    if !st.image.eq_ignore_ascii_case(&backup.image) {
        diffs.push("映像路径或启动参数");
    }
    if st.delayed != backup.delayed {
        diffs.push("延迟启动标记");
    }
    if st.mode != SERVICE_DISABLED && st.mode != backup.mode {
        diffs.push("启动类型");
    }
    diffs
}

pub fn inspect_status() -> (NvDisplayContainerStatus, bool) {
    let state = match query_scm_state() {
        Ok(s) => s,
        Err(e) => {
            return (
                NvDisplayContainerStatus {
                    detail: format!("无法核验 NVIDIA 显示容器：{e}"),
                    fingerprint: None,
                    restore: false,
                },
                false,
            );
        }
    };
    let _pin = match pin_supported_nv_display_image(&state.image) {
        Ok(p) => p,
        Err(e) => {
            return (
                NvDisplayContainerStatus {
                    detail: format!("无法核验 NVIDIA 显示容器（映像核验）：{e}"),
                    fingerprint: None,
                    restore: false,
                },
                false,
            );
        }
    };

    let stable = state.run == SERVICE_RUNNING || state.run == SERVICE_STOPPED;
    let runtime_text = describe_runtime(&state);
    let backup = match read_backup_strict() {
        Ok(b) => b,
        Err(e) => {
            return (
                NvDisplayContainerStatus {
                    detail: format!("{runtime_text}。原设置备份无法核验：{e} 当前无法执行切换。"),
                    fingerprint: None,
                    restore: false,
                },
                stable,
            );
        }
    };
    if !stable {
        return (
            NvDisplayContainerStatus {
                detail: format!("{runtime_text}。请稍后刷新。"),
                fingerprint: None,
                restore: false,
            },
            false,
        );
    }
    // Reject disabling an already-disabled service with no backup (Mode: 4 must never be backed up!)
    if backup.is_none() && state.mode == SERVICE_DISABLED {
        return (
            NvDisplayContainerStatus {
                detail: format!("{runtime_text}。没有恢复备份，不猜测原设置。"),
                fingerprint: None,
                restore: false,
            },
            true,
        );
    }

    let diffs = backup
        .as_ref()
        .map(|b| describe_differences(&state, b))
        .unwrap_or_default();
    let conflict = !diffs.is_empty();
    if conflict && state.mode != SERVICE_AUTO_START && state.mode != SERVICE_DEMAND_START {
        return (
            NvDisplayContainerStatus {
                detail: format!(
                    "{runtime_text}。服务配置与备份不匹配（{}），无法安全切换。",
                    diffs.join("、")
                ),
                fingerprint: None,
                restore: false,
            },
            true,
        );
    }

    let restore = backup.is_some() && !conflict;
    let detail = if conflict {
        format!(
            "{runtime_text}。旧备份与当前配置不匹配（{}）。确认停用后将归档旧备份并保存当前配置。",
            diffs.join("、")
        )
    } else if backup.is_none() {
        format!("{runtime_text}。")
    } else {
        format!("{runtime_text}。已找到原设置备份，可恢复。")
    };
    let fp = compute_fingerprint(&state, backup.as_ref(), restore);
    (
        NvDisplayContainerStatus {
            detail,
            fingerprint: Some(fp),
            restore,
        },
        true,
    )
}

pub fn reconcile_snapshot() -> Value {
    let (st, verified) = inspect_status();
    let recovery_scopes = if verified && st.restore {
        if let Some(ref fp) = st.fingerprint {
            vec![json!({
                "id": "nv-display-container",
                "description": "恢复 NVIDIA 显示容器原设置并回读核对",
                "available": true,
                "reason": "",
                "affectedCount": 1,
                "fingerprint": fp
            })]
        } else {
            Vec::new()
        }
    } else {
        Vec::new()
    };
    json!({
        "module": "gpu",
        "summary": st.detail,
        "complete": verified,
        "items": [{
            "id": "nv-display-container",
            "kind": "service",
            "state": st.detail,
            "hasBackup": st.restore,
            "detail": ""
        }],
        "recoveryScopes": recovery_scopes
    })
}

fn should_stop_on_change(restore: bool, current_run: u32) -> bool {
    !restore && current_run == SERVICE_RUNNING
}

fn should_start_on_change(restore: bool, was_running: bool, current_run: u32) -> bool {
    restore && was_running && current_run == SERVICE_STOPPED
}

fn validate_config_readback(
    actual: &ScmState,
    expected_mode: u32,
    backup: &NvContainerBackup,
) -> Result<(), String> {
    let diffs = describe_differences(actual, backup);
    if !diffs.is_empty() || actual.mode != expected_mode {
        return Err(format!(
            "服务配置回读与预期不符：差异={}，启动方式={}（预期 {}），运行状态={}。",
            diffs.join("、"),
            actual.mode,
            expected_mode,
            actual.run
        ));
    }
    Ok(())
}

fn validate_final_run_state(restore: bool, was_running: bool, actual: &ScmState) -> Result<(), String> {
    if !restore {
        if actual.run != SERVICE_STOPPED {
            return Err(format!(
                "未确认服务停止，SCM 状态 {}，原值备份已保留，请刷新核对。",
                actual.run
            ));
        }
        return Ok(());
    }
    let stable = actual.run == SERVICE_RUNNING || actual.run == SERVICE_STOPPED;
    if !stable || (was_running && actual.run != SERVICE_RUNNING) {
        return Err(format!(
            "恢复后的 SCM 状态尚未确认（{}），原值备份已保留，请刷新核对。",
            actual.run
        ));
    }
    Ok(())
}

fn wait_for_service_state(svc: SC_HANDLE, expected_run: u32, timeout: Duration) -> bool {
    let deadline = Instant::now() + timeout;
    while Instant::now() < deadline {
        let mut ssp: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
        let mut needed = 0u32;
        if unsafe {
            QueryServiceStatusEx(
                svc,
                SC_STATUS_PROCESS_INFO,
                &mut ssp as *mut _ as *mut u8,
                std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
                &mut needed,
            )
        } != 0
            && ssp.dwCurrentState == expected_run
        {
            return true;
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    false
}

pub fn change_container(restore: bool, fingerprint: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    let _gate = match acquire_named_mutex(
        CONTAINER_MUTEX_NAME,
        0,
        "另一 NVIDIA 显示容器操作尚未结束，请等待完成。",
    ) {
        Ok(g) => g,
        Err(e) => return OperationResult::fail(e),
    };

    let (status, verified) = inspect_status();
    if !verified
        || status.fingerprint.is_none()
        || !status
            .fingerprint
            .as_deref()
            .is_some_and(|fp| fp.eq_ignore_ascii_case(fingerprint))
        || restore != status.restore
    {
        return OperationResult::fail(format!(
            "状态与确认时不一致，未改动服务。请刷新。{}",
            status.detail
        ));
    }

    match game_exited_strict() {
        Ok(true) => {}
        Ok(false) => return OperationResult::fail("请先退出游戏，再操作 NVIDIA 显示容器。"),
        Err(e) => return OperationResult::fail(format!("无法确认游戏进程状态，未改动服务：{e}")),
    }

    let state = match query_scm_state() {
        Ok(s) => s,
        Err(e) => return OperationResult::fail(e),
    };
    // Pin NVDisplay.Container.exe (FILE_SHARE_READ only) across the entire write/start/readback sequence.
    let _image_pin = match pin_supported_nv_display_image(&state.image) {
        Ok(f) => f,
        Err(e) => return OperationResult::fail(format!("映像核验失败，未改动服务：{e}")),
    };
    match query_scm_state() {
        Ok(recheck) if recheck == state => {}
        Ok(_) => return OperationResult::fail("服务状态在写入前变化，未改动服务，请刷新。"),
        Err(e) => return OperationResult::fail(format!("写入前复核服务状态失败，未改动服务：{e}")),
    }

    let (backup_for_close, target_mode, target_delayed, want_running) = if restore {
        let b = match read_backup_strict() {
            Ok(Some(b)) => b,
            Ok(None) => return OperationResult::fail("缺少原值备份，无法恢复 NVIDIA 显示容器。"),
            Err(e) => return OperationResult::fail(format!("原值备份核验失败：{e}")),
        };
        // Import legacy registry backup to canonical file before touching SCM
        match read_canonical_record() {
            Ok(None) => {
                if let Err(e) = write_canonical_record(&b, false) {
                    return OperationResult::fail(format!("迁移显示容器原值备份失败：{e}"));
                }
            }
            Ok(Some(_)) => {}
            Err(e) => return OperationResult::fail(format!("核验显示容器原值备份失败：{e}")),
        }
        (b.clone(), b.mode, b.delayed, b.was_running)
    } else {
        if state.mode != SERVICE_AUTO_START && state.mode != SERVICE_DEMAND_START {
            return OperationResult::fail("显示容器已处于禁用状态且无有效备份，拒绝覆盖备份。");
        }
        let existing = match read_backup_strict() {
            Ok(b) => b,
            Err(e) => return OperationResult::fail(format!("读取原值备份失败：{e}")),
        };
        let replacement = NvContainerBackup {
            image: state.image.clone(),
            mode: state.mode,
            delayed: state.delayed,
            was_running: state.run == SERVICE_RUNNING,
            account: None,
        };
        if let Some(old) = existing {
            // Archive conflicting old backup before writing current state (fail-closed)
            let archive = canonical_backup_dir()
                .join(format!("display-container.conflict-{}.json", Uuid::new_v4().simple()));
            let machine = match machine_id() {
                Ok(m) => m,
                Err(e) => return OperationResult::fail(format!("归档旧显示容器备份失败，未改动服务：{e}")),
            };
            let old_rec = NvContainerFileRecord {
                schema: 1,
                machine,
                backup: old,
                restored: false,
            };
            let bytes = match serde_json::to_vec_pretty(&old_rec) {
                Ok(b) => b,
                Err(e) => return OperationResult::fail(format!("序列化旧显示容器备份失败，未改动服务：{e}")),
            };
            if let Err(e) = ensure_admin_only_directory(&canonical_backup_dir())
                .and_then(|()| atomic_write_durable(&archive, &bytes))
                .and_then(|()| verify_path_admin_protected(&archive))
            {
                return OperationResult::fail(format!("归档旧显示容器备份失败，未改动服务：{e}"));
            }
        }
        if let Err(e) = write_canonical_record(&replacement, false) {
            return OperationResult::fail(format!("保存显示容器原值备份失败：{e}"));
        }
        (replacement, SERVICE_DISABLED, false, false)
    };

    // Recheck game and service state after backup persistence before mutating SCM
    match game_exited_strict() {
        Ok(true) => {}
        Ok(false) => return OperationResult::fail("请先退出游戏，再操作 NVIDIA 显示容器。"),
        Err(e) => return OperationResult::fail(format!("无法确认游戏进程状态，未改动服务：{e}")),
    }
    match query_scm_state() {
        Ok(recheck) if recheck == state => {}
        Ok(_) => return OperationResult::fail("服务状态在写入前变化，未改动服务，请刷新。"),
        Err(e) => return OperationResult::fail(format!("写入前复核服务状态失败，未改动服务：{e}")),
    }

    let scm = ScmHandleGuard(unsafe {
        OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT)
    });
    if scm.0.is_null() {
        return OperationResult::fail("无法连接 SCM。");
    }
    let wname = to_wide_null(SERVICE_NAME);
    let svc = ScmHandleGuard(unsafe {
        OpenServiceW(
            scm.0,
            wname.as_ptr(),
            SERVICE_CHANGE_CONFIG | SERVICE_START | SERVICE_STOP | SERVICE_QUERY_STATUS,
        )
    });
    if svc.0.is_null() {
        return OperationResult::fail("无法打开 NVIDIA 显示容器服务进行修改。");
    }

    let mut service_write_attempted = false;
    if state.mode != target_mode {
        service_write_attempted = true;
        let ok_cfg = unsafe {
            ChangeServiceConfigW(
                svc.0,
                SERVICE_NO_CHANGE,
                target_mode,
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
        if ok_cfg == 0 {
            let err = std::io::Error::last_os_error();
            return OperationResult::unknown(format!("修改 NVIDIA 显示容器启动类型失败：{err}"));
        }
    }

    if target_mode == SERVICE_AUTO_START
        && (state.mode != SERVICE_AUTO_START || state.delayed != target_delayed)
    {
        service_write_attempted = true;
        let dinfo = SERVICE_DELAYED_AUTO_START_INFO {
            fDelayedAutostart: if target_delayed { 1 } else { 0 },
        };
        let ok_d = unsafe {
            ChangeServiceConfig2W(
                svc.0,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                &dinfo as *const _ as *const _,
            )
        };
        if ok_d == 0 {
            let err = std::io::Error::last_os_error();
            return OperationResult::unknown(format!(
                "恢复延迟自动启动标记失败：{err}（备份已保留）"
            ));
        }
    }

    // Config readback verification before changing running state (matching C# ReadBack())
    let read_back_checked = || -> Result<ScmState, String> {
        let actual = query_scm_state()?;
        validate_config_readback(&actual, target_mode, &backup_for_close)?;
        Ok(actual)
    };
    let current = match read_back_checked() {
        Ok(s) => s,
        Err(e) => {
            return if service_write_attempted {
                OperationResult::unknown(format!("{e} 请只读核对当前服务状态及原设置备份。"))
            } else {
                OperationResult::fail(format!("未改动服务。{e}"))
            };
        }
    };

    if !restore {
        if should_stop_on_change(false, current.run) {
            match game_exited_strict() {
                Ok(true) => {}
                Ok(false) => {
                    return if service_write_attempted {
                        OperationResult::unknown("请先退出游戏，再停止 NVIDIA 显示容器。请只读核对当前服务状态及原设置备份。")
                    } else {
                        OperationResult::fail("请先退出游戏，再操作 NVIDIA 显示容器。")
                    };
                }
                Err(e) => {
                    return if service_write_attempted {
                        OperationResult::unknown(format!("无法确认游戏进程状态：{e} 请只读核对当前服务状态及原设置备份。"))
                    } else {
                        OperationResult::fail(format!("无法确认游戏进程状态，未改动服务：{e}"))
                    };
                }
            }
            service_write_attempted = true;
            let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
            let rc = unsafe { ControlService(svc.0, SERVICE_CONTROL_STOP, &mut st) };
            if rc == 0 {
                let err = std::io::Error::last_os_error();
                if err.raw_os_error() != Some(ERROR_SERVICE_NOT_ACTIVE as i32) {
                    return OperationResult::unknown(format!(
                        "停止 NVIDIA 显示容器失败：{err}（原值备份已保留，请刷新核对）"
                    ));
                }
            }
        }
        if current.run != SERVICE_STOPPED
            && !wait_for_service_state(svc.0, SERVICE_STOPPED, Duration::from_secs(25))
        {
            return OperationResult::unknown(
                "等待 NVIDIA 显示容器切换到目标状态（已停止）超时，原值备份保留；请刷新核对。",
            );
        }
        let disabled = match read_back_checked() {
            Ok(s) => s,
            Err(e) => {
                return OperationResult::unknown(format!(
                    "{e} 请只读核对当前服务状态及原设置备份。"
                ));
            }
        };
        if let Err(e) = validate_final_run_state(false, false, &disabled) {
            return OperationResult::unknown(e);
        }
        return OperationResult::ok(
            "显示容器已禁用并停止。要打开 NVIDIA 控制面板或结束测试，可恢复原设置。",
        );
    }

    // Restore path: ONLY start when backup.was_running && current.run == SERVICE_STOPPED.
    // NEVER stop a running service on restore!
    if want_running {
        if should_start_on_change(true, want_running, current.run) {
            match game_exited_strict() {
                Ok(true) => {}
                Ok(false) => {
                    return if service_write_attempted {
                        OperationResult::unknown("请先退出游戏，再启动 NVIDIA 显示容器。请只读核对当前服务状态及原设置备份。")
                    } else {
                        OperationResult::fail("请先退出游戏，再操作 NVIDIA 显示容器。")
                    };
                }
                Err(e) => {
                    return if service_write_attempted {
                        OperationResult::unknown(format!("无法确认游戏进程状态：{e} 请只读核对当前服务状态及原设置备份。"))
                    } else {
                        OperationResult::fail(format!("无法确认游戏进程状态，未改动服务：{e}"))
                    };
                }
            }
            service_write_attempted = true;
            let rc = unsafe { StartServiceW(svc.0, 0, std::ptr::null()) };
            if rc == 0 {
                let err = std::io::Error::last_os_error();
                if err.raw_os_error() != Some(ERROR_SERVICE_ALREADY_RUNNING as i32) {
                    return OperationResult::unknown(format!(
                        "启动 NVIDIA 显示容器失败：{err}（原值备份已保留，请刷新核对）"
                    ));
                }
            }
        }
        if current.run != SERVICE_RUNNING
            && !wait_for_service_state(svc.0, SERVICE_RUNNING, Duration::from_secs(25))
        {
            return OperationResult::unknown(
                "等待 NVIDIA 显示容器切换到目标状态（运行中）超时，原值备份保留；请刷新核对。",
            );
        }
    }

    let restored = match read_back_checked() {
        Ok(s) => s,
        Err(e) => {
            return OperationResult::unknown(format!(
                "{e} 请只读核对当前服务状态及原设置备份。"
            ));
        }
    };
    if let Err(e) = validate_final_run_state(true, want_running, &restored) {
        return OperationResult::unknown(e);
    }

    // Release SCM handles and image pin after final ReadBack confirmation
    drop(svc);
    drop(scm);
    drop(_image_pin);

    if let Err(e) = write_canonical_record(&backup_for_close, true) {
        return OperationResult::fail(format!(
            "服务恢复已通过回读，备份收尾失败（{e}），请刷新核对。"
        ));
    }
    OperationResult::ok(format!(
        "已恢复原启动方式。当前服务{}（已通过回读确认）。",
        if restored.run == SERVICE_RUNNING {
            "运行中"
        } else {
            "已停止"
        }
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_display_image_expands_systemroot_and_rejects_untrusted() {
        let ok1 = parse_display_image(
            r#"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef123456\Display.NvContainer\NVDisplay.Container.exe -arg "<ExeDir>\arguments.txt""#,
        );
        assert!(ok1.is_ok());

        let ok2 = parse_display_image(
            r#""%SystemRoot%\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_01234567\Display.NvContainer\NVDisplay.Container.exe""#,
        );
        assert!(ok2.is_ok());

        // Reject arbitrary exe outside DriverStore
        assert!(parse_display_image(r"C:\Temp\NVDisplay.Container.exe").is_err());
        // Reject unexpected extra arguments
        assert!(parse_display_image(
            r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe --evil"
        )
        .is_err());
    }

    #[test]
    fn validate_record_rejects_mode_4_and_raw_guid() {
        let machine = sha256_hex_upper(b"11111111-1111-1111-1111-111111111111");
        let valid_img = r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe".to_string();
        let bad_mode = NvContainerFileRecord {
            schema: 1,
            machine: machine.clone(),
            backup: NvContainerBackup {
                image: valid_img.clone(),
                mode: SERVICE_DISABLED,
                delayed: false,
                was_running: false,
                account: None,
            },
            restored: false,
        };
        assert!(validate_record(&bad_mode, &machine).is_err());

        let raw_guid = NvContainerFileRecord {
            schema: 1,
            machine: "11111111-1111-1111-1111-111111111111".to_string(),
            backup: NvContainerBackup {
                image: valid_img,
                mode: SERVICE_AUTO_START,
                delayed: false,
                was_running: true,
                account: None,
            },
            restored: false,
        };
        assert!(validate_record(&raw_guid, &machine).is_err());
    }

    #[test]
    fn canonical_record_parses_with_utf8_bom_and_display_image_handles_multibyte_safely() {
        let machine = sha256_hex_upper(b"11111111-1111-1111-1111-111111111111");
        let valid_img = r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe";
        let rec = NvContainerFileRecord {
            schema: 1,
            machine: machine.clone(),
            backup: NvContainerBackup {
                image: valid_img.to_string(),
                mode: SERVICE_AUTO_START,
                delayed: false,
                was_running: true,
                account: None,
            },
            restored: false,
        };
        let mut bom_bytes = vec![0xEF, 0xBB, 0xBF];
        bom_bytes.extend_from_slice(&serde_json::to_vec(&rec).unwrap());
        let parsed: NvContainerFileRecord =
            serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bom_bytes)).unwrap();
        assert!(validate_record(&parsed, &machine).is_ok());

        // Multibyte UTF-8 right around System32\DriverStore\FileRepository boundary must not panic
        assert!(parse_display_image("C:\\中中中中中中中中中中中中中中中中\\NVDisplay.Container.exe").is_err());
    }

    #[test]
    fn compute_fingerprint_matches_canonical_nv_container_v2_vectors() {
        let img = r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe";
        let state_disabled = ScmState {
            image: img.to_string(),
            mode: SERVICE_DISABLED,
            delayed: false,
            run: SERVICE_STOPPED,
        };
        let backup = NvContainerBackup {
            image: img.to_string(),
            mode: SERVICE_AUTO_START,
            delayed: false,
            was_running: true,
            account: None,
        };
        assert_eq!(
            compute_fingerprint(&state_disabled, Some(&backup), true),
            "01CAB691B3E1C8E294CC7170AC6847A1C155BCBCF222B1464684B6B2B374B00B"
        );

        let state_running = ScmState {
            image: img.to_string(),
            mode: SERVICE_AUTO_START,
            delayed: false,
            run: SERVICE_RUNNING,
        };
        assert_eq!(
            compute_fingerprint(&state_running, None, false),
            "8FE98C1C7143A48BA73A78C21D8BD89C566F6E64C55BB2FF7329D1F1743087E0"
        );
    }

    #[test]
    fn restore_never_stops_running_service_and_readback_validates_config() {
        let img = r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe";
        let backup_stopped = NvContainerBackup {
            image: img.to_string(),
            mode: SERVICE_DEMAND_START,
            delayed: false,
            was_running: false,
            account: None,
        };
        // Restore with was_running=false MUST NOT stop a currently running service
        assert!(!should_stop_on_change(true, SERVICE_RUNNING));
        assert!(!should_start_on_change(true, false, SERVICE_STOPPED));
        assert!(!should_start_on_change(true, false, SERVICE_RUNNING));
        // Restore with was_running=true starts ONLY when currently stopped
        assert!(should_start_on_change(true, true, SERVICE_STOPPED));
        assert!(!should_start_on_change(true, true, SERVICE_RUNNING));
        // Disable stops when currently running
        assert!(should_stop_on_change(false, SERVICE_RUNNING));
        assert!(!should_stop_on_change(false, SERVICE_STOPPED));

        let restored_running = ScmState {
            image: img.to_string(),
            mode: SERVICE_DEMAND_START,
            delayed: false,
            run: SERVICE_RUNNING,
        };
        assert!(validate_config_readback(&restored_running, SERVICE_DEMAND_START, &backup_stopped).is_ok());
        assert!(validate_final_run_state(true, false, &restored_running).is_ok());
        // Mode mismatch fails readback
        assert!(validate_config_readback(&restored_running, SERVICE_AUTO_START, &backup_stopped).is_err());
        // Delayed mismatch fails readback
        let delayed_mismatch = ScmState {
            delayed: true,
            ..restored_running.clone()
        };
        assert!(validate_config_readback(&delayed_mismatch, SERVICE_DEMAND_START, &backup_stopped).is_err());
        // Pending/unstable run state fails final check
        let pending_state = ScmState {
            run: 2, // SERVICE_START_PENDING
            ..restored_running.clone()
        };
        assert!(validate_final_run_state(true, false, &pending_state).is_err());
        // Restore with was_running=true requires SERVICE_RUNNING
        let stopped_state = ScmState {
            run: SERVICE_STOPPED,
            ..restored_running
        };
        assert!(validate_final_run_state(true, true, &stopped_state).is_err());
    }

    #[test]
    fn decode_legacy_nds1_backup_fails_closed_on_corrupt_payloads() {
        let img = r"\SystemRoot\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_abcdef12\Display.NvContainer\NVDisplay.Container.exe";
        let mut valid = Vec::new();
        valid.extend_from_slice(&0x3153_444Eu32.to_le_bytes());
        valid.push(2); // SERVICE_AUTO_START
        valid.push(3); // delayed=true, was_running=true
        // 7-bit encode img.len()
        let mut rem = img.len();
        loop {
            let mut b = (rem & 0x7F) as u8;
            rem >>= 7;
            if rem != 0 {
                b |= 0x80;
            }
            valid.push(b);
            if rem == 0 {
                break;
            }
        }
        valid.extend_from_slice(img.as_bytes());
        let decoded = decode_legacy_nds1_backup(&valid).unwrap();
        assert_eq!(decoded.mode, SERVICE_AUTO_START);
        assert!(decoded.delayed);
        assert!(decoded.was_running);
        assert_eq!(decoded.image, img);

        // Corrupt magic
        let mut bad_magic = valid.clone();
        bad_magic[0] = b'X';
        assert!(decode_legacy_nds1_backup(&bad_magic).is_err());
        // Invalid mode (4 = Disabled)
        let mut bad_mode = valid.clone();
        bad_mode[4] = 4;
        assert!(decode_legacy_nds1_backup(&bad_mode).is_err());
        // Invalid flags (> 3)
        let mut bad_flags = valid.clone();
        bad_flags[5] = 4;
        assert!(decode_legacy_nds1_backup(&bad_flags).is_err());
        // Trailing garbage
        let mut trailing = valid.clone();
        trailing.push(0);
        assert!(decode_legacy_nds1_backup(&trailing).is_err());
        // Truncated varint (high bit set at EOF)
        assert!(decode_legacy_nds1_backup(&[0x4E, 0x44, 0x53, 0x31, 2, 0, 0x80]).is_err());
    }

    #[test]
    fn custom_game_exe_from_settings_fails_closed_on_corrupt_json_and_handles_bom() {
        let dir = std::env::temp_dir().join(format!("dnfd-nvc-set-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let sp = dir.join("settings.json");

        // Missing file -> Ok(None)
        assert_eq!(custom_game_exe_from_settings_path(&sp).unwrap(), None);

        // BOM + CustomGameModeEnabled -> Ok(Some("MyGame.exe"))
        let mut bom = vec![0xEF, 0xBB, 0xBF];
        bom.extend_from_slice(
            br#"{"CustomGameModeEnabled":true,"CustomGameExecutablePath":"C:\\Games\\MyGame.exe"}"#,
        );
        std::fs::write(&sp, &bom).unwrap();
        assert_eq!(
            custom_game_exe_from_settings_path(&sp).unwrap().as_deref(),
            Some("MyGame.exe")
        );

        // Corrupt JSON -> Err (fail-closed)
        std::fs::write(&sp, b"{bad json").unwrap();
        assert!(custom_game_exe_from_settings_path(&sp).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
