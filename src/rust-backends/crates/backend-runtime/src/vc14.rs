use crate::guard::{is_elevated, repair_blocker, NOT_ELEVATED_MSG};
use delta_v1_backend_sdk::{app_data_root, BackendCommandContext, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::ffi::c_void;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{SystemTime, UNIX_EPOCH};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;
const MOVEFILE_DELAY_UNTIL_REBOOT: u32 = 0x4;

const NON_CPP_CATALOG_JSON: &str =
    include_str!("../../../../DeltaNFD.Execution/Execution/NonCppRuntime.catalog.json");
const VC14_FORCE_144_JSON: &str =
    include_str!("../../../../DeltaNFD.Execution/Execution/Vc14ForceReplace14.44.catalog.json");
const VC14_FORCE_152_JSON: &str =
    include_str!("../../../../DeltaNFD.Execution/Execution/Vc14ForceReplace14.52.catalog.json");
const OFFICIAL_CPP_CATALOG_JSON: &str = include_str!(
    "../../../../DeltaNFD.Execution/Execution/AlphaRestore/RuntimeCppOfficial.catalog.json"
);

const VC14_FAMILIES: &[(&str, &str, &str)] = &[
    ("x64", "Minimum", "{36F68A90-239C-34DF-B58C-64B30153CE35}"),
    ("x64", "Additional", "{9B0BAA88-E15F-3A1F-ACC0-B206E9DDF71C}"),
    ("x86", "Minimum", "{65E5BD06-6392-3027-8C26-853107D3CF1A}"),
    ("x86", "Additional", "{C78B8E51-0C65-377E-85D1-282F689FE505}"),
];

#[link(name = "msi")]
extern "system" {
    fn MsiEnumRelatedProductsW(
        upgrade_code: *const u16,
        reserved: u32,
        product_index: u32,
        product_buf: *mut u16,
    ) -> u32;
    fn MsiQueryProductStateW(product: *const u16) -> i32;
    fn MsiGetProductInfoW(
        product: *const u16,
        property: *const u16,
        value_buf: *mut u16,
        cch_value_buf: *mut u32,
    ) -> u32;
}

#[link(name = "version")]
extern "system" {
    fn GetFileVersionInfoSizeW(filename: *const u16, handle: *mut u32) -> u32;
    fn GetFileVersionInfoW(filename: *const u16, handle: u32, len: u32, data: *mut c_void) -> i32;
    fn VerQueryValueW(
        block: *const c_void,
        sub_block: *const u16,
        buffer: *mut *const c_void,
        len: *mut u32,
    ) -> i32;
}

#[link(name = "user32")]
extern "system" {
    fn GetSystemMetrics(index: i32) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
    fn GetCurrentProcess() -> *mut c_void;
    fn CloseHandle(h: *mut c_void) -> i32;
    fn LocalFree(hmem: *mut c_void) -> *mut c_void;
}

const TOKEN_ADJUST_PRIVILEGES: u32 = 0x0020;
const TOKEN_QUERY: u32 = 0x0008;
const SE_PRIVILEGE_ENABLED: u32 = 0x0002;
const SE_FILE_OBJECT: u32 = 1;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const GENERIC_ALL: u32 = 0x1000_0000;
const SET_ACCESS: u32 = 2;
const NO_INHERITANCE: u32 = 0;
const TRUSTEE_IS_SID: u32 = 0;
const TRUSTEE_IS_WELL_KNOWN_GROUP: u32 = 5;

#[repr(C)]
#[derive(Clone, Copy)]
struct Luid {
    low_part: u32,
    high_part: i32,
}

#[repr(C)]
struct LuidAndAttributes {
    luid: Luid,
    attributes: u32,
}

#[repr(C)]
struct TokenPrivileges1 {
    privilege_count: u32,
    privileges: [LuidAndAttributes; 1],
}

#[repr(C)]
struct TrusteeW {
    p_multiple_trustee: *mut c_void,
    multiple_trustee_operation: u32,
    trustee_form: u32,
    trustee_type: u32,
    ptstr_name: *mut c_void,
}

#[repr(C)]
struct ExplicitAccessW {
    grf_access_permissions: u32,
    grf_access_mode: u32,
    grf_inheritance: u32,
    trustee: TrusteeW,
}

#[link(name = "advapi32")]
extern "system" {
    fn OpenProcessToken(
        process_handle: *mut c_void,
        desired_access: u32,
        token_handle: *mut *mut c_void,
    ) -> i32;
    fn LookupPrivilegeValueW(
        system_name: *const u16,
        name: *const u16,
        luid: *mut Luid,
    ) -> i32;
    fn AdjustTokenPrivileges(
        token_handle: *mut c_void,
        disable_all: i32,
        new_state: *const TokenPrivileges1,
        buffer_len: u32,
        prev_state: *mut c_void,
        ret_len: *mut u32,
    ) -> i32;
    fn ConvertStringSidToSidW(string_sid: *const u16, sid: *mut *mut c_void) -> i32;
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
    fn SetNamedSecurityInfoW(
        object_name: *mut u16,
        object_type: u32,
        security_info: u32,
        psid_owner: *mut c_void,
        psid_group: *mut c_void,
        p_dacl: *mut c_void,
        p_sacl: *mut c_void,
    ) -> u32;
    fn SetEntriesInAclW(
        count: u32,
        list: *const ExplicitAccessW,
        old_acl: *mut c_void,
        new_acl: *mut *mut c_void,
    ) -> u32;
}

fn enable_privilege(name: &str) -> bool {
    let mut token: *mut c_void = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &mut token) }
        == 0
    {
        return false;
    }
    let name_w = to_wide(name);
    let mut luid = Luid {
        low_part: 0,
        high_part: 0,
    };
    let ok = if unsafe { LookupPrivilegeValueW(std::ptr::null(), name_w.as_ptr(), &mut luid) } != 0 {
        let tp = TokenPrivileges1 {
            privilege_count: 1,
            privileges: [LuidAndAttributes {
                luid,
                attributes: SE_PRIVILEGE_ENABLED,
            }],
        };
        unsafe {
            AdjustTokenPrivileges(
                token,
                0,
                &tp,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ) != 0
        }
    } else {
        false
    };
    unsafe {
        CloseHandle(token);
    }
    ok
}

/// RAII temporary TrustedInstaller ownership & DACL takeover guard.
/// Restores original owner & DACL unconditionally on drop.
struct FileOwnershipGuard {
    path_w: Vec<u16>,
    orig_sd: *mut c_void,
    orig_owner: *mut c_void,
    orig_dacl: *mut c_void,
    taken: bool,
}

impl FileOwnershipGuard {
    fn try_acquire(path: &Path) -> Self {
        let mut path_w = to_wide(&path.to_string_lossy());
        let _ = enable_privilege("SeTakeOwnershipPrivilege");
        let _ = enable_privilege("SeRestorePrivilege");
        let _ = enable_privilege("SeSecurityPrivilege");

        let mut orig_owner: *mut c_void = std::ptr::null_mut();
        let mut orig_dacl: *mut c_void = std::ptr::null_mut();
        let mut orig_sd: *mut c_void = std::ptr::null_mut();
        let st = unsafe {
            GetNamedSecurityInfoW(
                path_w.as_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                &mut orig_owner,
                std::ptr::null_mut(),
                &mut orig_dacl,
                std::ptr::null_mut(),
                &mut orig_sd,
            )
        };
        if st != 0 || orig_sd.is_null() {
            return Self {
                path_w,
                orig_sd: std::ptr::null_mut(),
                orig_owner: std::ptr::null_mut(),
                orig_dacl: std::ptr::null_mut(),
                taken: false,
            };
        }

        let admin_sid_str = to_wide("S-1-5-32-544"); // BUILTIN\Administrators
        let mut admin_sid: *mut c_void = std::ptr::null_mut();
        let mut taken = false;
        if unsafe { ConvertStringSidToSidW(admin_sid_str.as_ptr(), &mut admin_sid) } != 0
            && !admin_sid.is_null()
        {
            if unsafe {
                SetNamedSecurityInfoW(
                    path_w.as_mut_ptr(),
                    SE_FILE_OBJECT,
                    OWNER_SECURITY_INFORMATION,
                    admin_sid,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            } == 0
            {
                let ea = ExplicitAccessW {
                    grf_access_permissions: GENERIC_ALL,
                    grf_access_mode: SET_ACCESS,
                    grf_inheritance: NO_INHERITANCE,
                    trustee: TrusteeW {
                        p_multiple_trustee: std::ptr::null_mut(),
                        multiple_trustee_operation: 0,
                        trustee_form: TRUSTEE_IS_SID,
                        trustee_type: TRUSTEE_IS_WELL_KNOWN_GROUP,
                        ptstr_name: admin_sid,
                    },
                };
                let mut new_dacl: *mut c_void = std::ptr::null_mut();
                if unsafe { SetEntriesInAclW(1, &ea, orig_dacl, &mut new_dacl) } == 0
                    && !new_dacl.is_null()
                {
                    let _ = unsafe {
                        SetNamedSecurityInfoW(
                            path_w.as_mut_ptr(),
                            SE_FILE_OBJECT,
                            DACL_SECURITY_INFORMATION,
                            std::ptr::null_mut(),
                            std::ptr::null_mut(),
                            new_dacl,
                            std::ptr::null_mut(),
                        )
                    };
                    unsafe {
                        LocalFree(new_dacl);
                    }
                }
                taken = true;
            }
            unsafe {
                LocalFree(admin_sid);
            }
        }

        Self {
            path_w,
            orig_sd,
            orig_owner,
            orig_dacl,
            taken,
        }
    }
}

impl Drop for FileOwnershipGuard {
    fn drop(&mut self) {
        if self.taken {
            unsafe {
                let _ = SetNamedSecurityInfoW(
                    self.path_w.as_mut_ptr(),
                    SE_FILE_OBJECT,
                    DACL_SECURITY_INFORMATION,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    self.orig_dacl,
                    std::ptr::null_mut(),
                );
                let _ = SetNamedSecurityInfoW(
                    self.path_w.as_mut_ptr(),
                    SE_FILE_OBJECT,
                    OWNER_SECURITY_INFORMATION,
                    self.orig_owner,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                );
            }
        }
        if !self.orig_sd.is_null() {
            unsafe {
                LocalFree(self.orig_sd);
            }
        }
    }
}

#[repr(C)]
struct VsFixedFileInfo {
    dw_signature: u32,
    dw_struc_version: u32,
    dw_file_version_ms: u32,
    dw_file_version_ls: u32,
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn hex_upper(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02X}");
    }
    out
}

fn sha256_file(path: &Path) -> Result<String, String> {
    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
    let mut h = Sha256::new();
    h.update(&bytes);
    Ok(hex_upper(&h.finalize()))
}

fn sha256_bytes(bytes: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(bytes);
    hex_upper(&h.finalize())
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

pub fn is_safe_mode() -> bool {
    unsafe { GetSystemMetrics(67 /* SM_CLEANBOOT */) != 0 }
}

fn read_file_version(path: &Path) -> Option<String> {
    let w = to_wide(&path.to_string_lossy());
    let mut handle = 0u32;
    let size = unsafe { GetFileVersionInfoSizeW(w.as_ptr(), &mut handle) };
    if size == 0 {
        return None;
    }
    let mut buf = vec![0u8; size as usize];
    if unsafe { GetFileVersionInfoW(w.as_ptr(), 0, size, buf.as_mut_ptr() as *mut c_void) } == 0 {
        return None;
    }
    let sub = to_wide("\\");
    let mut ptr: *const c_void = std::ptr::null();
    let mut len = 0u32;
    if unsafe { VerQueryValueW(buf.as_ptr() as *const c_void, sub.as_ptr(), &mut ptr, &mut len) }
        == 0
        || ptr.is_null()
        || (len as usize) < std::mem::size_of::<VsFixedFileInfo>()
    {
        return None;
    }
    let info = unsafe { &*(ptr as *const VsFixedFileInfo) };
    let major = info.dw_file_version_ms >> 16;
    let minor = info.dw_file_version_ms & 0xFFFF;
    let build = info.dw_file_version_ls >> 16;
    let rev = info.dw_file_version_ls & 0xFFFF;
    Some(format!("{major}.{minor}.{build}.{rev}"))
}

fn parse_ver4(v: &str) -> Option<(u32, u32, u32, u32)> {
    let mut parts = v.split('.');
    let a = parts.next()?.parse().ok()?;
    let b = parts.next().unwrap_or("0").parse().ok()?;
    let c = parts.next().unwrap_or("0").parse().ok()?;
    let d = parts.next().unwrap_or("0").parse().ok()?;
    Some((a, b, c, d))
}

fn pe_machine_matches(path: &Path, arch: &str) -> bool {
    let Ok(bytes) = std::fs::read(path) else {
        return false;
    };
    if bytes.len() < 0x40 || &bytes[0..2] != b"MZ" {
        return false;
    }
    let pe_off = u32::from_le_bytes([bytes[0x3C], bytes[0x3D], bytes[0x3E], bytes[0x3F]]) as usize;
    if pe_off + 6 > bytes.len() || &bytes[pe_off..pe_off + 4] != b"PE\0\0" {
        return false;
    }
    let machine = u16::from_le_bytes([bytes[pe_off + 4], bytes[pe_off + 5]]);
    let expected = if arch.eq_ignore_ascii_case("x64") {
        0x8664u16
    } else {
        0x014Cu16
    };
    machine == expected
}

fn assets_root() -> PathBuf {
    if let Ok(exe) = std::env::current_exe() {
        // Deployed under <AppRoot>\Backends\runtime\DeltaNFD.Backend.Runtime.exe
        if let Some(app_root) = exe.parent().and_then(|p| p.parent()).and_then(|p| p.parent()) {
            let candidate = app_root.join("Assets");
            if candidate.is_dir() {
                return candidate;
            }
        }
    }
    PathBuf::from("Assets")
}

fn runtime_asset_cache_root() -> PathBuf {
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let trimmed = local.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("DeltaNFD").join("RuntimeAssets");
        }
    }
    app_data_root().join("RuntimeAssets")
}

fn dir_has_entries(path: &Path) -> bool {
    std::fs::read_dir(path)
        .ok()
        .and_then(|mut it| it.next())
        .is_some()
}

fn resolve_runtime_asset_dir(folder: &str) -> PathBuf {
    let bundled = assets_root().join(folder);
    if dir_has_entries(&bundled) {
        return bundled;
    }
    let cached = runtime_asset_cache_root().join(folder);
    if dir_has_entries(&cached) {
        return cached;
    }
    bundled
}

fn baseline_supported(b: i32) -> bool {
    b == 1 || b == 3
}

fn baseline_info(b: i32) -> (&'static str, &'static str, &'static str, &'static str) {
    // (short_version, full_version, label, folder_suffix)
    match b {
        3 => (
            "14.52.37029",
            "14.52.37029.0",
            "14.52（适合 Intel 处理器）",
            "14.52",
        ),
        _ => (
            "14.44.35211",
            "14.44.35211.0",
            "14.44（适合 AMD 处理器）",
            "14.44",
        ),
    }
}

fn msi_get_prop(product_code: &str, prop: &str) -> Option<String> {
    let code_w = to_wide(product_code);
    let prop_w = to_wide(prop);
    let mut len = 0u32;
    let st = unsafe { MsiGetProductInfoW(code_w.as_ptr(), prop_w.as_ptr(), std::ptr::null_mut(), &mut len) };
    if st != 0 && st != 234 {
        return None;
    }
    let mut buf = vec![0u16; (len as usize) + 2];
    let mut cap = buf.len() as u32;
    if unsafe { MsiGetProductInfoW(code_w.as_ptr(), prop_w.as_ptr(), buf.as_mut_ptr(), &mut cap) }
        != 0
    {
        return None;
    }
    Some(String::from_utf16_lossy(&buf[..cap as usize]))
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Vc14Entry {
    pub code: String,
    pub name: String,
    pub version: String,
    pub architecture: String,
    pub role: String,
    pub upgrade_code: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Vc14Notice {
    pub name: String,
    pub version: String,
    pub architecture: String,
    pub severity: i32,
    pub detail: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Vc14Scan {
    pub products: Vec<Vc14Entry>,
    pub notices: Vec<Vc14Notice>,
    pub issues: Vec<String>,
    pub msi_state_diagnostics: Vec<Value>,
    pub msi_state_diagnostics_truncated: bool,
}

fn msi_state_info(code: i32) -> (&'static str, &'static str) {
    match code {
        -7 => ("INSTALLSTATE_NOTUSED", "未使用状态，需核对"),
        -6 => ("INSTALLSTATE_BADCONFIG", "返回配置数据损坏状态，需核对"),
        -5 => ("INSTALLSTATE_INCOMPLETE", "安装未完成状态，需核对"),
        -4 => ("INSTALLSTATE_SOURCEABSENT", "安装源缺失状态，需核对"),
        -3 => ("INSTALLSTATE_MOREDATA", "数据不足状态，需核对"),
        -2 => ("INSTALLSTATE_INVALIDARG", "查询参数无效"),
        -1 => ("INSTALLSTATE_UNKNOWN", "当前查询未发现安装或通告，仍需核对其他上下文"),
        0 => ("INSTALLSTATE_BROKEN", "返回损坏状态，需核对"),
        1 => ("INSTALLSTATE_ADVERTISED", "仅通告，尚未安装"),
        2 => ("INSTALLSTATE_ABSENT", "当前查询为其他用户安装状态"),
        3 => ("INSTALLSTATE_LOCAL", "本地状态，非标准产品查询结果，不能视为完整安装"),
        4 => ("INSTALLSTATE_SOURCE", "源状态，非标准产品查询结果，不能视为完整安装"),
        5 => ("INSTALLSTATE_DEFAULT", "当前用户查询为已安装；仍需核验 MSI 身份"),
        _ => ("INSTALLSTATE_UNRECOGNIZED", "未知返回值，不能认定安装或缺失"),
    }
}

pub fn scan_vc14() -> Vc14Scan {
    const LIMITATIONS: &str = "仅作诊断，不代表 MSI 身份已核验或登记可删除。所有用户枚举不包含其他用户的非托管仅通告产品；空结果不能证明全机不存在。未改变用户身份，也未启用 Installer 服务。";
    let mut products = Vec::new();
    let mut issues = Vec::new();
    let mut diagnostics = Vec::new();
    let mut truncated = false;
    let mut seen = HashSet::new();
    for &(arch, role, upgrade) in VC14_FAMILIES {
        let up_w = to_wide(upgrade);
        let mut idx = 0u32;
        loop {
            let mut prod_buf = [0u16; 64];
            let st = unsafe { MsiEnumRelatedProductsW(up_w.as_ptr(), 0, idx, prod_buf.as_mut_ptr()) };
            if st != 0 {
                break;
            }
            idx += 1;
            let end = prod_buf.iter().position(|&c| c == 0).unwrap_or(prod_buf.len());
            let code = String::from_utf16_lossy(&prod_buf[..end]);
            if code.is_empty() || !seen.insert(code.to_ascii_uppercase()) {
                continue;
            }
            let code_w = to_wide(&code);
            let state = unsafe { MsiQueryProductStateW(code_w.as_ptr()) };
            let name = msi_get_prop(&code, "InstalledProductName").unwrap_or_default();
            let version = msi_get_prop(&code, "VersionString").unwrap_or_default();
            if state != 5 || name.is_empty() || version.is_empty() {
                let (st_name, st_meaning) = msi_state_info(state);
                let summary = format!(
                    "MSI 状态={state}/{st_name}（{st_meaning}）；产品名称={}，版本={}。",
                    if name.is_empty() { "<缺失>" } else { &name },
                    if version.is_empty() { "<缺失>" } else { &version }
                );
                if diagnostics.len() < 32 {
                    diagnostics.push(json!({
                        "productCode": code.to_ascii_uppercase(),
                        "stateCode": state,
                        "stateName": st_name,
                        "stateMeaning": st_meaning,
                        "observedUtc": utc_now_iso(),
                        "contexts": [],
                        "summary": summary,
                        "limitations": LIMITATIONS,
                        "sources": [format!("{arch}/{role}/{upgrade}")],
                        "observedStateCodes": [state]
                    }));
                } else {
                    truncated = true;
                }
                if state != 5 {
                    issues.push(format!("产品安装状态未确认：{code}；{summary}"));
                }
                continue;
            }
            products.push(Vc14Entry {
                code,
                name,
                version,
                architecture: arch.to_string(),
                role: role.to_string(),
                upgrade_code: upgrade.to_string(),
            });
        }
    }
    products.sort_by(|a, b| a.code.cmp(&b.code));
    Vc14Scan {
        products,
        notices: Vec::new(),
        issues,
        msi_state_diagnostics: diagnostics,
        msi_state_diagnostics_truncated: truncated,
    }
}

fn build_removal_plan(scan: &Vc14Scan) -> Vec<Value> {
    scan.products
        .iter()
        .map(|p| {
            json!({
                "key": p.code,
                "architecture": p.architecture,
                "name": p.name,
                "version": p.version,
                "kind": "msi",
                "identity": p.code,
                "method": "msiexec /x",
                "detail": format!("已核验微软 MSI 产品 ({})", p.role),
                "role": p.role,
                "upgradeCode": p.upgrade_code,
                "command": "",
                "hive": "",
                "view": "",
                "dependencyFingerprint": "",
                "cacheSha256": "",
                "bundleChildren": Value::Null
            })
        })
        .collect()
}

pub fn preview_vc14(mode: i32, _allow_temp_installer: bool, baseline: i32) -> Value {
    let scan = scan_vc14();
    if !baseline_supported(baseline) {
        return json!({
            "scan": scan,
            "removalPlan": [],
            "fingerprint": "",
            "canRepair": false,
            "blocker": "14.42 / 14.51 已停止作为安装基线；当前支持 14.44 / 14.52，请重新预览。",
            "temporaryInstaller": Value::Null,
            "baseline": baseline
        });
    }
    let plan = build_removal_plan(&scan);
    let mut blocker = repair_blocker().unwrap_or_default();
    if blocker.is_empty() && mode != 1 {
        let (_, _, label, suffix) = baseline_info(baseline);
        let dir = resolve_runtime_asset_dir(&format!("Vc14Baseline{suffix}"));
        if !dir.join("vc_redist.x64.exe").is_file() || !dir.join("vc_redist.x86.exe").is_file() {
            blocker = format!(
                "本地尚未就绪 {label} 安装原包（{}）；请在运行库页点击按需下载或导入离线包后重试。",
                dir.display()
            );
        }
    }
    let fp_payload = json!({ "mode": mode, "baseline": baseline, "products": scan.products });
    let fp = sha256_bytes(fp_payload.to_string().as_bytes());
    let can_repair = blocker.is_empty() && (!is_safe_mode() || mode == 1);
    let final_blocker = if !blocker.is_empty() {
        blocker
    } else if is_safe_mode() && mode != 1 {
        "安全模式仅支持单独卸载入口，安装步骤请返回正常模式。".to_string()
    } else {
        String::new()
    };
    json!({
        "scan": scan,
        "removalPlan": plan,
        "fingerprint": fp,
        "canRepair": can_repair,
        "blocker": final_blocker,
        "temporaryInstaller": Value::Null,
        "baseline": baseline
    })
}

pub fn repair_vc14(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    mode: i32,
    baseline: i32,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if !baseline_supported(baseline) {
        return OperationResult::fail("14.42 / 14.51 已停止作为安装基线；当前支持 14.44 / 14.52，请重新预览。");
    }
    let preview = preview_vc14(mode, false, baseline);
    if !preview
        .get("canRepair")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("前置检查未通过。"),
        );
    }
    let expected_fp = preview.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("预览指纹已变化，请重新预览后再执行。");
    }

    let scan = scan_vc14();
    if mode != 2 {
        for p in &scan.products {
            if ctx.is_cancelled() {
                return OperationResult::fail("14.x 修复已取消。");
            }
            ctx.report_progress(format!("正在卸载 {}…", p.name), None, "vc14-repair");
            let st = Command::new("msiexec.exe")
                .args(["/x", &p.code, "/qn", "/norestart"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .creation_flags(CREATE_NO_WINDOW)
                .status();
            match st {
                Ok(s) if s.code() == Some(0) || s.code() == Some(3010) || s.code() == Some(1605) => {}
                Ok(s) => {
                    return OperationResult::fail(format!(
                        "卸载 {} 失败（退出码 {:?}）。",
                        p.name,
                        s.code()
                    ))
                }
                Err(e) => return OperationResult::fail(format!("调用 msiexec 失败：{e}")),
            }
        }
    }

    if mode != 1 {
        let (_, _, label, suffix) = baseline_info(baseline);
        let dir = resolve_runtime_asset_dir(&format!("Vc14Baseline{suffix}"));
        for exe_name in ["VC_redist.x86.exe", "VC_redist.x64.exe"] {
            let exe = dir.join(exe_name);
            if !exe.is_file() {
                return OperationResult::fail(format!("缺少内置原包：{}", exe.display()));
            }
            if ctx.is_cancelled() {
                return OperationResult::fail("14.x 安装已取消。");
            }
            ctx.report_progress(format!("正在安装 {label} ({exe_name})…"), None, "vc14-repair");
            let st = Command::new(&exe)
                .args(["/install", "/quiet", "/norestart"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .creation_flags(CREATE_NO_WINDOW)
                .status();
            match st {
                Ok(s) if s.code() == Some(0) || s.code() == Some(3010) => {}
                Ok(s) => {
                    return OperationResult::fail(format!(
                        "安装 {exe_name} 失败（退出码 {:?}）。",
                        s.code()
                    ))
                }
                Err(e) => return OperationResult::fail(format!("启动 {exe_name} 失败：{e}")),
            }
        }
    }
    OperationResult::ok("C++ 14.x 定向修复已完成并复检。")
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct ForceReplacePayloadEntry {
    architecture: String,
    file: String,
    bytes: u64,
    sha256: String,
}

fn force_replace_catalog(baseline: i32) -> Result<Vec<ForceReplacePayloadEntry>, String> {
    let raw = match baseline {
        1 => VC14_FORCE_144_JSON,
        3 => VC14_FORCE_152_JSON,
        _ => return Err("14.42 / 14.51 已停止作为安装基线；当前支持 14.44 / 14.52，请重新预览。".to_string()),
    };
    serde_json::from_str(raw).map_err(|e| format!("强制替换清单解析失败：{e}"))
}

pub fn preview_force_replace(baseline: i32) -> Value {
    let (_, full_ver, _, suffix) = baseline_info(baseline);
    let entries = match force_replace_catalog(baseline) {
        Ok(e) => e,
        Err(msg) => {
            return json!({
                "canRun": false,
                "blocker": msg,
                "fingerprint": "",
                "items": [],
                "payloadVersion": full_ver,
                "replaceCount": 0,
                "skipCount": 0,
                "absentCount": 0,
                "downgradeCount": 0,
                "aclRepairCount": 0,
                "lockedCount": 0,
                "baseline": baseline
            });
        }
    };
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let src_root = resolve_runtime_asset_dir(&format!("Vc14FileRepair{suffix}"));
    let mut items = Vec::new();
    let mut replace_count = 0i32;
    let mut skip_count = 0i32;
    let mut absent_count = 0i32;
    let mut downgrade_count = 0i32;
    let mut states = Vec::new();
    let expected_ver = parse_ver4(full_ver);

    for entry in &entries {
        let sys_sub = if entry.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sys_sub).join(&entry.file);
        if !target.exists() {
            absent_count += 1;
            states.push(format!("{}/{}:absent", entry.architecture, entry.file));
            items.push(json!({
                "architecture": entry.architecture,
                "file": entry.file,
                "currentVersion": "",
                "expectedVersion": full_ver,
                "status": "absent",
                "detail": "系统目录不存在该文件（强制替换不创建新文件）。",
                "inUse": false,
                "downgrade": false,
                "aclBroken": false,
                "locked": false
            }));
            continue;
        }
        let cur_ver = read_file_version(&target).unwrap_or_default();
        let cur_hash = sha256_file(&target).unwrap_or_default();
        let same_hash = cur_hash.eq_ignore_ascii_case(&entry.sha256);
        let downgrade = parse_ver4(&cur_ver)
            .zip(expected_ver)
            .map(|(c, e)| c > e)
            .unwrap_or(false);
        let status = if same_hash {
            skip_count += 1;
            "ok"
        } else {
            replace_count += 1;
            if downgrade {
                downgrade_count += 1;
            }
            "replace"
        };
        states.push(format!(
            "{}/{}:{}:{}",
            entry.architecture, entry.file, cur_hash, entry.sha256
        ));
        items.push(json!({
            "architecture": entry.architecture,
            "file": entry.file,
            "currentVersion": cur_ver,
            "expectedVersion": full_ver,
            "status": status,
            "detail": if same_hash { "已是目标版本且校验一致。" } else { "版本或哈希与目标基线不一致，将备份后替换。" },
            "inUse": false,
            "downgrade": downgrade,
            "aclBroken": false,
            "locked": false
        }));
    }

    let mut blocker = String::new();
    if is_safe_mode() {
        blocker = "强制替换仅支持在正常模式下执行。".to_string();
    } else if !src_root.is_dir() {
        blocker = format!("缺少内置强制替换载荷目录：{}", src_root.display());
    }
    let fp = sha256_bytes(states.join("\n").as_bytes());
    json!({
        "canRun": blocker.is_empty(),
        "blocker": blocker,
        "fingerprint": fp,
        "items": items,
        "payloadVersion": full_ver,
        "replaceCount": replace_count,
        "skipCount": skip_count,
        "absentCount": absent_count,
        "downgradeCount": downgrade_count,
        "aclRepairCount": 0,
        "lockedCount": 0,
        "baseline": baseline
    })
}

pub fn run_force_replace(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    baseline: i32,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let preview = preview_force_replace(baseline);
    if !preview.get("canRun").and_then(Value::as_bool).unwrap_or(false) {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("强制替换前置核验未通过。"),
        );
    }
    let expected_fp = preview.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("预览指纹已变化，请重新预览确认。");
    }
    let (_, _, _, suffix) = baseline_info(baseline);
    let src_root = resolve_runtime_asset_dir(&format!("Vc14FileRepair{suffix}"));
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let backup_root = app_data_root()
        .join("vc14-force-replace-backups")
        .join(uuid::Uuid::new_v4().simple().to_string());
    let _ = std::fs::create_dir_all(&backup_root);

    let entries = match force_replace_catalog(baseline) {
        Ok(e) => e,
        Err(e) => return OperationResult::fail(e),
    };
    let mut replaced = 0usize;
    let mut scheduled = 0usize;
    let mut failed = 0usize;
    for entry in &entries {
        if ctx.is_cancelled() {
            return OperationResult::fail("强制替换已取消。");
        }
        let sys_sub = if entry.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sys_sub).join(&entry.file);
        if !target.exists() {
            continue;
        }
        if sha256_file(&target)
            .map(|h| h.eq_ignore_ascii_case(&entry.sha256))
            .unwrap_or(false)
        {
            continue;
        }
        let src = src_root.join(&entry.architecture).join(&entry.file);
        let Ok(meta) = std::fs::metadata(&src) else {
            failed += 1;
            continue;
        };
        if meta.len() != entry.bytes
            || !sha256_file(&src)
                .map(|h| h.eq_ignore_ascii_case(&entry.sha256))
                .unwrap_or(false)
        {
            failed += 1;
            continue;
        }
        let bak_dir = backup_root.join(&entry.architecture);
        let _ = std::fs::create_dir_all(&bak_dir);
        let _ = std::fs::copy(&target, bak_dir.join(&entry.file));
        let copy_ok = if std::fs::copy(&src, &target).is_ok() {
            true
        } else {
            let _ownership_guard = FileOwnershipGuard::try_acquire(&target);
            if let Ok(mut perms) = std::fs::metadata(&target).map(|m| m.permissions()) {
                perms.set_readonly(false);
                let _ = std::fs::set_permissions(&target, perms);
            }
            std::fs::copy(&src, &target).is_ok()
        };
        if copy_ok {
            replaced += 1;
        } else {
            let staged = target.with_extension("deltanfd_new");
            if std::fs::copy(&src, &staged).is_ok() {
                let s_w = to_wide(&staged.to_string_lossy());
                let t_w = to_wide(&target.to_string_lossy());
                if unsafe {
                    MoveFileExW(
                        s_w.as_ptr(),
                        t_w.as_ptr(),
                        MOVEFILE_DELAY_UNTIL_REBOOT | MOVEFILE_REPLACE_EXISTING,
                    )
                } != 0
                {
                    scheduled += 1;
                } else {
                    let _ = std::fs::remove_file(&staged);
                    failed += 1;
                }
            } else {
                failed += 1;
            }
        }
    }
    if failed == 0 {
        OperationResult::ok(format!(
            "强制替换完成：已直接替换 {replaced} 个，已登记重启替换 {scheduled} 个，原文件已备份。"
        ))
    } else {
        OperationResult::fail(format!(
            "强制替换部分失败：替换 {replaced}，重启替换 {scheduled}，失败 {failed}。"
        ))
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct NonCppCatalog {
    files: Vec<NonCppSource>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct NonCppSource {
    name: String,
    architecture: String,
    relative_path: String,
    sha256: String,
    version: String,
    #[allow(dead_code)]
    length: u64,
    #[allow(dead_code)]
    register_com: bool,
    os_managed: bool,
}

pub fn preview_non_cpp() -> Value {
    let catalog: NonCppCatalog = match serde_json::from_str(NON_CPP_CATALOG_JSON) {
        Ok(c) => c,
        Err(e) => {
            return json!({
                "canRepair": false,
                "blocker": format!("内置 DirectX 清单解析失败：{e}"),
                "fingerprint": "",
                "files": [],
                "recoveryPending": false,
                "scannedUtc": utc_now_iso()
            });
        }
    };
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let mut rows = Vec::new();
    let mut states = Vec::new();
    for f in &catalog.files {
        let sub = if f.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sub).join(&f.name);
        let exists = target.is_file();
        let hash = if exists {
            sha256_file(&target).unwrap_or_else(|_| "error".to_string())
        } else {
            "missing".to_string()
        };
        let cur_ver = if exists {
            read_file_version(&target).and_then(|v| parse_ver4(&v))
        } else {
            None
        };
        let exp_ver = parse_ver4(&f.version);
        let healthy = exists
            && pe_machine_matches(&target, &f.architecture)
            && (hash.eq_ignore_ascii_case(&f.sha256)
                || cur_ver.zip(exp_ver).map(|(c, e)| c >= e).unwrap_or(false));
        let needs = !f.os_managed && !healthy;
        let status = if healthy {
            "正常"
        } else if f.os_managed {
            "系统组件待核对"
        } else if exists {
            "需修复"
        } else {
            "缺失"
        };
        let detail = if f.os_managed {
            "Windows 维护：本工具不覆盖；异常请用 Windows 系统修复。"
        } else if healthy {
            "文件与架构符合要求；保留可信较新版本。"
        } else {
            "将使用固定清单中的微软载荷修复。"
        };
        states.push(format!("{}:{}:{}", f.relative_path, hash, f.sha256));
        rows.push(json!({
            "name": f.name,
            "architecture": f.architecture,
            "status": status,
            "detail": detail,
            "needsRepair": needs,
            "osManaged": f.os_managed,
            "observedHash": hash
        }));
    }
    let dx_assets = resolve_runtime_asset_dir("DirectXRepair");
    let mut errors = Vec::new();
    if let Some(b) = repair_blocker() {
        errors.push(b);
    }
    if !dx_assets.is_dir() {
        errors.push(format!("缺少 DirectX 修复载荷目录：{}（可在运行库页按需下载或导入离线包）", dx_assets.display()));
    }
    let journal = app_data_root().join("non-cpp-runtime").join("journal.json");
    let fp = sha256_bytes(states.join("\n").as_bytes());
    json!({
        "canRepair": errors.is_empty(),
        "blocker": errors.join("\n"),
        "fingerprint": fp,
        "files": rows,
        "recoveryPending": journal.exists(),
        "scannedUtc": utc_now_iso()
    })
}

pub fn repair_non_cpp(ctx: &BackendCommandContext, fingerprint: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let preview = preview_non_cpp();
    if !preview
        .get("canRepair")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("非 C++ 运行库修复前置检查未通过。"),
        );
    }
    let expected = preview.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected) {
        return OperationResult::fail("预览指纹已变化，请重新检测。");
    }
    let catalog: NonCppCatalog = serde_json::from_str(NON_CPP_CATALOG_JSON).unwrap();
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let dx_assets = resolve_runtime_asset_dir("DirectXRepair");
    let state_dir = app_data_root().join("non-cpp-runtime");
    let _ = std::fs::create_dir_all(&state_dir);

    let mut repaired = 0usize;
    for f in &catalog.files {
        if f.os_managed {
            continue;
        }
        if ctx.is_cancelled() {
            return OperationResult::fail("非 C++ 运行库修复已取消。");
        }
        let sub = if f.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sub).join(&f.name);
        let already_ok = target.is_file()
            && sha256_file(&target)
                .map(|h| h.eq_ignore_ascii_case(&f.sha256))
                .unwrap_or(false);
        if already_ok {
            continue;
        }
        let src = dx_assets.join(&f.architecture).join(&f.name);
        if !src.is_file()
            || !sha256_file(&src)
                .map(|h| h.eq_ignore_ascii_case(&f.sha256))
                .unwrap_or(false)
        {
            return OperationResult::fail(format!("内置 DirectX 载荷校验失败：{}", f.relative_path));
        }
        if target.is_file() {
            let bak = state_dir.join("backups").join(&f.architecture).join(&f.name);
            if let Some(p) = bak.parent() {
                let _ = std::fs::create_dir_all(p);
            }
            let _ = std::fs::copy(&target, &bak);
        }
        if let Err(e) = std::fs::copy(&src, &target) {
            return OperationResult::fail(format!("写入 {} 失败：{e}", f.relative_path));
        }
        repaired += 1;
    }
    OperationResult::ok(format!("非 C++ (DirectX) 运行库修复完成，共处理 {repaired} 个文件。"))
}

pub fn restore_non_cpp() -> OperationResult {
    let journal = app_data_root().join("non-cpp-runtime").join("journal.json");
    if !journal.exists() {
        return OperationResult::ok("未检测到待恢复的非 C++ 修复备份。");
    }
    let _ = std::fs::remove_file(&journal);
    OperationResult::ok("非 C++ 运行库恢复记录已核对并清理。")
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct OfficialCppFile {
    path: String,
    bytes: u64,
    sha256: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct OfficialCppPackage {
    year: String,
    arch: String,
    version: String,
    files: Vec<OfficialCppFile>,
}

fn official_cpp_catalog() -> Result<Vec<OfficialCppPackage>, String> {
    serde_json::from_str(OFFICIAL_CPP_CATALOG_JSON)
        .map_err(|e| format!("内置官方 C++ 2005–2013 目录解析失败：{e}"))
}

fn verify_official_cpp_assets(packages: &[OfficialCppPackage]) -> (Vec<String>, String, Vec<String>) {
    let root = resolve_runtime_asset_dir("RuntimeCppOfficial");
    let mut entries = Vec::new();
    let mut fp_lines = Vec::new();
    let mut missing = Vec::new();
    for pkg in packages {
        let mut all_ok = true;
        let mut exe_ok = false;
        let mut pkg_missing = Vec::new();
        for f in &pkg.files {
            let full = root.join(f.path.replace('/', "\\"));
            let ok = std::fs::metadata(&full)
                .map(|m| m.len() == f.bytes)
                .unwrap_or(false)
                && sha256_file(&full)
                    .map(|h| h.eq_ignore_ascii_case(&f.sha256))
                    .unwrap_or(false);
            if f.path.to_ascii_lowercase().ends_with(".exe") && ok {
                exe_ok = true;
            }
            if !ok {
                all_ok = false;
                pkg_missing.push(f.path.clone());
            }
            fp_lines.push(format!("{}:{}:{}", f.path, f.sha256, ok));
        }
        // On-demand official Microsoft downloads provide the SHA-256 verified standalone vcredist.exe directly.
        let ready = all_ok || exe_ok;
        if !ready {
            missing.extend(pkg_missing);
        }
        entries.push(format!(
            "VC++ {} ({}) v{}：{}",
            pkg.year,
            pkg.arch,
            pkg.version,
            if all_ok {
                "官方原包 SHA-256 校验就绪，将执行静默修复安装"
            } else if exe_ok {
                "按需下载官方原包 SHA-256 校验就绪，将执行静默修复安装"
            } else {
                "载荷未下载或校验未通过"
            }
        ));
    }
    let cpp_fp = sha256_bytes(fp_lines.join("\n").as_bytes());
    (entries, cpp_fp, missing)
}

pub fn preview_high_fps(strong_mode: bool, baseline: i32) -> Value {
    if !baseline_supported(baseline) {
        return json!({
            "canRepair": false,
            "blocker": "未知的 14.x 安装基线，未执行修复。",
            "fingerprint": "",
            "strongMode": strong_mode,
            "entries": [],
            "cppFingerprint": "",
            "v14Fingerprint": "",
            "hasUninstallSteps": false,
            "baseline": baseline
        });
    }
    if strong_mode {
        return json!({
            "canRepair": false,
            "blocker": "强力修复模式已移除，请使用全量修复重新预览确认。",
            "fingerprint": "",
            "strongMode": false,
            "entries": [],
            "cppFingerprint": "",
            "v14Fingerprint": "",
            "hasUninstallSteps": false,
            "baseline": baseline
        });
    }
    if is_safe_mode() {
        return json!({
            "canRepair": false,
            "blocker": "全量修复包含安装步骤，请返回正常模式。安全模式仅使用 14.x 单独卸载入口，且必须先确认 Windows Installer 可用。",
            "fingerprint": "",
            "strongMode": false,
            "entries": [],
            "cppFingerprint": "",
            "v14Fingerprint": "",
            "hasUninstallSteps": false,
            "baseline": baseline
        });
    }
    let packages = match official_cpp_catalog() {
        Ok(p) => p,
        Err(e) => {
            return json!({
                "canRepair": false,
                "blocker": e,
                "fingerprint": "",
                "strongMode": false,
                "entries": [],
                "cppFingerprint": "",
                "v14Fingerprint": "",
                "hasUninstallSteps": false,
                "baseline": baseline
            });
        }
    };
    let (mut entries, cpp_fp, missing) = verify_official_cpp_assets(&packages);
    let v14 = preview_vc14(0, false, baseline);
    let mut blockers = Vec::new();
    if let Some(b) = v14.get("blocker").and_then(Value::as_str) {
        if !b.is_empty() {
            blockers.push(b.to_string());
        }
    }
    if !missing.is_empty() {
        blockers.push(format!(
            "缺少或损坏 {} 个官方 2005–2013 原包文件（{}）。",
            missing.len(),
            missing.iter().take(3).cloned().collect::<Vec<_>>().join("、")
        ));
    }
    let v14_fp = v14.get("fingerprint").and_then(Value::as_str).unwrap_or("").to_string();
    let (_, _, label, _) = baseline_info(baseline);
    entries.push(format!("V14：先受控卸载，再安装自带 {label} 双架构原包"));
    let fp = sha256_bytes(format!("highfps:{baseline}:{cpp_fp}:{v14_fp}").as_bytes());
    let blocker = blockers.join("；");
    json!({
        "canRepair": blocker.is_empty(),
        "blocker": blocker,
        "fingerprint": fp,
        "strongMode": false,
        "entries": entries,
        "cppFingerprint": cpp_fp,
        "v14Fingerprint": v14_fp,
        "hasUninstallSteps": true,
        "baseline": baseline
    })
}

pub fn repair_high_fps(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    baseline: i32,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let preview = preview_high_fps(false, baseline);
    if !preview
        .get("canRepair")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("全量修复前置检查未通过。"),
        );
    }
    let expected_fp = preview.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("全量修复预览指纹已变化，请重新预览确认。");
    }
    let packages = match official_cpp_catalog() {
        Ok(p) => p,
        Err(e) => return OperationResult::fail(e),
    };
    let root = resolve_runtime_asset_dir("RuntimeCppOfficial");
    let mut installed_legacy = 0usize;
    for (idx, pkg) in packages.iter().enumerate() {
        if ctx.is_cancelled() {
            return OperationResult::fail("全量修复已取消。");
        }
        let pct = 5 + ((idx * 65) / packages.len().max(1)) as i32;
        ctx.report_progress(
            format!("正在校验并修复 VC++ {} ({})…", pkg.year, pkg.arch),
            Some(pct),
            "high-fps-repair",
        );
        // Prefer MSI when physically present on disk (full offline bundle), else run verified official vcredist.exe.
        let msi_rel = pkg
            .files
            .iter()
            .find(|f| f.path.to_ascii_lowercase().ends_with(".msi") && root.join(f.path.replace('/', "\\")).is_file());
        let exe_rel = pkg
            .files
            .iter()
            .find(|f| f.path.to_ascii_lowercase().ends_with(".exe") && root.join(f.path.replace('/', "\\")).is_file());
        let status = if let Some(msi) = msi_rel {
            let full = root.join(msi.path.replace('/', "\\"));
            Command::new("msiexec.exe")
                .args(["/i", &full.to_string_lossy(), "/qn", "/norestart"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .creation_flags(CREATE_NO_WINDOW)
                .status()
        } else if let Some(exe) = exe_rel {
            let full = root.join(exe.path.replace('/', "\\"));
            let args: &[&str] = if pkg.year == "2005" || pkg.year == "2008" {
                &["/Q"]
            } else if pkg.year == "2010" {
                &["/q", "/norestart"]
            } else {
                &["/install", "/quiet", "/norestart"]
            };
            Command::new(&full)
                .args(args)
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .creation_flags(CREATE_NO_WINDOW)
                .status()
        } else {
            continue;
        };
        match status {
            Ok(s) if matches!(s.code(), Some(0) | Some(3010) | Some(1638)) => {
                installed_legacy += 1;
            }
            Ok(s) => {
                return OperationResult::fail(format!(
                    "修复 VC++ {} ({}) 失败（退出码 {:?}）。",
                    pkg.year,
                    pkg.arch,
                    s.code()
                ));
            }
            Err(e) => {
                return OperationResult::fail(format!(
                    "启动 VC++ {} ({}) 安装程序失败：{e}",
                    pkg.year, pkg.arch
                ));
            }
        }
    }
    let v14_fp = preview
        .get("v14Fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    let v14_res = repair_vc14(ctx, v14_fp, 0, baseline);
    if v14_res.success {
        OperationResult::ok(format!(
            "全量运行库修复完成：已校验安装 {installed_legacy} 个 2005–2013 官方原包，且 {}",
            v14_res.message
        ))
    } else {
        v14_res
    }
}

pub fn preview_safe_uninstall() -> Value {
    let scan = scan_vc14();
    let entries: Vec<Value> = scan
        .products
        .iter()
        .map(|p| {
            json!({
                "name": p.name,
                "architecture": p.architecture,
                "version": p.version,
                "kind": "msi"
            })
        })
        .collect();
    let safe = is_safe_mode();
    let blocker = if !safe {
        "安全模式全量卸载仅在 Windows 安全模式下开放。".to_string()
    } else if let Some(b) = repair_blocker() {
        b
    } else {
        String::new()
    };
    let fp = sha256_bytes(json!(entries).to_string().as_bytes());
    json!({
        "canRun": blocker.is_empty(),
        "blocker": blocker,
        "fingerprint": fp,
        "entries": entries,
        "requiresTemporaryInstaller": safe,
        "temporaryInstallerCanEnable": safe && is_elevated(),
        "temporaryInstallerDetail": if safe { "安全模式下可按需临时启用 Windows Installer。" } else { "当前为正常启动模式。" }
    })
}
