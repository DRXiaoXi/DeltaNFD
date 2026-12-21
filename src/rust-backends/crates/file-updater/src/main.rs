use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::os::windows::fs::MetadataExt;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows_sys::Win32::Foundation::{
    CloseHandle, FILETIME, HANDLE, WAIT_ABANDONED, WAIT_OBJECT_0,
};
use windows_sys::Win32::Storage::FileSystem::{
    MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_LOCAL_MACHINE,
    KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    CreateMutexW, GetCurrentProcess, GetProcessTimes, ReleaseMutex, WaitForSingleObject,
};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
const MAX_MANIFEST_BYTES: usize = 8 * 1024 * 1024;
const UNINSTALL_REG_SUBKEY: &str =
    r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1";
const DEPLOYMENT_MUTEX_NAME: &str = r"Local\DeltaNFD_7A3E9C4D_Deployment";
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;

const ALLOWED_PRODUCT_DIRS: &[&str] = &[
    "assets",
    "backends",
    "views",
    "licenses",
    "tools",
    "docs",
    "microsoft.ui.xaml",
    "npudetect",
    "controls",
    "themes",
];

const RESERVED_PART_NAMES: &[&str] = &["logs", "backups", "plugins", "userdata"];

const CORE_REQUIRED_FILES: &[&str] = &[
    "DeltaNFD.exe",
    "DeltaNFD.pri",
    "Tools/DeploymentControl.ps1",
    "Backends/DeltaNFD.FileUpdater.exe",
];

const CLASSIC_MANAGED_REQUIRED_FILES: &[&str] = &[
    "DeltaNFD.deps.json",
    "DeltaNFD.runtimeconfig.json",
    "DeltaNFD.Shared.dll",
    "DeltaNFD.Contracts.dll",
    "DeltaNFD.UpdateCore.dll",
];

const OFFICIAL_BACKEND_NAMES: &[&str] = &[
    "Ace",
    "Gpu",
    "Runtime",
    "SystemMaintenance",
    "CpuFrame",
    "Procman",
];

const SE_FILE_OBJECT: u32 = 1;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const SE_DACL_PROTECTED: u16 = 0x1000;
const ACL_SIZE_INFORMATION_CLASS: u32 = 2;
const ACCESS_ALLOWED_ACE_TYPE: u8 = 0;

#[repr(C)]
struct AclSizeInformation {
    ace_count: u32,
    acl_bytes_in_use: u32,
    acl_bytes_free: u32,
}

#[repr(C)]
struct AceHeader {
    ace_type: u8,
    ace_flags: u8,
    ace_size: u16,
}

#[repr(C)]
struct AccessAllowedAce {
    header: AceHeader,
    mask: u32,
    sid_start: u32,
}

#[link(name = "advapi32")]
extern "system" {
    fn GetNamedSecurityInfoW(
        object_name: *const u16,
        object_type: u32,
        security_info: u32,
        ppsid_owner: *mut *mut c_void,
        ppsid_group: *mut *mut c_void,
        pp_dacl: *mut *mut c_void,
        pp_sacl: *mut *mut c_void,
        pp_sd: *mut *mut c_void,
    ) -> u32;
    fn GetSecurityDescriptorControl(
        sd: *mut c_void,
        control: *mut u16,
        revision: *mut u32,
    ) -> i32;
    fn ConvertStringSidToSidW(string_sid: *const u16, sid: *mut *mut c_void) -> i32;
    fn EqualSid(sid1: *mut c_void, sid2: *mut c_void) -> i32;
    fn GetAclInformation(
        acl: *mut c_void,
        info: *mut c_void,
        info_len: u32,
        info_class: u32,
    ) -> i32;
    fn GetAce(acl: *mut c_void, index: u32, ace: *mut *mut c_void) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn LocalFree(hmem: *mut c_void) -> *mut c_void;
}

#[link(name = "user32")]
extern "system" {
    fn MessageBoxW(hwnd: isize, text: *const u16, caption: *const u16, flags: u32) -> i32;
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn utc_now_iso() -> String {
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

fn hex_upper(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02X}");
    }
    out
}

fn sha256_bytes(bytes: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(bytes);
    hex_upper(&h.finalize())
}

fn sha256_file(path: &Path) -> Result<String, String> {
    let mut f = File::open(path).map_err(|e| format!("无法读取文件 {}：{e}", path.display()))?;
    let mut h = Sha256::new();
    let mut buf = [0u8; 65536];
    loop {
        let n = f
            .read(&mut buf)
            .map_err(|e| format!("读取文件失败 {}：{e}", path.display()))?;
        if n == 0 {
            break;
        }
        h.update(&buf[..n]);
    }
    Ok(hex_upper(&h.finalize()))
}

fn is_hex_64(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_guid_32(text: &str) -> bool {
    text.len() == 32 && text.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_reparse_point(path: &Path) -> bool {
    fs::symlink_metadata(path)
        .map(|m| (m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        .unwrap_or(false)
}

fn matches_file(path: &Path, expected_size: u64, expected_hash: &str) -> bool {
    let Ok(meta) = fs::metadata(path) else {
        return false;
    };
    if !meta.is_file() || meta.len() != expected_size {
        return false;
    }
    sha256_file(path)
        .map(|h| h.eq_ignore_ascii_case(expected_hash))
        .unwrap_or(false)
}

fn trim_dir_str(p: &Path) -> String {
    p.to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_string()
}

fn same_path(a: &Path, b: &Path) -> bool {
    trim_dir_str(a).eq_ignore_ascii_case(&trim_dir_str(b))
}

fn is_reserved_dos_name(part: &str) -> bool {
    let stem = part.split('.').next().unwrap_or(part).to_ascii_uppercase();
    matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (stem.len() == 4
            && (stem.starts_with("COM") || stem.starts_with("LPT"))
            && stem.as_bytes()[3].is_ascii_digit())
}

fn is_locale_dir(part: &str) -> bool {
    let segs: Vec<&str> = part.split('-').collect();
    if segs.is_empty() || segs.len() > 3 {
        return false;
    }
    let first = segs[0];
    if !(2..=3).contains(&first.len()) || !first.bytes().all(|b| b.is_ascii_lowercase()) {
        return false;
    }
    segs[1..]
        .iter()
        .all(|s| (2..=8).contains(&s.len()) && s.bytes().all(|b| b.is_ascii_alphanumeric()))
}

fn validate_relative_path(path: &str, product: bool) -> Result<&str, String> {
    if path.trim().is_empty()
        || path.len() > 512
        || path.contains('\\')
        || path.starts_with('/')
        || path
            .chars()
            .any(|c| (c as u32) < 32 || ":*?\"<>|".contains(c))
    {
        return Err("更新相对路径非法。".to_string());
    }
    let parts: Vec<&str> = path.split('/').collect();
    for &part in &parts {
        if part.is_empty()
            || part == "."
            || part == ".."
            || part.ends_with('.')
            || part.ends_with(' ')
            || is_reserved_dos_name(part)
            || RESERVED_PART_NAMES
                .iter()
                .any(|r| r.eq_ignore_ascii_case(part))
        {
            return Err("更新路径含受保护或保留名称。".to_string());
        }
    }
    if product {
        let p0 = parts[0].to_ascii_lowercase();
        if (p0 == "controls" || p0 == "themes")
            && (parts.len() != 2 || !parts[1].to_ascii_lowercase().ends_with(".xbf"))
        {
            return Err("UI 更新目录仅允许直接包含编译后的 XBF 资源。".to_string());
        }
        if parts.len() > 1 {
            if !ALLOWED_PRODUCT_DIRS.contains(&p0.as_str()) && !is_locale_dir(parts[0]) {
                return Err("更新不能改写用户数据、卸载器或更新事务。".to_string());
            }
        } else if p0.starts_with("unins")
            || p0 == "settings.json"
            || p0 == "update-source.json"
            || p0.starts_with("file-update")
        {
            return Err("更新不能改写用户数据、卸载器或更新事务。".to_string());
        }
    }
    Ok(path)
}

fn under_no_links(root: &Path, relative: &str) -> Result<PathBuf, String> {
    validate_relative_path(relative, false)?;
    let root_norm = trim_dir_str(root);
    let mut full = PathBuf::from(&root_norm);
    for seg in relative.split('/') {
        full.push(seg);
    }
    let full_str = full.to_string_lossy();
    let expected_prefix = format!("{root_norm}\\");
    if !full_str
        .to_ascii_lowercase()
        .starts_with(&expected_prefix.to_ascii_lowercase())
    {
        return Err("更新路径越界。".to_string());
    }
    // Check leaf and every ancestor up to drive root for reparse points / junctions
    let mut cur: Option<&Path> = Some(full.as_path());
    while let Some(p) = cur {
        if (p.exists() || fs::symlink_metadata(p).is_ok()) && is_reparse_point(p) {
            return Err("更新路径包含符号链接或联接点。".to_string());
        }
        cur = p.parent();
    }
    Ok(full)
}

fn strip_utf8_bom_bytes(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes)
}

fn atomic_replace_file(src: &Path, dst: &Path) -> std::io::Result<()> {
    let src_w = to_wide(&src.to_string_lossy());
    let dst_w = to_wide(&dst.to_string_lossy());
    let ok = unsafe {
        MoveFileExW(
            src_w.as_ptr(),
            dst_w.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok != 0 {
        Ok(())
    } else {
        Err(std::io::Error::last_os_error())
    }
}

fn atomic_write_bytes(path: &Path, bytes: &[u8]) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("创建目录失败：{e}"))?;
    }
    let tmp = PathBuf::from(format!("{}.tmp", path.display()));
    {
        let mut f = OpenOptions::new()
            .create(true)
            .write(true)
            .truncate(true)
            .open(&tmp)
            .map_err(|e| format!("写入临时文件失败：{e}"))?;
        f.write_all(bytes)
            .map_err(|e| format!("写入临时文件内容失败：{e}"))?;
        f.sync_all()
            .map_err(|e| format!("刷新临时文件落盘失败：{e}"))?;
    }
    atomic_replace_file(&tmp, path).map_err(|e| {
        let _ = fs::remove_file(&tmp);
        format!("原子替换文件失败：{e}")
    })
}

fn atomic_write_json<T: Serialize>(path: &Path, val: &T) -> Result<(), String> {
    let bytes = serde_json::to_vec_pretty(val).map_err(|e| format!("序列化 JSON 失败：{e}"))?;
    atomic_write_bytes(path, &bytes)
}

fn atomic_copy(src: &Path, dst: &Path) -> Result<(), String> {
    if let Some(parent) = dst.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("创建目标目录失败：{e}"))?;
    }
    let tmp = PathBuf::from(format!(
        "{}.file-update-{}",
        dst.display(),
        uuid::Uuid::new_v4().simple()
    ));
    let res = (|| -> Result<(), String> {
        let mut input = File::open(src).map_err(|e| format!("打开源文件失败：{e}"))?;
        let mut output = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&tmp)
            .map_err(|e| format!("创建临时替换文件失败：{e}"))?;
        std::io::copy(&mut input, &mut output).map_err(|e| format!("复制文件失败：{e}"))?;
        output
            .sync_all()
            .map_err(|e| format!("同步落盘失败：{e}"))?;
        drop(output);
        if dst.exists() {
            if let Ok(mut perms) = fs::metadata(dst).map(|m| m.permissions()) {
                if perms.readonly() {
                    perms.set_readonly(false);
                    let _ = fs::set_permissions(dst, perms);
                }
            }
        }
        atomic_replace_file(&tmp, dst).map_err(|e| format!("原子覆盖目标文件失败：{e}"))
    })();
    if res.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    res
}

// ---------------- Protected Session ACL Validation ----------------

fn protected_sessions_base() -> PathBuf {
    let prog_data = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(prog_data).join("DeltaNFD-FileUpdates")
}

fn validate_protected_directory_acl(dir: &Path) -> Result<(), String> {
    under_no_links(dir, "probe")?;
    let w = to_wide(&dir.to_string_lossy());
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let st = unsafe {
        GetNamedSecurityInfoW(
            w.as_ptr(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut owner_sid,
            std::ptr::null_mut(),
            &mut dacl,
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if st != 0 || sd.is_null() || owner_sid.is_null() || dacl.is_null() {
        if !sd.is_null() {
            unsafe {
                LocalFree(sd);
            }
        }
        return Err("更新暂存目录安全描述符读取失败。".to_string());
    }

    let result = (|| -> Result<(), String> {
        let mut control: u16 = 0;
        let mut rev: u32 = 0;
        if unsafe { GetSecurityDescriptorControl(sd, &mut control, &mut rev) } == 0
            || (control & SE_DACL_PROTECTED) == 0
        {
            return Err("更新暂存目录所有者或权限不可信。".to_string());
        }
        let admin_w = to_wide("S-1-5-32-544");
        let sys_w = to_wide("S-1-5-18");
        let mut admin_sid: *mut c_void = std::ptr::null_mut();
        let mut sys_sid: *mut c_void = std::ptr::null_mut();
        let ok_sids = unsafe {
            ConvertStringSidToSidW(admin_w.as_ptr(), &mut admin_sid) != 0
                && ConvertStringSidToSidW(sys_w.as_ptr(), &mut sys_sid) != 0
        };
        if !ok_sids {
            if !admin_sid.is_null() {
                unsafe {
                    LocalFree(admin_sid);
                }
            }
            if !sys_sid.is_null() {
                unsafe {
                    LocalFree(sys_sid);
                }
            }
            return Err("无法解析系统安全标识符。".to_string());
        }

        let check = (|| -> Result<(), String> {
            if unsafe { EqualSid(owner_sid, admin_sid) } == 0 {
                return Err("更新暂存目录所有者或权限不可信。".to_string());
            }
            let mut info = AclSizeInformation {
                ace_count: 0,
                acl_bytes_in_use: 0,
                acl_bytes_free: 0,
            };
            if unsafe {
                GetAclInformation(
                    dacl,
                    &mut info as *mut _ as *mut c_void,
                    std::mem::size_of::<AclSizeInformation>() as u32,
                    ACL_SIZE_INFORMATION_CLASS,
                )
            } == 0
            {
                return Err("无法读取更新暂存目录 ACL 列表。".to_string());
            }
            for i in 0..info.ace_count {
                let mut ace_ptr: *mut c_void = std::ptr::null_mut();
                if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                    return Err("读取 ACL 项失败。".to_string());
                }
                let hdr = unsafe { &*(ace_ptr as *const AceHeader) };
                if hdr.ace_type == ACCESS_ALLOWED_ACE_TYPE {
                    let allow = unsafe { &*(ace_ptr as *const AccessAllowedAce) };
                    let sid_ptr = &allow.sid_start as *const u32 as *mut c_void;
                    let is_admin = unsafe { EqualSid(sid_ptr, admin_sid) } != 0;
                    let is_sys = unsafe { EqualSid(sid_ptr, sys_sid) } != 0;
                    if !is_admin && !is_sys {
                        return Err("更新暂存目录允许非管理员写入，已拒绝使用。".to_string());
                    }
                }
            }
            Ok(())
        })();

        unsafe {
            LocalFree(admin_sid);
            LocalFree(sys_sid);
        }
        check
    })();

    unsafe {
        LocalFree(sd);
    }
    result
}

fn validate_protected_session(session: &Path) -> Result<(), String> {
    let base = protected_sessions_base();
    let Some(parent) = session.parent() else {
        return Err("更新会话目录非法。".to_string());
    };
    let Some(leaf) = session.file_name().and_then(|s| s.to_str()) else {
        return Err("更新会话目录非法。".to_string());
    };
    if !same_path(parent, &base) || !is_guid_32(leaf) {
        return Err("更新会话目录非法。".to_string());
    }
    validate_protected_directory_acl(&base)?;
    validate_protected_directory_acl(session)
}

// ---------------- Manifest & Transaction Models ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct FileUpdateEntry {
    #[serde(alias = "path")]
    path: String,
    #[serde(alias = "sizeBytes")]
    size_bytes: i64,
    #[serde(alias = "sha256")]
    sha256: String,
    #[serde(alias = "downloadSize")]
    download_size: i64,
    #[serde(alias = "downloadSha256")]
    download_sha256: String,
    #[serde(default = "default_gzip", alias = "compression")]
    compression: String,
    #[serde(default, alias = "urls")]
    urls: Vec<String>,
}

fn default_gzip() -> String {
    "gzip".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct FileUpdateRemoval {
    #[serde(alias = "path")]
    path: String,
    #[serde(alias = "previousSha256")]
    previous_sha256: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct FileUpdateManifest {
    #[serde(default, alias = "schemaVersion")]
    schema_version: i32,
    #[serde(default, alias = "version")]
    version: String,
    #[serde(default, alias = "displayVersion")]
    display_version: String,
    #[serde(default, alias = "channel")]
    channel: String,
    #[serde(default, alias = "files")]
    files: Vec<FileUpdateEntry>,
    #[serde(default, alias = "remove")]
    remove: Vec<FileUpdateRemoval>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct FileJournalEntry {
    #[serde(alias = "path")]
    path: String,
    #[serde(default, alias = "oldHash")]
    old_hash: String,
    #[serde(default, alias = "newHash")]
    new_hash: String,
    #[serde(default, alias = "oldSize")]
    old_size: u64,
    #[serde(default, alias = "backup")]
    backup: String,
    #[serde(default = "default_pending", alias = "state")]
    state: String,
}

fn default_pending() -> String {
    "Pending".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct FileJournal {
    #[serde(default, alias = "root")]
    root: String,
    #[serde(default = "default_prepared", alias = "state")]
    state: String,
    #[serde(default, alias = "entries")]
    entries: Vec<FileJournalEntry>,
}

fn default_prepared() -> String {
    "Prepared".to_string()
}

fn is_valid_version_str(v: &str) -> bool {
    let parts: Vec<&str> = v.split('.').collect();
    (2..=4).contains(&parts.len()) && parts.iter().all(|p| p.parse::<u32>().is_ok())
}

fn is_allowed_https_url(u: &str) -> bool {
    let Some(rest) = u.strip_prefix("https://") else {
        return false;
    };
    if rest.contains('#') || rest.contains('@') || rest.is_empty() {
        return false;
    }
    let host = rest.split('/').next().unwrap_or("");
    if host.is_empty() || host.contains(':') {
        return false;
    }
    true
}

fn validate_manifest(manifest: &FileUpdateManifest, require_product: bool) -> Result<(), String> {
    if manifest.schema_version != 1
        || !is_valid_version_str(&manifest.version)
        || manifest.files.is_empty()
        || manifest.files.len() > 10_000
        || manifest.remove.len() > 10_000
    {
        return Err("不支持的文件清单。".to_string());
    }
    let mut paths: HashSet<String> = HashSet::new();
    let mut file_paths: HashSet<String> = HashSet::new();
    let mut total: u64 = 0;
    let mut by_hash: HashMap<String, (i64, i64, String, String)> = HashMap::new();

    for file in &manifest.files {
        validate_relative_path(&file.path, true)?;
        let low = file.path.to_ascii_lowercase();
        file_paths.insert(low.clone());
        if !paths.insert(low)
            || !is_hex_64(&file.sha256)
            || !is_hex_64(&file.download_sha256)
            || !(0..=1_073_741_824).contains(&file.size_bytes)
            || !(1..=1_073_741_824).contains(&file.download_size)
            || (file.compression != "gzip" && file.compression != "none")
            || file.urls.is_empty()
            || file.urls.len() > 4
            || file.urls.iter().any(|u| !is_allowed_https_url(u))
        {
            return Err("文件条目、路径重复或内容身份非法。".to_string());
        }
        total = total
            .checked_add(file.size_bytes as u64)
            .ok_or_else(|| "文件清单总量溢出。".to_string())?;
        let key = file.sha256.to_ascii_uppercase();
        let rep = (
            file.size_bytes,
            file.download_size,
            file.compression.clone(),
            file.download_sha256.to_ascii_uppercase(),
        );
        if let Some(prev) = by_hash.get(&key) {
            if prev != &rep {
                return Err("相同文件哈希存在冲突的内容声明。".to_string());
            }
        } else {
            by_hash.insert(key, rep);
        }
    }
    if total > 4u64 * 1024 * 1024 * 1024 {
        return Err("文件清单总量异常。".to_string());
    }
    for rem in &manifest.remove {
        validate_relative_path(&rem.path, true)?;
        if !paths.insert(rem.path.to_ascii_lowercase()) || !is_hex_64(&rem.previous_sha256) {
            return Err("旧文件删除条目非法或重复。".to_string());
        }
    }
    for path in &paths {
        let mut idx = path.rfind('/');
        while let Some(pos) = idx {
            if paths.contains(&path[..pos]) {
                return Err("更新文件与目录路径冲突。".to_string());
            }
            idx = path[..pos].rfind('/');
        }
    }
    if require_product {
        let has = |p: &str| file_paths.contains(&p.to_ascii_lowercase());
        for &req in CORE_REQUIRED_FILES {
            if !has(req) {
                return Err(format!("完整文件清单缺少必要组件：{req}"));
            }
        }
        // If DeltaNFD ships DeltaNFD.dll (classic .NET layout), require its managed assemblies and runtime manifests too.
        if has("DeltaNFD.dll") {
            for &req in CLASSIC_MANAGED_REQUIRED_FILES {
                if !has(req) {
                    return Err(format!("完整文件清单缺少必要组件：{req}"));
                }
            }
        }
        // If FileUpdater ships .dll (legacy .NET layout), require its .deps.json & .runtimeconfig.json too.
        if has("Backends/DeltaNFD.FileUpdater.dll")
            && (!has("Backends/DeltaNFD.FileUpdater.deps.json")
                || !has("Backends/DeltaNFD.FileUpdater.runtimeconfig.json"))
        {
            return Err("完整文件清单缺少更新器运行时清单。".to_string());
        }
        for &name in OFFICIAL_BACKEND_NAMES {
            let exe = format!("Backends/DeltaNFD.Backend.{name}.exe");
            if !has(&exe) {
                return Err("完整文件清单缺少官方后端。".to_string());
            }
            let dll = format!("Backends/DeltaNFD.Backend.{name}.dll");
            if has(&dll)
                && (!has(&format!("Backends/DeltaNFD.Backend.{name}.runtimeconfig.json"))
                    || !has(&format!("Backends/DeltaNFD.Backend.{name}.deps.json")))
            {
                return Err("完整文件清单缺少官方后端运行时清单。".to_string());
            }
        }
    }
    Ok(())
}

fn read_manifest(bytes: &[u8], expected_hash: &str, require_product: bool) -> Result<FileUpdateManifest, String> {
    if bytes.is_empty()
        || bytes.len() > MAX_MANIFEST_BYTES
        || !is_hex_64(expected_hash)
        || !sha256_bytes(bytes).eq_ignore_ascii_case(expected_hash)
    {
        return Err("文件清单大小或 SHA256 校验失败。".to_string());
    }
    let manifest: FileUpdateManifest =
        serde_json::from_slice(strip_utf8_bom_bytes(bytes))
            .map_err(|e| format!("文件清单 JSON 解析失败：{e}"))?;
    validate_manifest(&manifest, require_product)?;
    Ok(manifest)
}

fn changed_files(root: &Path, manifest: &FileUpdateManifest) -> Result<Vec<FileUpdateEntry>, String> {
    let mut out = Vec::new();
    for file in &manifest.files {
        let target = under_no_links(root, &file.path)?;
        if !matches_file(&target, file.size_bytes as u64, &file.sha256) {
            out.push(file.clone());
        }
    }
    Ok(out)
}

fn validate_payload(root: &Path, payload: &Path, manifest: &FileUpdateManifest) -> Result<(), String> {
    for file in changed_files(root, manifest)? {
        let p = under_no_links(payload, &file.sha256.to_ascii_lowercase())?;
        if !matches_file(&p, file.size_bytes as u64, &file.sha256) {
            return Err(format!("待替换文件缺失或已变化：{}", file.path));
        }
    }
    Ok(())
}

fn apply_transaction<F>(
    root: &Path,
    payload: &Path,
    manifest: &FileUpdateManifest,
    transaction: &Path,
    verify_startup: F,
) -> Result<(), String>
where
    F: FnOnce() -> Result<(), String>,
{
    validate_manifest(manifest, false)?;
    if transaction.exists() {
        return Err("事务目录已存在，必须先核对或恢复。".to_string());
    }
    validate_payload(root, payload, manifest)?;
    let changed = changed_files(root, manifest)?;
    let mut removals = Vec::new();
    for rem in &manifest.remove {
        let target = under_no_links(root, &rem.path)?;
        if target.is_file()
            && sha256_file(&target)
                .map(|h| h.eq_ignore_ascii_case(&rem.previous_sha256))
                .unwrap_or(false)
        {
            removals.push(rem.clone());
        }
    }

    fs::create_dir_all(transaction.join("backup")).map_err(|e| format!("创建事务备份目录失败：{e}"))?;
    let journal_path = transaction.join("journal.json");
    let mut journal = FileJournal {
        root: trim_dir_str(root),
        state: "Prepared".to_string(),
        entries: Vec::new(),
    };

    let mut work: Vec<(String, String)> = changed
        .iter()
        .map(|f| (f.path.clone(), f.sha256.clone()))
        .collect();
    for rem in &removals {
        work.push((rem.path.clone(), String::new()));
    }

    for (rel, new_hash) in work {
        let target = under_no_links(root, &rel)?;
        let bak_rel = format!("backup/{}", journal.entries.len());
        let mut entry = FileJournalEntry {
            path: rel,
            old_hash: String::new(),
            new_hash,
            old_size: 0,
            backup: bak_rel.clone(),
            state: "Pending".to_string(),
        };
        if target.is_file() {
            let meta = fs::metadata(&target).map_err(|e| e.to_string())?;
            entry.old_size = meta.len();
            entry.old_hash = sha256_file(&target)?;
            let bak_abs = under_no_links(transaction, &bak_rel)?;
            fs::copy(&target, &bak_abs).map_err(|e| format!("备份原文件失败：{e}"))?;
            if !matches_file(&bak_abs, entry.old_size, &entry.old_hash) {
                return Err("备份校验失败。".to_string());
            }
            if let Ok(f) = OpenOptions::new().read(true).write(true).open(&bak_abs) {
                let _ = f.sync_all();
            }
        }
        journal.entries.push(entry);
    }
    atomic_write_json(&journal_path, &journal)?;

    let apply_res = (|| -> Result<(), String> {
        journal.state = "Applying".to_string();
        atomic_write_json(&journal_path, &journal)?;
        for idx in 0..journal.entries.len() {
            let target = under_no_links(root, &journal.entries[idx].path)?;
            let current = if target.is_file() {
                sha256_file(&target)?
            } else {
                String::new()
            };
            if !current.eq_ignore_ascii_case(&journal.entries[idx].old_hash) {
                return Err("备份后原文件发生变化。".to_string());
            }
            journal.entries[idx].state = "Intent".to_string();
            atomic_write_json(&journal_path, &journal)?;
            if journal.entries[idx].new_hash.is_empty() {
                fs::remove_file(&target).map_err(|e| format!("删除旧文件失败：{e}"))?;
            } else {
                let src = under_no_links(payload, &journal.entries[idx].new_hash.to_ascii_lowercase())?;
                atomic_copy(&src, &target)?;
            }
            journal.entries[idx].state = "Done".to_string();
            atomic_write_json(&journal_path, &journal)?;
        }
        journal.state = "Verifying".to_string();
        atomic_write_json(&journal_path, &journal)?;
        if !changed_files(root, manifest)?.is_empty() {
            return Err("替换后完整目录校验失败。".to_string());
        }
        verify_startup()?;
        journal.state = "Committed".to_string();
        atomic_write_json(&journal_path, &journal)?;
        Ok(())
    })();

    if let Err(failure) = apply_res {
        if let Err(rb_err) = rollback_transaction(transaction, root) {
            return Err(format!(
                "增量更新失败且恢复尚未完成，保留独立更新器和备份。原错误：{failure}；回滚错误：{rb_err}"
            ));
        }
        return Err(failure);
    }
    Ok(())
}

fn is_valid_backup_rel(s: &str) -> bool {
    s.strip_prefix("backup/")
        .map(|rest| !rest.is_empty() && rest.bytes().all(|b| b.is_ascii_digit()))
        .unwrap_or(false)
}

fn rollback_transaction(transaction: &Path, expected_root: &Path) -> Result<FileJournal, String> {
    let journal_path = transaction.join("journal.json");
    let raw = fs::read(&journal_path).map_err(|e| format!("事务记录缺失：{e}"))?;
    let mut journal: FileJournal =
        serde_json::from_slice(strip_utf8_bom_bytes(&raw))
            .map_err(|e| format!("事务记录解析失败：{e}"))?;
    if !same_path(Path::new(&journal.root), expected_root) || journal.entries.len() > 10_000 {
        return Err("事务安装目录不匹配。".to_string());
    }
    if journal.state == "Committed" || journal.state == "RolledBack" {
        return Ok(journal);
    }
    let mut unique = HashSet::new();
    for entry in &journal.entries {
        validate_relative_path(&entry.path, true)?;
        if !unique.insert(entry.path.to_ascii_lowercase())
            || (!entry.old_hash.is_empty() && !is_hex_64(&entry.old_hash))
            || (!entry.new_hash.is_empty() && !is_hex_64(&entry.new_hash))
            || !is_valid_backup_rel(&entry.backup)
        {
            return Err("事务条目非法。".to_string());
        }
        if entry.state != "Pending" && !entry.old_hash.is_empty() {
            let bak = under_no_links(transaction, &entry.backup)?;
            if !matches_file(&bak, entry.old_size, &entry.old_hash) {
                return Err("恢复备份缺失或不匹配，保留现场。".to_string());
            }
        }
    }
    journal.state = "RollingBack".to_string();
    atomic_write_json(&journal_path, &journal)?;

    let rb_res = (|| -> Result<(), String> {
        for entry in journal.entries.iter().rev() {
            if entry.state == "Pending" {
                continue;
            }
            let target = under_no_links(expected_root, &entry.path)?;
            let current = if target.is_file() {
                sha256_file(&target)?
            } else {
                String::new()
            };
            if current.eq_ignore_ascii_case(&entry.old_hash) {
                continue;
            }
            if !current.eq_ignore_ascii_case(&entry.new_hash) {
                return Err(format!("恢复目标已被其他程序修改，拒绝覆盖：{}", entry.path));
            }
            if entry.old_hash.is_empty() {
                if target.exists() {
                    fs::remove_file(&target).map_err(|e| format!("清理新增文件失败：{e}"))?;
                }
            } else {
                let bak = under_no_links(transaction, &entry.backup)?;
                atomic_copy(&bak, &target)?;
                if !matches_file(&target, entry.old_size, &entry.old_hash) {
                    return Err("恢复后的文件校验失败。".to_string());
                }
            }
        }
        Ok(())
    })();

    match rb_res {
        Ok(()) => {
            journal.state = "RolledBack".to_string();
            atomic_write_json(&journal_path, &journal)?;
            Ok(journal)
        }
        Err(e) => {
            journal.state = "RollbackFailed".to_string();
            let _ = atomic_write_json(&journal_path, &journal);
            Err(e)
        }
    }
}

// ---------------- Registry Helpers (64-bit HKLM) ----------------

fn read_uninstall_install_location() -> Option<String> {
    let sub_w = to_wide(UNINSTALL_REG_SUBKEY);
    let val_w = to_wide("InstallLocation");
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub_w.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } != 0
    {
        return None;
    }
    let mut ty: u32 = 0;
    let mut len: u32 = 0;
    let mut out = None;
    if unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut len,
        )
    } == 0
        && len >= 2
    {
        let mut buf = vec![0u16; (len as usize + 1) / 2];
        if unsafe {
            RegQueryValueExW(
                hkey,
                val_w.as_ptr(),
                std::ptr::null_mut(),
                &mut ty,
                buf.as_mut_ptr() as *mut u8,
                &mut len,
            )
        } == 0
        {
            let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
            out = Some(String::from_utf16_lossy(&buf[..end]));
        }
    }
    unsafe {
        RegCloseKey(hkey);
    }
    out
}

fn update_uninstall_registration(manifest: &FileUpdateManifest) -> Result<(), String> {
    let sub_w = to_wide(UNINSTALL_REG_SUBKEY);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub_w.as_ptr(),
            0,
            KEY_WRITE | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if st != 0 {
        return Err("卸载登记不可写。".to_string());
    }
    let set_sz = |name: &str, value: &str| -> Result<(), String> {
        let nw = to_wide(name);
        let vw = to_wide(value);
        let rc = unsafe {
            RegSetValueExW(
                hkey,
                nw.as_ptr(),
                0,
                REG_SZ,
                vw.as_ptr() as *const u8,
                (vw.len() * 2) as u32,
            )
        };
        if rc == 0 {
            Ok(())
        } else {
            Err(format!("写入 {name} 失败：{rc}"))
        }
    };
    let set_dw = |name: &str, value: u32| -> Result<(), String> {
        let nw = to_wide(name);
        let rc = unsafe {
            RegSetValueExW(
                hkey,
                nw.as_ptr(),
                0,
                REG_DWORD,
                &value as *const u32 as *const u8,
                4,
            )
        };
        if rc == 0 {
            Ok(())
        } else {
            Err(format!("写入 {name} 失败：{rc}"))
        }
    };

    let total_bytes: u64 = manifest.files.iter().map(|f| f.size_bytes.max(0) as u64).sum();
    let est_kb = ((total_bytes.saturating_add(1023)) / 1024).min(u32::MAX as u64) as u32;
    let batch_id = uuid::Uuid::new_v4().hyphenated().to_string();

    let res = (|| -> Result<(), String> {
        set_sz("DisplayVersion", &manifest.version)?;
        set_dw("EstimatedSize", est_kb)?;
        set_sz("UpdateChannelInstallationVersion", &manifest.display_version)?;
        if manifest.display_version.to_ascii_lowercase().starts_with("alpha") {
            set_sz("UpdateChannelAlphaInstallationId", &batch_id)?;
        }
        set_sz("UpdateChannelInstallationId", &batch_id)?;
        Ok(())
    })();

    unsafe {
        RegCloseKey(hkey);
    }
    res
}

fn active_session_file_path(root: &Path) -> PathBuf {
    let key = trim_dir_str(root).to_uppercase();
    let hash = sha256_bytes(key.as_bytes());
    protected_sessions_base().join(format!("active-{}.json", hash.get(..24).unwrap_or(&hash)))
}

fn current_process_start_utc_ticks() -> i64 {
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    if unsafe { GetProcessTimes(GetCurrentProcess(), &mut creation, &mut z, &mut z, &mut z) } != 0 {
        let raw = ((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64);
        (raw as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS)
    } else {
        0
    }
}

fn write_status(session: &Path, state: &str, detail: &str) {
    let _ = atomic_write_json(
        &session.join("status.json"),
        &json!({
            "state": state,
            "detail": detail,
            "utc": utc_now_iso()
        }),
    );
}

fn show_notice_box(text: &str) {
    let t = to_wide(text);
    let c = to_wide("三角帧不掉洲 · 文件更新");
    unsafe {
        MessageBoxW(0, t.as_ptr(), c.as_ptr(), 0x10);
    }
}

fn wait_child_with_timeout(child: &mut std::process::Child, timeout: Duration) -> Result<i32, bool> {
    let start = Instant::now();
    loop {
        if let Ok(Some(status)) = child.try_wait() {
            return Ok(status.code().unwrap_or(-1));
        }
        if start.elapsed() >= timeout {
            return Err(true);
        }
        std::thread::sleep(Duration::from_millis(100));
    }
}

struct MutexGuard {
    handle: HANDLE,
    acquired: bool,
}

impl Drop for MutexGuard {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            if self.acquired {
                unsafe {
                    ReleaseMutex(self.handle);
                }
            }
            unsafe {
                CloseHandle(self.handle);
            }
        }
    }
}

fn run_main(args: &[String]) -> i32 {
    if args.len() == 1 && args[0] == "--describe" {
        println!("{{\"moduleId\":\"file-updater\",\"protocol\":1}}");
        return 0;
    }
    if args.len() != 4 || (args[0] != "--apply" && args[0] != "--recover") {
        return 2;
    }
    let mode = args[0].as_str();
    let session = PathBuf::from(&args[1]);
    let expected_hash = args[2].as_str();
    let root = PathBuf::from(args[3].trim_end_matches(['\\', '/']));

    let mut exited = false;
    let mut failure_message: Option<String> = None;
    let mut mutex_guard = MutexGuard {
        handle: std::ptr::null_mut(),
        acquired: false,
    };

    let outcome: Result<(), String> = (|| -> Result<(), String> {
        validate_protected_session(&session)?;
        let self_exe = std::env::current_exe().map_err(|e| e.to_string())?;
        let worker = self_exe
            .parent()
            .ok_or_else(|| "无法确定更新器目录。".to_string())?;
        if !same_path(worker, &session.join("worker")) {
            return Err("更新器必须从本次受保护会话运行。".to_string());
        }
        let Some(reg_loc) = read_uninstall_install_location() else {
            return Err("目标不是本工具登记的安装目录。".to_string());
        };
        if !same_path(Path::new(&reg_loc), &root) {
            return Err("目标不是本工具登记的安装目录。".to_string());
        }
        let manifest_bytes = fs::read(session.join("manifest.json"))
            .map_err(|e| format!("读取文件清单失败：{e}"))?;
        let manifest = read_manifest(&manifest_bytes, expected_hash, true)?;
        let payload = session.join("payload");
        if mode == "--apply" {
            validate_payload(&root, &payload, &manifest)?;
        }

        // Acquire deployment mutex
        let mname = to_wide(DEPLOYMENT_MUTEX_NAME);
        let h = unsafe { CreateMutexW(std::ptr::null(), 0, mname.as_ptr()) };
        if h.is_null() {
            return Err("无法创建部署互斥锁。".to_string());
        }
        mutex_guard.handle = h;
        let wait = unsafe { WaitForSingleObject(h, 0) };
        if wait != WAIT_OBJECT_0 && wait != WAIT_ABANDONED {
            return Err("其他安装或更新正在运行。".to_string());
        }
        mutex_guard.acquired = true;

        let active_path = active_session_file_path(&root);
        if active_path.is_file() {
            let raw = fs::read(&active_path)
                .map_err(|e| format!("无法读取上次文件更新记录，已中止以避免覆盖恢复现场：{e}"))?;
            let old_str = serde_json::from_slice::<String>(strip_utf8_bom_bytes(&raw))
                .map_err(|e| format!("上次文件更新记录格式损坏，请先核对恢复证据：{e}"))?;
            let old_path = PathBuf::from(&old_str);
            check_previous_active_session(&old_path, &session, &root, true)?;
        }
        atomic_write_json(&active_path, &trim_dir_str(&session))?;
        write_status(&session, "Ready", "文件已核验，正在请求安全退出。");

        if mode == "--apply" {
            let approval = session.join("apply-approved.txt");
            wait_for_apply_approval(
                &approval,
                expected_hash,
                Duration::from_secs(30),
                Duration::from_millis(50),
            )?;
        }

        // Cooperative exit via DeploymentControl.ps1
        let win_dir = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
        let ps_exe = PathBuf::from(&win_dir)
            .join("System32")
            .join("WindowsPowerShell")
            .join("v1.0")
            .join("powershell.exe");
        let handover_path = session.join("handover.txt");
        let mut ctrl = Command::new(&ps_exe)
            .current_dir(PathBuf::from(&win_dir).join("System32"))
            .args([
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                &worker.join("DeploymentControl.ps1").to_string_lossy(),
                "-InstallRoot",
                &trim_dir_str(&root),
                "-Mode",
                "install",
                "-ReportPath",
                &handover_path.to_string_lossy(),
            ])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .map_err(|_| "安全退出协调器未启动。".to_string())?;
        let code = wait_child_with_timeout(&mut ctrl, Duration::from_secs(620))
            .map_err(|_| "安全退出仍未完成，未强杀进程或替换文件。".to_string())?;
        if code != 0 && code != 10 {
            let report = fs::read_to_string(&handover_path).unwrap_or_default();
            return Err(format!("安全交接未完成：{report}"));
        }
        exited = true;

        let transaction = session.join("transaction");
        if mode == "--recover" {
            let recovered = rollback_transaction(&transaction, &root)?;
            let msg = if recovered.state == "Committed" {
                "该事务已提交，无需恢复。"
            } else {
                "上次文件替换已恢复。"
            };
            write_status(&session, &recovered.state, msg);
            if recovered.state == "Committed" || recovered.state == "RolledBack" {
                let _ = fs::remove_file(&active_path);
            }
        } else {
            write_status(&session, "Applying", "已安全退出，正在备份并替换文件。");
            apply_transaction(&root, &payload, &manifest, &transaction, || {
                write_status(&session, "Verifying", "正在校验新版启动。");
                let nonce = uuid::Uuid::new_v4().simple().to_string();
                atomic_write_json(
                    &session.join("health-request.json"),
                    &json!({
                        "nonce": nonce,
                        "root": trim_dir_str(&root),
                        "version": manifest.version
                    }),
                )?;
                let mut child = Command::new(root.join("DeltaNFD.exe"))
                    .current_dir(&root)
                    .args([
                        "--verify-file-update",
                        &trim_dir_str(&session),
                        &nonce,
                    ])
                    .spawn()
                    .map_err(|_| "新版启动验证未启动。".to_string())?;
                match wait_child_with_timeout(&mut child, Duration::from_secs(45)) {
                    Ok(0) => {}
                    Ok(_) => return Err("新版启动失败，将恢复原文件。".to_string()),
                    Err(_) => {
                        let _ = child.kill();
                        if wait_child_with_timeout(&mut child, Duration::from_secs(10)).is_err() {
                            return Err("只读验证进程尚未退出，保留恢复证据。".to_string());
                        }
                        return Err("新版只读启动验证超时，将恢复旧文件。".to_string());
                    }
                }
                let ack = fs::read_to_string(session.join("health-ok.txt")).unwrap_or_default();
                if ack != nonce {
                    return Err("新版启动失败，将恢复原文件。".to_string());
                }
                Ok(())
            })?;
            let warning = match update_uninstall_registration(&manifest) {
                Ok(()) => String::new(),
                Err(e) => format!("；文件已更新，但系统版本登记未更新：{e}"),
            };
            write_status(
                &session,
                "Committed",
                &format!("文件更新及启动校验完成{warning}"),
            );
            let _ = fs::remove_file(&active_path);
        }
        Ok(())
    })();

    let exit_code = match outcome {
        Ok(()) => 0,
        Err(err) => {
            failure_message = Some(err.clone());
            if validate_protected_session(&session).is_ok() {
                write_status(&session, "Failed", &err);
            }
            eprintln!("{err}");
            1
        }
    };

    drop(mutex_guard);

    if exited {
        let mut resumed = false;
        let safe_to_start = is_safe_to_restart_app(&session, &root);
        if safe_to_start {
            let mut cmd = Command::new(root.join("DeltaNFD.exe"));
            cmd.current_dir(&root);
            if let Some(ref reason) = failure_message {
                if mode == "--apply" {
                    let now_secs = SystemTime::now()
                        .duration_since(UNIX_EPOCH)
                        .unwrap_or_default()
                        .as_secs() as i64;
                    if let Ok(nonce) =
                        validate_fallback_intent(&session, &root, expected_hash, now_secs)
                    {
                        let ready = json!({
                            "Nonce": nonce,
                            "Reason": reason,
                            "WorkerPid": std::process::id() as i32,
                            "WorkerStartUtcTicks": current_process_start_utc_ticks()
                        });
                        if atomic_write_json(&session.join("full-fallback-ready.json"), &ready)
                            .is_ok()
                        {
                            cmd.args([
                                "--resume-file-update-fallback",
                                &trim_dir_str(&session),
                                &nonce,
                            ]);
                            resumed = true;
                        }
                    }
                }
            }
            if cmd.spawn().is_err() {
                resumed = false;
            }
        }
        if let Some(ref reason) = failure_message {
            if !resumed {
                show_notice_box(&format!(
                    "增量更新未完成。已保留更新记录和备份，请核对更新结果；必要时使用完整安装包。\n\n{reason}\n\n记录目录：{}",
                    session.display()
                ));
            }
        }
    }

    exit_code
}

const MAX_FALLBACK_RECORD_BYTES: usize = 512 * 1024;
const MAX_FALLBACK_RELEASE_JSON_UTF16_LEN: usize = 262_144;

fn days_from_civil(y: i64, m: i64, d: i64) -> i64 {
    let y = y - if m <= 2 { 1 } else { 0 };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let doy = (153 * (m + if m > 2 { -3 } else { 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

fn parse_iso8601_utc_secs(s: &str) -> Option<i64> {
    let s = s.trim();
    if s.len() < 20 || !s.is_ascii() {
        return None;
    }
    let b = s.as_bytes();
    if b[4] != b'-'
        || b[7] != b'-'
        || (b[10] != b'T' && b[10] != b't')
        || b[13] != b':'
        || b[16] != b':'
    {
        return None;
    }
    let year: i64 = s.get(0..4)?.parse().ok()?;
    let month: i64 = s.get(5..7)?.parse().ok()?;
    let day: i64 = s.get(8..10)?.parse().ok()?;
    let hour: i64 = s.get(11..13)?.parse().ok()?;
    let min: i64 = s.get(14..16)?.parse().ok()?;
    let sec: i64 = s.get(17..19)?.parse().ok()?;
    if !(1..=12).contains(&month)
        || !(1..=31).contains(&day)
        || !(0..=23).contains(&hour)
        || !(0..=59).contains(&min)
        || !(0..=60).contains(&sec)
    {
        return None;
    }
    let mut rest = s.get(19..)?;
    if let Some(after_dot) = rest.strip_prefix('.') {
        let digits = after_dot.bytes().take_while(|c| c.is_ascii_digit()).count();
        if digits == 0 {
            return None;
        }
        rest = after_dot.get(digits..)?;
    }
    let offset_secs: i64 = if rest == "Z" || rest == "z" {
        0
    } else if rest.len() == 6
        && (rest.starts_with('+') || rest.starts_with('-'))
        && rest.as_bytes()[3] == b':'
    {
        let sign = if rest.starts_with('+') { 1 } else { -1 };
        let oh: i64 = rest.get(1..3)?.parse().ok()?;
        let om: i64 = rest.get(4..6)?.parse().ok()?;
        if oh > 23 || om > 59 {
            return None;
        }
        sign * (oh * 3600 + om * 60)
    } else {
        return None;
    };
    let days = days_from_civil(year, month, day);
    Some(days * 86_400 + hour * 3600 + min * 60 + sec - offset_secs)
}

fn read_bounded_bytes(path: &Path, max_bytes: usize) -> Result<Vec<u8>, String> {
    let meta = fs::metadata(path).map_err(|e| format!("无法读取记录元数据：{e}"))?;
    if !meta.is_file() || meta.len() as usize > max_bytes {
        return Err("更新恢复记录类型无效或过大。".to_string());
    }
    let bytes = fs::read(path).map_err(|e| format!("无法读取记录：{e}"))?;
    if bytes.len() > max_bytes {
        return Err("更新恢复记录过大。".to_string());
    }
    Ok(bytes)
}

/// Safe to restart `DeltaNFD.exe`: if `transaction/` directory exists, `journal.json` MUST exist,
/// parse cleanly, match `root`, and be in `Committed` or `RolledBack` state.
fn is_safe_to_restart_app(session: &Path, root: &Path) -> bool {
    let tx_dir = session.join("transaction");
    if !tx_dir.exists() {
        return true;
    }
    let jp = tx_dir.join("journal.json");
    let Ok(bytes) = read_bounded_bytes(&jp, MAX_FALLBACK_RECORD_BYTES) else {
        return false;
    };
    let slice = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
    let Ok(j) = serde_json::from_slice::<FileJournal>(slice) else {
        return false;
    };
    same_path(Path::new(&j.root), root) && (j.state == "Committed" || j.state == "RolledBack")
}

/// Mirrors C# `FileUpdateFallback.RequireSafeTransaction`:
/// If `transaction/` directory exists without a valid `journal.json` in `RolledBack` state
/// matching `root`, fail closed (do NOT launch `--resume-file-update-fallback`).
fn require_safe_transaction(session: &Path, root: &Path) -> Result<(), String> {
    let tx_dir = session.join("transaction");
    if !tx_dir.exists() {
        return Ok(());
    }
    let jp = tx_dir.join("journal.json");
    if !jp.is_file() {
        return Err("事务目录存在但缺少 journal.json，无法确认已回滚。".to_string());
    }
    let bytes = read_bounded_bytes(&jp, MAX_FALLBACK_RECORD_BYTES)?;
    let slice = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
    let journal: FileJournal =
        serde_json::from_slice(slice).map_err(|_| "事务日志损坏，无法确认已回滚。".to_string())?;
    if journal.state != "RolledBack" || !same_path(Path::new(&journal.root), root) {
        return Err("文件更新事务尚未确认回滚，已保留现场。".to_string());
    }
    Ok(())
}

/// Mirrors C# `FileUpdateFallback.ReadIntent` + `RequireSafeTransaction` before launching
/// `--resume-file-update-fallback`: enforces safe transaction, `apply-approved.txt`,
/// `CreatedUtc` expiry (`[-2h, +1m]`), and `ReleaseJson` bounds (`2..=262144` UTF-16 code units).
fn validate_fallback_intent(
    session: &Path,
    root: &Path,
    expected_hash: &str,
    now_secs: i64,
) -> Result<String, String> {
    require_safe_transaction(session, root)?;
    let approved_ok = fs::read_to_string(session.join("apply-approved.txt"))
        .map(|s| s.trim().eq_ignore_ascii_case(expected_hash))
        .unwrap_or(false);
    if !approved_ok {
        return Err("文件更新未经本次确认。".to_string());
    }
    let intent_path = session.join("full-fallback-intent.json");
    let raw = read_bounded_bytes(&intent_path, MAX_FALLBACK_RECORD_BYTES)?;
    let slice = raw.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&raw);
    let v: Value =
        serde_json::from_slice(slice).map_err(|_| "全量回退意图 JSON 损坏。".to_string())?;
    let intent_root = v
        .get("Root")
        .or_else(|| v.get("root"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let intent_hash = v
        .get("ManifestHash")
        .or_else(|| v.get("manifestHash"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let nonce = v
        .get("Nonce")
        .or_else(|| v.get("nonce"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let release_json = v
        .get("ReleaseJson")
        .or_else(|| v.get("releaseJson"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let created_utc = v
        .get("CreatedUtc")
        .or_else(|| v.get("createdUtc"))
        .and_then(Value::as_str)
        .unwrap_or("");

    if !is_guid_32(nonce)
        || intent_root.is_empty()
        || !same_path(Path::new(intent_root), root)
        || !intent_hash.eq_ignore_ascii_case(expected_hash)
    {
        return Err("全量回退记录身份不匹配。".to_string());
    }
    let release_utf16_len = release_json.encode_utf16().count();
    if !(2..=MAX_FALLBACK_RELEASE_JSON_UTF16_LEN).contains(&release_utf16_len) {
        return Err("全量回退 ReleaseJson 长度超出安全边界。".to_string());
    }
    let Some(created_secs) = parse_iso8601_utc_secs(created_utc) else {
        return Err("全量回退 CreatedUtc 无效。".to_string());
    };
    if created_secs > now_secs + 60 || created_secs < now_secs - 2 * 3600 {
        return Err("全量回退记录已过期或时间戳异常。".to_string());
    }
    Ok(nonce.to_string())
}

fn wait_for_apply_approval(
    approval: &Path,
    expected_hash: &str,
    timeout: Duration,
    poll_interval: Duration,
) -> Result<(), String> {
    let wait_start = Instant::now();
    loop {
        match fs::read_to_string(approval) {
            Ok(content) => {
                let normalized = content.trim_start_matches('\u{FEFF}').trim();
                if normalized.eq_ignore_ascii_case(expected_hash) {
                    return Ok(());
                }
            }
            Err(_) => {
                // Retry on NotFound, ERROR_SHARING_VIOLATION, or transient lock while C# writes.
            }
        }
        if wait_start.elapsed() >= timeout {
            return Err("主程序未确认更新器就绪，本次未退出或替换文件。".to_string());
        }
        std::thread::sleep(poll_interval);
    }
}

fn check_previous_active_session(
    old_path: &Path,
    current_session: &Path,
    root: &Path,
    enforce_protected_acl: bool,
) -> Result<(), String> {
    if same_path(old_path, current_session) {
        return Ok(());
    }
    if enforce_protected_acl {
        let base = protected_sessions_base();
        let Some(parent) = old_path.parent() else {
            return Err("上次更新会话目录非法。".to_string());
        };
        let Some(leaf) = old_path.file_name().and_then(|s| s.to_str()) else {
            return Err("上次更新会话目录非法。".to_string());
        };
        if !same_path(parent, &base) || !is_guid_32(leaf) {
            return Err("上次更新会话目录非法。".to_string());
        }
        validate_protected_directory_acl(&base)?;
    }
    match fs::symlink_metadata(old_path) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            // Lingering active-<hash>.json pointing to an already-deleted (e.g. cleaned-up Committed)
            // session directory under admin-protected base: no transaction evidence remains to recover.
            return Ok(());
        }
        Err(e) => {
            return Err(format!("无法读取上次更新会话目录元数据：{e}"));
        }
        Ok(_) => {
            if enforce_protected_acl {
                validate_protected_session(old_path)?;
            }
        }
    }
    let tx_dir = old_path.join("transaction");
    match fs::symlink_metadata(&tx_dir) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(format!("无法读取上次更新事务目录：{e}")),
        Ok(_) => {}
    }
    let jp = tx_dir.join("journal.json");
    if !jp.is_file() {
        return Err(format!(
            "上次更新事务目录存在但缺少 journal.json，请先使用保留的独立更新器核对恢复：{}",
            old_path.display()
        ));
    }
    let jr = read_bounded_bytes(&jp, MAX_FALLBACK_RECORD_BYTES)
        .map_err(|e| format!("无法读取上次更新事务日志：{e}"))?;
    let old_j = serde_json::from_slice::<FileJournal>(strip_utf8_bom_bytes(&jr))
        .map_err(|e| format!("上次更新事务日志损坏，请先使用独立更新器核对：{e}"))?;
    if (old_j.state != "Committed" && old_j.state != "RolledBack")
        || !same_path(Path::new(&old_j.root), root)
    {
        return Err(format!(
            "上次更新事务尚未完成，请先使用保留的独立更新器 --recover 恢复：{}",
            old_path.display()
        ));
    }
    Ok(())
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = run_main(&args);
    std::process::exit(code);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn mk_entry(path: &str, content: &[u8]) -> FileUpdateEntry {
        let h = sha256_bytes(content);
        FileUpdateEntry {
            path: path.to_string(),
            size_bytes: content.len() as i64,
            sha256: h.clone(),
            download_size: content.len().max(1) as i64,
            download_sha256: h,
            compression: "none".to_string(),
            urls: vec!["https://deltaxiaoxi.xin/updates/obj".to_string()],
        }
    }

    #[test]
    fn path_rules_reject_traversal_and_protected_names() {
        assert!(validate_relative_path("../escape.dll", true).is_err());
        assert!(validate_relative_path("logs/a.txt", true).is_err());
        assert!(validate_relative_path("settings.json", true).is_err());
        assert!(validate_relative_path("unins000.exe", true).is_err());
        assert!(validate_relative_path("Controls/Main.dll", true).is_err());
        assert!(validate_relative_path("Controls/Main.xbf", true).is_ok());
        assert!(validate_relative_path("Backends/DeltaNFD.Backend.Ace.exe", true).is_ok());
    }

    #[test]
    fn manifest_accepts_native_rust_backends_without_dotnet_companions() {
        let mut files: Vec<FileUpdateEntry> = CORE_REQUIRED_FILES
            .iter()
            .map(|p| mk_entry(p, b"core"))
            .collect();
        for name in OFFICIAL_BACKEND_NAMES {
            files.push(mk_entry(
                &format!("Backends/DeltaNFD.Backend.{name}.exe"),
                b"rust-exe",
            ));
        }
        let manifest = FileUpdateManifest {
            schema_version: 1,
            version: "0.9602.0".to_string(),
            display_version: "Alpha0.96-RC2".to_string(),
            channel: "alpha".to_string(),
            files,
            remove: Vec::new(),
        };
        assert!(validate_manifest(&manifest, true).is_ok());
    }

    #[test]
    fn transaction_apply_and_rollback_on_probe_failure() {
        let base = std::env::temp_dir().join(format!("delta-fu-test-{}", uuid::Uuid::new_v4().simple()));
        let root = base.join("install");
        let payload = base.join("payload");
        let tx = base.join("tx");
        fs::create_dir_all(root.join("Backends")).unwrap();
        fs::create_dir_all(&payload).unwrap();

        let old_bytes = b"old-backend-binary-v1";
        let new_bytes = b"new-backend-binary-v2";
        fs::write(root.join("Backends").join("DeltaNFD.Backend.Ace.exe"), old_bytes).unwrap();
        let new_hash = sha256_bytes(new_bytes);
        fs::write(payload.join(new_hash.to_ascii_lowercase()), new_bytes).unwrap();

        let manifest = FileUpdateManifest {
            schema_version: 1,
            version: "0.9603.0".to_string(),
            display_version: "Alpha0.96-RC3".to_string(),
            channel: "alpha".to_string(),
            files: vec![mk_entry("Backends/DeltaNFD.Backend.Ace.exe", new_bytes)],
            remove: Vec::new(),
        };

        // Fail startup verification -> must rollback automatically to old_bytes
        let res = apply_transaction(&root, &payload, &manifest, &tx, || {
            Err("simulated startup failure".to_string())
        });
        assert!(res.is_err());
        assert_eq!(
            fs::read(root.join("Backends").join("DeltaNFD.Backend.Ace.exe")).unwrap(),
            old_bytes
        );
        let j: FileJournal = serde_json::from_slice(&fs::read(tx.join("journal.json")).unwrap()).unwrap();
        assert_eq!(j.state, "RolledBack");

        // Second apply with passing verification -> must commit new_bytes
        let tx2 = base.join("tx2");
        let ok = apply_transaction(&root, &payload, &manifest, &tx2, || Ok(()));
        assert!(ok.is_ok());
        assert_eq!(
            fs::read(root.join("Backends").join("DeltaNFD.Backend.Ace.exe")).unwrap(),
            new_bytes
        );
        let j2: FileJournal = serde_json::from_slice(&fs::read(tx2.join("journal.json")).unwrap()).unwrap();
        assert_eq!(j2.state, "Committed");

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn fallback_intent_enforces_safe_transaction_expiry_and_release_json_bounds() {
        let base = std::env::temp_dir().join(format!("delta-fu-fb-{}", uuid::Uuid::new_v4().simple()));
        let root = base.join("install");
        let session = base.join("session");
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&session).unwrap();

        let hash = "a".repeat(64);
        let nonce = "0123456789abcdef0123456789abcdef";
        fs::write(session.join("apply-approved.txt"), &hash).unwrap();

        let now_secs = parse_iso8601_utc_secs("2026-12-17T04:00:00Z").unwrap();
        let write_intent = |created: &str, release_json: &str| {
            let v = json!({
                "Nonce": nonce,
                "CreatedUtc": created,
                "Root": root.to_string_lossy(),
                "ManifestHash": hash,
                "ReleaseJson": release_json,
                "Mode": 0,
                "Server": 0,
                "Channel": 0
            });
            fs::write(
                session.join("full-fallback-intent.json"),
                serde_json::to_vec(&v).unwrap(),
            )
            .unwrap();
        };

        // 1. Valid intent without transaction/ directory passes
        write_intent("2026-12-17T03:55:00Z", r#"{"version":"0.9603.0"}"#);
        assert_eq!(
            validate_fallback_intent(&session, &root, &hash, now_secs).unwrap(),
            nonce
        );

        // 2. transaction/ exists WITHOUT journal.json MUST fail closed!
        fs::create_dir_all(session.join("transaction")).unwrap();
        assert!(!is_safe_to_restart_app(&session, &root));
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_err());

        // 3. transaction/journal.json with RolledBack & matching root passes
        let journal = json!({
            "Version": 1,
            "Root": root.to_string_lossy(),
            "TargetVersion": "0.9603.0",
            "State": "RolledBack",
            "Entries": []
        });
        fs::write(
            session.join("transaction").join("journal.json"),
            serde_json::to_vec(&journal).unwrap(),
        )
        .unwrap();
        assert!(is_safe_to_restart_app(&session, &root));
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_ok());

        // 4. Expired CreatedUtc (> 2 hours old) rejected
        write_intent("2026-12-17T01:59:00Z", r#"{"version":"0.9603.0"}"#);
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_err());

        // 5. Future CreatedUtc (> 1 minute ahead) rejected
        write_intent("2026-12-17T04:02:00Z", r#"{"version":"0.9603.0"}"#);
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_err());

        // 6. ReleaseJson out of bounds (<2 or >262144) rejected
        write_intent("2026-12-17T03:55:00Z", "x");
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_err());
        let huge = "a".repeat(MAX_FALLBACK_RELEASE_JSON_UTF16_LEN + 1);
        write_intent("2026-12-17T03:55:00Z", &huge);
        assert!(validate_fallback_intent(&session, &root, &hash, now_secs).is_err());

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn parse_iso8601_utc_secs_rejects_multibyte_utf8_without_panic() {
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:中Z").is_none());
        assert!(parse_iso8601_utc_secs("2中-12-17T04:00:00Z").is_none());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00+0中:00").is_none());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00+08:00").is_some());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00.123Z").is_some());
    }

    #[test]
    fn manifest_and_journal_strip_utf8_bom() {
        let mut files: Vec<FileUpdateEntry> = CORE_REQUIRED_FILES
            .iter()
            .map(|p| mk_entry(p, b"core"))
            .collect();
        for name in OFFICIAL_BACKEND_NAMES {
            files.push(mk_entry(
                &format!("Backends/DeltaNFD.Backend.{name}.exe"),
                b"rust-exe",
            ));
        }
        let manifest = FileUpdateManifest {
            schema_version: 1,
            version: "0.9603.0".to_string(),
            display_version: "Alpha0.96-RC3".to_string(),
            channel: "alpha".to_string(),
            files,
            remove: Vec::new(),
        };
        let mut bom_json = vec![0xEF, 0xBB, 0xBF];
        bom_json.extend_from_slice(&serde_json::to_vec(&manifest).unwrap());
        let expected_hash = sha256_bytes(&bom_json);
        assert!(read_manifest(&bom_json, &expected_hash, true).is_ok());

        let base = std::env::temp_dir().join(format!("delta-fu-bom-{}", uuid::Uuid::new_v4().simple()));
        let root = base.join("install");
        let tx = base.join("tx");
        fs::create_dir_all(&tx).unwrap();
        let mut j_bom = vec![0xEF, 0xBB, 0xBF];
        j_bom.extend_from_slice(
            serde_json::to_string(&json!({
                "Root": root.to_string_lossy(),
                "State": "RolledBack",
                "Entries": []
            }))
            .unwrap()
            .as_bytes(),
        );
        fs::write(tx.join("journal.json"), j_bom).unwrap();
        let rb = rollback_transaction(&tx, &root).unwrap();
        assert_eq!(rb.state, "RolledBack");
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn wait_for_apply_approval_retries_zero_byte_and_sharing_lock() {
        use std::os::windows::fs::OpenOptionsExt;

        let base = std::env::temp_dir().join(format!("delta-fu-approve-{}", uuid::Uuid::new_v4().simple()));
        fs::create_dir_all(&base).unwrap();
        let approval = base.join("apply-approved.txt");
        let expected = "A".repeat(64);

        // Start with 0-byte file, then populate after 120ms to simulate non-atomic File.WriteAllText.
        fs::write(&approval, b"").unwrap();
        let p = approval.clone();
        let h = expected.clone();
        let writer = std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(120));
            let mut f = OpenOptions::new()
                .write(true)
                .truncate(true)
                .share_mode(0)
                .open(&p)
                .unwrap();
            std::thread::sleep(std::time::Duration::from_millis(80));
            f.write_all(h.as_bytes()).unwrap();
            f.sync_all().unwrap();
        });

        assert!(
            wait_for_apply_approval(
                &approval,
                &expected,
                Duration::from_secs(2),
                Duration::from_millis(25),
            )
            .is_ok()
        );
        writer.join().unwrap();

        // Mismatch times out cleanly.
        fs::write(&approval, "wrong-hash").unwrap();
        assert!(
            wait_for_apply_approval(
                &approval,
                &expected,
                Duration::from_millis(120),
                Duration::from_millis(25),
            )
            .is_err()
        );
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn check_previous_active_session_fails_closed_on_journalless_tx_and_handles_missing_dir() {
        let base = std::env::temp_dir().join(format!("delta-fu-prev-{}", uuid::Uuid::new_v4().simple()));
        let root = base.join("install");
        let cur = base.join("current-session");
        let old = base.join("old-session");
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&cur).unwrap();

        // 1. Deleted/missing old session dir does not permanently brick updates.
        assert!(check_previous_active_session(&old, &cur, &root, false).is_ok());

        // 2. Existing old session with journal-less transaction/ MUST fail closed.
        fs::create_dir_all(old.join("transaction")).unwrap();
        assert!(check_previous_active_session(&old, &cur, &root, false).is_err());

        // 3. In-progress journal fails closed.
        fs::write(
            old.join("transaction").join("journal.json"),
            serde_json::to_vec(&json!({
                "Root": root.to_string_lossy(),
                "State": "Applying",
                "Entries": []
            }))
            .unwrap(),
        )
        .unwrap();
        assert!(check_previous_active_session(&old, &cur, &root, false).is_err());

        // 4. Committed journal for same root passes.
        fs::write(
            old.join("transaction").join("journal.json"),
            serde_json::to_vec(&json!({
                "Root": root.to_string_lossy(),
                "State": "Committed",
                "Entries": []
            }))
            .unwrap(),
        )
        .unwrap();
        assert!(check_previous_active_session(&old, &cur, &root, false).is_ok());

        let _ = fs::remove_dir_all(&base);
    }
}
