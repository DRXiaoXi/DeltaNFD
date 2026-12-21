use delta_v1_backend_sdk::{app_data_root, has_reparse_point_in_chain, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::ffi::c_void;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_ACCESS_DENIED, ERROR_FILE_NOT_FOUND,
    ERROR_INVALID_PARAMETER, ERROR_SUCCESS, FILETIME, HANDLE, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteKeyW, RegDeleteValueW, RegEnumKeyExW, RegOpenKeyExW,
    RegQueryInfoKeyW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
    KEY_WOW64_32KEY, KEY_WOW64_64KEY, KEY_WRITE, REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetExitCodeProcess, GetProcessTimes, OpenProcess, OpenProcessToken,
    WaitForSingleObject, PROCESS_QUERY_LIMITED_INFORMATION,
};

const IFEO_ROOT: &str = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
const GUARD_DEBUGGER: &str = r"%windir%\System32\taskkill.exe";
const OWNER_NAME: &str = "DeltaNFD_RuntimeGuard_Owner";
const OWNER_PREFIX: &str = "DeltaNFD.RuntimeGuard/1/";
const FOREIGN_OWNER_NAME: &str = "RuntimeGuardHotPatch_Owner";

const SE_FILE_OBJECT: u32 = 1;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const GROUP_SECURITY_INFORMATION: u32 = 0x0000_0002;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const UNPROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x2000_0000;
const PROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x8000_0000;
const SE_DACL_PROTECTED: u16 = 0x1000;
const SDDL_REVISION_1: u32 = 1;
const ACL_REVISION: u32 = 2;
const ACL_SIZE_INFORMATION_CLASS: u32 = 2;
const ACCESS_ALLOWED_ACE_TYPE: u8 = 0;
const ACCESS_DENIED_ACE_TYPE: u8 = 1;
const INHERITED_ACE: u8 = 0x10;
const FILE_EXECUTE: u32 = 0x0000_0020;
// SYNCHRONIZE | READ_CONTROL | FILE_READ_ATTRIBUTES: remaining bits of FILE_GENERIC_EXECUTE minus FILE_EXECUTE.
const EXECUTE_RESIDUE: u32 = 0x0010_0000 | 0x0002_0000 | 0x0000_0080;

const GUARD_WRITE_MASK: u32 = 0x0000_0002 // FILE_WRITE_DATA
    | 0x0000_0004 // FILE_APPEND_DATA
    | 0x0000_0010 // FILE_WRITE_EA
    | 0x0000_0040 // FILE_DELETE_CHILD
    | 0x0000_0100 // FILE_WRITE_ATTRIBUTES
    | 0x0001_0000 // DELETE
    | 0x0004_0000 // WRITE_DAC
    | 0x0008_0000 // WRITE_OWNER
    | 0x1000_0000 // GENERIC_ALL
    | 0x4000_0000; // GENERIC_WRITE

const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const SYNCHRONIZE: u32 = 0x0010_0000;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_ABANDONED: u32 = 0x0000_0080;
const STILL_ACTIVE: u32 = 259;

pub const REVIEW_SCOPE: &str = "repair-review";
pub const RESTART_CHECKPOINT_SCOPE: &str = "repair-restart-checkpoint";

pub const IFEO_NAMES: &[&str] = &[
    "vc_redist.x64.exe",
    "vc_redist.x86.exe",
    "vc_redist.arm64.exe",
    "vcredist_x64.exe",
    "vcredist_x86.exe",
    "vcredist_ia64.exe",
    "vcredist.exe",
    "DXSETUP.exe",
    "dxwebsetup.exe",
    "UE4PrereqSetup_x64.exe",
    "UE4PrereqSetup_x86.exe",
];

pub const NOT_ELEVATED_MSG: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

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
struct AccessAcePrefix {
    header: AceHeader,
    mask: u32,
    sid_start: u32,
}

#[repr(C)]
struct BootEnvironmentInfo {
    boot_identifier: [u8; 16],
    firmware_type: u32,
    boot_flags: u64,
}

#[link(name = "ntdll")]
extern "system" {
    fn NtQuerySystemInformation(
        information_class: i32,
        system_information: *mut c_void,
        system_information_length: u32,
        return_length: *mut u32,
    ) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn OpenMutexW(desired_access: u32, inherit_handle: i32, name: *const u16) -> HANDLE;
    fn ReleaseMutex(h_mutex: HANDLE) -> i32;
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
    fn GetLogicalDrives() -> u32;
    fn GetDriveTypeW(root_path_name: *const u16) -> u32;
}

#[link(name = "advapi32")]
extern "system" {
    fn LookupPrivilegeValueW(
        system_name: *const u16,
        name: *const u16,
        luid: *mut Luid,
    ) -> i32;
    fn AdjustTokenPrivileges(
        token_handle: HANDLE,
        disable_all: i32,
        new_state: *const TokenPrivileges1,
        buffer_len: u32,
        prev_state: *mut c_void,
        ret_len: *mut u32,
    ) -> i32;
    fn ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string_security_descriptor: *const u16,
        string_sd_revision: u32,
        security_descriptor: *mut *mut c_void,
        security_descriptor_size: *mut u32,
    ) -> i32;
    fn GetSecurityDescriptorOwner(
        p_security_descriptor: *const c_void,
        p_owner: *mut *mut c_void,
        lpb_owner_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorGroup(
        p_security_descriptor: *const c_void,
        p_group: *mut *mut c_void,
        lpb_group_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorDacl(
        p_security_descriptor: *const c_void,
        lpb_dacl_present: *mut i32,
        p_dacl: *mut *mut c_void,
        lpb_dacl_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorControl(
        p_security_descriptor: *const c_void,
        p_control: *mut u16,
        lpdw_revision: *mut u32,
    ) -> i32;
    fn GetNamedSecurityInfoW(
        p_object_name: *const u16,
        object_type: u32,
        security_info: u32,
        ppsid_owner: *mut *mut c_void,
        ppsid_group: *mut *mut c_void,
        pp_dacl: *mut *mut c_void,
        pp_sacl: *mut *mut c_void,
        pp_security_descriptor: *mut *mut c_void,
    ) -> u32;
    fn SetNamedSecurityInfoW(
        p_object_name: *mut u16,
        object_type: u32,
        security_info: u32,
        psid_owner: *mut c_void,
        psid_group: *mut c_void,
        p_dacl: *mut c_void,
        p_sacl: *mut c_void,
    ) -> u32;
    fn GetAclInformation(
        p_acl: *const c_void,
        p_acl_information: *mut c_void,
        n_acl_information_length: u32,
        dw_acl_information_class: u32,
    ) -> i32;
    fn GetAce(p_acl: *const c_void, dw_ace_index: u32, p_ace: *mut *mut c_void) -> i32;
    fn InitializeAcl(p_acl: *mut c_void, n_acl_length: u32, dw_acl_revision: u32) -> i32;
    fn AddAce(
        p_acl: *mut c_void,
        dw_ace_revision: u32,
        dw_starting_ace_index: u32,
        p_ace_list: *const c_void,
        n_ace_list_length: u32,
    ) -> i32;
    fn ConvertSidToStringSidW(sid: *const c_void, string_sid: *mut *mut u16) -> i32;
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VcRedistInfo {
    pub display_name: String,
    pub version: String,
    pub architecture: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeGuardLegacyEntry {
    pub name: String,
    pub fingerprint: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeGuardStatus {
    pub installed_redists: Vec<VcRedistInfo>,
    pub ifeo_applied: bool,
    pub ifeo_count: i32,
    pub ifeo_total: i32,
    pub ifeo_managed_count: i32,
    pub ifeo_external_count: i32,
    pub mode: i32, // 0 = BasicV14, 1 = Full
    pub scope_managed_count: i32,
    pub scope_blocked_count: i32,
    pub legacy_ifeo: Vec<RuntimeGuardLegacyEntry>,
    pub ifeo_restore_pending: bool,
    pub ue4_restore_pending: bool,
    pub can_repair_legacy_ue4_acl: bool,
    pub guard_issue: String,
    pub ue4_prereq_found: bool,
    pub ue4_prereq_path: String,
    pub ue4_prereq_denied: bool,
}

/// Exact disk schema matching `DeltaNFD.Inspection.GuardProtectionState` / `GuardReadModels.cs`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardIfeoRecord {
    #[serde(default)]
    name: String,
    #[serde(default, alias = "Owner")]
    marker: String,
    #[serde(default)]
    original: Option<String>,
    #[serde(default)]
    original_kind: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardAclRecord {
    #[serde(default)]
    path: String,
    #[serde(default)]
    identity: String,
    #[serde(default)]
    original: String,
    #[serde(default)]
    applied: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardLegacyAclRepair {
    #[serde(default)]
    path: String,
    #[serde(default)]
    identity: String,
    #[serde(default)]
    before: String,
    #[serde(default)]
    after: String,
    #[serde(default)]
    completed: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardRegistrySnapshot {
    #[serde(default)]
    debugger: Option<String>,
    #[serde(default)]
    kind: i32,
    #[serde(default)]
    owner: Option<String>,
    #[serde(default)]
    foreign_owner: bool,
    #[serde(default)]
    foreign_marker: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardLegacyIfeoRepair {
    #[serde(default)]
    name: String,
    before: GuardRegistrySnapshot,
    #[serde(default)]
    completed: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct GuardStateDisk {
    #[serde(default = "default_ver")]
    version: i32,
    #[serde(default)]
    ifeo: Vec<GuardIfeoRecord>,
    #[serde(default)]
    acls: Vec<GuardAclRecord>,
    #[serde(default)]
    legacy_acl_repairs: Vec<GuardLegacyAclRepair>,
    #[serde(default)]
    mode: Option<i32>,
    #[serde(default)]
    legacy_ifeo_repairs: Vec<GuardLegacyIfeoRepair>,
}

impl Default for GuardStateDisk {
    fn default() -> Self {
        Self {
            version: 1,
            ifeo: Vec::new(),
            acls: Vec::new(),
            legacy_acl_repairs: Vec::new(),
            mode: None,
            legacy_ifeo_repairs: Vec::new(),
        }
    }
}

fn default_ver() -> i32 {
    1
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn from_wide_ptr(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    unsafe {
        while *ptr.add(len) != 0 && len < 4096 {
            len += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(ptr, len))
    }
}

fn sid_to_string(sid: *const c_void) -> Option<String> {
    if sid.is_null() {
        return None;
    }
    let mut ptr: *mut u16 = std::ptr::null_mut();
    if unsafe { ConvertSidToStringSidW(sid, &mut ptr) } == 0 || ptr.is_null() {
        return None;
    }
    let s = from_wide_ptr(ptr);
    unsafe {
        LocalFree(ptr as *mut c_void);
    }
    Some(s)
}

fn is_admin_or_system_sid(sid: &str) -> bool {
    sid.eq_ignore_ascii_case("S-1-5-32-544") || sid.eq_ignore_ascii_case("S-1-5-18")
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

fn is_isolated_mode() -> bool {
    std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some()
}

fn state_path() -> PathBuf {
    if is_isolated_mode() {
        return app_data_root().join("RuntimeGuard").join("state.json");
    }
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(base)
        .join("Delta NFD")
        .join("RuntimeGuard")
        .join("state.json")
}

fn enable_guard_privilege(name: &str) {
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), 0x0020 | TOKEN_QUERY, &mut token) } == 0 {
        return;
    }
    let name_w = to_wide(name);
    let mut luid = Luid {
        low_part: 0,
        high_part: 0,
    };
    if unsafe { LookupPrivilegeValueW(std::ptr::null(), name_w.as_ptr(), &mut luid) } != 0 {
        let tp = TokenPrivileges1 {
            privilege_count: 1,
            privileges: [LuidAndAttributes {
                luid,
                attributes: 0x0002, // SE_PRIVILEGE_ENABLED
            }],
        };
        unsafe {
            let _ = AdjustTokenPrivileges(
                token,
                0,
                &tp,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            );
        }
    }
    unsafe {
        CloseHandle(token);
    }
}

/// Applies `O:BAG:BAD:P(...)` to a file or directory, locking owner/group to BUILTIN\Administrators
/// and DACL exclusively to SYSTEM & Administrators (no non-admin ACEs).
fn apply_guard_sddl(path: &Path, sddl_str: &str) -> Result<(), String> {
    if has_reparse_point_in_chain(path) {
        return Err("防护状态路径包含重解析点，拒绝设置权限。".to_string());
    }
    enable_guard_privilege("SeTakeOwnershipPrivilege");
    enable_guard_privilege("SeRestorePrivilege");
    let sddl_w = to_wide(sddl_str);
    let mut sd: *mut c_void = std::ptr::null_mut();
    if unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl_w.as_ptr(),
            SDDL_REVISION_1,
            &mut sd,
            std::ptr::null_mut(),
        )
    } == 0
        || sd.is_null()
    {
        return Err("构造防护状态安全描述符失败。".to_string());
    }
    let res = (|| -> Result<(), String> {
        let mut owner: *mut c_void = std::ptr::null_mut();
        let mut group: *mut c_void = std::ptr::null_mut();
        let mut dacl: *mut c_void = std::ptr::null_mut();
        let mut defaulted = 0i32;
        let mut present = 0i32;
        if unsafe { GetSecurityDescriptorOwner(sd, &mut owner, &mut defaulted) } == 0
            || owner.is_null()
        {
            return Err("提取防护状态属主 SID 失败。".to_string());
        }
        if unsafe { GetSecurityDescriptorGroup(sd, &mut group, &mut defaulted) } == 0
            || group.is_null()
        {
            return Err("提取防护状态组 SID 失败。".to_string());
        }
        if unsafe { GetSecurityDescriptorDacl(sd, &mut present, &mut dacl, &mut defaulted) } == 0
            || present == 0
            || dacl.is_null()
        {
            return Err("提取防护状态 DACL 失败。".to_string());
        }
        let mut path_w = to_wide(&path.to_string_lossy());
        let rc = unsafe {
            SetNamedSecurityInfoW(
                path_w.as_mut_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION
                    | GROUP_SECURITY_INFORMATION
                    | DACL_SECURITY_INFORMATION
                    | PROTECTED_DACL_SECURITY_INFORMATION,
                owner,
                group,
                dacl,
                std::ptr::null_mut(),
            )
        };
        if rc != ERROR_SUCCESS {
            return Err(format!("锁定防护状态权限失败（Win32 {rc}）。"));
        }
        Ok(())
    })();
    unsafe {
        LocalFree(sd);
    }
    res
}

/// Verifies `path` matches `GuardReadStore.CheckSecurity`:
/// - no reparse points in chain
/// - owner is BUILTIN\Administrators (`S-1-5-32-544`) or SYSTEM (`S-1-5-18`)
/// - no Allow ACE grants write/delete/change-permissions/take-ownership to any non-admin/non-SYSTEM SID.
pub fn verify_guard_path_security(path: &Path) -> Result<(), String> {
    if has_reparse_point_in_chain(path) {
        return Err("防护状态路径包含重解析点，拒绝访问。".to_string());
    }
    let path_w = to_wide(&path.to_string_lossy());
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let rc = unsafe {
        GetNamedSecurityInfoW(
            path_w.as_ptr(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut owner_sid,
            std::ptr::null_mut(),
            &mut dacl,
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc != ERROR_SUCCESS || sd.is_null() {
        return Err(format!("读取防护状态安全描述符失败（Win32 {rc}）。"));
    }
    let res = (|| -> Result<(), String> {
        let owner = sid_to_string(owner_sid).ok_or_else(|| "无法确认防护状态属主。".to_string())?;
        if !is_admin_or_system_sid(&owner) {
            return Err(format!("防护状态属主（{owner}）不是管理员组或 SYSTEM。"));
        }
        if dacl.is_null() {
            return Err("防护状态 DACL 为空，拒绝使用。".to_string());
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
            return Err("无法读取防护状态 ACL 条目。".to_string());
        }
        for i in 0..info.ace_count {
            let mut ace_ptr: *mut c_void = std::ptr::null_mut();
            if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                return Err("读取防护状态 ACE 失败。".to_string());
            }
            let header = unsafe { &*(ace_ptr as *const AceHeader) };
            if header.ace_type != ACCESS_ALLOWED_ACE_TYPE {
                continue;
            }
            let ace = unsafe { &*(ace_ptr as *const AccessAcePrefix) };
            if (ace.mask & GUARD_WRITE_MASK) == 0 {
                continue;
            }
            let sid_ptr = &ace.sid_start as *const u32 as *const c_void;
            let sid_str =
                sid_to_string(sid_ptr).ok_or_else(|| "无法解析防护状态 ACL 主体 SID。".to_string())?;
            if !is_admin_or_system_sid(&sid_str) {
                return Err(format!(
                    "防护状态可被非管理员（{sid_str}）修改，拒绝使用。"
                ));
            }
        }
        Ok(())
    })();
    unsafe {
        LocalFree(sd);
    }
    res
}

fn validate_guard_state_disk(state: &GuardStateDisk) -> Result<(), String> {
    if state.version != 1 {
        return Err("防护状态结构无效（版本不支持）。".to_string());
    }
    if let Some(m) = state.mode {
        if m != 0 && m != 1 {
            return Err("防护状态结构无效（模式值非法）。".to_string());
        }
    }
    let mut seen_names: HashSet<String> = HashSet::new();
    for e in &state.ifeo {
        if !IFEO_NAMES.iter().any(|n| n.eq_ignore_ascii_case(&e.name)) {
            return Err(format!("防护状态包含未知 IFEO 项：{}", e.name));
        }
        if !e.marker.starts_with(OWNER_PREFIX) {
            return Err("防护状态结构无效（缺少合法 Marker 前缀）。".to_string());
        }
        if !seen_names.insert(e.name.to_ascii_lowercase()) {
            return Err("防护状态包含重复 IFEO 项。".to_string());
        }
    }
    for r in &state.legacy_ifeo_repairs {
        if !IFEO_NAMES.iter().any(|n| n.eq_ignore_ascii_case(&r.name)) {
            return Err(format!("旧 IFEO 清理记录无效：{}", r.name));
        }
    }
    for a in &state.acls {
        if !Path::new(&a.path).is_absolute() {
            return Err("防护 ACL 路径无效。".to_string());
        }
    }
    for r in &state.legacy_acl_repairs {
        if !Path::new(&r.path).is_absolute() {
            return Err("旧防护 ACL 路径无效。".to_string());
        }
    }
    Ok(())
}

fn load_state_from_path(p: &Path, enforce_machine_acl: bool) -> (GuardStateDisk, String) {
    if has_reparse_point_in_chain(p) {
        return (
            GuardStateDisk::default(),
            "防护状态文件无法读取：防护状态路径包含重解析点，拒绝访问。".to_string(),
        );
    }
    if enforce_machine_acl {
        if let Some(dir) = p.parent() {
            if let Some(parent) = dir.parent() {
                if parent.exists() {
                    if let Err(e) = verify_guard_path_security(parent) {
                        return (GuardStateDisk::default(), format!("防护状态文件无法读取：{e}"));
                    }
                }
            }
            if dir.exists() {
                if let Err(e) = verify_guard_path_security(dir) {
                    return (GuardStateDisk::default(), format!("防护状态文件无法读取：{e}"));
                }
            }
        }
        if p.exists() {
            if let Err(e) = verify_guard_path_security(p) {
                return (GuardStateDisk::default(), format!("防护状态文件无法读取：{e}"));
            }
        }
    }
    if !p.exists() {
        return (GuardStateDisk::default(), String::new());
    }
    if std::fs::metadata(p).map(|m| m.len() > 1024 * 1024).unwrap_or(true) {
        return (
            GuardStateDisk::default(),
            "防护状态文件无法读取：防护状态文件过大。".to_string(),
        );
    }
    match std::fs::read_to_string(p)
        .map_err(|e| e.to_string())
        .and_then(|s| serde_json::from_str::<GuardStateDisk>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).map_err(|e| e.to_string()))
        .and_then(|st| validate_guard_state_disk(&st).map(|()| st))
    {
        Ok(st) => (st, String::new()),
        Err(e) => (GuardStateDisk::default(), format!("防护状态文件无法读取：{e}")),
    }
}

fn load_state() -> (GuardStateDisk, String) {
    let p = state_path();
    load_state_from_path(&p, !is_isolated_mode())
}

fn save_state_to_path(
    p: &Path,
    state: &GuardStateDisk,
    enforce_machine_acl: bool,
) -> Result<(), String> {
    validate_guard_state_disk(state)?;
    if has_reparse_point_in_chain(p) {
        return Err("防护状态路径包含重解析点，拒绝访问。".to_string());
    }
    let dir = p
        .parent()
        .ok_or_else(|| "防护状态路径缺少父目录。".to_string())?;
    let parent = dir.parent();

    if let Some(par) = parent {
        if has_reparse_point_in_chain(par) {
            return Err("防护状态父目录包含重解析点，拒绝访问。".to_string());
        }
        std::fs::create_dir_all(par).map_err(|e| format!("创建防护状态父目录失败：{e}"))?;
        if enforce_machine_acl {
            apply_guard_sddl(par, "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)")?;
            verify_guard_path_security(par)?;
        }
    }
    std::fs::create_dir_all(dir).map_err(|e| format!("创建防护状态目录失败：{e}"))?;
    if enforce_machine_acl {
        apply_guard_sddl(dir, "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)")?;
        verify_guard_path_security(dir)?;
    }

    let tmp = p.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
    if has_reparse_point_in_chain(&tmp) {
        return Err("防护状态临时路径包含重解析点。".to_string());
    }
    let txt = serde_json::to_string_pretty(state).map_err(|e| e.to_string())?;
    if let Err(e) = std::fs::write(&tmp, txt.as_bytes()) {
        let _ = std::fs::remove_file(&tmp);
        return Err(format!("写入防护状态临时文件失败：{e}"));
    }
    if enforce_machine_acl {
        if let Err(e) = apply_guard_sddl(&tmp, "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)")
            .and_then(|()| verify_guard_path_security(&tmp))
        {
            let _ = std::fs::remove_file(&tmp);
            return Err(e);
        }
    }
    let tmp_w = to_wide(&tmp.to_string_lossy());
    let dst_w = to_wide(&p.to_string_lossy());
    if unsafe { MoveFileExW(tmp_w.as_ptr(), dst_w.as_ptr(), MOVEFILE_REPLACE_EXISTING) } == 0 {
        let err = std::io::Error::last_os_error();
        let _ = std::fs::remove_file(&tmp);
        return Err(format!("原子提交防护状态文件失败：{err}"));
    }
    if enforce_machine_acl {
        verify_guard_path_security(p)?;
    }
    Ok(())
}

fn save_state(state: &GuardStateDisk) -> Result<(), String> {
    let p = state_path();
    save_state_to_path(&p, state, !is_isolated_mode())
}

fn scope_names(mode: i32) -> &'static [&'static str] {
    if mode == 1 {
        IFEO_NAMES
    } else {
        &IFEO_NAMES[..3]
    }
}

fn read_reg_str(hkey: HKEY, name: &str) -> Option<(String, u32)> {
    let w = to_wide(name);
    let mut kind = 0u32;
    let mut size = 0u32;
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            std::ptr::null_mut(),
            &mut size,
        )
    } != ERROR_SUCCESS
        || size == 0
    {
        return None;
    }
    let mut buf = vec![0u8; size as usize];
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            buf.as_mut_ptr(),
            &mut size,
        )
    } != ERROR_SUCCESS
    {
        return None;
    }
    if kind != REG_SZ && kind != REG_EXPAND_SZ {
        return Some(("<unsupported>".to_string(), kind));
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Some((String::from_utf16_lossy(&u16s[..end]), kind))
}

fn is_guard_debugger(dbg: &str) -> bool {
    let t = dbg.trim();
    if t.is_empty() {
        return false;
    }
    let img = if let Some(rest) = t.strip_prefix('"') {
        rest.split('"').next().unwrap_or(rest)
    } else {
        t.split_whitespace().next().unwrap_or(t)
    };
    let name = Path::new(img)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(img);
    name.eq_ignore_ascii_case("taskkill.exe") || name.eq_ignore_ascii_case("taskkill")
}

#[derive(Debug, Clone)]
struct IfeoRead {
    debugger: Option<String>,
    debugger_kind: u32,
    owner: Option<String>,
    foreign_owner: bool,
    foreign_marker: Option<String>,
}

impl IfeoRead {
    fn has_debugger(&self) -> bool {
        self.debugger
            .as_deref()
            .map(|s| !s.trim().is_empty())
            .unwrap_or(false)
    }

    fn is_guard(&self) -> bool {
        (self.debugger_kind == REG_SZ || self.debugger_kind == REG_EXPAND_SZ)
            && self.debugger.as_deref().map(is_guard_debugger).unwrap_or(false)
    }

    fn is_ours(&self) -> bool {
        self.is_guard() && !self.foreign_owner
    }

    fn is_delta_nfd_owned(&self) -> bool {
        self.is_ours() || (self.owner.is_some() && !self.foreign_owner && !self.has_debugger())
    }
}

fn json_escape_csharp_default(s: &str) -> String {
    let mut out = String::with_capacity(s.len() + 2);
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str(r#"\""#),
            '\\' => out.push_str(r"\\"),
            '\u{0008}' => out.push_str(r"\b"),
            '\u{000C}' => out.push_str(r"\f"),
            '\n' => out.push_str(r"\n"),
            '\r' => out.push_str(r"\r"),
            '\t' => out.push_str(r"\t"),
            '<' | '>' | '&' | '+' | '\'' => {
                use std::fmt::Write as _;
                let _ = write!(&mut out, "\\u{:04X}", ch as u32);
            }
            c if (c as u32) < 0x20 || (c as u32) >= 0x7F => {
                use std::fmt::Write as _;
                let mut u16_buf = [0u16; 2];
                for unit in c.encode_utf16(&mut u16_buf) {
                    let _ = write!(&mut out, "\\u{:04X}", *unit);
                }
            }
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

fn json_opt_str_csharp(val: Option<&str>) -> String {
    match val {
        Some(s) => json_escape_csharp_default(s),
        None => "null".to_string(),
    }
}

/// Computes the exact SHA-256 uppercase hex fingerprint matching C# `GuardProtectionInspection.cs:59`:
/// `SHA256(UTF8(JsonSerializer.Serialize(new GuardRegistryFingerprint(name.ToLowerInvariant(), value))))`.
fn guard_registry_fingerprint(name: &str, val: &IfeoRead) -> String {
    let kind_i32: i32 = if val.debugger.is_some() {
        val.debugger_kind as i32
    } else {
        -1 // Microsoft.Win32.RegistryValueKind.None
    };
    let payload = format!(
        "{{\"Name\":{},\"Value\":{{\"Debugger\":{},\"Kind\":{},\"Owner\":{},\"ForeignOwner\":{},\"ForeignMarker\":{}}}}}",
        json_escape_csharp_default(&name.to_ascii_lowercase()),
        json_opt_str_csharp(val.debugger.as_deref()),
        kind_i32,
        json_opt_str_csharp(val.owner.as_deref()),
        if val.foreign_owner { "true" } else { "false" },
        json_opt_str_csharp(val.foreign_marker.as_deref()),
    );
    hex_upper(&Sha256::digest(payload.as_bytes()))
}

fn read_ifeo(name: &str) -> IfeoRead {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            w.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } != ERROR_SUCCESS
    {
        return IfeoRead {
            debugger: None,
            debugger_kind: 0,
            owner: None,
            foreign_owner: false,
            foreign_marker: None,
        };
    }
    let (debugger, debugger_kind) = match read_reg_str(hkey, "Debugger") {
        Some((s, k)) if k == REG_SZ || k == REG_EXPAND_SZ => (Some(s), k),
        Some((_, k)) => (Some("<unsupported debugger type>".to_string()), k),
        None => (None, 0),
    };
    let owner = read_reg_str(hkey, OWNER_NAME).map(|(s, k)| {
        if k == REG_SZ || k == REG_EXPAND_SZ {
            s
        } else {
            "<invalid owner>".to_string()
        }
    });
    let foreign_read = read_reg_str(hkey, FOREIGN_OWNER_NAME);
    let foreign_owner = foreign_read.is_some();
    let foreign_marker = foreign_read.and_then(|(s, k)| if k == REG_SZ { Some(s) } else { None });
    unsafe {
        RegCloseKey(hkey);
    }
    IfeoRead {
        debugger,
        debugger_kind,
        owner,
        foreign_owner,
        foreign_marker,
    }
}

fn write_ifeo_debugger(
    name: &str,
    debugger: Option<&str>,
    debugger_kind: u32,
    owner: Option<&str>,
) -> Result<(), String> {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    if debugger.is_some() || owner.is_some() {
        let mut disp = 0u32;
        let st = unsafe {
            RegCreateKeyExW(
                HKEY_LOCAL_MACHINE,
                w.as_ptr(),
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
            return Err(format!("无法写入 IFEO 项 {name}（错误 {st}）。"));
        }
    } else {
        let st = unsafe {
            RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                w.as_ptr(),
                0,
                KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
                &mut hkey,
            )
        };
        if st == ERROR_FILE_NOT_FOUND {
            return Ok(());
        }
        if st != ERROR_SUCCESS {
            return Err(format!("无法打开 IFEO 项 {name}（错误 {st}）。"));
        }
    }

    let dbg_w = to_wide("Debugger");
    if let Some(d) = debugger {
        let val_w = to_wide(d);
        let reg_ty = if debugger_kind == REG_SZ || debugger_kind == REG_EXPAND_SZ {
            debugger_kind
        } else {
            REG_SZ
        };
        let st = unsafe {
            RegSetValueExW(
                hkey,
                dbg_w.as_ptr(),
                0,
                reg_ty,
                val_w.as_ptr() as *const u8,
                (val_w.len() * 2) as u32,
            )
        };
        if st != ERROR_SUCCESS {
            unsafe {
                RegCloseKey(hkey);
            }
            return Err(format!("写入 Debugger 失败（错误 {st}）。"));
        }
    } else {
        let st = unsafe { RegDeleteValueW(hkey, dbg_w.as_ptr()) };
        if st != ERROR_SUCCESS && st != ERROR_FILE_NOT_FOUND {
            unsafe {
                RegCloseKey(hkey);
            }
            return Err(format!("删除 Debugger 失败（错误 {st}）。"));
        }
    }

    let own_w = to_wide(OWNER_NAME);
    if let Some(o) = owner {
        let val_w = to_wide(o);
        let st = unsafe {
            RegSetValueExW(
                hkey,
                own_w.as_ptr(),
                0,
                REG_SZ,
                val_w.as_ptr() as *const u8,
                (val_w.len() * 2) as u32,
            )
        };
        if st != ERROR_SUCCESS {
            unsafe {
                RegCloseKey(hkey);
            }
            return Err(format!("写入属主标记失败（错误 {st}）。"));
        }
    } else {
        let st = unsafe { RegDeleteValueW(hkey, own_w.as_ptr()) };
        if st != ERROR_SUCCESS && st != ERROR_FILE_NOT_FOUND {
            unsafe {
                RegCloseKey(hkey);
            }
            return Err(format!("删除属主标记失败（错误 {st}）。"));
        }
    }

    let mut subkeys = 0u32;
    let mut values = 0u32;
    let queried = unsafe {
        RegQueryInfoKeyW(
            hkey,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut subkeys,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut values,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if queried == ERROR_SUCCESS && subkeys == 0 && values == 0 {
        unsafe {
            RegDeleteKeyW(HKEY_LOCAL_MACHINE, w.as_ptr());
        }
    }
    Ok(())
}

fn delete_ifeo_owner_only(name: &str) -> Result<(), String> {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            w.as_ptr(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if st == ERROR_FILE_NOT_FOUND {
        return Ok(());
    }
    if st != ERROR_SUCCESS {
        return Err(format!("无法打开 IFEO 项 {name}（错误 {st}）。"));
    }
    let own_w = to_wide(OWNER_NAME);
    let del_st = unsafe { RegDeleteValueW(hkey, own_w.as_ptr()) };
    unsafe {
        RegCloseKey(hkey);
    }
    if del_st != ERROR_SUCCESS && del_st != ERROR_FILE_NOT_FOUND {
        return Err(format!("删除属主标记失败（错误 {del_st}）。"));
    }
    Ok(())
}

fn delete_ifeo_foreign_owner(name: &str) -> Result<(), String> {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    let st = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            w.as_ptr(),
            0,
            KEY_WRITE | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if st == ERROR_FILE_NOT_FOUND {
        return Ok(());
    }
    if st != ERROR_SUCCESS {
        return Err(format!("无法打开 IFEO 项 {name} 以清理独立工具标记（错误 {st}）。"));
    }
    let fw = to_wide(FOREIGN_OWNER_NAME);
    let del_st = unsafe { RegDeleteValueW(hkey, fw.as_ptr()) };
    unsafe {
        RegCloseKey(hkey);
    }
    if del_st != ERROR_SUCCESS && del_st != ERROR_FILE_NOT_FOUND {
        return Err(format!("删除独立工具标记失败（错误 {del_st}）。"));
    }
    Ok(())
}

pub fn enumerate_installed_redists() -> Vec<VcRedistInfo> {
    let mut result: Vec<VcRedistInfo> = Vec::new();
    let roots = [
        (r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", KEY_WOW64_64KEY),
        (r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", KEY_WOW64_32KEY),
    ];
    for (root_path, flag) in roots {
        let w = to_wide(root_path);
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            let st = unsafe {
                RegEnumKeyExW(
                    hroot,
                    idx,
                    name_buf.as_mut_ptr(),
                    &mut name_len,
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
            let sub_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let sub_w = to_wide(&sub_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let display = read_reg_str(hsub, "DisplayName").map(|(s, _)| s);
            let version = read_reg_str(hsub, "DisplayVersion")
                .map(|(s, _)| s)
                .unwrap_or_else(|| "未知".to_string());
            unsafe {
                RegCloseKey(hsub);
            }
            let Some(dn) = display else {
                continue;
            };
            let lower = dn.to_ascii_lowercase();
            if !lower.contains("visual c++") {
                continue;
            }
            let arch = if lower.contains("x64") {
                "x64"
            } else if lower.contains("arm64") {
                "arm64"
            } else {
                "x86"
            };
            if !result.iter().any(|r| r.display_name == dn) {
                result.push(VcRedistInfo {
                    display_name: dn,
                    version,
                    architecture: arch.to_string(),
                });
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }
    result.sort_by(|a, b| {
        a.architecture
            .cmp(&b.architecture)
            .then_with(|| a.display_name.cmp(&b.display_name))
    });
    result
}

// ---------------- UE4 Prereq Discovery & Native Win32 DACL Inspection/Stripping ----------------

fn is_ue4_prereq_path(path: &Path) -> bool {
    let fname = path.file_name().and_then(|s| s.to_str()).unwrap_or("");
    let lower = fname.to_ascii_lowercase();
    lower.starts_with("ue4prereqsetup_") && lower.ends_with(".exe")
}

fn looks_like_game_payload(dir: &Path) -> bool {
    dir.is_dir()
        && (dir
            .join("Binaries")
            .join("Win64")
            .join("DeltaForceClient-Win64-Shipping.exe")
            .is_file()
            || dir.join("Content").join("Paks").is_dir())
}

fn push_unique_path(list: &mut Vec<PathBuf>, p: PathBuf) {
    let key = p.to_string_lossy().to_ascii_lowercase();
    if !list.iter().any(|x| x.to_string_lossy().to_ascii_lowercase() == key) {
        list.push(p);
    }
}

fn collect_game_roots_from_settings(settings_val: &Value, out: &mut Vec<PathBuf>) {
    let try_add = |raw: &str, out: &mut Vec<PathBuf>| {
        let trimmed = raw.trim().trim_matches('"');
        if trimmed.is_empty() {
            return;
        }
        let base = PathBuf::from(trimmed);
        if !base.is_dir() {
            return;
        }
        if looks_like_game_payload(&base) || looks_like_game_payload(&base.join("DeltaForce")) {
            push_unique_path(out, base);
        }
    };
    // Exact keys from DeltaForceLocator.cs: GameInstallRoots (array) & GameRootOverride (string)
    if let Some(arr) = settings_val.get("GameInstallRoots").and_then(Value::as_array) {
        for v in arr {
            if let Some(s) = v.as_str() {
                try_add(s, out);
            }
        }
    }
    if let Some(s) = settings_val.get("GameRootOverride").and_then(Value::as_str) {
        try_add(s, out);
    }
}

fn find_game_roots() -> Vec<PathBuf> {
    let mut roots: Vec<PathBuf> = Vec::new();
    let settings_path = app_data_root().join("settings.json");
    if let Ok(raw) = std::fs::read_to_string(&settings_path) {
        if let Ok(val) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) {
            collect_game_roots_from_settings(&val, &mut roots);
        }
    }
    if is_isolated_mode() {
        return roots;
    }
    // WeGame registry discovery (matches DeltaForceLocator.cs:96-113)
    let wegame_w = to_wide(r"SOFTWARE\WOW6432Node\Tencent\WeGame\Games");
    let mut hroot: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wegame_w.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hroot,
        )
    } == ERROR_SUCCESS
    {
        let mut idx = 0u32;
        loop {
            let mut buf = [0u16; 256];
            let mut len = buf.len() as u32;
            if unsafe {
                RegEnumKeyExW(
                    hroot,
                    idx,
                    buf.as_mut_ptr(),
                    &mut len,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let sub_name = String::from_utf16_lossy(&buf[..len as usize]);
            let sub_w = to_wide(&sub_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hsub) }
                == ERROR_SUCCESS
            {
                if let Some((loc, _)) = read_reg_str(hsub, "InstallLocation") {
                    if loc.to_ascii_lowercase().contains("deltaforce") || loc.contains("三角洲") {
                        let p = PathBuf::from(loc.trim().trim_matches('"'));
                        if looks_like_game_payload(&p)
                            || looks_like_game_payload(&p.join("DeltaForce"))
                        {
                            push_unique_path(&mut roots, p);
                        }
                    }
                }
                unsafe {
                    RegCloseKey(hsub);
                }
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }
    // Common WeGameApps\rail_apps\DeltaForce* scan on fixed drives (matches DeltaForceLocator.cs:121-149)
    let drive_mask = unsafe { GetLogicalDrives() };
    for bit in 0..26u32 {
        if (drive_mask & (1u32 << bit)) == 0 {
            continue;
        }
        let letter = (b'A' + bit as u8) as char;
        let drive_root = format!("{letter}:\\");
        let w = to_wide(&drive_root);
        if unsafe { GetDriveTypeW(w.as_ptr()) } != 3 /* DRIVE_FIXED */ {
            continue;
        }
        for rel in [
            r"WeGameApps\rail_apps",
            r"Program Files (x86)\WeGameApps\rail_apps",
            r"Games\WeGameApps\rail_apps",
        ] {
            let rail = PathBuf::from(&drive_root).join(rel);
            if !rail.is_dir() {
                continue;
            }
            if let Ok(rd) = std::fs::read_dir(&rail) {
                for entry in rd.flatten() {
                    let fname = entry.file_name().to_string_lossy().to_ascii_lowercase();
                    if !fname.starts_with("deltaforce") {
                        continue;
                    }
                    let p = entry.path();
                    if looks_like_game_payload(&p) || looks_like_game_payload(&p.join("DeltaForce")) {
                        push_unique_path(&mut roots, p);
                    }
                }
            }
        }
    }
    roots
}

fn find_ue4_prereq_paths_in_roots(roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut results = Vec::new();
    for game_root in roots {
        let candidates = [
            game_root.join("Engine").join("Extras").join("Redist").join("en-us"),
            game_root
                .join("DeltaForce")
                .join("Engine")
                .join("Extras")
                .join("Redist")
                .join("en-us"),
        ];
        for cand_dir in candidates {
            if !cand_dir.is_dir() || has_reparse_point_in_chain(&cand_dir) {
                continue;
            }
            if let Ok(rd) = std::fs::read_dir(&cand_dir) {
                let mut matched: Vec<PathBuf> = rd
                    .flatten()
                    .map(|e| e.path())
                    .filter(|p| p.is_file() && is_ue4_prereq_path(p) && !has_reparse_point_in_chain(p))
                    .collect();
                matched.sort();
                if let Some(first) = matched.into_iter().next() {
                    push_unique_path(&mut results, first);
                }
            }
        }
    }
    results
}

fn find_ue4_prereq_paths() -> Vec<PathBuf> {
    let roots = find_game_roots();
    find_ue4_prereq_paths_in_roots(&roots)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Ue4AclCheck {
    Clean,
    ExplicitDeny,
    InheritedDenyOnly,
}

/// Inspects the real Win32 DACL on `path` for Everyone (`S-1-1-0`) AccessDenied ACEs with `FILE_EXECUTE (0x20)`.
/// Never parses localized `icacls.exe` stdout.
fn inspect_everyone_execute_deny(path: &Path) -> Result<Ue4AclCheck, String> {
    if has_reparse_point_in_chain(path) {
        return Err("路径包含重解析点。".to_string());
    }
    let path_w = to_wide(&path.to_string_lossy());
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let rc = unsafe {
        GetNamedSecurityInfoW(
            path_w.as_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut dacl,
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc != ERROR_SUCCESS || sd.is_null() {
        return Err(format!("读取 DACL 失败（Win32 {rc}）。"));
    }
    let res = (|| -> Result<Ue4AclCheck, String> {
        if dacl.is_null() {
            return Ok(Ue4AclCheck::Clean);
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
            return Err("无法读取 ACL 大小信息。".to_string());
        }
        let mut has_explicit = false;
        let mut has_inherited = false;
        for i in 0..info.ace_count {
            let mut ace_ptr: *mut c_void = std::ptr::null_mut();
            if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                return Err("读取 ACE 失败。".to_string());
            }
            let header = unsafe { &*(ace_ptr as *const AceHeader) };
            if header.ace_type != ACCESS_DENIED_ACE_TYPE {
                continue;
            }
            let ace = unsafe { &*(ace_ptr as *const AccessAcePrefix) };
            if (ace.mask & FILE_EXECUTE) == 0 {
                continue;
            }
            let sid_ptr = &ace.sid_start as *const u32 as *const c_void;
            if sid_to_string(sid_ptr).as_deref() == Some("S-1-1-0") {
                if (header.ace_flags & INHERITED_ACE) == 0 {
                    has_explicit = true;
                } else {
                    has_inherited = true;
                }
            }
        }
        if has_explicit {
            Ok(Ue4AclCheck::ExplicitDeny)
        } else if has_inherited {
            Ok(Ue4AclCheck::InheritedDenyOnly)
        } else {
            Ok(Ue4AclCheck::Clean)
        }
    })();
    unsafe {
        LocalFree(sd);
    }
    res
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AclStripOutcome {
    Missing,
    Clean,
    Stripped,
    InheritedOnly,
}

/// Strips explicit (non-inherited) Everyone (`S-1-1-0`) Deny `FILE_EXECUTE` bit(s) directly via Win32 DACL APIs.
/// Matches `RuntimeGuardProtection.StripExecuteDeny` / `StripAcl`.
fn strip_explicit_everyone_execute_deny(path: &Path) -> Result<AclStripOutcome, String> {
    if !path.exists() {
        return Ok(AclStripOutcome::Missing);
    }
    if has_reparse_point_in_chain(path) {
        return Err("游戏前置包路径包含符号链接或目录联接，未修改权限。".to_string());
    }
    if !is_ue4_prereq_path(path) {
        return Err("拒绝修改非 UE4 前置包文件权限。".to_string());
    }
    let mut path_w = to_wide(&path.to_string_lossy());
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let rc = unsafe {
        GetNamedSecurityInfoW(
            path_w.as_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut dacl,
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc == ERROR_FILE_NOT_FOUND || rc == 3 {
        return Ok(AclStripOutcome::Missing);
    }
    if rc != ERROR_SUCCESS || sd.is_null() {
        return Err(format!("读取 UE4 前置包权限失败（Win32 {rc}）。"));
    }

    let step = (|| -> Result<AclStripOutcome, String> {
        if dacl.is_null() {
            return Ok(AclStripOutcome::Clean);
        }
        let mut control = 0u16;
        let mut rev = 0u32;
        if unsafe { GetSecurityDescriptorControl(sd, &mut control, &mut rev) } == 0 {
            return Err("无法读取安全描述符控制标志。".to_string());
        }
        let dacl_protected = (control & SE_DACL_PROTECTED) != 0;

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
            return Err("无法读取 ACL 信息。".to_string());
        }

        let mut new_acl_buf = vec![0u8; (info.acl_bytes_in_use as usize).max(64) + 256];
        if unsafe {
            InitializeAcl(
                new_acl_buf.as_mut_ptr() as *mut c_void,
                new_acl_buf.len() as u32,
                ACL_REVISION,
            )
        } == 0
        {
            return Err("初始化新 DACL 失败。".to_string());
        }

        let mut stripped_any = false;
        let mut inherited_deny = false;
        for i in 0..info.ace_count {
            let mut ace_ptr: *mut c_void = std::ptr::null_mut();
            if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                return Err("遍历 ACE 失败。".to_string());
            }
            let header = unsafe { &*(ace_ptr as *const AceHeader) };
            let ace_size = header.ace_size as usize;
            let is_inherited = (header.ace_flags & INHERITED_ACE) != 0;

            if header.ace_type == ACCESS_DENIED_ACE_TYPE {
                let ace = unsafe { &*(ace_ptr as *const AccessAcePrefix) };
                let sid_ptr = &ace.sid_start as *const u32 as *const c_void;
                if (ace.mask & FILE_EXECUTE) != 0
                    && sid_to_string(sid_ptr).as_deref() == Some("S-1-1-0")
                {
                    if is_inherited {
                        inherited_deny = true;
                    } else {
                        stripped_any = true;
                        let rest = ace.mask & !FILE_EXECUTE;
                        if (rest & !EXECUTE_RESIDUE) != 0 {
                            let mut cloned =
                                unsafe { std::slice::from_raw_parts(ace_ptr as *const u8, ace_size) }
                                    .to_vec();
                            cloned[4..8].copy_from_slice(&rest.to_le_bytes());
                            if unsafe {
                                AddAce(
                                    new_acl_buf.as_mut_ptr() as *mut c_void,
                                    ACL_REVISION,
                                    u32::MAX,
                                    cloned.as_ptr() as *const c_void,
                                    cloned.len() as u32,
                                )
                            } == 0
                            {
                                return Err("写入修订后的 ACE 失败。".to_string());
                            }
                        }
                        continue;
                    }
                }
            }

            // When DACL is unprotected, let Windows re-inherit parent ACEs cleanly.
            if is_inherited && !dacl_protected {
                continue;
            }
            if unsafe {
                AddAce(
                    new_acl_buf.as_mut_ptr() as *mut c_void,
                    ACL_REVISION,
                    u32::MAX,
                    ace_ptr,
                    ace_size as u32,
                )
            } == 0
            {
                return Err("复制既有 ACE 失败。".to_string());
            }
        }

        if !stripped_any {
            return Ok(if inherited_deny {
                AclStripOutcome::InheritedOnly
            } else {
                AclStripOutcome::Clean
            });
        }

        let sec_flags = DACL_SECURITY_INFORMATION
            | if dacl_protected {
                PROTECTED_DACL_SECURITY_INFORMATION
            } else {
                UNPROTECTED_DACL_SECURITY_INFORMATION
            };
        let set_rc = unsafe {
            SetNamedSecurityInfoW(
                path_w.as_mut_ptr(),
                SE_FILE_OBJECT,
                sec_flags,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                new_acl_buf.as_mut_ptr() as *mut c_void,
                std::ptr::null_mut(),
            )
        };
        if set_rc != ERROR_SUCCESS {
            return Err(format!("写入 UE4 前置包权限失败（Win32 {set_rc}）。"));
        }
        Ok(AclStripOutcome::Stripped)
    })();
    unsafe {
        LocalFree(sd);
    }

    let outcome = step?;
    if outcome == AclStripOutcome::Stripped {
        match inspect_everyone_execute_deny(path) {
            Ok(Ue4AclCheck::ExplicitDeny) => {
                return Err("拒绝执行权限移除后复读仍存在。".to_string());
            }
            Ok(_) => {}
            Err(e) => {
                return Err(format!("拒绝执行权限移除后复读校验失败：{e}"));
            }
        }
    }
    Ok(outcome)
}

fn all_ue4_acl_paths(state: &GuardStateDisk, detected_paths: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for a in &state.acls {
        let p = PathBuf::from(&a.path);
        if is_ue4_prereq_path(&p) {
            push_unique_path(&mut out, p);
        }
    }
    for r in &state.legacy_acl_repairs {
        if !r.completed {
            let p = PathBuf::from(&r.path);
            if is_ue4_prereq_path(&p) {
                push_unique_path(&mut out, p);
            }
        }
    }
    for p in detected_paths {
        if is_ue4_prereq_path(p) {
            push_unique_path(&mut out, p.clone());
        }
    }
    out
}

fn detect_ue4_prereq_state(state: &GuardStateDisk, notes: &mut Vec<String>) -> (bool, String, bool, bool) {
    let detected = find_ue4_prereq_paths();
    let first_path = detected
        .first()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    let found = !first_path.is_empty();

    let mut any_denied = false;
    for p in all_ue4_acl_paths(state, &detected) {
        if !p.exists() {
            continue;
        }
        match inspect_everyone_execute_deny(&p) {
            Ok(Ue4AclCheck::ExplicitDeny) => any_denied = true,
            Ok(_) => {}
            Err(e) => notes.push(format!("UE4 前置包权限无法读取：{e}")),
        }
    }

    let can_repair_first = if found {
        matches!(
            inspect_everyone_execute_deny(Path::new(&first_path)),
            Ok(Ue4AclCheck::ExplicitDeny)
        )
    } else {
        false
    };
    (found, first_path, any_denied, can_repair_first)
}

// ---------------- Boot Identity, MSI Busy, & RuntimeInstallationReview (P0-10) ----------------

pub fn read_boot_identity() -> Option<String> {
    let mut info = BootEnvironmentInfo {
        boot_identifier: [0u8; 16],
        firmware_type: 0,
        boot_flags: 0,
    };
    let size = std::mem::size_of::<BootEnvironmentInfo>() as u32;
    let mut returned = 0u32;
    let st = unsafe {
        NtQuerySystemInformation(
            0x5A,
            &mut info as *mut _ as *mut c_void,
            size,
            &mut returned,
        )
    };
    if st != 0 || returned != size || info.boot_identifier.iter().all(|&b| b == 0) {
        return None;
    }
    let b = info.boot_identifier;
    let d1 = u32::from_le_bytes([b[0], b[1], b[2], b[3]]);
    let d2 = u16::from_le_bytes([b[4], b[5]]);
    let d3 = u16::from_le_bytes([b[6], b[7]]);
    Some(format!(
        "{d1:08x}-{d2:04x}-{d3:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]
    ))
}

fn is_valid_guid_d(s: &str) -> bool {
    let Ok(u) = uuid::Uuid::parse_str(s) else {
        return false;
    };
    !u.is_nil() && s.len() == 36
}

fn is_valid_guid_any(s: &str) -> bool {
    let trimmed = s.trim().trim_start_matches('{').trim_end_matches('}');
    let Ok(u) = uuid::Uuid::parse_str(trimmed) else {
        return false;
    };
    !u.is_nil()
}

pub fn installer_busy() -> bool {
    for name in [r"Global\_MSIExecute", "_MSIExecute"] {
        let w = to_wide(name);
        let h = unsafe { OpenMutexW(SYNCHRONIZE, 0, w.as_ptr()) };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            let err = unsafe { GetLastError() };
            if err == ERROR_ACCESS_DENIED {
                return true;
            }
            continue;
        }
        let wait = unsafe { WaitForSingleObject(h, 0) };
        if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
            unsafe {
                let _ = ReleaseMutex(h);
                CloseHandle(h);
            }
        } else {
            unsafe {
                CloseHandle(h);
            }
            return true;
        }
    }
    false
}

fn process_alive_with_ticks(pid: i32, expected_utc_ticks: i64) -> Result<bool, String> {
    if pid <= 0 || expected_utc_ticks <= 0 {
        return Ok(false);
    }
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid as u32) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        let err = unsafe { GetLastError() };
        if err == ERROR_INVALID_PARAMETER {
            return Ok(false);
        }
        return Err(format!("无法核对进程 PID {pid} 状态（Win32 {err}）。"));
    }
    let mut exit_code = 0u32;
    let got_exit = unsafe { GetExitCodeProcess(h, &mut exit_code) } != 0;
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    let got_times = unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } != 0;
    unsafe {
        CloseHandle(h);
    }
    if !got_exit || !got_times {
        return Err(format!("无法读取进程 PID {pid} 启动时间。"));
    }
    if exit_code != STILL_ACTIVE {
        return Ok(false);
    }
    let ft = ((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64);
    let ticks = (ft as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS);
    Ok(ticks == expected_utc_ticks)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RuntimeActivityRecord {
    id: String,
    stage: String,
    pid: i32,
    start_ticks: i64,
    executable: String,
    owner_pid: i32,
    owner_start_ticks: i64,
    #[serde(default)]
    created_utc: Option<Value>,
    #[serde(default)]
    boot_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RuntimeRestartCheckpoint {
    activity_id: String,
    activity_hash: String,
    boot_id: String,
}

fn read_evidence_bytes(path: &Path) -> Result<Vec<u8>, String> {
    if has_reparse_point_in_chain(path) {
        return Err("安装记录含重解析点。".to_string());
    }
    let meta = std::fs::metadata(path).map_err(|e| format!("读取安装记录元数据失败：{e}"))?;
    if meta.len() == 0 || meta.len() > 1024 * 1024 {
        return Err("安装记录大小无效。".to_string());
    }
    std::fs::read(path).map_err(|e| format!("读取安装记录失败：{e}"))
}

fn parse_activity_record(bytes: &[u8]) -> Result<RuntimeActivityRecord, String> {
    let rec: RuntimeActivityRecord =
        serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(bytes))
            .map_err(|e| format!("安装身份记录解析失败：{e}"))?;
    if !is_valid_guid_any(&rec.id)
        || rec.owner_pid <= 0
        || rec.owner_start_ticks <= 0
        || !Path::new(&rec.executable).is_absolute()
        || !(rec.stage == "prepared" || rec.stage == "running")
        || rec
            .boot_id
            .as_deref()
            .is_some_and(|b| !b.is_empty() && !is_valid_guid_d(b))
    {
        return Err("安装身份记录无效".to_string());
    }
    Ok(rec)
}

fn activity_untracked(rec: &RuntimeActivityRecord) -> bool {
    rec.stage == "prepared" || rec.pid <= 0 || rec.start_ticks <= 0
}

fn activity_crossed_restart(
    root: &Path,
    rec: &RuntimeActivityRecord,
    bytes: &[u8],
    current_boot: Option<&str>,
) -> Result<bool, String> {
    let Some(cur_boot) = current_boot else {
        return Ok(false);
    };
    if let Some(rec_boot) = rec.boot_id.as_deref() {
        if is_valid_guid_d(rec_boot) {
            return Ok(!rec_boot.eq_ignore_ascii_case(cur_boot));
        }
    }
    let cp_path = root.join("runtime-repair-restart.json");
    if cp_path.is_dir() {
        return Err("重启核对点路径被目录占用。".to_string());
    }
    if !cp_path.exists() {
        return Ok(false);
    }
    let cp_bytes = read_evidence_bytes(&cp_path)?;
    let cp: RuntimeRestartCheckpoint =
        serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&cp_bytes))
            .map_err(|_| "重启核对点格式无效。".to_string())?;
    if !is_valid_guid_d(&cp.boot_id) {
        return Err("重启核对点启动身份无效。".to_string());
    }
    Ok(cp.activity_id == rec.id
        && cp.activity_hash.eq_ignore_ascii_case(&sha256_bytes(bytes))
        && !cp.boot_id.eq_ignore_ascii_case(cur_boot))
}

fn review_fingerprint_in(root: &Path) -> Result<String, String> {
    let rec_path = root.join("runtime-repair-active.json");
    if rec_path.is_dir() {
        return Err("安装记录路径被目录占用。".to_string());
    }
    if !rec_path.exists() {
        return Ok(String::new());
    }
    let bytes = read_evidence_bytes(&rec_path)?;
    Ok(sha256_bytes(&bytes))
}

fn inspect_pending_in<F>(
    root: &Path,
    busy: bool,
    archive_ended: bool,
    expected_fp: Option<&str>,
    current_boot: Option<&str>,
    alive_fn: &F,
) -> (Option<String>, bool)
where
    F: Fn(i32, i64) -> Result<bool, String>,
{
    let rec_path = root.join("runtime-repair-active.json");
    if rec_path.is_dir() {
        return (Some("安装记录路径被目录占用，状态无法确认。".to_string()), false);
    }
    if !rec_path.exists() {
        if expected_fp.is_some_and(|fp| !fp.is_empty()) {
            return (Some("安装记录已变化，请重新核对。".to_string()), false);
        }
        return (None, false);
    }
    let res: Result<(Option<String>, bool), String> = (|| {
        if let Some(exp) = expected_fp {
            let actual = review_fingerprint_in(root)?;
            if !actual.eq_ignore_ascii_case(exp) {
                return Ok((Some("安装记录已变化，请重新核对。".to_string()), false));
            }
        }
        let bytes = read_evidence_bytes(&rec_path)?;
        let rec = parse_activity_record(&bytes)?;
        if rec.pid > 0 && rec.start_ticks > 0 && alive_fn(rec.pid, rec.start_ticks)? {
            return Ok((
                Some(format!("上次安装器仍运行（PID {}），暂不能归档。", rec.pid)),
                false,
            ));
        }
        if activity_untracked(&rec) {
            if alive_fn(rec.owner_pid, rec.owner_start_ticks)? {
                return Ok((Some("原安装执行者仍在运行，暂不能核对结束。".to_string()), false));
            }
            if !activity_crossed_restart(root, &rec, &bytes, current_boot)? {
                let msg = if rec.boot_id.as_deref().is_some_and(is_valid_guid_d) {
                    "安装器身份未确认，尚未取得启动身份变化的证据。请在方便时使用 Windows 的“重启”，然后重新核对；启动身份读取失败时继续保留阻塞。"
                } else {
                    "安装器启动结果或身份未确认。请先建立重启核对点，在方便时使用 Windows 的“重启”，然后重新核对；已有核对点时直接重启即可。启动身份读取失败时继续保留阻塞。"
                };
                return Ok((Some(msg.to_string()), false));
            }
        }
        if busy {
            return Ok((
                Some("旧安装器进程已退出，但 Windows Installer 事务仍忙，暂不能归档。".to_string()),
                false,
            ));
        }
        if !archive_ended {
            return Ok((None, true));
        }
        let archive_dir = root.join("runtime-repair-history");
        std::fs::create_dir_all(&archive_dir)
            .map_err(|e| format!("创建安装历史归档目录失败：{e}"))?;
        let recheck = read_evidence_bytes(&rec_path)?;
        if recheck != bytes {
            return Err("安装记录已变化，请重新核对。".to_string());
        }
        let dst = archive_dir.join(format!("{}-ended-unknown.json", rec.id));
        let src_w = to_wide(&rec_path.to_string_lossy());
        let dst_w = to_wide(&dst.to_string_lossy());
        if unsafe { MoveFileExW(src_w.as_ptr(), dst_w.as_ptr(), MOVEFILE_REPLACE_EXISTING) } == 0 {
            return Err(format!("归档安装记录失败：{}", std::io::Error::last_os_error()));
        }
        Ok((None, true))
    })();
    match res {
        Ok(v) => v,
        Err(e) => (Some(format!("上次安装记录无法确认，记录保持待核对：{e}")), false),
    }
}

fn can_prepare_restart_checkpoint_in<F>(
    root: &Path,
    busy: bool,
    current_boot: Option<&str>,
    alive_fn: &F,
) -> bool
where
    F: Fn(i32, i64) -> Result<bool, String>,
{
    let Some(cur_boot) = current_boot else {
        return false;
    };
    if busy {
        return false;
    }
    let rec_path = root.join("runtime-repair-active.json");
    if !rec_path.is_file() {
        return false;
    }
    let Ok(bytes) = read_evidence_bytes(&rec_path) else {
        return false;
    };
    let Ok(rec) = parse_activity_record(&bytes) else {
        return false;
    };
    if !activity_untracked(&rec) || rec.boot_id.as_deref().is_some_and(is_valid_guid_d) {
        return false;
    }
    if alive_fn(rec.owner_pid, rec.owner_start_ticks).unwrap_or(true) {
        return false;
    }
    if rec.pid > 0 && rec.start_ticks > 0 && alive_fn(rec.pid, rec.start_ticks).unwrap_or(true) {
        return false;
    }
    if activity_crossed_restart(root, &rec, &bytes, Some(cur_boot)).unwrap_or(true) {
        return false;
    }
    let cp_path = root.join("runtime-repair-restart.json");
    if cp_path.is_dir() {
        return false;
    }
    if !cp_path.exists() {
        return true;
    }
    let Ok(cp_bytes) = read_evidence_bytes(&cp_path) else {
        return false;
    };
    let Ok(cp) = serde_json::from_slice::<RuntimeRestartCheckpoint>(&cp_bytes) else {
        return false;
    };
    cp.activity_id != rec.id
        || !cp.activity_hash.eq_ignore_ascii_case(&sha256_bytes(&bytes))
        || !cp.boot_id.eq_ignore_ascii_case(cur_boot)
}

fn prepare_restart_checkpoint_in<F>(
    root: &Path,
    busy: bool,
    expected_fp: &str,
    current_boot: Option<&str>,
    alive_fn: &F,
) -> Result<String, String>
where
    F: Fn(i32, i64) -> Result<bool, String>,
{
    if !can_prepare_restart_checkpoint_in(root, busy, current_boot, alive_fn) {
        return Err("尚不满足建立重启核对点的条件；请重新核对。".to_string());
    }
    let rec_path = root.join("runtime-repair-active.json");
    let bytes = read_evidence_bytes(&rec_path)?;
    let rec = parse_activity_record(&bytes)?;
    let boot = current_boot.ok_or_else(|| "无法读取启动身份。".to_string())?;
    let hash = sha256_bytes(&bytes);
    if !hash.eq_ignore_ascii_case(expected_fp) {
        return Err("安装记录已变化，请重新核对。".to_string());
    }
    if alive_fn(rec.owner_pid, rec.owner_start_ticks)? {
        return Err("原执行者仍在运行，未建立核对点。".to_string());
    }
    let cp_path = root.join("runtime-repair-restart.json");
    if cp_path.exists() {
        let history = root.join("runtime-repair-history");
        std::fs::create_dir_all(&history).map_err(|e| format!("创建核对点历史目录失败：{e}"))?;
        let archived = history.join(format!(
            "restart-checkpoint-{}.json",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::copy(&cp_path, &archived).map_err(|e| format!("备份旧重启核对点失败：{e}"))?;
    }
    let recheck = read_evidence_bytes(&rec_path)?;
    if recheck != bytes {
        return Err("安装记录已变化，请重新核对。".to_string());
    }
    let cp = RuntimeRestartCheckpoint {
        activity_id: rec.id,
        activity_hash: hash,
        boot_id: boot.to_string(),
    };
    let tmp = cp_path.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
    let json_bytes = serde_json::to_vec_pretty(&cp).map_err(|e| e.to_string())?;
    std::fs::write(&tmp, &json_bytes).map_err(|e| format!("写入重启核对点失败：{e}"))?;
    let tmp_w = to_wide(&tmp.to_string_lossy());
    let dst_w = to_wide(&cp_path.to_string_lossy());
    if unsafe { MoveFileExW(tmp_w.as_ptr(), dst_w.as_ptr(), MOVEFILE_REPLACE_EXISTING) } == 0 {
        let err = std::io::Error::last_os_error();
        let _ = std::fs::remove_file(&tmp);
        return Err(format!("提交重启核对点失败：{err}"));
    }
    Ok("已建立重启核对点，原始事务和模块阻塞仍保留。请保存工作，在方便时使用 Windows 的“重启”，再回到此处核对。\n不会自动重启，也不会重新执行上次修复；重启后仍须确认 MSI 空闲并扫描当前运行库。".to_string())
}

pub fn has_pending_installation_review() -> Option<String> {
    let root = app_data_root();
    let busy = installer_busy();
    let boot = read_boot_identity();
    let (blocker, ended) = inspect_pending_in(
        &root,
        busy,
        false,
        None,
        boot.as_deref(),
        &process_alive_with_ticks,
    );
    if let Some(b) = blocker {
        return Some(b);
    }
    if ended {
        return Some("上次运行库操作结果待核对，请先核对未完成操作。".to_string());
    }
    if busy {
        return Some("Windows Installer 仍在执行事务，请结束后重试。".to_string());
    }
    None
}

fn build_installation_review_scopes_in<F>(
    root: &Path,
    busy: bool,
    current_boot: Option<&str>,
    alive_fn: &F,
    basis_complete: bool,
) -> (bool, bool, String, Value, Value)
where
    F: Fn(i32, i64) -> Result<bool, String>,
{
    let (mut blocker, ended) =
        inspect_pending_in(root, busy, false, None, current_boot, alive_fn);
    let can_checkpoint = can_prepare_restart_checkpoint_in(root, busy, current_boot, alive_fn);
    if busy && blocker.is_none() {
        blocker = Some("Windows Installer 事务仍忙，请等待结束后重新核对。".to_string());
    }
    let available = blocker.is_none() && basis_complete;
    let detail = blocker.clone().unwrap_or_else(|| {
        if ended {
            "上次进程已退出，结果未知；可核对当前状态并归档。".to_string()
        } else {
            "未发现未结束的安装进程记录。".to_string()
        }
    });
    let review_scope = json!({
        "id": REVIEW_SCOPE,
        "description": "核对安装事务已结束，归档记录并恢复可用（不回滚、不重新安装）",
        "available": available,
        "reason": if available {
            String::new()
        } else {
            blocker.unwrap_or_else(|| "运行库防护状态尚未完整核对。".to_string())
        },
        "affectedCount": 1,
        "fingerprint": Value::Null
    });
    let checkpoint_available = can_checkpoint && basis_complete;
    let checkpoint_scope = json!({
        "id": RESTART_CHECKPOINT_SCOPE,
        "description": "建立重启核对点（保留阻塞，不自动重启）",
        "available": checkpoint_available,
        "reason": if can_checkpoint { String::new() } else { detail.clone() },
        "affectedCount": 1,
        "fingerprint": Value::Null
    });
    (available, checkpoint_available, detail, review_scope, checkpoint_scope)
}

/// Mirrors `RuntimeLegacyInstallationReview.InspectAsync()` for `runtime.reconcile` when
/// `scope` is `"repair-review"` or `"repair-restart-checkpoint"`.
pub fn inspect_installation_review() -> Value {
    let root = app_data_root();
    let busy = installer_busy();
    let boot = read_boot_identity();
    let redists = enumerate_installed_redists();
    let (_, _, detail, review_scope, checkpoint_scope) = build_installation_review_scopes_in(
        &root,
        busy,
        boot.as_deref(),
        &process_alive_with_ticks,
        true,
    );
    let installed = format!(
        "当前读取到 {} 项安装登记；不据此判断 DLL 完整性或性能。",
        redists.len()
    );
    let basis_summary = "本次核对安装事务与当前 C++ 登记，不修改或还原运行库防护。";
    json!({
        "module": "runtime",
        "complete": true,
        "summary": format!("{detail}\n{installed}\n{basis_summary}"),
        "items": [
            {
                "id": REVIEW_SCOPE,
                "kind": "installation-review",
                "state": detail,
                "hasBackup": false,
                "detail": installed
            }
        ],
        "recoveryScopes": [review_scope, checkpoint_scope]
    })
}

/// Mirrors `RuntimeLegacyInstallationReview.ReviewAsync()` / `PrepareRestartCheckpointAsync()`
/// for `runtime.recover` with `"repair-review"` or `"repair-restart-checkpoint"`.
pub fn recover_installation_review(restart_checkpoint: bool) -> Value {
    let root = app_data_root();
    let scope = if restart_checkpoint {
        RESTART_CHECKPOINT_SCOPE
    } else {
        REVIEW_SCOPE
    };
    let boot = read_boot_identity();
    let fp = match review_fingerprint_in(&root) {
        Ok(f) => f,
        Err(e) => {
            let snap = inspect_installation_review();
            return json!({
                "scope": scope,
                "success": false,
                "verified": false,
                "message": format!("安装记录无法核对：{e}"),
                "verifiedSnapshot": snap
            });
        }
    };
    let snapshot = inspect_installation_review();
    let scope_available = snapshot
        .get("recoveryScopes")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter().any(|s| {
                s.get("id").and_then(Value::as_str) == Some(scope)
                    && s.get("available").and_then(Value::as_bool) == Some(true)
            })
        })
        .unwrap_or(false);
    let snap_summary = snapshot
        .get("summary")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    if !scope_available {
        return json!({
            "scope": scope,
            "success": false,
            "verified": false,
            "message": format!("安装事务尚未满足核对条件，记录保留。\n{snap_summary}"),
            "verifiedSnapshot": snapshot
        });
    }
    let fp_now = review_fingerprint_in(&root).unwrap_or_default();
    if !fp_now.eq_ignore_ascii_case(&fp) {
        return json!({
            "scope": scope,
            "success": false,
            "verified": false,
            "message": "安装记录已变化，请重新核对；原始证据保留。",
            "verifiedSnapshot": snapshot
        });
    }
    if restart_checkpoint {
        let busy = installer_busy();
        match prepare_restart_checkpoint_in(
            &root,
            busy,
            &fp,
            boot.as_deref(),
            &process_alive_with_ticks,
        ) {
            Ok(msg) => {
                // Checkpoint is NEVER a verified recovery and must not archive pending layers.
                return json!({
                    "scope": scope,
                    "success": true,
                    "verified": false,
                    "message": msg,
                    "verifiedSnapshot": snapshot
                });
            }
            Err(e) => {
                return json!({
                    "scope": scope,
                    "success": false,
                    "verified": false,
                    "message": e,
                    "verifiedSnapshot": snapshot
                });
            }
        }
    }
    let busy = installer_busy();
    let pending_err = if busy {
        Some("Windows Installer 事务仍忙，尚未解除阻塞。".to_string())
    } else {
        let (err, _) = inspect_pending_in(
            &root,
            false,
            true,
            Some(&fp),
            boot.as_deref(),
            &process_alive_with_ticks,
        );
        err
    };
    if let Some(err) = pending_err {
        return json!({
            "scope": REVIEW_SCOPE,
            "success": false,
            "verified": false,
            "message": err,
            "verifiedSnapshot": snapshot
        });
    }
    let after = inspect_installation_review();
    let after_summary = after
        .get("summary")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    let verified = after.get("complete").and_then(Value::as_bool) == Some(true)
        && after
            .get("recoveryScopes")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter().any(|s| {
                    s.get("id").and_then(Value::as_str) == Some(REVIEW_SCOPE)
                        && s.get("available").and_then(Value::as_bool) == Some(true)
                })
            })
            .unwrap_or(false);
    let msg = if verified {
        format!(
            "已确认安装事务结束并扫描当前运行库；活动记录已归档，可解除操作待核对。\n这不表示上次修复成功，也不表示组件已回滚。\n{after_summary}"
        )
    } else {
        format!("归档后复检未完成，仍保留模块待核对记录。\n{after_summary}")
    };
    json!({
        "scope": REVIEW_SCOPE,
        "success": verified,
        "verified": verified,
        "message": msg,
        "verifiedSnapshot": after
    })
}

// ---------------- Guard Status, Reconcile, & Operations ----------------

pub fn get_guard_status() -> RuntimeGuardStatus {
    let (state, issue) = load_state();
    let mode = state
        .mode
        .unwrap_or_else(|| if !state.ifeo.is_empty() || !state.acls.is_empty() { 1 } else { 0 });
    let scope = scope_names(mode);
    let mut blocked = 0i32;
    let mut managed = 0i32;
    let mut external = 0i32;
    let mut scope_managed = 0i32;
    let mut scope_blocked = 0i32;
    let mut marker_residue = false;
    let mut legacy_ifeo = Vec::new();

    for &name in IFEO_NAMES {
        let val = read_ifeo(name);
        if !val.has_debugger() {
            if val.owner.is_some() {
                marker_residue = true;
            }
            continue;
        }
        blocked += 1;
        let in_scope = scope.contains(&name);
        if in_scope {
            scope_blocked += 1;
        }
        if val.is_ours() {
            managed += 1;
            if in_scope {
                scope_managed += 1;
            }
        } else {
            external += 1;
            if val.is_guard() && val.foreign_owner {
                let fp = guard_registry_fingerprint(name, &val);
                legacy_ifeo.push(RuntimeGuardLegacyEntry {
                    name: name.to_string(),
                    fingerprint: fp,
                });
            }
        }
    }

    let mut notes = Vec::new();
    if !issue.is_empty() {
        notes.push(issue);
    }
    let (ue4_found, ue4_path, ue4_denied, can_repair_ue4) =
        detect_ue4_prereq_state(&state, &mut notes);
    let total = scope.len() as i32;
    let pending_ifeo =
        marker_residue || state.legacy_ifeo_repairs.iter().any(|r| !r.completed);
    let pending_acl = !state.acls.is_empty()
        || state.legacy_acl_repairs.iter().any(|r| !r.completed);

    RuntimeGuardStatus {
        installed_redists: enumerate_installed_redists(),
        ifeo_applied: scope_managed == total,
        ifeo_count: blocked,
        ifeo_total: total,
        ifeo_managed_count: managed,
        ifeo_external_count: external,
        mode,
        scope_managed_count: scope_managed,
        scope_blocked_count: scope_blocked,
        legacy_ifeo,
        ifeo_restore_pending: pending_ifeo,
        ue4_restore_pending: pending_acl,
        can_repair_legacy_ue4_acl: can_repair_ue4,
        guard_issue: notes.join("；"),
        ue4_prereq_found: ue4_found,
        ue4_prereq_path: ue4_path,
        ue4_prereq_denied: ue4_denied,
    }
}

pub fn verified_guard_closed(status: &RuntimeGuardStatus) -> bool {
    let complete = status.guard_issue.is_empty()
        && status.ifeo_total > 0
        && status.ifeo_count >= 0
        && status.ifeo_managed_count >= 0
        && status.ifeo_external_count >= 0
        && status.scope_managed_count >= 0
        && status.scope_blocked_count >= 0
        && status.ifeo_managed_count + status.ifeo_external_count == status.ifeo_count
        && status.scope_managed_count <= status.ifeo_managed_count
        && status.scope_blocked_count <= status.ifeo_count
        && status.scope_managed_count <= status.scope_blocked_count
        && status.scope_blocked_count <= status.ifeo_total
        && (!status.ifeo_applied || status.scope_managed_count == status.ifeo_total);
    let needs_ordinary = status.ifeo_applied
        || status.ifeo_managed_count > 0
        || status.ifeo_restore_pending
        || status.ue4_prereq_denied
        || status.ue4_restore_pending;
    complete
        && !needs_ordinary
        && status.ifeo_count == 0
        && status.ifeo_external_count == 0
        && status.scope_blocked_count == 0
}

pub fn repair_blocker() -> Option<String> {
    let st = get_guard_status();
    if st.ifeo_managed_count > 0 {
        return Some("运行库防护仍在开启，安装器会被拦截。请先关闭防护再修复运行库；尚未卸载任何运行库。".to_string());
    }
    if st.ifeo_count > 0 {
        return Some(format!(
            "有 {} 个运行库安装器被其他程序设置了 IFEO 拦截。请使用「强制清理拦截」后再修复；尚未卸载任何运行库。",
            st.ifeo_count
        ));
    }
    None
}

fn non_cpp_journal_pending_and_backup() -> (bool, bool) {
    let p = app_data_root().join("non-cpp-runtime").join("journal.json");
    if !p.exists() {
        return (false, false);
    }
    if has_reparse_point_in_chain(&p) {
        return (true, true);
    }
    let pending = std::fs::read_to_string(&p)
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).ok())
        .and_then(|v| v.get("Complete").and_then(Value::as_bool))
        .map(|complete| !complete)
        .unwrap_or(true);
    (pending, true)
}

pub fn build_guard_reconcile_snapshot(status: &RuntimeGuardStatus) -> Value {
    build_reconcile_snapshot_inner(status, false)
}

pub fn build_reconcile_snapshot(status: &RuntimeGuardStatus) -> Value {
    build_reconcile_snapshot_inner(status, true)
}

fn build_reconcile_snapshot_inner(status: &RuntimeGuardStatus, include_non_cpp_in_complete: bool) -> Value {
    let guard_complete = status.guard_issue.is_empty()
        && status.ifeo_total > 0
        && status.ifeo_managed_count + status.ifeo_external_count == status.ifeo_count;
    let available = status.ifeo_applied
        || status.ifeo_managed_count > 0
        || status.ifeo_restore_pending
        || status.ue4_prereq_denied
        || status.ue4_restore_pending;
    let (non_cpp_pending, non_cpp_backup) = non_cpp_journal_pending_and_backup();
    let complete = if include_non_cpp_in_complete {
        guard_complete && !non_cpp_pending
    } else {
        guard_complete
    };

    let base_summary = if !guard_complete {
        "运行库防护状态核对不完整，不能确认已关闭。"
    } else if status.ifeo_applied {
        "运行库防护全部生效，可关闭并复核。"
    } else if available {
        "运行库防护部分生效或有旧残留，可关闭并复核；不是无需恢复。"
    } else if status.ifeo_count > 0 {
        "仍有其他程序的安装器拦截；普通关闭不会强制移除，请在运行库页确认清理。"
    } else {
        "未检测到运行库拦截或待恢复残留。"
    };
    let summary = if non_cpp_pending {
        format!("{base_summary}\n非 C++ 修复未完成，需核对文件恢复记录。")
    } else {
        base_summary.to_string()
    };
    let reason = if available {
        ""
    } else if !guard_complete {
        "状态不完整，请在运行库页重新核对或重试关闭。"
    } else if status.ifeo_count > 0 {
        "仅有外部拦截，需在运行库页明确确认「强制清理拦截」。"
    } else {
        "没有本工具拦截或待恢复残留。"
    };
    let ifeo_state = if status.ifeo_count > 0 {
        format!(
            "IFEO 拦截：本工具 {} 项、外部 {} 项；当前范围 {}/{}",
            status.ifeo_managed_count,
            status.ifeo_external_count,
            status.scope_managed_count,
            status.ifeo_total
        )
    } else if status.ifeo_restore_pending {
        "IFEO 有待处理记录或归属标记残留".to_string()
    } else {
        "未发现 IFEO 拦截".to_string()
    };
    let ue4_state = if status.ue4_prereq_denied {
        "UE4 旧版拒绝执行权限仍存在"
    } else if status.ue4_restore_pending {
        "UE4 权限仍有待处理记录"
    } else {
        "未发现 UE4 旧权限残留"
    };
    let safe_installer_pending = app_data_root().join("safe-installer-active.json").exists();

    let root = app_data_root();
    let busy = installer_busy();
    let boot = read_boot_identity();
    let (_, _, review_detail, review_scope, checkpoint_scope) = build_installation_review_scopes_in(
        &root,
        busy,
        boot.as_deref(),
        &process_alive_with_ticks,
        true,
    );

    json!({
        "module": "runtime",
        "summary": summary,
        "complete": complete,
        "items": [
            { "id": "ifeo", "kind": "guard", "state": ifeo_state, "hasBackup": false, "detail": status.guard_issue },
            { "id": "ue4", "kind": "guard", "state": ue4_state, "hasBackup": false, "detail": "" },
            { "id": "redist", "kind": "redist", "state": format!("已安装 VC++ 2015-2022 运行库 {} 项", status.installed_redists.len()), "hasBackup": false, "detail": "" },
            { "id": REVIEW_SCOPE, "kind": "installation-review", "state": review_detail, "hasBackup": false, "detail": "" }
        ],
        "recoveryScopes": [
            {
                "id": "guard",
                "description": "关闭本工具运行库拦截并处理旧残留，完成后再次核对",
                "available": available,
                "reason": reason,
                "affectedCount": status.ifeo_managed_count
                    + i32::from(status.ifeo_restore_pending)
                    + i32::from(status.ue4_prereq_denied || status.ue4_restore_pending),
                "fingerprint": Value::Null
            },
            {
                "id": "non-cpp",
                "description": "恢复非 C++ 运行库修复前文件（不撤销 COM 登记）",
                "available": non_cpp_backup,
                "reason": "",
                "affectedCount": i32::from(non_cpp_backup),
                "fingerprint": Value::Null
            },
            {
                "id": "safe-installer",
                "description": "恢复安全模式临时启用的 Windows Installer (SafeBoot\\MSIServer)",
                "available": safe_installer_pending,
                "reason": if safe_installer_pending { "" } else { "没有挂起的临时 Installer 修改记录。" },
                "affectedCount": i32::from(safe_installer_pending),
                "fingerprint": Value::Null
            },
            review_scope,
            checkpoint_scope
        ]
    })
}

fn sync_runtime_guard_enabled_setting() {
    let status = get_guard_status();
    let enabled = status.ifeo_managed_count > 0
        || status.ue4_prereq_denied
        || status.ue4_restore_pending
        || status.ifeo_restore_pending;
    let _ = delta_v1_backend_sdk::update_app_settings_json(|m| {
        m.insert("RuntimeGuardEnabled".to_string(), Value::Bool(enabled));
    });
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DisableIfeoAction {
    ToolOwnedClearStaleOwner,
    RemoveOurBlock,
    ClearStaleOwnerKeepThirdPartyDebugger,
    KeepThirdParty,
    Nothing,
}

fn classify_disable_ifeo_action(cur: &IfeoRead) -> DisableIfeoAction {
    if cur.is_guard() && cur.foreign_owner {
        DisableIfeoAction::ToolOwnedClearStaleOwner
    } else if cur.is_ours() {
        DisableIfeoAction::RemoveOurBlock
    } else if cur.has_debugger() {
        // Non-guard third-party Debugger: NEVER delete or overwrite it, even if our stale owner value exists.
        if cur.owner.is_some() {
            DisableIfeoAction::ClearStaleOwnerKeepThirdPartyDebugger
        } else {
            DisableIfeoAction::KeepThirdParty
        }
    } else if cur.owner.is_some() {
        DisableIfeoAction::RemoveOurBlock
    } else {
        DisableIfeoAction::Nothing
    }
}

pub fn enable_guard() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(pending) = has_pending_installation_review() {
        return OperationResult::fail(format!(
            "安装事务仍运行或结果待核对，暂不能开启安装器拦截。{pending}"
        ));
    }
    let (mut state, issue) = load_state();
    if !issue.is_empty() {
        return OperationResult::fail(format!(
            "防护状态文件无法读取（{issue}），已保留原文件未覆盖；请先使用「强制清理拦截」重置后再开启。"
        ));
    }
    let mode = state
        .mode
        .unwrap_or_else(|| if !state.ifeo.is_empty() || !state.acls.is_empty() { 1 } else { 0 });
    let scope = scope_names(mode);
    let mut notes = Vec::new();

    // Remove out-of-scope DeltaNFD blocks if switching to narrower scope (matches RuntimeGuardProtection.cs:258-266).
    for &name in IFEO_NAMES {
        if scope.contains(&name) {
            continue;
        }
        let cur = read_ifeo(name);
        if cur.is_delta_nfd_owned() {
            if let Err(e) = write_ifeo_debugger(name, None, REG_SZ, None) {
                notes.push(format!("{name}（范围外旧拦截未移除）：{e}"));
            }
        }
    }

    let mut applied = 0usize;
    let mut skipped = Vec::new();
    let mut recorded: Vec<GuardIfeoRecord> = Vec::new();
    for &name in scope {
        let cur = read_ifeo(name);
        if cur.has_debugger() && !cur.is_guard() {
            skipped.push(format!("{name}（已有其他程序的 Debugger，未覆盖）"));
            continue;
        }
        let marker = if !cur.foreign_owner
            && cur
                .owner
                .as_deref()
                .is_some_and(|o| o.starts_with(OWNER_PREFIX))
        {
            cur.owner.clone().unwrap()
        } else {
            format!("{OWNER_PREFIX}{}/absent", uuid::Uuid::new_v4().simple())
        };
        let owner_to_write = if cur.foreign_owner {
            cur.owner.as_deref()
        } else {
            Some(marker.as_str())
        };
        let write_res = if cur.is_guard() && cur.foreign_owner {
            Ok(())
        } else {
            write_ifeo_debugger(name, Some(GUARD_DEBUGGER), REG_SZ, owner_to_write)
        };
        match write_res {
            Ok(()) => {
                let verified = read_ifeo(name);
                if !verified.is_guard() {
                    skipped.push(format!("{name}（写后复核未生效）"));
                    continue;
                }
                applied += 1;
                if !cur.foreign_owner {
                    recorded.push(GuardIfeoRecord {
                        name: name.to_string(),
                        marker,
                        original: None,
                        original_kind: 0,
                    });
                }
            }
            Err(e) => skipped.push(format!("{name}（{e}）")),
        }
    }
    state.mode = Some(mode);
    state.ifeo = recorded;
    if let Err(e) = save_state(&state) {
        skipped.push(format!("防护记录未能保存（{e}）"));
    }
    sync_runtime_guard_enabled_setting();
    let label = if mode == 0 { "基础 V14 防护" } else { "完全防护" };
    let note_tail = if notes.is_empty() {
        String::new()
    } else {
        format!("；{}", notes.join("；"))
    };
    if applied == scope.len() && skipped.is_empty() {
        OperationResult::ok(format!(
            "{label}已开启：已应用 {applied} 项 IFEO 拦截。{note_tail}"
        ))
    } else if applied == 0 {
        OperationResult::fail(format!(
            "{label}未能开启：{}{note_tail}",
            if skipped.is_empty() {
                "没有目标生效".to_string()
            } else {
                skipped.join("；")
            }
        ))
    } else {
        OperationResult::fail(format!(
            "{label}已部分开启（{applied}/{}），已生效的项保留。未生效：{}{note_tail}",
            scope.len(),
            skipped.join("；")
        ))
    }
}

fn strip_all_ue4_acl_residue(state: &GuardStateDisk, errors: &mut Vec<String>) -> Vec<String> {
    let detected = find_ue4_prereq_paths();
    let paths = all_ue4_acl_paths(state, &detected);
    let mut notes = Vec::new();
    for p in paths {
        match strip_explicit_everyone_execute_deny(&p) {
            Ok(AclStripOutcome::Stripped) => {
                notes.push("已移除 UE4 前置包的旧版拒绝执行权限".to_string());
            }
            Ok(AclStripOutcome::InheritedOnly) => {
                notes.push("UE4 前置包的拒绝执行继承自上级目录，非本工具写入，未改动".to_string());
            }
            Ok(AclStripOutcome::Missing | AclStripOutcome::Clean) => {}
            Err(e) => errors.push(format!("UE4 前置包权限：{e}")),
        }
    }
    notes
}

pub fn disable_guard() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let (mut state, issue) = load_state();
    let mut removed = 0usize;
    let mut errors = Vec::new();
    let mut kept = Vec::new();
    let mut tool_owned = Vec::new();

    for &name in IFEO_NAMES {
        let cur = read_ifeo(name);
        match classify_disable_ifeo_action(&cur) {
            DisableIfeoAction::ToolOwnedClearStaleOwner => {
                tool_owned.push(name);
                if cur.owner.is_some() {
                    if let Err(e) = delete_ifeo_owner_only(name) {
                        errors.push(format!("{name}：{e}"));
                    }
                }
            }
            DisableIfeoAction::ClearStaleOwnerKeepThirdPartyDebugger => {
                kept.push(name);
                if let Err(e) = delete_ifeo_owner_only(name) {
                    errors.push(format!("{name}：{e}"));
                }
            }
            DisableIfeoAction::KeepThirdParty => {
                kept.push(name);
            }
            DisableIfeoAction::Nothing => {}
            DisableIfeoAction::RemoveOurBlock => {
                let orig = state
                    .ifeo
                    .iter()
                    .find(|r| r.name.eq_ignore_ascii_case(name))
                    .and_then(|r| {
                        r.original
                            .as_deref()
                            .filter(|o| !o.is_empty() && !is_guard_debugger(o))
                            .map(|o| (o, r.original_kind as u32))
                    });
                let res = if cur.is_guard() {
                    if let Some((orig_dbg, orig_kind)) = orig {
                        if orig_kind == REG_SZ || orig_kind == REG_EXPAND_SZ {
                            write_ifeo_debugger(name, Some(orig_dbg), orig_kind, None)
                        } else {
                            write_ifeo_debugger(name, None, REG_SZ, None)
                        }
                    } else {
                        write_ifeo_debugger(name, None, REG_SZ, None)
                    }
                } else {
                    delete_ifeo_owner_only(name)
                };
                match res {
                    Ok(()) => {
                        let after = read_ifeo(name);
                        if after.is_guard() || after.owner.is_some() {
                            errors.push(format!("{name}：移除后复读仍存在拦截或属主标记"));
                        } else {
                            removed += 1;
                        }
                    }
                    Err(e) => errors.push(format!("{name}：{e}")),
                }
            }
        }
    }

    let mut notes = strip_all_ue4_acl_residue(&state, &mut errors);

    if errors.is_empty() {
        state.ifeo.clear();
        state.acls.clear();
        for r in &mut state.legacy_acl_repairs {
            r.completed = true;
        }
        for r in &mut state.legacy_ifeo_repairs {
            r.completed = true;
        }
        if issue.is_empty() {
            if let Err(e) = save_state(&state) {
                errors.push(format!("拦截已移除，防护记录未能更新（{e}）"));
            }
        }
    }
    sync_runtime_guard_enabled_setting();

    if !tool_owned.is_empty() {
        notes.push(format!(
            "另有 {} 项由独立防护工具写入的拦截未删除（{}），如需移除请使用「强制清理拦截」",
            tool_owned.len(),
            tool_owned.join("、")
        ));
    }
    if !kept.is_empty() {
        notes.push(format!("其他程序的 Debugger 未改动：{}", kept.join("、")));
    }
    if !issue.is_empty() {
        notes.push("防护状态文件无法读取，已保留原文件；如需重置请使用「强制清理拦截」".to_string());
    }
    let tail = if notes.is_empty() {
        String::new()
    } else {
        format!("。{}。", notes.join("；"))
    };
    if errors.is_empty() {
        OperationResult::ok(format!(
            "运行库防护已关闭：已清理 {removed} 项本工具拦截{tail}"
        ))
    } else {
        OperationResult::fail(format!(
            "运行库防护关闭未完成：{}{tail}",
            errors.join("；")
        ))
    }
}

pub fn select_guard_mode(mode: i32) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if mode != 0 && mode != 1 {
        return OperationResult::fail("无效的运行库防护范围。");
    }
    let cur = get_guard_status();
    if cur.ifeo_managed_count > 0 {
        return OperationResult::fail("防护开启中，请先关闭防护再选择防护范围。");
    }
    let (mut state, issue) = load_state();
    if !issue.is_empty() {
        return OperationResult::fail(format!(
            "防护状态文件无法读取（{issue}），已保留原文件未覆盖；请先使用「强制清理拦截」重置后再切换范围。"
        ));
    }
    state.mode = Some(mode);
    match save_state(&state) {
        Ok(()) => OperationResult::ok("防护范围已保存，尚未开启防护。"),
        Err(e) => OperationResult::fail(format!("防护范围保存失败：{e}")),
    }
}

/// Decides whether `cleanup_legacy_ifeo` targets an IFEO entry.
/// Matches C# `RuntimeGuardProtection.cs:348-362`:
/// - When `names` is empty, targets ALL 11 `IFEO_NAMES` entries that have any debugger, DeltaNFD owner, or `FOREIGN_OWNER_NAME`.
/// - When `names` is non-empty, targets only explicitly confirmed entries in `names` (validated against `IFEO_NAMES`).
fn should_cleanup_ifeo_entry(name: &str, names: &[String], cur: &IfeoRead) -> bool {
    if !IFEO_NAMES.iter().any(|n| n.eq_ignore_ascii_case(name)) {
        return false;
    }
    let has_anything = cur.has_debugger() || cur.owner.is_some() || cur.foreign_owner;
    if !has_anything {
        return false;
    }
    if names.is_empty() {
        true
    } else {
        names.iter().any(|n| n.eq_ignore_ascii_case(name))
    }
}

pub fn cleanup_legacy_ifeo(names: &[String]) -> OperationResult {
    let entries: Vec<(String, Option<String>)> = names.iter().map(|n| (n.clone(), None)).collect();
    cleanup_legacy_ifeo_entries(&entries)
}

pub fn cleanup_legacy_ifeo_entries(entries: &[(String, Option<String>)]) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let names: Vec<String> = entries.iter().map(|(n, _)| n.clone()).collect();
    let valid_explicit: Vec<&str> = names
        .iter()
        .filter_map(|n| IFEO_NAMES.iter().copied().find(|&x| x.eq_ignore_ascii_case(n)))
        .collect();
    if !names.is_empty() && valid_explicit.is_empty() {
        return OperationResult::fail("未提供有效的运行库 IFEO 清理目标，未修改注册表。");
    }

    let (mut state, issue) = load_state();
    if !issue.is_empty() {
        let path = state_path();
        if has_reparse_point_in_chain(&path) || !path.is_file()
            || std::fs::copy(&path, path.with_extension(format!("{}.damaged", uuid::Uuid::new_v4()))).is_err() {
            return OperationResult::fail("无法保留损坏的防护记录，未清理。");
        }
    }
    let mut cleaned = 0usize;
    let mut errors = Vec::new();
    let mut cleaned_names: Vec<String> = Vec::new();
    let mut cleared_debuggers: Vec<&str> = Vec::new();
    let mut removed_labels: Vec<String> = Vec::new();

    for &name in IFEO_NAMES {
        let cur = read_ifeo(name);
        if !should_cleanup_ifeo_entry(name, &names, &cur) {
            continue;
        }
        if let Some(expected_fp) = entries
            .iter()
            .find(|(n, _)| n.eq_ignore_ascii_case(name))
            .and_then(|(_, fp)| fp.as_deref())
            .map(str::trim)
            .filter(|fp| !fp.is_empty())
        {
            let actual_fp = guard_registry_fingerprint(name, &cur);
            if !actual_fp.eq_ignore_ascii_case(expected_fp) {
                errors.push(format!("{name}：当前状态与确认快照不一致，已跳过清理，请刷新后重试"));
                continue;
            }
        }

        let mut item_err: Option<String> = None;
        if cur.foreign_owner {
            if let Err(e) = delete_ifeo_foreign_owner(name) {
                item_err = Some(e);
            }
        }
        if item_err.is_none() {
            if let Err(e) = write_ifeo_debugger(name, None, REG_SZ, None) {
                item_err = Some(e);
            }
        }
        let succeeded = if let Some(e) = item_err {
            errors.push(format!("{name}：{e}"));
            false
        } else {
            let after = read_ifeo(name);
            if after.has_debugger() || after.owner.is_some() || after.foreign_owner {
                errors.push(format!("{name}：清理后复读仍存在拦截或标记"));
                false
            } else {
                cleaned += 1;
                cleaned_names.push(name.to_string());
                if cur.has_debugger() {
                    cleared_debuggers.push(name);
                    if cur.is_guard() {
                        removed_labels.push(name.to_string());
                    } else {
                        removed_labels.push(format!(
                            "{name}（其他程序：{}）",
                            cur.debugger.as_deref().unwrap_or("")
                        ));
                    }
                }
                true
            }
        };

        if cur.has_debugger() {
            state.legacy_ifeo_repairs.push(GuardLegacyIfeoRepair {
                name: name.to_string(),
                before: GuardRegistrySnapshot {
                    debugger: cur.debugger.clone(),
                    kind: cur.debugger_kind as i32,
                    owner: cur.owner.clone(),
                    foreign_owner: cur.foreign_owner,
                    foreign_marker: cur.foreign_marker.clone(),
                },
                completed: succeeded,
            });
        }
    }

    let mut acl_notes = strip_all_ue4_acl_residue(&state, &mut errors);

    // 1-second rewrite probe matching C# RuntimeGuardProtection.cs:376-384.
    let mut rewritten = Vec::new();
    if !cleared_debuggers.is_empty() {
        std::thread::sleep(std::time::Duration::from_secs(1));
        for &name in &cleared_debuggers {
            if read_ifeo(name).has_debugger() {
                rewritten.push(name);
                if let Some(rec) = state
                    .legacy_ifeo_repairs
                    .iter_mut()
                    .rev()
                    .find(|r| r.name.eq_ignore_ascii_case(name))
                {
                    rec.completed = false;
                }
            }
        }
    }

    state.ifeo.retain(|r| {
        !cleaned_names
            .iter()
            .any(|c| c.eq_ignore_ascii_case(&r.name))
            || rewritten.iter().any(|rw| rw.eq_ignore_ascii_case(&r.name))
    });
    if errors.is_empty() && rewritten.is_empty() && names.is_empty() {
        state.acls.clear();
        for r in &mut state.legacy_acl_repairs {
            r.completed = true;
        }
    }
    if state.legacy_ifeo_repairs.len() > 66 {
        let excess = state.legacy_ifeo_repairs.len() - 66;
        state.legacy_ifeo_repairs.drain(0..excess);
    }
    if let Err(e) = save_state(&state) {
        errors.push(format!("防护记录未能更新（{e}）"));
    } else if !issue.is_empty() {
        acl_notes.push("无法读取的旧防护记录已重置".to_string());
    }
    sync_runtime_guard_enabled_setting();

    if !removed_labels.is_empty() {
        acl_notes.push(format!("已移除：{}", removed_labels.join("、")));
    }
    let tail = if acl_notes.is_empty() {
        String::new()
    } else {
        format!("；{}", acl_notes.join("；"))
    };
    if !rewritten.is_empty() {
        OperationResult::fail(format!(
            "清理后 {} 项拦截又被重新写入（{}），说明仍有防护程序在后台运行。请先退出独立运行库防护工具或其他安全软件的相关功能，再执行一次强制清理。{tail}",
            rewritten.len(),
            rewritten.join("、")
        ))
    } else if errors.is_empty() {
        OperationResult::ok(format!("强制清理完成：已处理 {cleaned} 项安装器拦截。{tail}"))
    } else {
        OperationResult::fail(format!("强制清理部分失败：{}{tail}", errors.join("；")))
    }
}

fn is_path_in_detected_ue4_prereqs(expected: &Path, detected: &[PathBuf]) -> bool {
    let norm_expected = delta_v1_backend_sdk::full_windows_path(expected);
    if norm_expected.is_empty() {
        return false;
    }
    detected.iter().any(|d| {
        let norm_d = delta_v1_backend_sdk::full_windows_path(d);
        !norm_d.is_empty() && norm_d.eq_ignore_ascii_case(&norm_expected)
    })
}

pub fn repair_ue4_acl(expected_path: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let trimmed = expected_path.trim();
    let p = Path::new(trimmed);
    if !p.is_absolute() || trimmed.contains("..") || trimmed.contains('\0') {
        return OperationResult::fail("游戏前置包路径格式无效，未修改权限。");
    }
    if !is_ue4_prereq_path(p) {
        return OperationResult::fail(
            "仅允许修复 UE4PrereqSetup_*.exe 的旧版 ACL，已拒绝执行。",
        );
    }
    let detected = find_ue4_prereq_paths();
    if !is_path_in_detected_ue4_prereqs(p, &detected) {
        return OperationResult::fail(
            "游戏前置包路径已变化或不在已检测的游戏安装目录内，未修改权限，请重新确认。",
        );
    }
    let res = match strip_explicit_everyone_execute_deny(p) {
        Ok(AclStripOutcome::Stripped) => {
            OperationResult::ok("已移除 UE4 前置包上的 Everyone 拒绝执行规则，其余权限保留。")
        }
        Ok(AclStripOutcome::InheritedOnly) => {
            OperationResult::fail("拒绝执行继承自上级目录，非本工具写入，未改动。")
        }
        Ok(AclStripOutcome::Missing) => OperationResult::ok("UE4 前置包已不存在，无需修复。"),
        Ok(AclStripOutcome::Clean) => OperationResult::ok("UE4 前置包没有拒绝执行规则，无需修复。"),
        Err(e) => OperationResult::fail(format!("UE4 前置包权限修复失败：{e}")),
    };
    sync_runtime_guard_enabled_setting();
    res
}

#[cfg(test)]
mod guard_tests {
    use super::*;

    #[test]
    fn guard_state_disk_serializes_marker_and_all_required_fields() {
        let mut st = GuardStateDisk::default();
        st.mode = Some(1);
        st.ifeo.push(GuardIfeoRecord {
            name: "vc_redist.x64.exe".to_string(),
            marker: format!("{OWNER_PREFIX}0123456789abcdef/absent"),
            original: None,
            original_kind: 0,
        });
        let raw = serde_json::to_string(&st).expect("serialize GuardStateDisk");
        let v: Value = serde_json::from_str(&raw).expect("parse json");
        assert_eq!(v["Version"], 1);
        assert_eq!(v["Mode"], 1);
        assert!(v["Acls"].is_array());
        assert!(v["LegacyAclRepairs"].is_array());
        assert!(v["LegacyIfeoRepairs"].is_array());
        let first = &v["Ifeo"][0];
        assert_eq!(first["Name"], "vc_redist.x64.exe");
        assert!(
            first["Marker"]
                .as_str()
                .unwrap()
                .starts_with(OWNER_PREFIX),
            "must serialize Marker (not Owner)"
        );
        assert!(first.get("Owner").is_none(), "must NOT emit Owner key");
        assert!(first.get("Original").is_some());
        assert_eq!(first["OriginalKind"], 0);
        assert!(validate_guard_state_disk(&st).is_ok());
    }

    #[test]
    fn cleanup_legacy_empty_list_cleans_all_11_entries_matching_csharp_contract() {
        let external = IfeoRead {
            debugger: Some(r"C:\Debuggers\cdb.exe".to_string()),
            debugger_kind: REG_SZ,
            owner: None,
            foreign_owner: false,
            foreign_marker: None,
        };
        let foreign_tool = IfeoRead {
            debugger: Some(GUARD_DEBUGGER.to_string()),
            debugger_kind: REG_SZ,
            owner: None,
            foreign_owner: true,
            foreign_marker: Some("hotpatch".to_string()),
        };
        let ours = IfeoRead {
            debugger: Some(GUARD_DEBUGGER.to_string()),
            debugger_kind: REG_SZ,
            owner: Some(format!("{OWNER_PREFIX}abc/absent")),
            foreign_owner: false,
            foreign_marker: None,
        };
        let empty = IfeoRead {
            debugger: None,
            debugger_kind: 0,
            owner: None,
            foreign_owner: false,
            foreign_marker: None,
        };
        // C-06: empty list cleans ALL 11 IFEO_NAMES entries with any debugger, owner, or foreign_owner.
        assert!(should_cleanup_ifeo_entry("vc_redist.x64.exe", &[], &external));
        assert!(should_cleanup_ifeo_entry("vc_redist.x64.exe", &[], &foreign_tool));
        assert!(should_cleanup_ifeo_entry("vc_redist.x64.exe", &[], &ours));
        assert!(!should_cleanup_ifeo_entry("vc_redist.x64.exe", &[], &empty));
        assert!(!should_cleanup_ifeo_entry("notepad.exe", &[], &external));

        // Explicitly named entry targets only that entry.
        let explicit = vec!["vc_redist.x64.exe".to_string()];
        assert!(should_cleanup_ifeo_entry("vc_redist.x64.exe", &explicit, &foreign_tool));
        assert!(!should_cleanup_ifeo_entry("vc_redist.x86.exe", &explicit, &foreign_tool));
    }

    #[test]
    fn guard_registry_fingerprint_matches_csharp_system_text_json_exactly() {
        let val = IfeoRead {
            debugger: Some(r"%windir%\System32\taskkill.exe".to_string()),
            debugger_kind: REG_SZ,
            owner: None,
            foreign_owner: true,
            foreign_marker: Some("HotPatch/1".to_string()),
        };
        let expected_json = r#"{"Name":"vc_redist.x64.exe","Value":{"Debugger":"%windir%\\System32\\taskkill.exe","Kind":1,"Owner":null,"ForeignOwner":true,"ForeignMarker":"HotPatch/1"}}"#;
        let expected_fp = hex_upper(&Sha256::digest(expected_json.as_bytes()));
        assert_eq!(guard_registry_fingerprint("VC_Redist.x64.exe", &val), expected_fp);

        let absent = IfeoRead {
            debugger: None,
            debugger_kind: 0,
            owner: None,
            foreign_owner: false,
            foreign_marker: None,
        };
        let expected_absent = r#"{"Name":"a.exe","Value":{"Debugger":null,"Kind":-1,"Owner":null,"ForeignOwner":false,"ForeignMarker":null}}"#;
        assert_eq!(
            guard_registry_fingerprint("A.exe", &absent),
            hex_upper(&Sha256::digest(expected_absent.as_bytes()))
        );
    }

    #[test]
    fn disable_guard_never_deletes_third_party_debugger_with_stale_owner() {
        let third_party_with_stale_owner = IfeoRead {
            debugger: Some(r"C:\Debuggers\windbg.exe".to_string()),
            debugger_kind: REG_SZ,
            owner: Some(format!("{OWNER_PREFIX}stale/absent")),
            foreign_owner: false,
            foreign_marker: None,
        };
        assert_eq!(
            classify_disable_ifeo_action(&third_party_with_stale_owner),
            DisableIfeoAction::ClearStaleOwnerKeepThirdPartyDebugger
        );
    }

    #[test]
    fn repair_ue4_acl_validates_against_detected_game_roots() {
        let detected = vec![PathBuf::from(r"D:\Games\DeltaForce\Engine\Extras\Redist\en-us\UE4PrereqSetup_x64.exe")];
        assert!(is_path_in_detected_ue4_prereqs(
            Path::new(r"d:\games\deltaforce\Engine\Extras\Redist\en-us\UE4PrereqSetup_x64.exe"),
            &detected
        ));
        assert!(!is_path_in_detected_ue4_prereqs(
            Path::new(r"C:\Temp\UE4PrereqSetup_x64.exe"),
            &detected
        ));
    }

    #[test]
    fn settings_ue4_discovery_reads_game_install_roots_and_override() {
        let tmp = std::env::temp_dir().join(format!("deltanfd-ue4-test-{}", uuid::Uuid::new_v4().simple()));
        let game_root = tmp.join("DeltaForce(2001918)");
        let exe_dir = game_root.join("DeltaForce").join("Binaries").join("Win64");
        let prereq_dir = game_root
            .join("DeltaForce")
            .join("Engine")
            .join("Extras")
            .join("Redist")
            .join("en-us");
        std::fs::create_dir_all(&exe_dir).unwrap();
        std::fs::create_dir_all(&prereq_dir).unwrap();
        std::fs::write(exe_dir.join("DeltaForceClient-Win64-Shipping.exe"), b"MZ").unwrap();
        let prereq = prereq_dir.join("UE4PrereqSetup_x64.exe");
        std::fs::write(&prereq, b"MZ").unwrap();

        let settings = json!({
            "GameInstallRoots": [game_root.to_string_lossy()],
            "GameRootOverride": ""
        });
        let mut roots = Vec::new();
        collect_game_roots_from_settings(&settings, &mut roots);
        assert_eq!(roots.len(), 1);
        let found = find_ue4_prereq_paths_in_roots(&roots);
        assert_eq!(found, vec![prereq]);

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn installation_review_supports_clean_review_and_restart_checkpoint_lifecycle() {
        let tmp = std::env::temp_dir().join(format!("deltanfd-rev-test-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir_all(&tmp).unwrap();
        let dead = |_: i32, _: i64| Ok(false);

        // 1) No active record -> repair-review is immediately available!
        let (avail, cp_avail, _, _, _) =
            build_installation_review_scopes_in(&tmp, false, Some("11111111-1111-1111-1111-111111111111"), &dead, true);
        assert!(avail, "repair-review must be available when no active record exists");
        assert!(!cp_avail);

        // 2) Untracked prepared record without BootId -> repair-review blocked, restart checkpoint available!
        let act_id = "22222222-2222-2222-2222-222222222222";
        let active_path = tmp.join("runtime-repair-active.json");
        std::fs::write(
            &active_path,
            serde_json::to_vec(&json!({
                "Id": act_id,
                "Stage": "prepared",
                "Pid": 0,
                "StartTicks": 0,
                "Executable": r"C:\Windows\System32\msiexec.exe",
                "OwnerPid": 999999,
                "OwnerStartTicks": 639000000000000000i64,
                "CreatedUtc": "2026-12-17T00:00:00Z",
                "BootId": Value::Null
            }))
            .unwrap(),
        )
        .unwrap();
        let boot1 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        let boot2 = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        let (avail, cp_avail, _, _, _) =
            build_installation_review_scopes_in(&tmp, false, Some(boot1), &dead, true);
        assert!(!avail, "untracked activity before restart must not be archivable yet");
        assert!(cp_avail, "restart checkpoint must be available for untracked activity without BootId");

        // 3) Create restart checkpoint on boot1 -> still blocked on boot1, becomes available on boot2!
        let fp = review_fingerprint_in(&tmp).unwrap();
        prepare_restart_checkpoint_in(&tmp, false, &fp, Some(boot1), &dead).unwrap();
        let (avail_same_boot, cp_same_boot, _, _, _) =
            build_installation_review_scopes_in(&tmp, false, Some(boot1), &dead, true);
        assert!(!avail_same_boot);
        assert!(!cp_same_boot);

        let (avail_after_reboot, _, _, _, _) =
            build_installation_review_scopes_in(&tmp, false, Some(boot2), &dead, true);
        assert!(avail_after_reboot, "after boot identity changes, repair-review must become available");

        // 4) Archive ended record on boot2 -> active file moved to runtime-repair-history
        let (err, ended) = inspect_pending_in(&tmp, false, true, Some(&fp), Some(boot2), &dead);
        assert!(err.is_none());
        assert!(ended);
        assert!(!active_path.exists());
        assert!(tmp
            .join("runtime-repair-history")
            .join(format!("{act_id}-ended-unknown.json"))
            .is_file());

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn native_ue4_acl_inspect_and_strip_removes_explicit_everyone_execute_deny() {
        let tmp = std::env::temp_dir().join(format!("deltanfd-acl-test-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir_all(&tmp).unwrap();
        let file = tmp.join("UE4PrereqSetup_x64.exe");
        std::fs::write(&file, b"MZ").unwrap();

        // Initially clean
        assert_eq!(inspect_everyone_execute_deny(&file).unwrap(), Ue4AclCheck::Clean);

        // Apply explicit Everyone Deny Execute ACE via SDDL (keep current user/admins/SYSTEM full access)
        let sddl_w = to_wide("D:(D;;FX;;;WD)(A;;FA;;;BA)(A;;FA;;;SY)(A;;FA;;;AU)");
        let mut sd: *mut c_void = std::ptr::null_mut();
        assert_ne!(
            unsafe {
                ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl_w.as_ptr(),
                    SDDL_REVISION_1,
                    &mut sd,
                    std::ptr::null_mut(),
                )
            },
            0
        );
        let mut present = 0i32;
        let mut defaulted = 0i32;
        let mut dacl: *mut c_void = std::ptr::null_mut();
        assert_ne!(
            unsafe { GetSecurityDescriptorDacl(sd, &mut present, &mut dacl, &mut defaulted) },
            0
        );
        let mut path_w = to_wide(&file.to_string_lossy());
        let rc = unsafe {
            SetNamedSecurityInfoW(
                path_w.as_mut_ptr(),
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                dacl,
                std::ptr::null_mut(),
            )
        };
        unsafe { LocalFree(sd) };
        assert_eq!(rc, ERROR_SUCCESS);

        assert_eq!(
            inspect_everyone_execute_deny(&file).unwrap(),
            Ue4AclCheck::ExplicitDeny
        );
        assert_eq!(
            strip_explicit_everyone_execute_deny(&file).unwrap(),
            AclStripOutcome::Stripped
        );
        assert_eq!(
            inspect_everyone_execute_deny(&file).unwrap(),
            Ue4AclCheck::Clean
        );

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn boot_identity_reads_valid_guid_on_windows() {
        assert_eq!(std::mem::size_of::<BootEnvironmentInfo>(), 32);
        let id = read_boot_identity().expect("NtQuerySystemInformation(0x5A) should return valid boot GUID");
        assert!(is_valid_guid_d(&id), "boot id should be valid D-format GUID: {id}");
    }
}
