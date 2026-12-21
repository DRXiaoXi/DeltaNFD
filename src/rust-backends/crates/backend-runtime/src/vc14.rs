use crate::guard::{
    has_pending_installation_review, installer_busy, is_elevated, read_boot_identity,
    repair_blocker, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{
    app_data_root, current_process_start_utc_ticks, ensure_admin_only_directory,
    has_reparse_point_in_chain, verify_authenticode_signer, BackendCommandContext, OperationResult,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_FILE_NOT_FOUND, ERROR_SUCCESS, FILETIME, HANDLE,
    INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteKeyW, RegDeleteValueW, RegEnumKeyExW, RegEnumValueW,
    RegOpenKeyExW, RegQueryInfoKeyW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER,
    HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_32KEY, KEY_WOW64_64KEY, KEY_WRITE, REG_BINARY,
    REG_DWORD, REG_EXPAND_SZ, REG_MULTI_SZ, REG_QWORD, REG_SZ,
};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;
const MOVEFILE_DELAY_UNTIL_REBOOT: u32 = 0x4;
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;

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

/// Known Burn bundle GUIDs per baseline & architecture (matches `Vc14BaselineInfo.cs`).
const ALL_BASELINE_BUNDLES: &[(i32, &str, &str)] = &[
    (0, "x64", "{804e7d66-ccc2-4c12-84ba-476da31d103d}"),
    (0, "x86", "{e7802eac-3305-4da0-9378-e55d1ed05518}"),
    (1, "x64", "{d8bbe9f9-7c5b-42c6-b715-9ee898a2e515}"),
    (1, "x86", "{0b5169e3-39da-4313-808e-1f9c0407f3bf}"),
    (2, "x64", "{0e3bb569-69d6-4c34-bff9-c2f81db5e5f0}"),
    (2, "x86", "{9a6ce18d-11c0-4452-aa35-9f2b8437c686}"),
    (3, "x64", "{be2c4202-8de2-4274-95c7-ef71b2bfdcad}"),
    (3, "x86", "{a88f8d56-9d66-4c09-a714-3c6d83981361}"),
];

const ALLOWED_UNINSTALL_VALUES: &[&str] = &[
    "DisplayName",
    "DisplayVersion",
    "DisplayIcon",
    "Version",
    "Publisher",
    "InstallDate",
    "UninstallString",
    "QuietUninstallString",
    "ModifyPath",
    "RepairPath",
    "InstallLocation",
    "InstallSource",
    "HelpLink",
    "URLInfoAbout",
    "URLUpdateInfo",
    "NoModify",
    "NoRepair",
    "NoRemove",
    "BundleCachePath",
    "BundleVersion",
    "ParentKeyName",
    "WindowsInstaller",
    "SystemComponent",
    "EstimatedSize",
    "Comments",
    "Contact",
    "Language",
    // MSI-specific extra allowed values from Vc14ResidueCleanup.MsiValueNames
    "AuthorizedCDFPrefix",
    "Readme",
    "Size",
    "VersionMajor",
    "VersionMinor",
    "HelpTelephone",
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
    fn MsiEnumProductsExW(
        product_code: *const u16,
        user_sid: *const u16,
        context: u32,
        index: u32,
        installed_product_code: *mut u16,
        installed_context: *mut u32,
        sid_buf: *mut u16,
        cch_sid_buf: *mut u32,
    ) -> u32;
    fn MsiOpenDatabaseW(db_path: *const u16, persist: usize, handle: *mut u32) -> u32;
    fn MsiDatabaseOpenViewW(db: u32, query: *const u16, view: *mut u32) -> u32;
    fn MsiViewExecute(view: u32, record: u32) -> u32;
    fn MsiViewFetch(view: u32, record: *mut u32) -> u32;
    fn MsiRecordGetStringW(record: u32, field: u32, buf: *mut u16, len: *mut u32) -> u32;
    fn MsiCloseHandle(handle: u32) -> u32;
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
}

const TOKEN_ADJUST_PRIVILEGES: u32 = 0x0020;
const TOKEN_QUERY: u32 = 0x0008;
const SE_PRIVILEGE_ENABLED: u32 = 0x0002;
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
const INHERIT_ONLY_ACE: u8 = 0x08;
const GENERIC_ALL: u32 = 0x1000_0000;
const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
const FILE_READ_DATA: u32 = 0x0000_0001;
const FILE_WRITE_DATA: u32 = 0x0000_0002;
const FILE_APPEND_DATA: u32 = 0x0000_0004;
const FILE_READ_EA: u32 = 0x0000_0008;
const FILE_WRITE_EA: u32 = 0x0000_0010;
const FILE_READ_ATTRIBUTES: u32 = 0x0000_0080;
const FILE_WRITE_ATTRIBUTES: u32 = 0x0000_0100;
const READ_CONTROL: u32 = 0x0002_0000;
const FILE_READ_REQUIRED: u32 = FILE_READ_DATA | FILE_READ_EA | FILE_READ_ATTRIBUTES | READ_CONTROL;
const FILE_WRITE_REQUIRED: u32 =
    FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES;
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

#[link(name = "advapi32")]
extern "system" {
    fn OpenProcessToken(
        process_handle: HANDLE,
        desired_access: u32,
        token_handle: *mut HANDLE,
    ) -> i32;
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
    fn ConvertStringSidToSidW(string_sid: *const u16, sid: *mut *mut c_void) -> i32;
    fn ConvertSidToStringSidW(sid: *const c_void, string_sid: *mut *mut u16) -> i32;
    fn ConvertSecurityDescriptorToStringSecurityDescriptorW(
        sd: *const c_void,
        requested_string_sd_revision: u32,
        security_information: u32,
        string_sd: *mut *mut u16,
        string_sd_len: *mut u32,
    ) -> i32;
    fn ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string_sd: *const u16,
        string_sd_revision: u32,
        sd: *mut *mut c_void,
        sd_size: *mut u32,
    ) -> i32;
    fn GetSecurityDescriptorDacl(
        sd: *const c_void,
        dacl_present: *mut i32,
        dacl: *mut *mut c_void,
        dacl_defaulted: *mut i32,
    ) -> i32;
    fn GetSecurityDescriptorControl(
        sd: *const c_void,
        control: *mut u16,
        revision: *mut u32,
    ) -> i32;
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
    fn GetAclInformation(
        p_acl: *const c_void,
        p_acl_information: *mut c_void,
        n_acl_information_length: u32,
        dw_acl_information_class: u32,
    ) -> i32;
    fn GetAce(p_acl: *const c_void, dw_ace_index: u32, p_ace: *mut *mut c_void) -> i32;
    fn InitializeAcl(p_acl: *mut c_void, n_acl_length: u32, dw_acl_revision: u32) -> i32;
    fn RegDeleteKeyExW(hkey: HKEY, subkey: *const u16, sam_desired: u32, reserved: u32) -> u32;
}

fn enable_privilege(name: &str) -> bool {
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe {
        OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
            &mut token,
        )
    } == 0
    {
        return false;
    }
    let name_w = to_wide(name);
    let mut luid = Luid {
        low_part: 0,
        high_part: 0,
    };
    let ok = if unsafe { LookupPrivilegeValueW(std::ptr::null(), name_w.as_ptr(), &mut luid) } != 0
    {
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
                && GetLastError() == ERROR_SUCCESS
        }
    } else {
        false
    };
    unsafe {
        CloseHandle(token);
    }
    ok
}

fn from_wide_ptr(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    unsafe {
        while *ptr.add(len) != 0 && len < 8192 {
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

#[derive(Debug, Clone)]
struct FileAclSnapshot {
    owner_sid: String,
    group_sid: String,
    sddl: String,
    dacl_protected: bool,
    users_can_read: bool,
    admins_can_write: bool,
}

fn is_broad_read_sid(sid: &str) -> bool {
    sid.eq_ignore_ascii_case("S-1-5-32-545") // BUILTIN\Users
        || sid.eq_ignore_ascii_case("S-1-1-0") // Everyone
        || sid.eq_ignore_ascii_case("S-1-5-11") // Authenticated Users
}

/// Inspects Owner, Group, and DACL of `path` matching `Vc14ForceReplaceAcl.Inspect`:
/// - `users_can_read`: Users/Everyone/Authenticated Users have Allow Read and no Deny ReadData
/// - `admins_can_write`: BUILTIN\Administrators (`S-1-5-32-544`) has Allow Write and no Deny WriteData
fn inspect_file_acl(path: &Path) -> Result<FileAclSnapshot, String> {
    let path_w = to_wide(&path.to_string_lossy());
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let mut group_sid: *mut c_void = std::ptr::null_mut();
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let sec_bits =
        OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
    let rc = unsafe {
        GetNamedSecurityInfoW(
            path_w.as_ptr(),
            SE_FILE_OBJECT,
            sec_bits,
            &mut owner_sid,
            &mut group_sid,
            &mut dacl,
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc != ERROR_SUCCESS || sd.is_null() {
        return Err(format!("无法读取文件 ACL（Win32 {rc}）"));
    }
    let res = (|| -> Result<FileAclSnapshot, String> {
        let owner_str = sid_to_string(owner_sid).unwrap_or_default();
        let group_str = sid_to_string(group_sid).unwrap_or_default();

        let mut control = 0u16;
        let mut rev = 0u32;
        let _ = unsafe { GetSecurityDescriptorControl(sd, &mut control, &mut rev) };
        let dacl_protected = (control & SE_DACL_PROTECTED) != 0;

        let mut sddl_ptr: *mut u16 = std::ptr::null_mut();
        let sddl = if unsafe {
            ConvertSecurityDescriptorToStringSecurityDescriptorW(
                sd,
                SDDL_REVISION_1,
                sec_bits,
                &mut sddl_ptr,
                std::ptr::null_mut(),
            )
        } != 0
            && !sddl_ptr.is_null()
        {
            let s = from_wide_ptr(sddl_ptr);
            unsafe {
                LocalFree(sddl_ptr as *mut c_void);
            }
            s
        } else {
            String::new()
        };

        let mut users_allow_read = false;
        let mut users_deny_read = false;
        let mut admins_allow_write = false;
        let mut admins_deny_write = false;

        if dacl.is_null() {
            // Null DACL grants full access to everyone.
            users_allow_read = true;
            admins_allow_write = true;
        } else {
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
                return Err("读取 ACL 条目数失败。".to_string());
            }
            for i in 0..info.ace_count {
                let mut ace_ptr: *mut c_void = std::ptr::null_mut();
                if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                    continue;
                }
                let header = unsafe { &*(ace_ptr as *const AceHeader) };
                if (header.ace_flags & INHERIT_ONLY_ACE) != 0 {
                    continue;
                }
                if header.ace_type != ACCESS_ALLOWED_ACE_TYPE
                    && header.ace_type != ACCESS_DENIED_ACE_TYPE
                {
                    continue;
                }
                let ace = unsafe { &*(ace_ptr as *const AccessAcePrefix) };
                let sid_ptr = &ace.sid_start as *const u32 as *const c_void;
                let Some(sid_str) = sid_to_string(sid_ptr) else {
                    continue;
                };
                let allow = header.ace_type == ACCESS_ALLOWED_ACE_TYPE;
                if is_broad_read_sid(&sid_str) {
                    if allow
                        && ((ace.mask & FILE_READ_REQUIRED) == FILE_READ_REQUIRED
                            || (ace.mask & (GENERIC_READ | GENERIC_ALL)) != 0)
                    {
                        users_allow_read = true;
                    } else if !allow
                        && (ace.mask & (FILE_READ_DATA | GENERIC_READ | GENERIC_ALL)) != 0
                    {
                        users_deny_read = true;
                    }
                }
                if sid_str.eq_ignore_ascii_case("S-1-5-32-544") {
                    if allow
                        && ((ace.mask & FILE_WRITE_REQUIRED) == FILE_WRITE_REQUIRED
                            || (ace.mask & (GENERIC_WRITE | GENERIC_ALL)) != 0)
                    {
                        admins_allow_write = true;
                    } else if !allow
                        && (ace.mask & (FILE_WRITE_DATA | GENERIC_WRITE | GENERIC_ALL)) != 0
                    {
                        admins_deny_write = true;
                    }
                }
            }
        }

        Ok(FileAclSnapshot {
            owner_sid: owner_str,
            group_sid: group_str,
            sddl,
            dacl_protected,
            users_can_read: users_allow_read && !users_deny_read,
            admins_can_write: admins_allow_write && !admins_deny_write,
        })
    })();
    unsafe {
        LocalFree(sd);
    }
    res
}

fn apply_dacl_from_sddl(path: &Path, sddl: &str) -> Result<(), String> {
    if sddl.is_empty() {
        return Err("缺少原 ACL 快照。".to_string());
    }
    let sddl_w = to_wide(sddl);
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
        return Err("解析 SDDL 失败。".to_string());
    }
    let mut control = 0u16;
    let mut rev = 0u32;
    let _ = unsafe { GetSecurityDescriptorControl(sd, &mut control, &mut rev) };
    let protected = (control & SE_DACL_PROTECTED) != 0;
    let mut present = 0i32;
    let mut defaulted = 0i32;
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let got = unsafe { GetSecurityDescriptorDacl(sd, &mut present, &mut dacl, &mut defaulted) };
    if got == 0 || present == 0 || dacl.is_null() {
        unsafe {
            LocalFree(sd);
        }
        return Err("SDDL 缺少 DACL。".to_string());
    }
    let mut path_w = to_wide(&path.to_string_lossy());
    let flags = DACL_SECURITY_INFORMATION
        | if protected {
            PROTECTED_DACL_SECURITY_INFORMATION
        } else {
            UNPROTECTED_DACL_SECURITY_INFORMATION
        };
    let rc = unsafe {
        SetNamedSecurityInfoW(
            path_w.as_mut_ptr(),
            SE_FILE_OBJECT,
            flags,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            dacl,
            std::ptr::null_mut(),
        )
    };
    unsafe {
        LocalFree(sd);
    }
    if rc == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 DACL 失败（Win32 {rc}）"))
    }
}

/// Resets file DACL to inherit from parent directory (equivalent to `SetAccessRuleProtection(false, false)` / `icacls /reset`),
/// falling back to safe default system-DLL ACL if inheritance still leaves Users unable to read.
fn reset_file_dacl_inherited(path: &Path) -> Result<(), String> {
    let mut empty_acl = [0u8; 64];
    if unsafe {
        InitializeAcl(
            empty_acl.as_mut_ptr() as *mut c_void,
            empty_acl.len() as u32,
            ACL_REVISION,
        )
    } == 0
    {
        return Err("初始化继承 DACL 失败。".to_string());
    }
    let mut path_w = to_wide(&path.to_string_lossy());
    let rc = unsafe {
        SetNamedSecurityInfoW(
            path_w.as_mut_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION | UNPROTECTED_DACL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            empty_acl.as_mut_ptr() as *mut c_void,
            std::ptr::null_mut(),
        )
    };
    if rc == ERROR_SUCCESS {
        if inspect_file_acl(path).map(|a| a.users_can_read).unwrap_or(false) {
            return Ok(());
        }
    }
    // Safe fallback ACL matching Vc14ForceReplaceAcl.ApplySafeAcl
    let safe_sddl = "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)(A;;0x1200a9;;;S-1-15-2-1)(A;;0x1200a9;;;S-1-15-2-2)(A;;FA;;;S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464)";
    apply_dacl_from_sddl(path, safe_sddl)?;
    if inspect_file_acl(path).map(|a| a.users_can_read).unwrap_or(false) {
        Ok(())
    } else {
        Err("权限重置后普通用户仍无法读取该文件。".to_string())
    }
}

/// Temporary TrustedInstaller ownership & DACL takeover guard with explicit error-propagating `restore()`.
struct FileOwnershipGuard {
    path: PathBuf,
    path_w: Vec<u16>,
    orig_sd: *mut c_void,
    orig_owner: *mut c_void,
    orig_dacl: *mut c_void,
    orig_dacl_protected: bool,
    taken: bool,
    restored: bool,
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
                path: path.to_path_buf(),
                path_w,
                orig_sd: std::ptr::null_mut(),
                orig_owner: std::ptr::null_mut(),
                orig_dacl: std::ptr::null_mut(),
                orig_dacl_protected: false,
                taken: false,
                restored: true,
            };
        }

        let mut control = 0u16;
        let mut rev = 0u32;
        let _ = unsafe { GetSecurityDescriptorControl(orig_sd, &mut control, &mut rev) };
        let orig_dacl_protected = (control & SE_DACL_PROTECTED) != 0;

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
            path: path.to_path_buf(),
            path_w,
            orig_sd,
            orig_owner,
            orig_dacl,
            orig_dacl_protected,
            taken,
            restored: !taken,
        }
    }

    /// Explicitly restores original DACL (unless `keep_current_dacl` is true) and original owner,
    /// propagating ANY Win32 restore error so callers NEVER silently lose ownership/ACL integrity!
    fn restore(&mut self, keep_current_dacl: bool) -> Result<(), String> {
        if !self.taken || self.restored {
            return Ok(());
        }
        self.restored = true;
        let _ = enable_privilege("SeRestorePrivilege");
        let _ = enable_privilege("SeTakeOwnershipPrivilege");

        let mut errs = Vec::new();
        if !keep_current_dacl {
            let dacl_flags = DACL_SECURITY_INFORMATION
                | if self.orig_dacl_protected {
                    PROTECTED_DACL_SECURITY_INFORMATION
                } else {
                    UNPROTECTED_DACL_SECURITY_INFORMATION
                };
            let rc_dacl = unsafe {
                SetNamedSecurityInfoW(
                    self.path_w.as_mut_ptr(),
                    SE_FILE_OBJECT,
                    dacl_flags,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    self.orig_dacl,
                    std::ptr::null_mut(),
                )
            };
            if rc_dacl != ERROR_SUCCESS {
                errs.push(format!("恢复原 DACL 失败（Win32 {rc_dacl}）"));
            }
        }
        let rc_owner = unsafe {
            SetNamedSecurityInfoW(
                self.path_w.as_mut_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION,
                self.orig_owner,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if rc_owner != ERROR_SUCCESS {
            errs.push(format!("恢复原属主失败（Win32 {rc_owner}）"));
        }
        if !errs.is_empty() {
            return Err(format!("{}：{}", self.path.display(), errs.join("；")));
        }
        Ok(())
    }
}

impl Drop for FileOwnershipGuard {
    fn drop(&mut self) {
        if self.taken && !self.restored {
            let _ = self.restore(false);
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

fn read_process_start_utc_ticks(pid: u32) -> i64 {
    if pid == 0 {
        return 0;
    }
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return 0;
    }
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut z = creation;
    let ok = unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } != 0;
    unsafe {
        CloseHandle(h);
    }
    if !ok {
        return 0;
    }
    let ft = ((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64);
    (ft as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS)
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
    let mut parts = v.trim().split('.');
    let a = parts.next()?.parse().ok()?;
    let b = parts.next().unwrap_or("0").parse().ok()?;
    let c = parts.next().unwrap_or("0").parse().ok()?;
    let d = parts.next().unwrap_or("0").parse().ok()?;
    Some((a, b, c, d))
}

fn same_version(a: &str, b: &str) -> bool {
    match (parse_ver4(a), parse_ver4(b)) {
        (Some(x), Some(y)) => x == y,
        _ => false,
    }
}

fn is_trusted_microsoft_binary(path: &Path) -> bool {
    verify_authenticode_signer(path)
        .map(|s| s.to_ascii_lowercase().contains("microsoft"))
        .unwrap_or(false)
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
        for anc in exe.ancestors().skip(1).take(6) {
            let candidate = anc.join("Assets");
            if candidate.is_dir() {
                return candidate;
            }
        }
    }
    PathBuf::from("Assets")
}

fn runtime_asset_cache_root() -> PathBuf {
    if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        return app_data_root().join("RuntimeAssets");
    }
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let trimmed = local.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("DeltaNFD").join("RuntimeAssets");
        }
    }
    app_data_root().join("RuntimeAssets")
}

fn pinned_vc14_baseline_spec(baseline: i32, arch: &str) -> Option<(u64, &'static str)> {
    match (baseline, arch.to_ascii_lowercase().as_str()) {
        (1, "x64") => Some((
            25_635_768,
            "CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B",
        )),
        (1, "x86") => Some((
            13_953_392,
            "0C09F2611660441084CE0DF425C51C11E147E6447963C3690F97E0B25C55ED64",
        )),
        (3, "x64") => Some((
            18_863_624,
            "9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9",
        )),
        (3, "x86") => Some((
            6_919_464,
            "7B0117E6E20E9E349029C000A8A2715A52CF37C15B6BB697B2908E8BC7066CDF",
        )),
        _ => None,
    }
}

fn admin_stage_base_dir() -> PathBuf {
    if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        return app_data_root().join("RuntimeStage");
    }
    let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(pd).join("DeltaNFD Runtime Stage")
}

/// Copies an installer into an Admin-only protected staging directory BEFORE verifying its exact
/// byte length and SHA-256 hash on the staged copy, eliminating user-cache LPE/TOCTOU.
fn stage_verified_installer(
    src: &Path,
    expected_bytes: u64,
    expected_sha256: &str,
    staged_name: &str,
) -> Result<(PathBuf, PathBuf), String> {
    if has_reparse_point_in_chain(src) {
        return Err(format!("安装源路径包含符号链接或目录联接：{}", src.display()));
    }
    if !src.is_file() {
        return Err(format!("缺少安装载荷文件：{}", src.display()));
    }
    let base = admin_stage_base_dir();
    if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        std::fs::create_dir_all(&base).map_err(|e| format!("创建暂存目录失败：{e}"))?;
    } else {
        ensure_admin_only_directory(&base)?;
    }
    let stage_dir = base.join(format!("run-{}", uuid::Uuid::new_v4().simple()));
    if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        std::fs::create_dir_all(&stage_dir).map_err(|e| format!("创建任务暂存目录失败：{e}"))?;
    } else {
        ensure_admin_only_directory(&stage_dir)?;
    }
    let staged_file = stage_dir.join(staged_name);
    if let Err(e) = std::fs::copy(src, &staged_file) {
        let _ = std::fs::remove_dir_all(&stage_dir);
        return Err(format!("复制安装包到受保护暂存区失败：{e}"));
    }
    let meta = match std::fs::metadata(&staged_file) {
        Ok(m) => m,
        Err(e) => {
            let _ = std::fs::remove_dir_all(&stage_dir);
            return Err(format!("读取暂存安装包信息失败：{e}"));
        }
    };
    let actual_sha = match sha256_file(&staged_file) {
        Ok(h) => h,
        Err(e) => {
            let _ = std::fs::remove_dir_all(&stage_dir);
            return Err(format!("计算暂存安装包哈希失败：{e}"));
        }
    };
    if meta.len() != expected_bytes || !actual_sha.eq_ignore_ascii_case(expected_sha256) {
        let _ = std::fs::remove_dir_all(&stage_dir);
        return Err(format!(
            "安装包完整性校验未通过（{}：大小 {} / 期望 {}），已拒绝高权限执行。",
            staged_name,
            meta.len(),
            expected_bytes
        ));
    }
    Ok((stage_dir, staged_file))
}

/// Runs an installer/uninstaller process while recording `runtime-repair-active.json` (and archiving
/// to `runtime-repair-history` on exit) so interrupted runs integrate cleanly with `repair-review`.
fn run_tracked_installer_process(
    ctx: &BackendCommandContext,
    exe: &Path,
    args: &[&str],
    work_dir: Option<&Path>,
) -> Result<Option<i32>, String> {
    let root = app_data_root();
    let _ = std::fs::create_dir_all(&root);
    let active_path = root.join("runtime-repair-active.json");
    let id = uuid::Uuid::new_v4().hyphenated().to_string();
    let owner_pid = std::process::id() as i32;
    let owner_ticks = current_process_start_utc_ticks()?;
    let boot_id = read_boot_identity();
    let exe_str = if exe.is_absolute() {
        exe.to_string_lossy().into_owned()
    } else {
        let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
        PathBuf::from(win)
            .join("System32")
            .join(exe)
            .to_string_lossy()
            .into_owned()
    };

    if ctx.is_cancelled() { return Err("操作已取消。".into()); }
    if let Some(reason) = has_pending_installation_review() { return Err(reason); }
    let write_record = |stage: &str, pid: i32, ticks: i64| -> Result<(), String> {
        let rec = json!({
            "Id": id,
            "Stage": stage,
            "Pid": pid,
            "StartTicks": ticks,
            "Executable": exe_str,
            "OwnerPid": owner_pid,
            "OwnerStartTicks": owner_ticks,
            "CreatedUtc": utc_now_iso(),
            "BootId": boot_id,
        });
        let tmp = active_path.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
        let data = serde_json::to_vec_pretty(&rec).map_err(|e| e.to_string())?;
        std::fs::write(&tmp, data).map_err(|e| format!("安装跟踪记录写入失败：{e}"))?;
        let src = to_wide(&tmp.to_string_lossy());
        let dest = to_wide(&active_path.to_string_lossy());
        let flags = if stage == "prepared" { 0 } else { MOVEFILE_REPLACE_EXISTING };
        if unsafe { MoveFileExW(src.as_ptr(), dest.as_ptr(), flags) } == 0 {
            let err = std::io::Error::last_os_error();
            let _ = std::fs::remove_file(&tmp);
            return Err(format!("安装记录提交失败：{err}"));
        }
        Ok(())
    };

    write_record("prepared", 0, 0)?;
    let mut cmd = Command::new(&exe_str);
    cmd.args(args)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW);
    if let Some(wd) = work_dir {
        cmd.current_dir(wd);
    }
    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => {
            let history = root.join("runtime-repair-history");
            let _ = std::fs::create_dir_all(&history);
            let _ = std::fs::rename(&active_path, history.join(format!("{id}-launch-failed.json")));
            return Err(format!("启动 {} 失败：{e}", exe.display()));
        }
    };
    let pid = child.id();
    let ticks = read_process_start_utc_ticks(pid);
    write_record("running", pid as i32, ticks)?;

    let start = Instant::now();
    let status = loop {
        if let Some(status) = child.try_wait().map_err(|e| format!("等待安装器退出失败：{e}"))? {
            break status;
        }
        if ctx.is_cancelled() {
            return Err("已取消后续操作，当前安装器尚未退出，保留记录待核对。".into());
        }
        if start.elapsed() >= Duration::from_secs(900) {
            return Err("安装器超过 15 分钟未退出，已停止后续操作，未强行终止安装器，请核对维护记录。".into());
        }
        std::thread::sleep(Duration::from_millis(200));
    };
    let code = status.code();
    let settle = Instant::now();
    while installer_busy() {
        if ctx.is_cancelled() || settle.elapsed() >= Duration::from_secs(30) {
            return Err("安装进程已退出，但安装事务仍忙，保留记录待核对。".into());
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    {
        let history = root.join("runtime-repair-history");
        let _ = std::fs::create_dir_all(&history);
        let suffix = code
            .map(|c| format!("exit-{c}"))
            .unwrap_or_else(|| "exit-unknown".to_string());
        std::fs::rename(&active_path, history.join(format!("{id}-{suffix}.json")))
            .map_err(|e| format!("安装记录归档失败：{e}"))?;
    }
    Ok(code)
}

/// Scans raw bytes for valid Microsoft Cabinet (`MSCF`) slices (used to extract payloads directly
/// from official WiX Burn `vc_redist.*.exe` bundles without extra downloads or external tools).
pub fn find_embedded_cab_ranges(bytes: &[u8]) -> Vec<(usize, usize)> {
    let mut ranges = Vec::new();
    let mut i = 0usize;
    while i + 36 <= bytes.len() {
        if &bytes[i..i + 8] == b"MSCF\0\0\0\0" {
            let cb_cab =
                u32::from_le_bytes([bytes[i + 8], bytes[i + 9], bytes[i + 10], bytes[i + 11]])
                    as usize;
            let coff_files = u32::from_le_bytes([
                bytes[i + 16],
                bytes[i + 17],
                bytes[i + 18],
                bytes[i + 19],
            ]) as usize;
            let ver_minor = bytes[i + 24];
            let ver_major = bytes[i + 25];
            let c_folders = u16::from_le_bytes([bytes[i + 26], bytes[i + 27]]);
            let c_files = u16::from_le_bytes([bytes[i + 28], bytes[i + 29]]);
            if cb_cab >= 36
                && cb_cab <= bytes.len() - i
                && coff_files >= 36
                && coff_files < cb_cab
                && ver_minor == 3
                && ver_major == 1
                && c_folders > 0
                && c_files > 0
            {
                ranges.push((i, i + cb_cab));
                i += cb_cab;
                continue;
            }
        }
        i += 1;
    }
    ranges
}

fn expand_cab_file(cab_path: &Path, out_dir: &Path) -> Result<(), String> {
    std::fs::create_dir_all(out_dir).map_err(|e| format!("创建 CAB 解包目录失败：{e}"))?;
    let st = Command::new("expand.exe")
        .args([
            cab_path.to_string_lossy().as_ref(),
            "-F:*",
            out_dir.to_string_lossy().as_ref(),
        ])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .status()
        .map_err(|e| format!("启动 expand.exe 失败：{e}"))?;
    if st.success() {
        Ok(())
    } else {
        Err(format!("expand.exe 解包失败（退出码 {:?}）", st.code()))
    }
}

/// Only DLL payloads are eligible for the Force Replace index (supports both loose `*.dll` and
/// Microsoft CAB-extracted `*.dll_amd64` / `*.dll_x86` / `*.dll_x64` filenames).
/// NEVER indexes raw `.cab`, `.msi`, `.exe`, or metadata files!
fn is_indexable_dll_payload(path: &Path) -> bool {
    let Some(name) = path.file_name().and_then(|s| s.to_str()) else {
        return false;
    };
    let lower = name.to_ascii_lowercase();
    lower.ends_with(".dll")
        || lower.ends_with(".dll_amd64")
        || lower.ends_with(".dll_x86")
        || lower.ends_with(".dll_x64")
}

/// Recursively discovers ALL `.cab` files under `dir` (including nested `packages\vcRuntime*\cab1.cab`),
/// skipping reparse points.
fn discover_cab_files_recursive(dir: &Path, out: &mut Vec<PathBuf>) {
    if !dir.is_dir() || has_reparse_point_in_chain(dir) {
        return;
    }
    let Ok(rd) = std::fs::read_dir(dir) else {
        return;
    };
    let mut entries: Vec<PathBuf> = rd.flatten().map(|e| e.path()).collect();
    entries.sort();
    for p in entries {
        if has_reparse_point_in_chain(&p) {
            continue;
        }
        if p.is_dir() {
            discover_cab_files_recursive(&p, out);
        } else if p.is_file()
            && p.extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("cab"))
        {
            out.push(p);
        }
    }
}

fn index_dir_by_size_and_sha(dir: &Path, out: &mut HashMap<(u64, String), PathBuf>) {
    let Ok(rd) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if has_reparse_point_in_chain(&p) {
            continue;
        }
        if p.is_dir() {
            index_dir_by_size_and_sha(&p, out);
        } else if p.is_file() && is_indexable_dll_payload(&p) {
            if let (Ok(meta), Ok(sha)) = (std::fs::metadata(&p), sha256_file(&p)) {
                out.entry((meta.len(), sha.to_ascii_uppercase()))
                    .or_insert(p);
            }
        }
    }
}

fn has_missing_catalog_dlls(
    entries: &[ForceReplacePayloadEntry],
    arch: &str,
    index: &HashMap<(u64, String), PathBuf>,
) -> bool {
    entries
        .iter()
        .filter(|e| e.architecture.eq_ignore_ascii_case(arch))
        .any(|e| !index.contains_key(&(e.bytes, e.sha256.to_ascii_uppercase())))
}

fn extract_vc_redist_payloads(
    exe_path: &Path,
    expected_bytes: u64,
    expected_sha: &str,
    work_dir: &Path,
    arch_tag: &str,
) -> Result<HashMap<(u64, String), PathBuf>, String> {
    let bytes = std::fs::read(exe_path).map_err(|e| format!("读取 {arch_tag} 原包失败：{e}"))?;
    if bytes.len() as u64 != expected_bytes {
        return Err(format!("{arch_tag} 原包字节大小不匹配。"));
    }
    let sha = sha256_bytes(&bytes);
    if !sha.eq_ignore_ascii_case(expected_sha) {
        return Err(format!("{arch_tag} 原包 SHA-256 校验未通过。"));
    }
    let ranges = find_embedded_cab_ranges(&bytes);
    if ranges.is_empty() {
        return Err(format!("{arch_tag} 原包未包含可解包的内嵌 CAB 载荷。"));
    }
    let outer_root = work_dir.join(format!("burn-{arch_tag}"));
    std::fs::create_dir_all(&outer_root).map_err(|e| e.to_string())?;
    let mut index = HashMap::new();
    for (idx, (start, end)) in ranges.into_iter().enumerate() {
        let cab_file = outer_root.join(format!("outer-{idx}.cab"));
        std::fs::write(&cab_file, &bytes[start..end]).map_err(|e| e.to_string())?;
        let exp_dir = outer_root.join(format!("outer-{idx}"));
        if expand_cab_file(&cab_file, &exp_dir).is_err() {
            continue;
        }
        // Inspect extracted files: any embedded MSCF cabinet (e.g. a0/a1 = cab1.cab) is expanded too!
        if let Ok(rd) = std::fs::read_dir(&exp_dir) {
            for (sub_idx, entry) in rd.flatten().enumerate() {
                let p = entry.path();
                if !p.is_file() {
                    continue;
                }
                let mut hdr = [0u8; 8];
                let is_cab = std::fs::File::open(&p)
                    .and_then(|mut f| std::io::Read::read_exact(&mut f, &mut hdr))
                    .map(|()| &hdr == b"MSCF\0\0\0\0")
                    .unwrap_or(false);
                if is_cab {
                    let inner_dir = outer_root.join(format!("inner-{idx}-{sub_idx}"));
                    let _ = expand_cab_file(&p, &inner_dir);
                    index_dir_by_size_and_sha(&inner_dir, &mut index);
                }
            }
        }
        index_dir_by_size_and_sha(&exp_dir, &mut index);
    }
    Ok(index)
}

fn dir_has_entries(path: &Path) -> bool {
    std::fs::read_dir(path)
        .ok()
        .and_then(|mut it| it.next())
        .is_some()
}

/// Resolves a runtime asset directory with content validation so a partial/corrupt bundled directory
/// falls back cleanly to the downloaded cache directory!
fn resolve_runtime_asset_dir_validated<F>(
    bundled_root: &Path,
    cache_root: &Path,
    folder: &str,
    is_valid: F,
) -> PathBuf
where
    F: Fn(&Path) -> bool,
{
    let bundled = bundled_root.join(folder);
    if bundled.is_dir() && !has_reparse_point_in_chain(&bundled) && is_valid(&bundled) {
        return bundled;
    }
    let cached = cache_root.join(folder);
    if cached.is_dir() && !has_reparse_point_in_chain(&cached) && is_valid(&cached) {
        return cached;
    }
    if dir_has_entries(&cached) && !has_reparse_point_in_chain(&cached) {
        return cached;
    }
    bundled
}

fn is_valid_directx_dir(dir: &Path, catalog: &NonCppCatalog) -> bool {
    for f in &catalog.files {
        if f.os_managed {
            continue;
        }
        let p = dir.join(&f.architecture).join(&f.name);
        if has_reparse_point_in_chain(&p)
            || !p.is_file()
            || std::fs::metadata(&p)
                .map(|m| m.len() != f.length)
                .unwrap_or(true)
        {
            return false;
        }
    }
    // Length check passed for all 182 non-OS files; confirm SHA-256 too so corrupted files fall back.
    for f in &catalog.files {
        if f.os_managed {
            continue;
        }
        let p = dir.join(&f.architecture).join(&f.name);
        if !sha256_file(&p)
            .map(|h| h.eq_ignore_ascii_case(&f.sha256))
            .unwrap_or(false)
        {
            return false;
        }
    }
    true
}

fn is_valid_official_cpp_dir(dir: &Path, packages: &[OfficialCppPackage]) -> bool {
    for pkg in packages {
        let mut all_ok = true;
        let mut exe_ok = false;
        for f in &pkg.files {
            let full = dir.join(f.path.replace('/', "\\"));
            let ok = !has_reparse_point_in_chain(&full)
                && std::fs::metadata(&full)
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
            }
        }
        if !all_ok && !exe_ok {
            return false;
        }
    }
    true
}

fn is_valid_file_repair_dir(dir: &Path) -> bool {
    for arch in ["x64", "x86"] {
        let sub = dir.join(arch);
        if !sub.is_dir() || has_reparse_point_in_chain(&sub) {
            return false;
        }
        let mut cabs = Vec::new();
        discover_cab_files_recursive(&sub, &mut cabs);
        if !cabs.is_empty() {
            continue;
        }
        let mut loose = HashMap::new();
        index_dir_by_size_and_sha(&sub, &mut loose);
        if loose.is_empty() {
            return false;
        }
    }
    true
}

fn resolve_directx_asset_dir(catalog: &NonCppCatalog) -> PathBuf {
    resolve_runtime_asset_dir_validated(
        &assets_root(),
        &runtime_asset_cache_root(),
        "DirectXRepair",
        |d| is_valid_directx_dir(d, catalog),
    )
}

fn resolve_official_cpp_asset_dir(packages: &[OfficialCppPackage]) -> PathBuf {
    resolve_runtime_asset_dir_validated(
        &assets_root(),
        &runtime_asset_cache_root(),
        "RuntimeCppOfficial",
        |d| is_valid_official_cpp_dir(d, packages),
    )
}

fn resolve_file_repair_asset_dir(suffix: &str) -> PathBuf {
    resolve_runtime_asset_dir_validated(
        &assets_root(),
        &runtime_asset_cache_root(),
        &format!("Vc14FileRepair{suffix}"),
        is_valid_file_repair_dir,
    )
}

fn resolve_baseline_exe_in(
    bundled_root: &Path,
    cache_root: &Path,
    baseline: i32,
    arch: &str,
) -> Option<(PathBuf, u64, &'static str)> {
    let (_, _, _, suffix) = baseline_info(baseline);
    let (exp_bytes, exp_sha) = pinned_vc14_baseline_spec(baseline, arch)?;
    let fname = if arch.eq_ignore_ascii_case("x64") {
        "vc_redist.x64.exe"
    } else {
        "vc_redist.x86.exe"
    };
    let folder = format!("Vc14Baseline{suffix}");
    for base in [bundled_root.join(&folder), cache_root.join(&folder)] {
        let p = base.join(fname);
        if p.is_file()
            && !has_reparse_point_in_chain(&p)
            && std::fs::metadata(&p)
                .map(|m| m.len() == exp_bytes)
                .unwrap_or(false)
            && sha256_file(&p)
                .map(|h| h.eq_ignore_ascii_case(exp_sha))
                .unwrap_or(false)
        {
            return Some((p, exp_bytes, exp_sha));
        }
    }
    None
}

fn resolve_baseline_exe(baseline: i32, arch: &str) -> Option<(PathBuf, u64, &'static str)> {
    resolve_baseline_exe_in(&assets_root(), &runtime_asset_cache_root(), baseline, arch)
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

fn baseline_bundle_id(baseline: i32, arch: &str) -> Option<&'static str> {
    ALL_BASELINE_BUNDLES
        .iter()
        .find(|&&(b, a, _)| b == baseline && a.eq_ignore_ascii_case(arch))
        .map(|&(_, _, id)| id)
}

fn is_any_baseline_bundle_id(key: &str) -> Option<(i32, &'static str)> {
    ALL_BASELINE_BUNDLES
        .iter()
        .find(|&&(_, _, id)| id.eq_ignore_ascii_case(key))
        .map(|&(b, a, _)| (b, a))
}

fn msi_get_prop(product_code: &str, prop: &str) -> Option<String> {
    let code_w = to_wide(product_code);
    let prop_w = to_wide(prop);
    let mut len = 0u32;
    let st = unsafe {
        MsiGetProductInfoW(
            code_w.as_ptr(),
            prop_w.as_ptr(),
            std::ptr::null_mut(),
            &mut len,
        )
    };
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

fn msi_read_db_property(msi_path: &str, prop: &str) -> Option<String> {
    if msi_path.is_empty() || !Path::new(msi_path).is_file() {
        return None;
    }
    let path_w = to_wide(msi_path);
    let mut db = 0u32;
    if unsafe { MsiOpenDatabaseW(path_w.as_ptr(), 0, &mut db) } != 0 || db == 0 {
        return None;
    }
    let query = format!("SELECT `Value` FROM `Property` WHERE `Property`='{prop}'");
    let query_w = to_wide(&query);
    let mut view = 0u32;
    let mut rec = 0u32;
    let mut out = None;
    if unsafe { MsiDatabaseOpenViewW(db, query_w.as_ptr(), &mut view) } == 0
        && unsafe { MsiViewExecute(view, 0) } == 0
        && unsafe { MsiViewFetch(view, &mut rec) } == 0
    {
        let mut buf = vec![0u16; 4096];
        let mut len = buf.len() as u32;
        if unsafe { MsiRecordGetStringW(rec, 1, buf.as_mut_ptr(), &mut len) } == 0 {
            out = Some(String::from_utf16_lossy(&buf[..len as usize]));
        }
    }
    unsafe {
        if rec != 0 {
            MsiCloseHandle(rec);
        }
        if view != 0 {
            MsiCloseHandle(view);
        }
        MsiCloseHandle(db);
    }
    out
}

fn read_reg_string(hkey: HKEY, name: &str) -> Option<String> {
    let w = to_wide(name);
    let mut ty = 0u32;
    let mut sz = 0u32;
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            std::ptr::null_mut(),
            &mut sz,
        )
    } != ERROR_SUCCESS
        || (ty != REG_SZ && ty != REG_EXPAND_SZ)
        || sz == 0
    {
        return None;
    }
    let mut buf = vec![0u8; sz as usize];
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            buf.as_mut_ptr(),
            &mut sz,
        )
    } != ERROR_SUCCESS
    {
        return None;
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Some(String::from_utf16_lossy(&u16s[..end]))
}

fn read_reg_dword(hkey: HKEY, name: &str) -> Option<u32> {
    let w = to_wide(name);
    let mut ty = 0u32;
    let mut val = 0u32;
    let mut sz = 4u32;
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            &mut val as *mut u32 as *mut u8,
            &mut sz,
        )
    } == ERROR_SUCCESS
        && ty == REG_DWORD
        && sz == 4
    {
        Some(val)
    } else {
        None
    }
}

fn registration_version_from_key(hkey: HKEY) -> String {
    if let Some(dv) = read_reg_string(hkey, "DisplayVersion") {
        if !dv.trim().is_empty() {
            return dv;
        }
    }
    if let Some(bv) = read_reg_string(hkey, "BundleVersion") {
        if !bv.trim().is_empty() {
            return bv;
        }
    }
    if let Some(v) = read_reg_dword(hkey, "Version") {
        if v > 0 {
            let maj = (v >> 24) & 0xFF;
            let min = (v >> 16) & 0xFF;
            let bld = (v >> 8) & 0xFF;
            let rev = v & 0xFF;
            return format!("{maj}.{min}.{bld}.{rev}");
        }
    }
    String::new()
}

fn is_braced_non_empty_guid(s: &str) -> bool {
    if s.len() != 38 || !s.starts_with('{') || !s.ends_with('}') {
        return false;
    }
    let Ok(u) = uuid::Uuid::parse_str(&s[1..37]) else {
        return false;
    };
    !u.is_nil()
}

fn is_appx_vc_package(name: &str) -> bool {
    let low = name.to_ascii_lowercase();
    low.starts_with("visual c++ library crt ") && low.contains(" appx ") && low.ends_with(" package")
}

fn is_vc14_relevant(name: &str, version: &str) -> bool {
    let low = name.to_ascii_lowercase();
    if !low.contains("visual c++") || low.contains("debug") {
        return false;
    }
    if low.contains("visual c++ v14") {
        return true;
    }
    parse_ver4(version).is_some_and(|(maj, _, _, _)| maj == 14)
}

fn infer_arch_from_name(name: &str) -> &'static str {
    let low = name.to_ascii_lowercase();
    if low.contains("arm64") {
        return "arm64";
    }
    // Word-boundary check for x64
    let bytes = low.as_bytes();
    let mut i = 0usize;
    while i + 3 <= bytes.len() {
        if &bytes[i..i + 3] == b"x64" {
            let before_ok = i == 0 || !bytes[i - 1].is_ascii_alphanumeric();
            let after_ok = i + 3 == bytes.len() || !bytes[i + 3].is_ascii_alphanumeric();
            if before_ok && after_ok {
                return "x64";
            }
        }
        i += 1;
    }
    "x86"
}

fn classify_vc14_severity(name: &str, version: &str) -> i32 {
    let low = name.to_ascii_lowercase();
    let parsed = parse_ver4(version);
    if low.contains("visual c++ v14")
        || matches!(parsed, Some((14, 50..=52, _, _)))
    {
        return 3; // Evaluation
    }
    if matches!(parsed, Some((14, 44, _, _))) {
        return 0; // Normal
    }
    1 // Warning
}

const UNINSTALL_VIEWS: &[(&str, HKEY, &str, u32)] = &[
    ("LocalMachine", HKEY_LOCAL_MACHINE, "Registry64", KEY_WOW64_64KEY),
    ("LocalMachine", HKEY_LOCAL_MACHINE, "Registry32", KEY_WOW64_32KEY),
    ("CurrentUser", HKEY_CURRENT_USER, "Registry64", KEY_WOW64_64KEY),
    ("CurrentUser", HKEY_CURRENT_USER, "Registry32", KEY_WOW64_32KEY),
];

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

/// Scans ALL VC14 UpgradeCode families (fixed 4 + dynamic MSI discovery across all 4 registry views
/// for 2026 / newer UpgradeCode families) plus Burn wrappers & Appx notices.
pub fn scan_vc14() -> Vc14Scan {
    const LIMITATIONS: &str = "仅作诊断，不代表 MSI 身份已核验或登记可删除。所有用户枚举不包含其他用户的非托管仅通告产品；空结果不能证明全机不存在。未改变用户身份，也未启用 Installer 服务。";
    let mut products = Vec::new();
    let mut notices: Vec<Vc14Notice> = Vec::new();
    let mut issues = Vec::new();
    let mut diagnostics = Vec::new();
    let mut truncated = false;
    let mut seen = HashSet::new();

    // 1) Fixed 4 VC14 UpgradeCode families
    for &(arch, role, upgrade) in VC14_FAMILIES {
        let up_w = to_wide(upgrade);
        let mut idx = 0u32;
        loop {
            let mut prod_buf = [0u16; 64];
            let st =
                unsafe { MsiEnumRelatedProductsW(up_w.as_ptr(), 0, idx, prod_buf.as_mut_ptr()) };
            if st != 0 {
                break;
            }
            idx += 1;
            let end = prod_buf
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(prod_buf.len());
            let code = String::from_utf16_lossy(&prod_buf[..end]);
            if code.is_empty() || !seen.insert(code.to_ascii_uppercase()) {
                continue;
            }
            let code_w = to_wide(&code);
            let state = unsafe { MsiQueryProductStateW(code_w.as_ptr()) };
            let name = msi_get_prop(&code, "InstalledProductName").unwrap_or_default();
            let version = msi_get_prop(&code, "VersionString").unwrap_or_default();
            let publisher = msi_get_prop(&code, "Publisher").unwrap_or_default();
            if state != 5
                || name.is_empty()
                || version.is_empty()
                || !publisher.eq_ignore_ascii_case("Microsoft Corporation")
            {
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
                        "capturedUtc": utc_now_iso(),
                        "contexts": [],
                        "summary": summary,
                        "limitations": LIMITATIONS,
                        "sources": [format!("{arch}/{role}/{upgrade}")],
                        "observedStateCodes": [state]
                    }));
                } else {
                    truncated = true;
                }
                issues.push(format!("产品安装状态未确认：{code}；{summary}"));
                continue;
            }
            let sev = classify_vc14_severity(&name, &version);
            notices.push(Vc14Notice {
                name: name.clone(),
                version: version.clone(),
                architecture: arch.to_string(),
                severity: sev,
                detail: "已核对 MSI 身份；此颜色为兼容性规则，不等于 DLL 损坏或已验证掉帧。".to_string(),
            });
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

    // 2) Dynamic MSI discovery across HKLM/HKCU 64/32 Uninstall views (catches 2026 / newer UpgradeCodes!)
    let uninstall_w = to_wide(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
    for &(hive_name, hbase, view_name, flag) in UNINSTALL_VIEWS {
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hbase, uninstall_w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            if unsafe {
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
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let key_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            if !is_braced_non_empty_guid(&key_name) || seen.contains(&key_name.to_ascii_uppercase())
            {
                continue;
            }
            let sub_w = to_wide(&key_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let disp_name = read_reg_string(hsub, "DisplayName").unwrap_or_default();
            let reg_ver = registration_version_from_key(hsub);
            let win_inst = read_reg_dword(hsub, "WindowsInstaller");
            unsafe {
                RegCloseKey(hsub);
            }
            if !is_vc14_relevant(&disp_name, &reg_ver)
                || is_appx_vc_package(&disp_name)
                || win_inst != Some(1)
            {
                continue;
            }
            let code_w = to_wide(&key_name);
            let state = unsafe { MsiQueryProductStateW(code_w.as_ptr()) };
            if state == -1 {
                // Absent MSI product -> handled by orphan registration survey, not installed product.
                continue;
            }
            if state != 5 {
                let (st_name, st_meaning) = msi_state_info(state);
                let summary = format!(
                    "动态 MSI 登记状态未确认：{key_name}（{hive_name}/{view_name}），MSI 状态={state}/{st_name}（{st_meaning}）。"
                );
                issues.push(summary.clone());
                if diagnostics.len() < 32 {
                    diagnostics.push(json!({
                        "productCode": key_name.to_ascii_uppercase(),
                        "stateCode": state,
                        "stateName": st_name,
                        "stateMeaning": st_meaning,
                        "capturedUtc": utc_now_iso(),
                        "contexts": [],
                        "summary": summary,
                        "limitations": LIMITATIONS,
                        "sources": [format!("动态登记 {hive_name}/{view_name}/{key_name}")],
                        "observedStateCodes": [state]
                    }));
                } else {
                    truncated = true;
                }
                continue;
            }
            let inst_name = msi_get_prop(&key_name, "InstalledProductName").unwrap_or_default();
            let inst_ver = msi_get_prop(&key_name, "VersionString").unwrap_or_default();
            let inst_pub = msi_get_prop(&key_name, "Publisher").unwrap_or_default();
            let local_pkg = msi_get_prop(&key_name, "LocalPackage").unwrap_or_default();
            if !inst_pub.eq_ignore_ascii_case("Microsoft Corporation")
                || !parse_ver4(&inst_ver).is_some_and(|(m, _, _, _)| m == 14)
            {
                continue;
            }
            let upgrade = msi_read_db_property(&local_pkg, "UpgradeCode")
                .unwrap_or_else(|| "dynamic".to_string());
            let arch = infer_arch_from_name(&inst_name);
            let role = if inst_name.to_ascii_lowercase().contains(" additional ") {
                "Additional"
            } else {
                "Minimum"
            };
            if seen.insert(key_name.to_ascii_uppercase()) {
                let sev = classify_vc14_severity(&inst_name, &inst_ver);
                notices.push(Vc14Notice {
                    name: inst_name.clone(),
                    version: inst_ver.clone(),
                    architecture: arch.to_string(),
                    severity: sev,
                    detail: format!(
                        "已核对 MSI 身份（动态发现家族：{upgrade}）；此颜色为兼容性规则，不等于 DLL 损坏或已验证掉帧。"
                    ),
                });
                products.push(Vc14Entry {
                    code: key_name.to_ascii_uppercase(),
                    name: inst_name,
                    version: inst_ver,
                    architecture: arch.to_string(),
                    role: role.to_string(),
                    upgrade_code: upgrade,
                });
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }

    // 3) Burn wrapper & ARP notices across all 4 Uninstall views
    let mut notice_keys: HashSet<String> = notices
        .iter()
        .map(|n| format!("{}|{}|{}", n.name, n.version, n.architecture))
        .collect();
    for &(_, hbase, _, flag) in UNINSTALL_VIEWS {
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hbase, uninstall_w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            if unsafe {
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
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let key_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let sub_w = to_wide(&key_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let disp_name = read_reg_string(hsub, "DisplayName").unwrap_or_default();
            let reg_ver = registration_version_from_key(hsub);
            unsafe {
                RegCloseKey(hsub);
            }
            if !is_vc14_relevant(&disp_name, &reg_ver) {
                continue;
            }
            if products
                .iter()
                .any(|p| p.name.eq_ignore_ascii_case(&disp_name))
            {
                continue;
            }
            let arch = infer_arch_from_name(&disp_name);
            let nkey = format!("{disp_name}|{reg_ver}|{arch}");
            if !notice_keys.insert(nkey) {
                continue;
            }
            if is_appx_vc_package(&disp_name) {
                notices.push(Vc14Notice {
                    name: disp_name,
                    version: reg_ver,
                    architecture: arch.to_string(),
                    severity: 0,
                    detail: "系统组件包，由 Windows 管理；不属于 Win32 可再发行运行库，不参与版本判定或卸载。".to_string(),
                });
                continue;
            }
            let associated = products
                .iter()
                .any(|p| p.architecture == arch && same_version(&p.version, &reg_ver));
            let base_sev = classify_vc14_severity(&disp_name, &reg_ver);
            let sev = if associated {
                if base_sev == 3 { 3 } else { 0 }
            } else {
                1
            };
            notices.push(Vc14Notice {
                name: disp_name,
                version: reg_ver,
                architecture: arch.to_string(),
                severity: sev,
                detail: if associated {
                    "同版本安装包装登记；不作为单独卸载对象。".to_string()
                } else {
                    "安装登记；当前关联组件未确认，可能是残留。可用“仅清理失效登记”核验 MSI 显示项；不会据此猜测卸载产品码。".to_string()
                },
            });
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }

    products.sort_by(|a, b| a.code.cmp(&b.code));
    Vc14Scan {
        products,
        notices,
        issues,
        msi_state_diagnostics: diagnostics,
        msi_state_diagnostics_truncated: truncated,
    }
}

// ---------------- P0-14: Stale/Orphaned VC14 MSI Registration Cleanup (mode == 3) ----------------

#[derive(Debug, Clone, PartialEq, Eq)]
struct Vc14MsiRegistrationInfo {
    hive_name: String,
    view_name: String,
    key_name: String,
    name: String,
    version: String,
    publisher: String,
    windows_installer: Option<u32>,
    uninstall: String,
    quiet_uninstall: String,
    simple_shape: bool,
    values_fingerprint: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct Vc14ResidueItem {
    hive_name: String,
    view_name: String,
    key_name: String,
    name: String,
    version: String,
    kind: String, // "msi-orphan" or "keep"
    detail: String,
    registration_fingerprint: String,
}

/// Parses `^Microsoft Visual C++ (2015|2017|2019|2022|2026|v14) (X64|X86) (Minimum|Additional) Runtime - (14\.\d+\.\d+(?:\.\d+)?)$`
/// Returns `Some((arch_lower, role, version_str))`.
fn parse_vc14_msi_candidate_name(name: &str) -> Option<(&'static str, &'static str, &str)> {
    let prefix = "microsoft visual c++ ";
    let low = name.to_ascii_lowercase();
    if !low.starts_with(prefix) {
        return None;
    }
    let rest = &name[prefix.len()..];
    let (year, rest) = rest.split_once(' ')?;
    if !matches!(
        year.to_ascii_lowercase().as_str(),
        "2015" | "2017" | "2019" | "2022" | "2026" | "v14"
    ) {
        return None;
    }
    let (arch_raw, rest) = rest.split_once(' ')?;
    let arch = if arch_raw.eq_ignore_ascii_case("x64") {
        "x64"
    } else if arch_raw.eq_ignore_ascii_case("x86") {
        "x86"
    } else {
        return None;
    };
    let (role_raw, rest) = rest.split_once(' ')?;
    let role = if role_raw.eq_ignore_ascii_case("minimum") {
        "Minimum"
    } else if role_raw.eq_ignore_ascii_case("additional") {
        "Additional"
    } else {
        return None;
    };
    let rest_low = rest.to_ascii_lowercase();
    if !rest_low.starts_with("runtime - ") {
        return None;
    }
    let ver = &rest["runtime - ".len()..];
    let parts: Vec<&str> = ver.split('.').collect();
    if !(parts.len() == 3 || parts.len() == 4)
        || parts[0] != "14"
        || !parts.iter().all(|p| !p.is_empty() && p.chars().all(|c| c.is_ascii_digit()))
    {
        return None;
    }
    Some((arch, role, ver))
}

fn split_uninstall_command(cmd: &str) -> (&str, &str) {
    let t = cmd.trim();
    if t.is_empty() {
        return ("", "");
    }
    if let Some(rest) = t.strip_prefix('"') {
        if let Some(close) = rest.find('"') {
            return (rest[..close].trim(), rest[close + 1..].trim());
        }
    }
    let low = t.to_ascii_lowercase();
    if let Some(pos) = low.find(".exe") {
        return (t[..pos + 4].trim(), t[pos + 4..].trim());
    }
    if let Some(sp) = t.find(' ') {
        (t[..sp].trim(), t[sp + 1..].trim())
    } else {
        (t, "")
    }
}

fn msi_uninstall_cmd_matches(command: &str, expected_product_code: &str) -> bool {
    let (exe, args) = split_uninstall_command(command);
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let sys_msiexec = format!(r"{win}\System32\msiexec.exe");
    let exe_ok = exe.eq_ignore_ascii_case("msiexec.exe") || exe.eq_ignore_ascii_case(&sys_msiexec);
    if !exe_ok {
        return false;
    }
    let tokens: Vec<&str> = args.split_whitespace().collect();
    if tokens.is_empty() {
        return false;
    }
    let (code_tok, rest) = if tokens[0].eq_ignore_ascii_case("/x")
        || tokens[0].eq_ignore_ascii_case("/i")
    {
        if tokens.len() < 2 {
            return false;
        }
        (tokens[1], &tokens[2..])
    } else if let Some((prefix, rest_code)) = tokens[0]
        .get(..2)
        .and_then(|p| tokens[0].get(2..).map(|r| (p, r)))
    {
        if (prefix.eq_ignore_ascii_case("/x") || prefix.eq_ignore_ascii_case("/i"))
            && !rest_code.is_empty()
        {
            (rest_code, &tokens[1..])
        } else {
            return false;
        }
    } else {
        return false;
    };
    if !is_braced_non_empty_guid(code_tok) || !code_tok.eq_ignore_ascii_case(expected_product_code) {
        return false;
    }
    rest.iter().all(|flag| {
        flag.eq_ignore_ascii_case("/qn")
            || flag.eq_ignore_ascii_case("/quiet")
            || flag.eq_ignore_ascii_case("/norestart")
    })
}

fn evaluate_msi_absence(product_state: i32, ctx_results: &[u32; 3]) -> (bool, String) {
    if product_state == -1 && ctx_results.iter().all(|&r| r == 259 || r == 1605) {
        (
            true,
            "Machine / all-user installed / current-user advertised contexts absent".to_string(),
        )
    } else {
        (
            false,
            format!(
                "产品状态={product_state}；安装上下文查询={},{},{}",
                ctx_results[0], ctx_results[1], ctx_results[2]
            ),
        )
    }
}

fn read_msi_absence(code: &str) -> (bool, String) {
    if !is_braced_non_empty_guid(code) {
        return (false, "产品码无效。".to_string());
    }
    let code_w = to_wide(code);
    let state = unsafe { MsiQueryProductStateW(code_w.as_ptr()) };
    let query_ctx = |sid: Option<&str>, ctx: u32| -> u32 {
        let sid_w = sid.map(to_wide);
        let sid_ptr = sid_w.as_ref().map(|v| v.as_ptr()).unwrap_or(std::ptr::null());
        let mut prod_buf = [0u16; 40];
        let mut out_ctx = 0u32;
        unsafe {
            MsiEnumProductsExW(
                code_w.as_ptr(),
                sid_ptr,
                ctx,
                0,
                prod_buf.as_mut_ptr(),
                &mut out_ctx,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        }
    };
    let results = [
        query_ctx(None, 4),            // MSIINSTALLCONTEXT_MACHINE
        query_ctx(Some("S-1-1-0"), 3), // all-user installed
        query_ctx(None, 3),            // current-user managed/unmanaged
    ];
    evaluate_msi_absence(state, &results)
}

fn read_reg_key_values_and_shape(hkey: HKEY) -> (bool, String, Vec<Value>) {
    let mut subkeys = 0u32;
    let mut val_count = 0u32;
    if unsafe {
        RegQueryInfoKeyW(
            hkey,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut subkeys,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut val_count,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    } != ERROR_SUCCESS
    {
        return (false, String::new(), Vec::new());
    }
    let mut simple = subkeys == 0;
    let mut entries: Vec<(String, u32, Value)> = Vec::new();
    for idx in 0..val_count {
        let mut name_buf = [0u16; 256];
        let mut name_len = name_buf.len() as u32;
        let mut ty = 0u32;
        let mut data_len = 0u32;
        let st = unsafe {
            RegEnumValueW(
                hkey,
                idx,
                name_buf.as_mut_ptr(),
                &mut name_len,
                std::ptr::null_mut(),
                &mut ty,
                std::ptr::null_mut(),
                &mut data_len,
            )
        };
        if st != ERROR_SUCCESS {
            simple = false;
            continue;
        }
        let vname = String::from_utf16_lossy(&name_buf[..name_len as usize]);
        if !ALLOWED_UNINSTALL_VALUES
            .iter()
            .any(|a| a.eq_ignore_ascii_case(&vname))
        {
            simple = false;
        }
        if data_len > 16384 {
            simple = false;
            continue;
        }
        let mut data = vec![0u8; data_len as usize];
        let mut nlen2 = name_buf.len() as u32;
        let mut dlen2 = data_len;
        if unsafe {
            RegEnumValueW(
                hkey,
                idx,
                name_buf.as_mut_ptr(),
                &mut nlen2,
                std::ptr::null_mut(),
                &mut ty,
                data.as_mut_ptr(),
                &mut dlen2,
            )
        } != ERROR_SUCCESS
        {
            simple = false;
            continue;
        }
        let json_val = match ty {
            REG_SZ | REG_EXPAND_SZ => {
                let u16s: Vec<u16> = data
                    .chunks_exact(2)
                    .map(|c| u16::from_le_bytes([c[0], c[1]]))
                    .collect();
                let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
                let s = String::from_utf16_lossy(&u16s[..end]);
                if s.len() > 8192 {
                    simple = false;
                }
                Value::String(s)
            }
            REG_DWORD if data.len() == 4 => {
                Value::Number(u32::from_le_bytes([data[0], data[1], data[2], data[3]]).into())
            }
            REG_QWORD if data.len() == 8 => Value::Number(
                u64::from_le_bytes([
                    data[0], data[1], data[2], data[3], data[4], data[5], data[6], data[7],
                ])
                .into(),
            ),
            REG_BINARY | REG_MULTI_SZ => {
                if data.len() > 8192 {
                    simple = false;
                }
                Value::String(hex_upper(&data))
            }
            _ => {
                simple = false;
                Value::String(hex_upper(&data))
            }
        };
        entries.push((vname, ty, json_val));
    }
    entries.sort_by(|a, b| a.0.to_ascii_lowercase().cmp(&b.0.to_ascii_lowercase()));
    let backup_vals: Vec<Value> = entries
        .into_iter()
        .map(|(n, ty, v)| json!({ "Name": n, "Kind": ty, "Value": v }))
        .collect();
    let fp = if simple {
        sha256_bytes(serde_json::to_vec(&backup_vals).unwrap_or_default().as_slice())
    } else {
        String::new()
    };
    (simple, fp, backup_vals)
}

/// Pure, unit-testable classifier mirroring `Vc14MsiOrphans.Describe`:
/// NEVER classifies a healthy installed VC14 MSI product (in `scan.products` or non-absent) as `"msi-orphan"`!
fn classify_vc14_msi_orphan<F>(
    r: &Vc14MsiRegistrationInfo,
    scan: &Vc14Scan,
    absence_fn: &F,
) -> Option<Vc14ResidueItem>
where
    F: Fn(&str) -> (bool, String),
{
    let (_, _, name_ver) = parse_vc14_msi_candidate_name(&r.name)?;
    let make = |kind: &str, detail: String| Vc14ResidueItem {
        hive_name: r.hive_name.clone(),
        view_name: r.view_name.clone(),
        key_name: r.key_name.clone(),
        name: r.name.clone(),
        version: r.version.clone(),
        kind: kind.to_string(),
        detail,
        registration_fingerprint: r.values_fingerprint.clone(),
    };
    if !scan.issues.is_empty() {
        return Some(make(
            "keep",
            "检测未完成，不能证明 MSI 显示登记已失效。".to_string(),
        ));
    }
    let valid_fp = r.values_fingerprint.len() == 64
        && r.values_fingerprint.chars().all(|c| c.is_ascii_hexdigit());
    if !is_braced_non_empty_guid(&r.key_name)
        || !(r.hive_name == "LocalMachine" || r.hive_name == "CurrentUser")
        || !(r.view_name == "Registry32" || r.view_name == "Registry64")
        || r.windows_installer != Some(1)
        || !r.publisher.eq_ignore_ascii_case("Microsoft Corporation")
        || !same_version(name_ver, &r.version)
        || !r.simple_shape
        || !valid_fp
    {
        return Some(make(
            "keep",
            "MSI 显示登记的产品码、微软发布者、版本或键值形状未确认，保留。".to_string(),
        ));
    }
    if scan
        .products
        .iter()
        .any(|p| p.code.eq_ignore_ascii_case(&r.key_name))
    {
        return Some(make("keep", "MSI 产品仍安装，保留显示登记。".to_string()));
    }
    if !msi_uninstall_cmd_matches(&r.uninstall, &r.key_name)
        || (!r.quiet_uninstall.is_empty()
            && !msi_uninstall_cmd_matches(&r.quiet_uninstall, &r.key_name))
    {
        return Some(make(
            "keep",
            "MSI 命令与登记产品码不一致或包含未知参数，保留。".to_string(),
        ));
    }
    let (confirmed_absent, detail) = absence_fn(&r.key_name);
    if confirmed_absent {
        Some(make(
            "msi-orphan",
            "Windows Installer 在本机、所有用户已安装及当前用户通告状态中均未发现此产品；将备份后仅删除该 Uninstall 显示登记，不执行卸载、不修改 Installer 组件数据库或 DLL。".to_string(),
        ))
    } else {
        Some(make("keep", format!("MSI 未安装状态未确认，保留：{detail}")))
    }
}

fn survey_vc14_msi_orphans(scan: &Vc14Scan) -> Vec<Vc14ResidueItem> {
    let mut items = Vec::new();
    let uninstall_w = to_wide(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
    for &(hive_name, hbase, view_name, flag) in UNINSTALL_VIEWS {
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hbase, uninstall_w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            if unsafe {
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
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let key_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let sub_w = to_wide(&key_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let disp_name = read_reg_string(hsub, "DisplayName").unwrap_or_default();
            if parse_vc14_msi_candidate_name(&disp_name).is_none() {
                unsafe {
                    RegCloseKey(hsub);
                }
                continue;
            }
            let version = registration_version_from_key(hsub);
            let publisher = read_reg_string(hsub, "Publisher").unwrap_or_default();
            let win_inst = read_reg_dword(hsub, "WindowsInstaller");
            let uninstall = read_reg_string(hsub, "UninstallString").unwrap_or_default();
            let quiet_uninstall = read_reg_string(hsub, "QuietUninstallString").unwrap_or_default();
            let (simple_shape, values_fingerprint, _) = read_reg_key_values_and_shape(hsub);
            unsafe {
                RegCloseKey(hsub);
            }
            let reg = Vc14MsiRegistrationInfo {
                hive_name: hive_name.to_string(),
                view_name: view_name.to_string(),
                key_name,
                name: disp_name,
                version,
                publisher,
                windows_installer: win_inst,
                uninstall,
                quiet_uninstall,
                simple_shape,
                values_fingerprint,
            };
            if let Some(item) = classify_vc14_msi_orphan(&reg, scan, &read_msi_absence) {
                items.push(item);
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }
    items
}

fn registration_cleanup_plan(residues: &[Vc14ResidueItem]) -> Vec<Value> {
    residues
        .iter()
        .filter(|r| r.kind == "msi-orphan")
        .map(|r| {
            let arch = infer_arch_from_name(&r.name);
            json!({
                "key": r.key_name,
                "architecture": arch,
                "name": r.name,
                "version": r.version,
                "kind": "msi-orphan",
                "identity": r.registration_fingerprint,
                "method": "备份后仅删除此失效显示登记",
                "detail": r.detail,
                "role": "",
                "upgradeCode": "",
                "command": "",
                "hive": r.hive_name,
                "view": r.view_name,
                "dependencyFingerprint": "",
                "cacheSha256": "",
                "bundleChildren": Value::Null
            })
        })
        .collect()
}

fn resolve_hive_and_view(hive_name: &str, view_name: &str) -> Result<(HKEY, u32), String> {
    let h = match hive_name {
        "LocalMachine" => HKEY_LOCAL_MACHINE,
        "CurrentUser" => HKEY_CURRENT_USER,
        _ => return Err(format!("未知注册表根键：{hive_name}")),
    };
    let v = match view_name {
        "Registry64" => KEY_WOW64_64KEY,
        "Registry32" => KEY_WOW64_32KEY,
        _ => return Err(format!("未知注册表视图：{view_name}")),
    };
    Ok((h, v))
}

fn vc14_mode_should_uninstall_msi(mode: i32) -> bool {
    mode == 0 || mode == 1
}

fn vc14_mode_should_install_baseline(mode: i32) -> bool {
    mode == 0 || mode == 2
}

fn run_vc14_registration_cleanup(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    baseline: i32,
) -> OperationResult {
    let preview = preview_vc14(3, false, baseline);
    if !preview
        .get("canRepair")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("失效登记清理前置核验未通过。"),
        );
    }
    let expected_fp = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("显示登记或 MSI 状态已变化，请重新预览确认。");
    }

    let before_scan = scan_vc14();
    if !before_scan.issues.is_empty() {
        return OperationResult::fail("MSI 检测未完成，不能清理显示登记。");
    }
    let before_products_fp = sha256_bytes(
        serde_json::to_vec(&before_scan.products)
            .unwrap_or_default()
            .as_slice(),
    );
    let confirmed: Vec<Vc14ResidueItem> = survey_vc14_msi_orphans(&before_scan)
        .into_iter()
        .filter(|r| r.kind == "msi-orphan")
        .collect();
    if confirmed.is_empty() {
        return OperationResult::fail("未发现已确认可清理的失效 MSI 显示登记。");
    }
    let recheck_plan = registration_cleanup_plan(&confirmed);
    let recheck_fp = sha256_bytes(
        json!({
            "mode": 3,
            "plan": recheck_plan,
            "products": before_scan.products
        })
        .to_string()
        .as_bytes(),
    );
    if !recheck_fp.eq_ignore_ascii_case(fingerprint) {
        return OperationResult::fail("显示登记证据已变化，未执行清理，请重新预览。");
    }

    let backup_root = app_data_root()
        .join("vc14-residue-backups")
        .join(uuid::Uuid::new_v4().simple().to_string());
    if let Err(e) = std::fs::create_dir_all(&backup_root) {
        return OperationResult::fail(format!("创建失效登记备份目录失败：{e}"));
    }

    let uninstall_w = to_wide(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
    let mut cleaned = Vec::new();
    for item in &confirmed {
        if ctx.is_cancelled() {
            let mut op = OperationResult::fail(format!(
                "已停止后续登记清理，已清理 {} 项；备份保留在 {}。",
                cleaned.len(),
                backup_root.display()
            ));
            op.is_partial = !cleaned.is_empty();
            op.outcome_unknown = !cleaned.is_empty();
            return op;
        }
        if installer_busy() || repair_blocker().is_some() {
            let mut op = OperationResult::fail(format!(
                "清理期间检测到安装事务或防护变化，已停止；备份保留在 {}。",
                backup_root.display()
            ));
            op.is_partial = !cleaned.is_empty();
            return op;
        }
        ctx.report_progress(format!("正在备份并清理失效登记 {}…", item.name), None, "vc14-reg-cleanup");

        let (hbase, flag) = match resolve_hive_and_view(&item.hive_name, &item.view_name) {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe {
            RegOpenKeyExW(
                hbase,
                uninstall_w.as_ptr(),
                0,
                KEY_READ | KEY_WRITE | flag,
                &mut hroot,
            )
        } != ERROR_SUCCESS
        {
            return OperationResult::fail(format!("无法打开 Uninstall 键写入：{}", item.hive_name));
        }

        let sub_w = to_wide(&item.key_name);
        let mut hleaf: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hleaf) }
            != ERROR_SUCCESS
        {
            unsafe {
                RegCloseKey(hroot);
            }
            return OperationResult::fail(format!("待清理显示登记已不存在：{}", item.key_name));
        }
        let (simple, cur_fp, backup_vals) = read_reg_key_values_and_shape(hleaf);
        unsafe {
            RegCloseKey(hleaf);
        }
        if !simple
            || !cur_fp.eq_ignore_ascii_case(&item.registration_fingerprint)
            || !read_msi_absence(&item.key_name).0
        {
            unsafe {
                RegCloseKey(hroot);
            }
            return OperationResult::fail(format!(
                "备份前显示登记或安装上下文已变化，未删除：{}",
                item.name
            ));
        }

        // Write backup JSON and read back SHA-256 before deleting leaf key.
        let item_bak_dir = backup_root.join(format!(
            "{}-{}-{}",
            item.hive_name, item.view_name, item.key_name
        ));
        if let Err(e) = std::fs::create_dir_all(&item_bak_dir) {
            unsafe {
                RegCloseKey(hroot);
            }
            return OperationResult::fail(format!("创建单项备份目录失败：{e}"));
        }
        let bak_payload = serde_json::to_vec_pretty(&json!({
            "HiveName": item.hive_name,
            "ViewName": item.view_name,
            "KeyName": item.key_name,
            "Values": backup_vals
        }))
        .unwrap_or_default();
        let bak_file = item_bak_dir.join("registration.json");
        if std::fs::write(&bak_file, &bak_payload).is_err()
            || sha256_file(&bak_file)
                .map(|h| !h.eq_ignore_ascii_case(&sha256_bytes(&bak_payload)))
                .unwrap_or(true)
        {
            unsafe {
                RegCloseKey(hroot);
            }
            return OperationResult::fail("登记备份回读未通过，未删除登记。");
        }

        // Final re-check immediately before non-recursive leaf key deletion.
        if installer_busy() || !read_msi_absence(&item.key_name).0 {
            unsafe {
                RegCloseKey(hroot);
            }
            return OperationResult::fail(format!(
                "备份后安装上下文已变化，未删除：{}",
                item.name
            ));
        }
        let del_rc = unsafe { RegDeleteKeyExW(hroot, sub_w.as_ptr(), flag, 0) };
        let mut hcheck: HKEY = std::ptr::null_mut();
        let still_exists =
            unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hcheck) }
                == ERROR_SUCCESS;
        if still_exists {
            unsafe {
                RegCloseKey(hcheck);
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
        if (del_rc != ERROR_SUCCESS && del_rc != ERROR_FILE_NOT_FOUND) || still_exists {
            let mut op = OperationResult::fail(format!(
                "删除显示登记后仍存在或未确认（Win32 {del_rc}）：{}；备份保留在 {}。",
                item.name,
                backup_root.display()
            ));
            op.is_partial = !cleaned.is_empty();
            return op;
        }
        cleaned.push(format!("{} · {}", item.name, item.version));
    }

    let after_scan = scan_vc14();
    let after_products_fp = sha256_bytes(
        serde_json::to_vec(&after_scan.products)
            .unwrap_or_default()
            .as_slice(),
    );
    if !after_scan.issues.is_empty() || after_products_fp != before_products_fp {
        let mut op = OperationResult::fail(format!(
            "清理后 MSI 状态发生变化，未确认完成；备份保留在 {}。",
            backup_root.display()
        ));
        op.is_partial = true;
        return op;
    }

    OperationResult::ok(format!(
        "已备份并清理 {} 项失效 14.x MSI 显示登记（备份目录：{}）。\n仅处理了失效显示登记，已安装运行库组件保持原状；未执行运行库安装或卸载。",
        cleaned.len(),
        backup_root.display()
    ))
}

// ---------------- VC14 Removal Plan, Burn Wrapper Discovery, & Baseline /repair ----------------

fn is_baseline_bundle_registered(baseline: i32, arch: &str) -> bool {
    let Some(bundle_id) = baseline_bundle_id(baseline, arch) else {
        return false;
    };
    let sub = format!(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{bundle_id}");
    let sub_w = to_wide(&sub);
    for flag in [KEY_WOW64_64KEY, KEY_WOW64_32KEY] {
        let mut hkey: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hkey) }
            == ERROR_SUCCESS
        {
            unsafe {
                RegCloseKey(hkey);
            }
            return true;
        }
    }
    false
}

fn verified_vc_bundle(path: &Path) -> bool {
    path.is_absolute() && path.is_file() && !has_reparse_point_in_chain(path)
        && path.parent().is_some_and(|dir| delta_v1_backend_sdk::win_sec::verify_path_admin_protected(dir).is_ok())
        && delta_v1_backend_sdk::win_sec::verify_path_admin_protected(path).is_ok()
        && read_file_version(path).and_then(|v| parse_ver4(&v)).is_some_and(|v| v.0 == 14)
        && verify_authenticode_signer(path).is_ok_and(|s| s.trim().eq_ignore_ascii_case("Microsoft Corporation"))
}

fn build_removal_plan(scan: &Vc14Scan) -> Vec<Value> {
    let mut plan: Vec<Value> = scan
        .products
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
        .collect();

    // Also discover VC14 Burn wrapper registrations across all 4 Uninstall views
    let mut covered: HashSet<String> = HashSet::new();
    let uninstall_w = to_wide(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
    for &(hive_name, hbase, view_name, flag) in UNINSTALL_VIEWS {
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(hbase, uninstall_w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            if unsafe {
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
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let key_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let loc_key = format!("{hive_name}:{view_name}:{}", key_name.to_ascii_lowercase());
            if !covered.insert(loc_key) {
                continue;
            }
            if scan
                .products
                .iter()
                .any(|p| p.code.eq_ignore_ascii_case(&key_name))
            {
                continue;
            }
            let sub_w = to_wide(&key_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let disp_name = read_reg_string(hsub, "DisplayName").unwrap_or_default();
            let reg_ver = registration_version_from_key(hsub);
            let bundle_cache = read_reg_string(hsub, "BundleCachePath").unwrap_or_default();
            let quiet_cmd = read_reg_string(hsub, "QuietUninstallString").unwrap_or_default();
            let uninstall_cmd = read_reg_string(hsub, "UninstallString").unwrap_or_default();
            let win_inst = read_reg_dword(hsub, "WindowsInstaller");
            unsafe {
                RegCloseKey(hsub);
            }
            if !is_vc14_relevant(&disp_name, &reg_ver) || is_appx_vc_package(&disp_name) {
                continue;
            }
            let arch = infer_arch_from_name(&disp_name);
            if arch == "arm64" {
                continue;
            }
            // Skip plain MSI orphan leaves here (those are handled by RegistrationCleanup / residue cleanup).
            if win_inst == Some(1) {
                continue;
            }
            let preferred_cmd = if !quiet_cmd.trim().is_empty() {
                quiet_cmd.trim().to_string()
            } else {
                uninstall_cmd.trim().to_string()
            };
            if is_braced_non_empty_guid(&key_name) && !bundle_cache.trim().is_empty() {
                let cache_p = Path::new(bundle_cache.trim());
                if hive_name == "LocalMachine" && verified_vc_bundle(cache_p)
                {
                    if let Ok(cache_sha) = sha256_file(cache_p) {
                        plan.push(json!({
                            "key": key_name,
                            "architecture": arch,
                            "name": disp_name,
                            "version": reg_ver,
                            "kind": "bundle",
                            "identity": bundle_cache.trim(),
                            "method": "已核验微软签名包装 /uninstall",
                            "detail": format!("已核验微软签名包装缓存：{}", bundle_cache.trim()),
                            "role": "",
                            "upgradeCode": "",
                            "command": preferred_cmd,
                            "hive": hive_name,
                            "view": view_name,
                            "dependencyFingerprint": "",
                            "cacheSha256": cache_sha,
                            "bundleChildren": Value::Null
                        }));
                        continue;
                    }
                }
            }
            if is_braced_non_empty_guid(&key_name) && is_any_baseline_bundle_id(&key_name).is_some()
            {
                plan.push(json!({
                    "key": key_name,
                    "architecture": arch,
                    "name": disp_name,
                    "version": reg_ver,
                    "kind": "baseline-bundle",
                    "identity": key_name,
                    "method": "安装阶段由原包 /repair 处理",
                    "detail": "基线包装登记仍在但缓存缺失或未通过核验；不先卸载，安装阶段用原包修复。",
                    "role": "",
                    "upgradeCode": "",
                    "command": "",
                    "hive": hive_name,
                    "view": view_name,
                    "dependencyFingerprint": "",
                    "cacheSha256": "",
                    "bundleChildren": Value::Null
                }));
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }
    plan
}

pub fn preview_vc14(mode: i32, allow_temp_installer: bool, baseline: i32) -> Value {
    let scan = scan_vc14();
    if !(0..=3).contains(&mode) {
        return json!({
            "scan": scan,
            "removalPlan": [],
            "fingerprint": "",
            "canRepair": false,
            "blocker": "未知的 14.x 修复阶段。",
            "temporaryInstaller": Value::Null,
            "baseline": baseline
        });
    }
    if mode != 3 && !baseline_supported(baseline) {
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

    // Mode 3 = RegistrationCleanup (P0-14): stale/orphaned MSI ARP display registrations ONLY!
    if mode == 3 {
        let mut blocker = repair_blocker().unwrap_or_default();
        if blocker.is_empty() {
            if let Some(p) = has_pending_installation_review() {
                blocker = p;
            }
        }
        if blocker.is_empty() && is_safe_mode() {
            blocker = "仅清理显示登记请在正常模式执行，无需进入安全模式或临时启用 Installer。".to_string();
        }
        if blocker.is_empty() && !scan.issues.is_empty() {
            blocker = format!(
                "MSI 检测未完成，不能确认显示登记失效：\n{}",
                scan.issues.join("\n")
            );
        }
        let residues = if blocker.is_empty() {
            survey_vc14_msi_orphans(&scan)
        } else {
            Vec::new()
        };
        let plan = registration_cleanup_plan(&residues);
        if blocker.is_empty() && plan.is_empty() {
            let kept_notes: Vec<String> = residues
                .iter()
                .filter(|r| r.kind == "keep")
                .take(8)
                .map(|r| format!("{}：{}", r.name, r.detail))
                .collect();
            blocker = if kept_notes.is_empty() {
                "未发现已确认可清理的失效 MSI 显示登记。".to_string()
            } else {
                format!(
                    "未发现已确认可清理的失效 MSI 显示登记。\n{}",
                    kept_notes.join("\n")
                )
            };
        }
        let fp_payload = json!({
            "mode": 3,
            "plan": plan,
            "products": scan.products
        });
        let fp = sha256_bytes(fp_payload.to_string().as_bytes());
        return json!({
            "scan": scan,
            "removalPlan": plan,
            "fingerprint": fp,
            "canRepair": blocker.is_empty(),
            "blocker": blocker,
            "temporaryInstaller": Value::Null,
            "baseline": baseline
        });
    }

    let plan = if mode == 2 {
        Vec::new()
    } else {
        build_removal_plan(&scan)
    };
    let mut blocker = repair_blocker().unwrap_or_default();
    if blocker.is_empty() {
        if let Some(p) = has_pending_installation_review() {
            blocker = p;
        }
    }
    if blocker.is_empty() && !scan.issues.is_empty() {
        blocker = format!("14.x 检测存在问题，暂不能重装：\n{}", scan.issues.join("\n"));
    }

    let safe = is_safe_mode();
    let mut temp_prep_val = Value::Null;
    let mut temp_fp = String::new();
    if safe {
        if mode != 1 {
            if blocker.is_empty() {
                blocker = "安全模式仅支持单独卸载阶段；安装和完整重装请返回正常模式执行。".to_string();
            }
        } else {
            // Safe Mode + UninstallOnly: honor allowTemporaryInstaller strictly!
            let prep = preview_safe_installer();
            if prep.required {
                if allow_temp_installer {
                    temp_fp = prep.fingerprint.clone();
                    temp_prep_val = json!({
                        "required": prep.required,
                        "canEnable": prep.can_enable,
                        "fingerprint": prep.fingerprint,
                        "detail": prep.detail
                    });
                    if blocker.is_empty() && !prep.can_enable {
                        blocker = prep.detail;
                    }
                } else if blocker.is_empty() {
                    blocker = "当前处于 Windows 安全模式且 Windows Installer 服务未运行；如需卸载请勾选「临时启用 Windows Installer」后重新预览。".to_string();
                }
            }
        }
    } else if safe_installer_journal_path().exists() && blocker.is_empty() {
        blocker = "上次临时 Installer 设置仍待恢复，请先点击“恢复临时 Installer 设置”。".to_string();
    }

    if blocker.is_empty() && vc14_mode_should_install_baseline(mode) {
        let (_, _, label, suffix) = baseline_info(baseline);
        let has_x64 = resolve_baseline_exe(baseline, "x64").is_some();
        let has_x86 = resolve_baseline_exe(baseline, "x86").is_some();
        if !has_x64 || !has_x86 {
            let dir = assets_root().join(format!("Vc14Baseline{suffix}"));
            blocker = format!(
                "本地尚未就绪已校验的 {label} 安装原包（{}）；请在运行库页点击按需下载或导入离线包后重试。",
                dir.display()
            );
        }
    }
    if blocker.is_empty() && mode == 2 && scan.products.iter()
        .any(|p| !same_version(&p.version, baseline_info(baseline).0)) {
        blocker = "检测到非目标版本的 14.x 组件，请重新预览完整修复。".into();
    }
    if blocker.is_empty() && mode == 1 && plan.is_empty() {
        let (_, _, label, _) = baseline_info(baseline);
        blocker = format!("未发现可卸载的 C++ 14.x 登记。如需补装，请返回正常模式，选择预览并仅修复 14.x 或安装 {label}。");
    }

    let fp_payload = json!({
        "mode": mode,
        "baseline": baseline,
        "allowTemp": allow_temp_installer,
        "tempFp": temp_fp,
        "plan": plan,
        "products": scan.products
    });
    let fp = sha256_bytes(fp_payload.to_string().as_bytes());
    json!({
        "scan": scan,
        "removalPlan": plan,
        "fingerprint": fp,
        "canRepair": blocker.is_empty(),
        "blocker": blocker,
        "temporaryInstaller": temp_prep_val,
        "baseline": baseline
    })
}

fn reboot_pending() -> OperationResult {
    let mut result = OperationResult::fail("安装器要求重启，已停止后续维护。重启后请重新检测并完成剩余步骤。");
    result.requires_reboot = true;
    result.is_partial = true;
    result
}

pub fn repair_vc14(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    mode: i32,
    allow_temp_installer: bool,
    baseline: i32,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if !(0..=3).contains(&mode) {
        return OperationResult::fail("未知的 14.x 修复阶段。");
    }
    if mode == 3 {
        // P0-14: NEVER uninstall healthy VC14 MSIs when mode == 3!
        return run_vc14_registration_cleanup(ctx, fingerprint, baseline);
    }
    if !baseline_supported(baseline) {
        return OperationResult::fail(
            "14.42 / 14.51 已停止作为安装基线；当前支持 14.44 / 14.52，请重新预览。",
        );
    }
    let preview = preview_vc14(mode, allow_temp_installer, baseline);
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
    let expected_fp = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("预览指纹已变化，请重新预览后再执行。");
    }

    // Honor allowTemporaryInstaller in Safe Mode (NEVER write SafeBoot\MSIServer when false!)
    let mut temp_enabled = false;
    if is_safe_mode() {
        let prep = preview_safe_installer();
        if prep.required {
            if !allow_temp_installer || mode != 1 {
                return OperationResult::fail(
                    "未授权临时启用 Windows Installer，未修改 SafeBoot\\MSIServer。",
                );
            }
            if let Err(e) = enable_temp_safe_installer(&prep.fingerprint) {
                let _ = recover_safe_installer();
                return OperationResult::fail(e);
            }
            temp_enabled = true;
        }
    }

    let mut attempted = false;
    let mut exec_res = (|| -> OperationResult {

        let plan = preview
            .get("removalPlan")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();

        // 1) Uninstall phase (ONLY for Full=0 and UninstallOnly=1)
        if vc14_mode_should_uninstall_msi(mode) {
            // First uninstall verified Burn wrappers (which cleanly remove their child MSIs)
            for item in &plan {
                if item.get("kind").and_then(Value::as_str) != Some("bundle") {
                    continue;
                }
                if ctx.is_cancelled() {
                    return OperationResult::fail("14.x 修复已取消。");
                }
                let cache_path = item.get("identity").and_then(Value::as_str).unwrap_or("");
                let expected_sha = item
                    .get("cacheSha256")
                    .and_then(Value::as_str)
                    .unwrap_or("");
                let name = item.get("name").and_then(Value::as_str).unwrap_or(cache_path);
                let p = Path::new(cache_path);
                if !verified_vc_bundle(p)
                    || !sha256_file(p)
                        .map(|h| h.eq_ignore_ascii_case(expected_sha))
                        .unwrap_or(false)
                {
                    return OperationResult::fail(format!(
                        "包装缓存身份已变化，未执行卸载：{name}"
                    ));
                }
                ctx.report_progress(format!("正在卸载微软包装 {name}…"), None, "vc14-repair");
                attempted = true;
                match run_tracked_installer_process(ctx,
                    p,
                    &["/uninstall", "/quiet", "/norestart"],
                    p.parent(),
                ) {
                    Ok(Some(3010 | 1641)) => return reboot_pending(),
                    Ok(Some(0)) | Ok(Some(1605)) => {}
                    Ok(code) => {
                        return OperationResult::fail(format!(
                            "卸载微软包装 {name} 失败（退出码 {code:?}）。"
                        ));
                    }
                    Err(e) => return OperationResult::fail(e),
                }
            }

            // Re-scan and uninstall any remaining installed VC14 MSI products
            let remaining = scan_vc14();
            if !remaining.issues.is_empty() || remaining.products.iter().any(|p|
                !plan.iter().any(|item| item["kind"] == "msi" && item["identity"] == p.code)) {
                return OperationResult::fail("登记已变化或检测不完整，停止卸载，请重新核对。");
            }
            for p in &remaining.products {
                if ctx.is_cancelled() {
                    return OperationResult::fail("14.x 修复已取消。");
                }
                ctx.report_progress(format!("正在卸载 {}…", p.name), None, "vc14-repair");
                attempted = true;
                match run_tracked_installer_process(ctx,
                    Path::new("msiexec.exe"),
                    &["/x", &p.code, "/qn", "/norestart"],
                    None,
                ) {
                    Ok(Some(3010 | 1641)) => return reboot_pending(),
                    Ok(Some(0)) | Ok(Some(1605)) => {}
                    Ok(code) => {
                        return OperationResult::fail(format!(
                            "卸载 {} 失败（退出码 {code:?}）。",
                            p.name
                        ));
                    }
                    Err(e) => return OperationResult::fail(e),
                }
            }
        }

        // 2) Install phase (ONLY for Full=0 and InstallOnly=2)
        if vc14_mode_should_install_baseline(mode) {
            let (_, _, label, _) = baseline_info(baseline);
            for arch in ["x64", "x86"] {
                let exe_name = if arch == "x64" {
                    "VC_redist.x64.exe"
                } else {
                    "VC_redist.x86.exe"
                };
                let Some((src_exe, exp_bytes, exp_sha)) = resolve_baseline_exe(baseline, arch)
                else {
                    return OperationResult::fail(format!(
                        "缺少已校验的 {label} 安装原包（{exe_name}）。"
                    ));
                };
                if ctx.is_cancelled() {
                    return OperationResult::fail("14.x 安装已取消。");
                }
                let (stage_dir, staged_exe) =
                    match stage_verified_installer(&src_exe, exp_bytes, exp_sha, exe_name) {
                        Ok(v) => v,
                        Err(e) => return OperationResult::fail(e),
                    };
                // Pass `/repair` when the selected baseline Burn wrapper is already registered!
                let action = if is_baseline_bundle_registered(baseline, arch) {
                    "/repair"
                } else {
                    "/install"
                };
                ctx.report_progress(
                    format!(
                        "正在{} {label} ({exe_name})…",
                        if action == "/repair" { "修复" } else { "安装" }
                    ),
                    None,
                    "vc14-repair",
                );
                attempted = true;
                let run_res = run_tracked_installer_process(ctx,
                    &staged_exe,
                    &[action, "/quiet", "/norestart"],
                    Some(&stage_dir),
                );
                if run_res.is_ok() { let _ = std::fs::remove_dir_all(&stage_dir); }
                match run_res {
                    Ok(Some(3010 | 1641)) => return reboot_pending(),
                    Ok(Some(0)) => {}
                    Ok(Some(1638)) => {
                        return OperationResult::fail(format!(
                            "{arch} 的 {label} 安装被其他已登记版本阻止（退出码 1638），可能仍有组件或包装登记未处理，已停止后续安装。"
                        ));
                    }
                    Ok(code) => {
                        return OperationResult::fail(format!(
                            "安装 {exe_name} 失败（退出码 {code:?}）。"
                        ));
                    }
                    Err(e) => return OperationResult::fail(e),
                }
            }
        }

        let after = scan_vc14();
        if !after.issues.is_empty() {
            return OperationResult::fail("安装登记复检不完整，请核对。");
        }
        if mode == 1 {
            if !after.products.is_empty() || build_removal_plan(&after).iter().any(|p| p["kind"] == "bundle") {
                return OperationResult::fail("卸载后仍检测到 14.x 组件或包装。");
            }
            return OperationResult::ok("14.x 卸载登记复检通过。");
        }
        let expected = baseline_info(baseline).0;
        for arch in ["x64", "x86"] {
            for role in ["Minimum", "Additional"] {
                if !after.products.iter().any(|p| p.architecture.eq_ignore_ascii_case(arch)
                    && p.role.eq_ignore_ascii_case(role) && same_version(&p.version, expected)) {
                    return OperationResult::fail(format!("{arch} {role} 登记未通过目标版本复检。"));
                }
            }
        }
        let files = match force_replace_catalog(baseline) {
            Ok(files) if files.len() == 51 => files,
            _ => return OperationResult::fail("无法完整读取 14.x 文件核验清单。"),
        };
        let win = PathBuf::from(std::env::var_os("SystemRoot").unwrap_or_default());
        for f in files {
            let path = win.join(if f.architecture == "x64" { "System32" } else { "SysWOW64" }).join(&f.file);
            if !win.is_absolute() || !sha256_file(&path).is_ok_and(|h| h.eq_ignore_ascii_case(&f.sha256)) {
                return OperationResult::fail(format!("{} {} 未通过目标文件复检。", f.architecture, f.file));
            }
        }
        OperationResult::ok("14.x 双架构登记和 51 个文件均已复检。")
    })();
    if attempted && !exec_res.success {
        exec_res.is_partial = true;
        exec_res.outcome_unknown |= app_data_root().join("runtime-repair-active.json").exists();
    }

    if temp_enabled {
        let restored = recover_safe_installer();
        let mut combined = exec_res;
        combined.message = format!("{}\n{}", combined.message, restored.message);
        if !restored.success {
            combined.success = false;
            combined.is_partial = true;
            combined.outcome_unknown = true;
        }
        combined
    } else {
        exec_res
    }
}

// ---------------- P0-11 & P1-18: Force Replace ----------------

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
        _ => {
            return Err(
                "14.42 / 14.51 已停止作为安装基线；当前支持 14.44 / 14.52，请重新预览。"
                    .to_string(),
            )
        }
    };
    serde_json::from_str(raw).map_err(|e| format!("强制替换清单解析失败：{e}"))
}

/// Checks if `path` is exclusively locked by another process (sharing/lock violation ONLY).
/// Access denied (`ERROR_ACCESS_DENIED = 5`) is an ACL/ownership condition (`aclBroken`/`locked`), NOT `inUse`.
fn probe_file_in_use(path: &Path) -> bool {
    use std::fs::OpenOptions;
    match OpenOptions::new().read(true).write(true).share_mode(0).open(path) {
        Ok(_) => false,
        Err(e) => matches!(e.raw_os_error(), Some(32) | Some(33)),
    }
}

fn force_replace_item_classification(
    same_hash: bool,
    acl_broken: bool,
    unreadable: bool,
) -> &'static str {
    if same_hash {
        if acl_broken {
            "acl"
        } else {
            "ok"
        }
    } else if acl_broken && unreadable {
        // Unreadable because ACL is broken: classify as "acl" first, matching Vc14ForceReplace.cs:176-182
        "acl"
    } else {
        "replace"
    }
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
    let src_root = resolve_file_repair_asset_dir(suffix);
    let has_valid_repair_dir = is_valid_file_repair_dir(&src_root);
    let has_baseline_bundles =
        resolve_baseline_exe(baseline, "x64").is_some() && resolve_baseline_exe(baseline, "x86").is_some();

    let mut items = Vec::new();
    let mut replace_count = 0i32;
    let mut skip_count = 0i32;
    let mut absent_count = 0i32;
    let mut downgrade_count = 0i32;
    let mut acl_repair_count = 0i32;
    let mut locked_count = 0i32;
    let mut link_blocked = false;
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
        if has_reparse_point_in_chain(&target) {
            link_blocked = true;
        }
        let cur_ver = read_file_version(&target).unwrap_or_default();
        let cur_hash = sha256_file(&target).unwrap_or_default();
        let same_hash = !cur_hash.is_empty() && cur_hash.eq_ignore_ascii_case(&entry.sha256);
        let downgrade = parse_ver4(&cur_ver)
            .zip(expected_ver)
            .map(|(c, e)| c > e)
            .unwrap_or(false);

        // ALWAYS run real Win32 ACL inspection even when file hash already matches,
        // aligning `aclBroken` (!UsersCanRead) and `locked` (!AdminsCanWrite) with Vc14ForceReplaceContracts.cs!
        let (acl_broken, locked, acl_read_err) = match inspect_file_acl(&target) {
            Ok(acl) => (!acl.users_can_read, !acl.admins_can_write, false),
            Err(_) => (true, true, true),
        };
        let in_use = probe_file_in_use(&target);

        let unreadable = cur_ver.is_empty() && cur_hash.is_empty();
        let status = force_replace_item_classification(same_hash, acl_broken, unreadable);
        match status {
            "ok" => {
                skip_count += 1;
            }
            "acl" => {
                acl_repair_count += 1;
                if locked {
                    locked_count += 1;
                }
            }
            _ => {
                replace_count += 1;
                if downgrade {
                    downgrade_count += 1;
                }
                if locked {
                    locked_count += 1;
                }
            }
        }

        let mut detail_parts = Vec::new();
        if acl_read_err {
            detail_parts.push("文件权限无法读取，执行时先尝试修复权限。".to_string());
        }
        match status {
            "ok" => {
                if locked {
                    detail_parts.push("已是目标版本且校验一致；管理员只读属主不影响普通程序加载。".to_string());
                } else {
                    detail_parts.push("已是目标版本且校验一致。".to_string());
                }
            }
            "acl" => {
                if same_hash {
                    detail_parts.push("内容已是目标版本，但普通用户无法读取（权限被改坏）；将重置为目录继承权限。".to_string());
                } else {
                    detail_parts.push("权限被改坏导致版本无法读取；将先重置权限再复判是否需要替换。".to_string());
                }
            }
            _ => {
                if downgrade {
                    detail_parts.push(format!("当前 {cur_ver} 较新；强制替换会降级到 {full_ver}。"));
                } else {
                    detail_parts.push("版本或哈希与目标基线不一致，将备份后替换。".to_string());
                }
                if acl_broken {
                    detail_parts.push("普通用户无法读取该文件，将一并修复权限。".to_string());
                }
                if locked {
                    detail_parts.push("管理员组无写权限，替换前将临时接管所有权并恢复原权限。".to_string());
                }
            }
        }
        if in_use {
            detail_parts.push("文件正被占用，将登记到下次启动替换。".to_string());
        }

        states.push(format!(
            "{}/{}:{}:{}:{}:{}:{}",
            entry.architecture,
            entry.file,
            cur_hash,
            entry.sha256,
            status,
            u8::from(acl_broken),
            u8::from(locked)
        ));
        items.push(json!({
            "architecture": entry.architecture,
            "file": entry.file,
            "currentVersion": cur_ver,
            "expectedVersion": full_ver,
            "status": status,
            "detail": detail_parts.join(" "),
            "inUse": in_use,
            "downgrade": downgrade,
            "aclBroken": acl_broken,
            "locked": locked
        }));
    }

    let mut blocker = String::new();
    if !is_elevated() || installer_busy() || has_pending_installation_review().is_some() {
        blocker = "请以管理员身份运行并先完成安装器维护核对。".into();
    } else if absent_count > 0 {
        blocker = "存在缺失文件，请先通过原包修复。".into();
    } else if is_safe_mode() {
        blocker = "强制替换仅支持在正常模式下执行。".to_string();
    } else if link_blocked {
        blocker = "目标系统运行库路径含符号链接或目录联接，已拒绝执行强制替换。".to_string();
    } else if !has_valid_repair_dir && !has_baseline_bundles {
        blocker = format!(
            "缺少已校验的 {suffix} 载荷（Vc14FileRepair{suffix} 或 Vc14Baseline{suffix}）；请先在运行库页按需下载或导入离线包。"
        );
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
        "aclRepairCount": acl_repair_count,
        "lockedCount": locked_count,
        "baseline": baseline
    })
}

/// Discovers & expands ALL nested `.cab` files under `src_root/{x64,x86}` into `stage_dir`,
/// indexing ONLY DLL payloads (`*.dll`, `*.dll_amd64`, `*.dll_x86`, `*.dll_x64`).
fn populate_force_replace_index_from_dir(
    src_root: &Path,
    stage_dir: &Path,
    arch: &str,
    index: &mut HashMap<(u64, String), PathBuf>,
) {
    let arch_dir = src_root.join(arch);
    if !arch_dir.is_dir() || has_reparse_point_in_chain(&arch_dir) {
        return;
    }
    index_dir_by_size_and_sha(&arch_dir, index);
    let mut cabs = Vec::new();
    discover_cab_files_recursive(&arch_dir, &mut cabs);
    for (i, cab_path) in cabs.into_iter().enumerate() {
        let out = stage_dir.join(format!("repair-{arch}-{i}"));
        if expand_cab_file(&cab_path, &out).is_ok() {
            index_dir_by_size_and_sha(&out, index);
        }
    }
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
    if !preview
        .get("canRun")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("强制替换前置核验未通过。"),
        );
    }
    let expected_fp = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("预览指纹已变化，请重新预览确认。");
    }
    let (_, full_ver, _, suffix) = baseline_info(baseline);
    let src_root = resolve_file_repair_asset_dir(suffix);
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let backup_root = app_data_root()
        .join("vc14-force-replace-backups")
        .join(uuid::Uuid::new_v4().simple().to_string());
    if let Err(e) = std::fs::create_dir_all(&backup_root) {
        return OperationResult::fail(format!("创建强制替换备份目录失败：{e}"));
    }

    let entries = match force_replace_catalog(baseline) {
        Ok(e) => e,
        Err(e) => return OperationResult::fail(e),
    };

    ctx.report_progress("正在解包并校验 14.x 微软官方 DLL 载荷…", Some(15), "vc14-force-replace");
    let stage_base = admin_stage_base_dir();
    let stage_dir = stage_base.join(format!("force-{}", uuid::Uuid::new_v4().simple()));
    let stage_ok = if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        std::fs::create_dir_all(&stage_dir).map_err(|e| e.to_string())
    } else {
        ensure_admin_only_directory(&stage_base)
            .and_then(|()| ensure_admin_only_directory(&stage_dir))
    };
    if let Err(e) = stage_ok {
        return OperationResult::fail(format!("创建受保护解包目录失败：{e}"));
    }

    // P0-11: recursively discover & expand ALL nested `.cab` files (e.g. packages\vcRuntime*\cab1.cab),
    // index ONLY DLL payloads (never raw .cab/.msi), and fall back to extract_vc_redist_payloads()
    // whenever ANY catalog DLL is still missing from the index!
    let mut x64_index: HashMap<(u64, String), PathBuf> = HashMap::new();
    let mut x86_index: HashMap<(u64, String), PathBuf> = HashMap::new();
    if dir_has_entries(&src_root) && !has_reparse_point_in_chain(&src_root) {
        populate_force_replace_index_from_dir(&src_root, &stage_dir, "x64", &mut x64_index);
        populate_force_replace_index_from_dir(&src_root, &stage_dir, "x86", &mut x86_index);
    }
    if has_missing_catalog_dlls(&entries, "x64", &x64_index) {
        if let Some((p, bytes, sha)) = resolve_baseline_exe(baseline, "x64") {
            match extract_vc_redist_payloads(&p, bytes, sha, &stage_dir, "x64") {
                Ok(m) => x64_index.extend(m),
                Err(e) => {
                    let _ = std::fs::remove_dir_all(&stage_dir);
                    return OperationResult::fail(e);
                }
            }
        }
    }
    if has_missing_catalog_dlls(&entries, "x86", &x86_index) {
        if let Some((p, bytes, sha)) = resolve_baseline_exe(baseline, "x86") {
            match extract_vc_redist_payloads(&p, bytes, sha, &stage_dir, "x86") {
                Ok(m) => x86_index.extend(m),
                Err(e) => {
                    let _ = std::fs::remove_dir_all(&stage_dir);
                    return OperationResult::fail(e);
                }
            }
        }
    }

    let mut replaced = 0usize;
    let mut acl_repaired = 0usize;
    let mut scheduled = 0usize;
    let mut failed = 0usize;
    let mut acl_unknown = 0usize;
    let mut acl_errors: Vec<String> = Vec::new();
    let mut inventory_items: Vec<Value> = Vec::new();
    let mut acl_items: Vec<Value> = Vec::new();
    let mut restore_lines: Vec<String> = vec![
        "# DeltaNFD VC14 Force Replace Backup Restore Script".to_string(),
        "$ErrorActionPreference = 'Stop'".to_string(),
    ];

    for entry in &entries {
        if ctx.is_cancelled() {
            failed += 1;
            acl_errors.push("强制替换已取消，保留已处理文件清单。".into());
            break;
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
        if has_reparse_point_in_chain(&target) {
            failed += 1;
            continue;
        }
        let orig_acl = inspect_file_acl(&target).ok();
        let acl_broken = orig_acl.as_ref().map(|a| !a.users_can_read).unwrap_or(true);
        let locked = orig_acl
            .as_ref()
            .map(|a| !a.admins_can_write)
            .unwrap_or(true);
        let orig_hash = sha256_file(&target).unwrap_or_default();
        let same_hash = !orig_hash.is_empty() && orig_hash.eq_ignore_ascii_case(&entry.sha256);

        if same_hash && !acl_broken {
            continue;
        }

        if let Some(ref snap) = orig_acl {
            acl_items.push(json!({
                "architecture": entry.architecture,
                "file": entry.file,
                "target": target.to_string_lossy(),
                "ownerSid": snap.owner_sid,
                "groupSid": snap.group_sid,
                "daclProtected": snap.dacl_protected,
                "usersCanRead": snap.users_can_read,
                "adminsCanWrite": snap.admins_can_write,
                "sddl": snap.sddl
            }));
        }

        // Pure ACL repair item (content already matches expected SHA-256, only ACL broken!)
        if same_hash && acl_broken {
            let mut ownership_guard = if locked {
                Some(FileOwnershipGuard::try_acquire(&target))
            } else {
                None
            };
            let reset_res = reset_file_dacl_inherited(&target);
            let restore_owner_res = if let Some(ref mut g) = ownership_guard {
                // Keep newly repaired inherited DACL, restore original owner only!
                g.restore(true)
            } else {
                Ok(())
            };
            let action_str = match (reset_res, restore_owner_res) {
                (Ok(()), Ok(())) => {
                    acl_repaired += 1;
                    "acl-repaired"
                }
                (Ok(()), Err(e)) => {
                    acl_unknown += 1;
                    failed += 1;
                    acl_errors.push(e);
                    "acl-unknown"
                }
                (Err(e), _) => {
                    failed += 1;
                    acl_errors.push(format!("{}：{e}", entry.file));
                    "failed"
                }
            };
            inventory_items.push(json!({
                "architecture": entry.architecture,
                "file": entry.file,
                "targetPath": target.to_string_lossy(),
                "backupPath": "",
                "originalSha256": orig_hash,
                "appliedSha256": entry.sha256,
                "action": action_str
            }));
            continue;
        }

        let idx_map = if entry.architecture.eq_ignore_ascii_case("x64") {
            &x64_index
        } else {
            &x86_index
        };
        let key = (entry.bytes, entry.sha256.to_ascii_uppercase());
        let Some(src) = idx_map.get(&key) else {
            failed += 1;
            continue;
        };
        // Re-verify staged source right before copy
        let src_ok = std::fs::metadata(src)
            .map(|m| m.len() == entry.bytes)
            .unwrap_or(false)
            && sha256_file(src)
                .map(|h| h.eq_ignore_ascii_case(&entry.sha256))
                .unwrap_or(false);
        if !src_ok {
            failed += 1;
            continue;
        }
        let bak_dir = backup_root.join(&entry.architecture);
        if std::fs::create_dir_all(&bak_dir).is_err() {
            failed += 1;
            continue;
        }
        let bak_file = bak_dir.join(&entry.file);
        if std::fs::copy(&target, &bak_file).is_err() {
            // Never overwrite a system DLL if backup copy failed!
            failed += 1;
            continue;
        }

        let mut ownership_guard: Option<FileOwnershipGuard> = None;
        let copy_ok = if !locked && std::fs::copy(src, &target).is_ok() {
            true
        } else {
            let g = FileOwnershipGuard::try_acquire(&target);
            if let Ok(mut perms) = std::fs::metadata(&target).map(|m| m.permissions()) {
                perms.set_readonly(false);
                let _ = std::fs::set_permissions(&target, perms);
            }
            let ok = std::fs::copy(src, &target).is_ok();
            ownership_guard = Some(g);
            ok
        };

        let mut action_str = if copy_ok && !sha256_file(&target).is_ok_and(|h| h.eq_ignore_ascii_case(&entry.sha256)) {
            failed += 1;
            let restored = std::fs::copy(&bak_file, &target).is_ok()
                && sha256_file(&target).is_ok_and(|h| h.eq_ignore_ascii_case(&orig_hash));
            if !restored { acl_unknown += 1; }
            acl_errors.push(format!("{} 写后校验失败，回滚核对结果：{restored}", entry.file));
            if restored { "rolled-back" } else { "rollback-pending" }
        } else if copy_ok {
            replaced += 1;
            "replaced"
        } else {
            let staged = target.with_extension("deltanfd_new");
            if std::fs::copy(src, &staged).is_ok() && sha256_file(&staged).is_ok_and(|h| h.eq_ignore_ascii_case(&entry.sha256)) {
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
                    "scheduledReboot"
                } else {
                    let _ = std::fs::remove_file(&staged);
                    failed += 1;
                    "failed"
                }
            } else {
                failed += 1;
                "failed"
            }
        };

        // Propagate ownership / ACL restore errors explicitly (NEVER swallow in Drop!).
        if action_str == "replaced" && acl_broken {
            if let Err(e) = reset_file_dacl_inherited(&target) {
                acl_unknown += 1;
                failed += 1;
                replaced = replaced.saturating_sub(1);
                acl_errors.push(format!("{}：{e}", entry.file));
                action_str = "acl-unknown";
            }
            if let Some(ref mut g) = ownership_guard {
                if let Err(e) = g.restore(true) {
                    acl_unknown += 1;
                    if action_str != "acl-unknown" {
                        failed += 1;
                        replaced = replaced.saturating_sub(1);
                    }
                    acl_errors.push(e);
                    action_str = "acl-unknown";
                }
            }
        } else if let Some(ref mut g) = ownership_guard {
            if let Err(e) = g.restore(false) {
                acl_unknown += 1;
                if action_str == "replaced" {
                    replaced = replaced.saturating_sub(1);
                    failed += 1;
                } else if action_str == "scheduledReboot" {
                    failed += 1;
                }
                acl_errors.push(e);
                action_str = "acl-unknown";
            }
        }

        inventory_items.push(json!({
            "architecture": entry.architecture,
            "file": entry.file,
            "targetPath": target.to_string_lossy(),
            "backupPath": bak_file.to_string_lossy(),
            "originalSha256": orig_hash,
            "appliedSha256": entry.sha256,
            "action": action_str
        }));
        if action_str != "failed" {
            let b_esc = bak_file.to_string_lossy().replace('\'', "''");
            let t_esc = target.to_string_lossy().replace('\'', "''");
            restore_lines.push(format!(
                "Copy-Item -LiteralPath '{b_esc}' -Destination '{t_esc}' -Force"
            ));
        }
    }

    let _ = std::fs::remove_dir_all(&stage_dir);

    let mut evidence_errors = Vec::new();
    let mut save_evidence = |path: PathBuf, data: Vec<u8>| {
        if data.is_empty() || std::fs::write(&path, data).is_err() {
            evidence_errors.push(format!("恢复资料未能写入：{}", path.display()));
        }
    };
    save_evidence(
        backup_root.join("inventory.json"),
        serde_json::to_vec_pretty(&json!({
            "schemaVersion": 2,
            "baselineVersion": full_ver,
            "createdUtc": utc_now_iso(),
            "replaced": replaced,
            "aclRepaired": acl_repaired,
            "scheduled": scheduled,
            "failed": failed,
            "aclUnknown": acl_unknown,
            "items": inventory_items
        }))
        .unwrap_or_default(),
    );
    save_evidence(
        backup_root.join("acl.json"),
        serde_json::to_vec_pretty(&json!({
            "tool": "DeltaNFD",
            "kind": "vc14-force-replace-acl",
            "createdAtUtc": utc_now_iso(),
            "items": acl_items
        }))
        .unwrap_or_default(),
    );
    save_evidence(backup_root.join("restore.ps1"), restore_lines.join("\r\n").into_bytes());
    save_evidence(
        backup_root.join("README.txt"),
        format!(
            "DeltaNFD VC++ 14.x ({full_ver}) Force Replace Backup\r\nCreated: {}\r\nReplaced: {replaced}, ACL repaired: {acl_repaired}, Scheduled on reboot: {scheduled}, Failed: {failed}, ACL unknown: {acl_unknown}\r\nRun restore.ps1 as Administrator to restore backed-up DLLs.\r\n",
            utc_now_iso()
        ).into_bytes(),
    );

    failed += evidence_errors.len();
    acl_unknown += evidence_errors.len();
    acl_errors.extend(evidence_errors);
    if failed == 0 && acl_unknown == 0 {
        let msg = format!(
            "强制替换完成：已直接替换 {replaced} 个，仅修复权限 {acl_repaired} 个，已登记重启替换 {scheduled} 个，原文件已备份至 {}。",
            backup_root.display()
        );
        if scheduled > 0 {
            OperationResult::ok_reboot(msg)
        } else {
            OperationResult::ok(msg)
        }
    } else {
        let err_tail = if acl_errors.is_empty() {
            String::new()
        } else {
            format!("\n权限/属主核对异常：{}", acl_errors.join("；"))
        };
        let mut op = OperationResult::fail(format!(
            "强制替换未完全通过：替换 {replaced}，仅修权限 {acl_repaired}，重启替换 {scheduled}，失败 {failed}（备份目录：{}）。{err_tail}",
            backup_root.display()
        ));
        op.is_partial = replaced > 0 || acl_repaired > 0 || scheduled > 0;
        op.requires_reboot = scheduled > 0;
        op.outcome_unknown = acl_unknown > 0;
        op
    }
}

// ---------------- P1-18: DirectX Non-C++ Maintenance ----------------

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
    length: u64,
    register_com: bool,
    os_managed: bool,
}

/// Exact C# `NonCppBackup` / `NonCppJournal` schema (`NonCppRuntimeMaintenance.cs:12-14`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct NonCppBackup {
    name: String,
    architecture: String,
    before_hash: String,
    applied_hash: String,
    acl: String,
    registration_attempted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct NonCppJournal {
    complete: bool,
    files: Vec<NonCppBackup>,
}

fn non_cpp_state_dir() -> PathBuf {
    app_data_root().join("non-cpp-runtime")
}

pub fn has_non_cpp_backup() -> bool {
    non_cpp_state_dir().join("journal.json").exists()
}

pub fn has_pending_non_cpp_recovery() -> bool {
    let p = non_cpp_state_dir().join("journal.json");
    if !p.exists() {
        return false;
    }
    if has_reparse_point_in_chain(&p) {
        return true;
    }
    std::fs::read(&p)
        .ok()
        .and_then(|b| serde_json::from_slice::<NonCppJournal>(delta_v1_backend_sdk::strip_utf8_bom_bytes(&b)).ok())
        .map(|j| !j.complete)
        .unwrap_or(true)
}

fn write_non_cpp_journal(path: &Path, journal: &NonCppJournal) -> Result<(), String> {
    if let Some(p) = path.parent() {
        if has_reparse_point_in_chain(p) {
            return Err("非 C++ 日志目录包含重解析点。".to_string());
        }
        std::fs::create_dir_all(p).map_err(|e| format!("创建非 C++ 日志目录失败：{e}"))?;
    }
    let bytes = serde_json::to_vec_pretty(journal).map_err(|e| e.to_string())?;
    let tmp = path.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
    std::fs::write(&tmp, &bytes).map_err(|e| format!("写入恢复日志临时文件失败：{e}"))?;
    let s_w = to_wide(&tmp.to_string_lossy());
    let d_w = to_wide(&path.to_string_lossy());
    if unsafe { MoveFileExW(s_w.as_ptr(), d_w.as_ptr(), MOVEFILE_REPLACE_EXISTING) } == 0 {
        let err = std::io::Error::last_os_error();
        let _ = std::fs::remove_file(&tmp);
        return Err(format!("提交恢复日志失败：{err}"));
    }
    Ok(())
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
    let dx_assets = resolve_directx_asset_dir(&catalog);
    let mut rows = Vec::new();
    let mut states = Vec::new();
    let mut errors = Vec::new();

    for f in &catalog.files {
        let sub = if f.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sub).join(&f.name);
        if has_reparse_point_in_chain(&target) {
            errors.push(format!("{}：路径含重解析点", f.relative_path));
            rows.push(json!({
                "name": f.name,
                "architecture": f.architecture,
                "status": "无法核验",
                "detail": "路径含链接，未执行",
                "needsRepair": false,
                "osManaged": f.os_managed,
                "observedHash": ""
            }));
            continue;
        }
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
        // Only preserve a newer version if Authenticode Microsoft trust ALSO passes!
        let healthy = exists
            && pe_machine_matches(&target, &f.architecture)
            && (hash.eq_ignore_ascii_case(&f.sha256)
                || (cur_ver.zip(exp_ver).map(|(c, e)| c >= e).unwrap_or(false)
                    && is_trusted_microsoft_binary(&target)));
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
    if has_pending_non_cpp_recovery() {
        errors.push("存在未完成非 C++ 修复；请先核对并恢复修复前文件，不能覆盖旧证据。".to_string());
    }
    if let Some(b) = repair_blocker() {
        errors.push(b);
    }
    if let Some(p) = has_pending_installation_review() {
        errors.push(p);
    }
    if !dx_assets.is_dir() || !is_valid_directx_dir(&dx_assets, &catalog) {
        errors.push(format!(
            "缺少或未通过校验的 DirectX 修复载荷目录：{}（可在运行库页按需下载或导入离线包）",
            dx_assets.display()
        ));
    }
    let fp = sha256_bytes(states.join("\n").as_bytes());
    json!({
        "canRepair": errors.is_empty(),
        "blocker": errors.join("\n"),
        "fingerprint": fp,
        "files": rows,
        "recoveryPending": has_non_cpp_backup(),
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
    let expected = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected) {
        return OperationResult::fail("预览指纹已变化，请重新检测。");
    }
    let catalog: NonCppCatalog = serde_json::from_str(NON_CPP_CATALOG_JSON).unwrap();
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let dx_assets = resolve_directx_asset_dir(&catalog);
    let state_dir = non_cpp_state_dir();
    let journal_path = state_dir.join("journal.json");

    // Archive any previously completed journal directory before starting a new repair.
    if journal_path.exists() {
        let archived = app_data_root().join(format!(
            "non-cpp-runtime-completed-{}",
            uuid::Uuid::new_v4().simple()
        ));
        if let Err(e) = std::fs::rename(&state_dir, &archived) {
            return OperationResult::fail(format!("归档旧非 C++ 修复备份失败：{e}"));
        }
    }
    if let Err(e) = std::fs::create_dir_all(&state_dir) {
        return OperationResult::fail(format!("创建非 C++ 备份目录失败：{e}"));
    }

    let mut journal = NonCppJournal {
        complete: false,
        files: Vec::new(),
    };
    let mut com_targets: Vec<(&NonCppSource, PathBuf, PathBuf)> = Vec::new();
    let mut repaired = 0usize;

    let fail_partial = |msg: String, count: usize| -> OperationResult {
        let mut op = OperationResult::fail(msg);
        op.is_partial = count > 0;
        op.outcome_unknown = count > 0;
        op
    };

    for f in &catalog.files {
        if f.os_managed {
            continue;
        }
        if ctx.is_cancelled() {
            return fail_partial("非 C++ 运行库修复已取消。".to_string(), journal.files.len());
        }
        let sub = if f.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = PathBuf::from(&win).join(sub).join(&f.name);
        if has_reparse_point_in_chain(&target) {
            return fail_partial(
                format!("目标路径包含重解析点，已中止：{}", target.display()),
                journal.files.len(),
            );
        }
        let exists = target.is_file();
        let cur_hash = if exists {
            sha256_file(&target).ok()
        } else {
            None
        };
        let cur_ver = if exists {
            read_file_version(&target).and_then(|v| parse_ver4(&v))
        } else {
            None
        };
        let exp_ver = parse_ver4(&f.version);
        let healthy = exists
            && pe_machine_matches(&target, &f.architecture)
            && (cur_hash
                .as_deref()
                .is_some_and(|h| h.eq_ignore_ascii_case(&f.sha256))
                || (cur_ver.zip(exp_ver).map(|(c, e)| c >= e).unwrap_or(false)
                    && is_trusted_microsoft_binary(&target)));
        if healthy {
            continue;
        }
        let src = dx_assets.join(&f.architecture).join(&f.name);
        if has_reparse_point_in_chain(&src)
            || !src.is_file()
            || std::fs::metadata(&src)
                .map(|m| m.len() != f.length)
                .unwrap_or(true)
            || !sha256_file(&src)
                .map(|h| h.eq_ignore_ascii_case(&f.sha256))
                .unwrap_or(false)
        {
            return fail_partial(
                format!("内置 DirectX 载荷校验失败：{}", f.relative_path),
                journal.files.len(),
            );
        }

        let before_hash = if exists {
            match cur_hash {
                Some(h) => h.to_ascii_uppercase(),
                None => {
                    return fail_partial(
                        format!("无法读取原文件哈希：{}", f.relative_path),
                        journal.files.len(),
                    );
                }
            }
        } else {
            "missing".to_string()
        };
        let acl_sddl = if exists {
            inspect_file_acl(&target).map(|a| a.sddl).unwrap_or_default()
        } else {
            String::new()
        };

        if exists {
            let bak = state_dir.join(format!("{}-{}.bak", f.architecture, f.name));
            if let Err(e) = std::fs::copy(&target, &bak) {
                return fail_partial(
                    format!("备份原文件 {} 失败，已停止覆盖：{e}", f.relative_path),
                    journal.files.len(),
                );
            }
            if !sha256_file(&bak)
                .map(|h| h.eq_ignore_ascii_case(&before_hash))
                .unwrap_or(false)
            {
                return fail_partial(
                    format!("备份校验不一致：{}", f.relative_path),
                    journal.files.len(),
                );
            }
        }
        journal.files.push(NonCppBackup {
            name: f.name.clone(),
            architecture: f.architecture.clone(),
            before_hash,
            applied_hash: f.sha256.to_ascii_uppercase(),
            acl: acl_sddl,
            registration_attempted: false,
        });
        if let Err(e) = write_non_cpp_journal(&journal_path, &journal) {
            return fail_partial(e, journal.files.len());
        }

        ctx.report_progress(format!("修复 DirectX：{}", f.relative_path), None, "non-cpp-repair");
        if let Err(e) = std::fs::copy(&src, &target) {
            return fail_partial(
                format!("写入 {} 失败：{e}", f.relative_path),
                journal.files.len(),
            );
        }
        if !sha256_file(&target)
            .map(|h| h.eq_ignore_ascii_case(&f.sha256))
            .unwrap_or(false)
        {
            return fail_partial(
                format!("写后文件校验失败：{}", f.relative_path),
                journal.files.len(),
            );
        }
        if f.register_com {
            let regsvr = PathBuf::from(&win).join(sub).join("regsvr32.exe");
            com_targets.push((f, target, regsvr));
        }
        repaired += 1;
    }

    // COM registration phase: record RegistrationAttempted BEFORE invoking regsvr32 and CHECK exit code!
    for (f, target, regsvr) in com_targets {
        if ctx.is_cancelled() {
            return fail_partial("非 C++ COM 注册已取消。".to_string(), journal.files.len());
        }
        if has_reparse_point_in_chain(&target) || has_reparse_point_in_chain(&regsvr) {
            return fail_partial(
                format!("COM 注册路径包含重解析点：{}", f.relative_path),
                journal.files.len(),
            );
        }
        if !sha256_file(&target)
            .map(|h| h.eq_ignore_ascii_case(&f.sha256))
            .unwrap_or(false)
        {
            return fail_partial(
                format!("COM 注册前文件校验失败：{}", f.relative_path),
                journal.files.len(),
            );
        }
        if let Some(entry) = journal
            .files
            .iter_mut()
            .find(|b| b.name == f.name && b.architecture == f.architecture)
        {
            entry.registration_attempted = true;
        }
        if let Err(e) = write_non_cpp_journal(&journal_path, &journal) {
            return fail_partial(e, journal.files.len());
        }
        let st = Command::new(&regsvr)
            .args(["/s", target.to_string_lossy().as_ref()])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .status();
        match st {
            Ok(s) if s.success() => {}
            Ok(s) => {
                return fail_partial(
                    format!(
                        "COM 注册失败（{}，退出码 {:?}）；已保留恢复记录。",
                        f.relative_path,
                        s.code()
                    ),
                    journal.files.len(),
                );
            }
            Err(e) => {
                return fail_partial(
                    format!("启动 regsvr32 注册 {} 失败：{e}；已保留恢复记录。", f.relative_path),
                    journal.files.len(),
                );
            }
        }
    }

    if !journal.files.is_empty() {
        journal.complete = true;
        if let Err(e) = write_non_cpp_journal(&journal_path, &journal) {
            return fail_partial(e, journal.files.len());
        }
    }
    OperationResult::ok(format!(
        "非 C++ (DirectX) 运行库修复完成，共处理 {repaired} 个文件。"
    ))
}

fn restore_non_cpp_in(state_dir: &Path, win_root: &Path, catalog: &NonCppCatalog) -> OperationResult {
    let journal_path = state_dir.join("journal.json");
    if !journal_path.exists() {
        return OperationResult::ok("未检测到待恢复的非 C++ 修复备份。");
    }
    if has_reparse_point_in_chain(&journal_path) {
        return OperationResult::unknown("非 C++ 恢复日志路径含重解析点，未清理。");
    }
    let bytes = match std::fs::read(&journal_path) {
        Ok(b) => b,
        Err(e) => return OperationResult::unknown(format!("读取非 C++ 恢复日志失败：{e}")),
    };
    let mut journal: NonCppJournal = match serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes)) {
        Ok(j) => j,
        Err(e) => return OperationResult::unknown(format!("非 C++ 恢复日志格式损坏，未清理：{e}")),
    };
    if journal.files.is_empty() {
        return OperationResult::unknown("非 C++ 恢复日志范围为空，未清理。");
    }
    journal.complete = false;
    if let Err(e) = write_non_cpp_journal(&journal_path, &journal) {
        return OperationResult::unknown(e);
    }

    let mut restored = 0usize;
    for b in journal.files.iter().rev() {
        let Some(f) = catalog
            .files
            .iter()
            .find(|x| x.name == b.name && x.architecture == b.architecture && !x.os_managed)
        else {
            return OperationResult::unknown(format!("备份项不在固定 DirectX 清单内：{}", b.name));
        };
        if !b.applied_hash.eq_ignore_ascii_case(&f.sha256) {
            return OperationResult::unknown(format!("备份与固定清单哈希不符：{}", b.name));
        }
        let sub = if b.architecture.eq_ignore_ascii_case("x64") {
            "System32"
        } else {
            "SysWOW64"
        };
        let target = win_root.join(sub).join(&b.name);
        if has_reparse_point_in_chain(&target) {
            return OperationResult::unknown(format!("目标路径含重解析点，未覆盖：{}", target.display()));
        }
        let bak = state_dir.join(format!("{}-{}.bak", b.architecture, b.name));
        if b.before_hash != "missing" {
            if has_reparse_point_in_chain(&bak)
                || !bak.is_file()
                || !sha256_file(&bak)
                    .map(|h| h.eq_ignore_ascii_case(&b.before_hash))
                    .unwrap_or(false)
            {
                return OperationResult::unknown(format!("备份文件缺失或哈希不可信：{}", bak.display()));
            }
        }
        let current = if target.is_file() {
            match sha256_file(&target) {
                Ok(h) => h,
                Err(e) => return OperationResult::unknown(format!("读取目标文件哈希失败：{e}")),
            }
        } else {
            "missing".to_string()
        };
        if !current.eq_ignore_ascii_case(&b.before_hash) {
            // CRITICAL: verify current hash matches AppliedHash before deleting or overwriting!
            if !current.eq_ignore_ascii_case(&b.applied_hash) {
                return OperationResult::unknown(format!(
                    "文件已由其他操作改变，未覆盖或删除：{}",
                    b.name
                ));
            }
            if b.before_hash == "missing" {
                // Re-verify right before delete
                if !sha256_file(&target)
                    .map(|h| h.eq_ignore_ascii_case(&b.applied_hash))
                    .unwrap_or(false)
                {
                    return OperationResult::unknown(format!("删除前文件哈希已变化：{}", b.name));
                }
                if let Err(e) = std::fs::remove_file(&target) {
                    return OperationResult::unknown(format!("移除新建文件 {} 失败：{e}", b.name));
                }
            } else {
                if let Err(e) = std::fs::copy(&bak, &target) {
                    return OperationResult::unknown(format!("恢复 {} 失败：{e}", b.name));
                }
            }
        }
        let after = if target.is_file() {
            sha256_file(&target).unwrap_or_default()
        } else {
            "missing".to_string()
        };
        if !after.eq_ignore_ascii_case(&b.before_hash) {
            return OperationResult::unknown(format!("恢复后哈希复核失败：{}", b.name));
        }
        if b.before_hash != "missing" && !b.acl.is_empty() {
            let cur_sddl = inspect_file_acl(&target).map(|a| a.sddl).unwrap_or_default();
            if cur_sddl != b.acl {
                if let Err(e) = apply_dacl_from_sddl(&target, &b.acl) {
                    return OperationResult::unknown(format!("恢复原权限失败（{}）：{e}", b.name));
                }
            }
        }
        restored += 1;
    }

    if journal.files.iter().any(|b| b.registration_attempted) {
        let mut op = OperationResult::unknown(
            "文件已恢复；COM 注册变更不能证明已撤销，记录继续保留。这不是完整系统恢复。",
        );
        op.is_partial = true;
        return op;
    }

    if let Some(parent) = state_dir.parent() {
        let archived = parent.join(format!(
            "non-cpp-runtime-restored-{}",
            uuid::Uuid::new_v4().simple()
        ));
        if std::fs::rename(state_dir, &archived).is_err() {
            let _ = std::fs::remove_file(&journal_path);
        }
    }
    OperationResult::ok(format!(
        "已核验恢复 {restored} 个非 C++ 运行库修复前文件（备份留存）。"
    ))
}

pub fn restore_non_cpp() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(b) = repair_blocker() {
        return OperationResult::fail(b);
    }
    let catalog: NonCppCatalog = match serde_json::from_str(NON_CPP_CATALOG_JSON) {
        Ok(c) => c,
        Err(e) => return OperationResult::fail(format!("内置 DirectX 清单解析失败：{e}")),
    };
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    restore_non_cpp_in(&non_cpp_state_dir(), Path::new(&win), &catalog)
}

// ---------------- P0-12 & P1-18: Full C++ Reinstall (repair_high_fps) ----------------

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

fn validate_safe_relative_asset_path(rel: &str) -> Result<PathBuf, String> {
    if rel.is_empty() || rel.starts_with('/') || rel.starts_with('\\') || rel.contains(':') {
        return Err(format!("原包相对路径非法：{rel}"));
    }
    let mut out = PathBuf::new();
    for seg in rel.split(['/', '\\']) {
        if seg.is_empty() || seg == "." || seg == ".." {
            return Err(format!("原包相对路径非法：{rel}"));
        }
        out.push(seg);
    }
    Ok(out)
}

/// P0-12: Stages official C++ package files while PRESERVING relative subdirectory structure so
/// `vcRuntimeAdditional_*/cab1.cab` NEVER overwrites `vcRuntimeMinimum_*/cab1.cab`!
/// Returns staged `.msi` paths ordered with `Minimum` before `Additional`.
fn stage_official_cpp_package_files(
    root: &Path,
    stage_dir: &Path,
    files: &[OfficialCppFile],
) -> Result<Vec<PathBuf>, String> {
    let mut staged_msis = Vec::new();
    for f in files {
        let rel = validate_safe_relative_asset_path(&f.path)?;
        let src = root.join(&rel);
        if !src.is_file() {
            if f.path.to_ascii_lowercase().ends_with(".exe") {
                continue;
            }
            return Err(format!("缺少配套安装包文件：{}", f.path));
        }
        if has_reparse_point_in_chain(&src) {
            return Err(format!("安装源包含重解析点：{}", f.path));
        }
        let dst = stage_dir.join(&rel);
        if let Some(parent) = dst.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|e| format!("创建暂存子目录失败（{}）：{e}", f.path))?;
        }
        std::fs::copy(&src, &dst).map_err(|e| format!("暂存 {} 失败：{e}", f.path))?;
        let ok_hash = std::fs::metadata(&dst)
            .map(|m| m.len() == f.bytes)
            .unwrap_or(false)
            && sha256_file(&dst)
                .map(|h| h.eq_ignore_ascii_case(&f.sha256))
                .unwrap_or(false);
        if !ok_hash {
            return Err(format!("文件 SHA-256 校验未通过：{}", f.path));
        }
        if f.path.to_ascii_lowercase().ends_with(".msi") {
            staged_msis.push(dst);
        }
    }
    // Install Minimum before Additional when both exist (e.g. 2012/2013)
    staged_msis.sort_by_key(|p| {
        let low = p.to_string_lossy().to_ascii_lowercase();
        if low.contains("minimum") {
            0u8
        } else if low.contains("additional") {
            1u8
        } else {
            2u8
        }
    });
    Ok(staged_msis)
}

fn legacy_exe_install_args(year: &str) -> &'static [&'static str] {
    if year == "2005" {
        &["/Q", "/C:msiexec.exe /i vcredist.msi /qn /norestart"]
    } else if year == "2008" {
        &["/Q", "/norestart"]
    } else if year == "2010" {
        &["/q", "/norestart"]
    } else {
        &["/install", "/quiet", "/norestart"]
    }
}

#[cfg(test)]
fn is_install_exit_code_success(code: Option<i32>) -> (bool, bool) {
    // Returns (ok, needs_reboot). NEVER silently treat 1638 as success!
    match code {
        Some(0) => (true, false),
        Some(3010) => (true, true),
        _ => (false, false),
    }
}

fn complete_msi_media(root: &Path, pkg: &OfficialCppPackage) -> bool {
    pkg.files.iter().any(|f| f.path.to_ascii_lowercase().ends_with(".msi"))
        && pkg.files.iter().all(|f| {
            let path = root.join(&f.path);
            !has_reparse_point_in_chain(&path)
                && std::fs::metadata(&path).is_ok_and(|m| m.len() == f.bytes)
                && sha256_file(&path).is_ok_and(|h| h.eq_ignore_ascii_case(&f.sha256))
        })
}

fn verify_official_cpp_assets(
    root: &Path,
    packages: &[OfficialCppPackage],
) -> (Vec<String>, String, Vec<String>) {
    let mut entries = Vec::new();
    let mut fp_lines = Vec::new();
    let mut missing = Vec::new();
    for pkg in packages {
        let mut all_ok = true;
        let mut exe_ok = false;
        let mut pkg_missing = Vec::new();
        for f in &pkg.files {
            let full = root.join(f.path.replace('/', "\\"));
            let ok = !has_reparse_point_in_chain(&full)
                && std::fs::metadata(&full)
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
                "官方原包 SHA-256 校验就绪，将先受控卸载旧版再安装"
            } else if exe_ok {
                "按需下载官方原包 SHA-256 校验就绪，将先受控卸载旧版再安装"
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
    let root = resolve_official_cpp_asset_dir(&packages);
    let (mut entries, cpp_fp, missing) = verify_official_cpp_assets(&root, &packages);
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
    let v14_fp = v14
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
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
    let expected_fp = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected_fp) {
        return OperationResult::fail("全量修复预览指纹已变化，请重新预览确认。");
    }
    let packages = match official_cpp_catalog() {
        Ok(p) => p,
        Err(e) => return OperationResult::fail(e),
    };
    let root = resolve_official_cpp_asset_dir(&packages);
    let mut installed_legacy = 0usize;
    let mut retained = 0;
    let mut attempted = false;
    let mut result = (|| {
    for (idx, pkg) in packages.iter().enumerate() {
        if ctx.is_cancelled() { return OperationResult::fail("全量修复已取消。"); }
        let pct = 5 + ((idx * 65) / packages.len().max(1)) as i32;
        let Some(source_version) = parse_ver4(&pkg.version) else {
            return OperationResult::fail("旧版运行库版本无法确认。");
        };
        let existing: Vec<_> = enumerate_legacy_cpp_msi_products().into_iter()
            .filter(|(_,name,_,arch)| arch.eq_ignore_ascii_case(&pkg.arch) && name.contains(&pkg.year))
            .collect();
        if existing.iter().any(|(_,_,v,_)| parse_ver4(v).is_none()) {
            return OperationResult::fail("无法确认已安装运行库版本，停止当前组。");
        }
        if existing.iter().any(|(_,_,v,_)| parse_ver4(v).is_some_and(|v| v > source_version)) {
            retained += 1;
            continue;
        }

        // Stage a complete verified set before the first uninstall of this year/architecture.
        let (stage_dir, installers) = if complete_msi_media(&root, pkg) {
            let base = admin_stage_base_dir();
            let stage_dir = base.join(format!(
                "cpp-{}-{}-{}",
                pkg.year,
                pkg.arch,
                uuid::Uuid::new_v4().simple()
            ));
            let mk = if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
                std::fs::create_dir_all(&stage_dir).map_err(|e| e.to_string())
            } else {
                ensure_admin_only_directory(&base)
                    .and_then(|()| ensure_admin_only_directory(&stage_dir))
            };
            if let Err(e) = mk {
                return OperationResult::fail(format!("创建受保护 MSI 暂存目录失败：{e}"));
            }
            match stage_official_cpp_package_files(&root, &stage_dir, &pkg.files) {
                Ok(v) if !v.is_empty() => (stage_dir, v),
                _ => {
                    let _ = std::fs::remove_dir_all(&stage_dir);
                    return OperationResult::fail("旧版 MSI 暂存核验失败，未卸载当前组。");
                }
            }
        } else {
            let Some(exe) = pkg.files.iter().find(|f| f.path.to_ascii_lowercase().ends_with(".exe")) else {
                return OperationResult::fail("缺少完整安装介质。");
            };
            match stage_verified_installer(&root.join(&exe.path), exe.bytes, &exe.sha256, "vcredist.exe") {
                Ok((dir, path)) => (dir, vec![path]),
                Err(e) => return OperationResult::fail(e),
            }
        };
        for (code, dn, _, _) in existing {
            if ctx.is_cancelled() { return OperationResult::fail("全量修复已取消。"); }
            let code_w = to_wide(&code);
            attempted = true;
            ctx.report_progress(format!("正在卸载旧版 {dn}…"), Some(pct), "high-fps-repair");
            match run_tracked_installer_process(ctx,
                Path::new("msiexec.exe"),
                &["/x", &code, "/qn", "/norestart"],
                None,
            ) {
                Ok(Some(3010 | 1641)) => {
                    let mut op = OperationResult::fail(format!(
                        "卸载旧版 {dn} 要求重启系统；已停止后续安装，请重启后重试全量修复。"
                    ));
                    op.is_partial = true;
                    op.requires_reboot = true;
                    return op;
                }
                Ok(Some(0)) | Ok(Some(1605)) => {
                    if unsafe { MsiQueryProductStateW(code_w.as_ptr()) } != -1 {
                        return OperationResult::fail(format!(
                            "卸载旧版 {dn} 后组件仍存在，未继续安装原包。"
                        ));
                    }
                }
                Ok(c) => {
                    return OperationResult::fail(format!("卸载旧版 {dn} 失败（退出码 {c:?}）。"));
                }
                Err(e) => return OperationResult::fail(e),
            }
        }
        for path in installers {
            attempted = true;
            let run = if path.extension().is_some_and(|s| s.eq_ignore_ascii_case("msi")) {
                run_tracked_installer_process(ctx, Path::new("msiexec.exe"),
                    &["/i", &path.to_string_lossy(), "/qn", "/norestart"], path.parent())
            } else {
                run_tracked_installer_process(ctx, &path, legacy_exe_install_args(&pkg.year), path.parent())
            };
            match run {
                Ok(Some(0)) => {}
                Ok(Some(3010 | 1641)) => return reboot_pending(),
                Ok(code) => return OperationResult::fail(format!("VC++ {} {} 安装失败（{code:?}）。",pkg.year,pkg.arch)),
                Err(e) => return OperationResult::fail(e),
            }
        }
        let _ = std::fs::remove_dir_all(&stage_dir);
        installed_legacy += 1;
    }
    let mut v14 = repair_vc14(ctx, preview["v14Fingerprint"].as_str().unwrap_or(""), 0, false, baseline);
    v14.message = format!("旧版安装完成 {installed_legacy} 组，保留较新版本 {retained} 组。{}", v14.message);
    v14
    })();
    if attempted && !result.success {
        result.is_partial = true;
        result.outcome_unknown |= app_data_root().join("runtime-repair-active.json").exists();
    }
    result
}

// ---------------- Safe Mode Uninstall & SafeBoot MSIServer Temporary Enable/Restore ----------------

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct SafeInstallerEntry {
    exists: bool,
    has_default: bool,
    default: Option<String>,
    kind: i32,
    other_hash: String,
    subkeys: i32,
    owner: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
struct SafeInstallerState {
    mode: i32,
    elevated: bool,
    service_exists: bool,
    disabled: bool,
    service_state: u32,
    entry: SafeInstallerEntry,
    service_pid: i32,
    service_start_ticks: i64,
}

#[derive(Debug, Clone)]
struct SafeInstallerPreparation {
    required: bool,
    can_enable: bool,
    fingerprint: String,
    detail: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct SafeInstallerJournal {
    id: String,
    mode: i32,
    before: SafeInstallerEntry,
    was_running: bool,
    owner_pid: i32,
    owner_start_ticks: i64,
    write_intent: bool,
    start_intent: bool,
    service_pid: i32,
    service_start_ticks: i64,
}

const SAFE_INSTALLER_MARKER: &str = "DeltaNFDTemporaryInstaller";

fn safe_boot_msiserver_key(mode: i32) -> Result<&'static str, String> {
    match mode {
        1 => Ok(r"SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\MSIServer"),
        2 => Ok(r"SYSTEM\CurrentControlSet\Control\SafeBoot\Network\MSIServer"),
        _ => Err("未知安全模式。".to_string()),
    }
}

fn safe_installer_journal_path() -> PathBuf {
    app_data_root().join("safe-installer-active.json")
}

fn query_msiserver_state() -> Result<(u32, u32), String> {
    use windows_sys::Win32::System::Services::{
        CloseServiceHandle, OpenSCManagerW, OpenServiceW, QueryServiceStatusEx, SC_MANAGER_CONNECT,
        SC_STATUS_PROCESS_INFO, SERVICE_QUERY_STATUS, SERVICE_STATUS_PROCESS,
    };
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err("无法连接 SCM。".to_string());
    }
    let wname = to_wide("msiserver");
    let svc = unsafe { OpenServiceW(scm, wname.as_ptr(), SERVICE_QUERY_STATUS) };
    if svc.is_null() {
        unsafe { CloseServiceHandle(scm) };
        return Err("无法打开 Windows Installer (msiserver) 服务。".to_string());
    }
    let mut ssp: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
    let mut needed = 0u32;
    let ok = unsafe {
        QueryServiceStatusEx(
            svc,
            SC_STATUS_PROCESS_INFO,
            &mut ssp as *mut _ as *mut u8,
            std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut needed,
        )
    };
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    if ok != 0 {
        Ok((ssp.dwCurrentState, ssp.dwProcessId))
    } else {
        Err("查询 Windows Installer 服务状态失败。".to_string())
    }
}

fn is_msiserver_disabled() -> bool {
    let w = to_wide(r"SYSTEM\CurrentControlSet\Services\msiserver");
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, w.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        != ERROR_SUCCESS
    {
        return false;
    }
    let disabled = read_reg_dword(hkey, "Start") == Some(4);
    unsafe {
        RegCloseKey(hkey);
    }
    disabled
}

fn control_msiserver(start: bool) -> Result<(), String> {
    use windows_sys::Win32::Foundation::{ERROR_SERVICE_ALREADY_RUNNING, ERROR_SERVICE_NOT_ACTIVE};
    use windows_sys::Win32::System::Services::{
        CloseServiceHandle, ControlService, OpenSCManagerW, OpenServiceW, QueryServiceStatusEx,
        StartServiceW, SC_MANAGER_CONNECT, SC_STATUS_PROCESS_INFO, SERVICE_CONTROL_STOP,
        SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START, SERVICE_STATUS,
        SERVICE_STATUS_PROCESS, SERVICE_STOP, SERVICE_STOPPED,
    };
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err("无法连接 SCM。".to_string());
    }
    let wname = to_wide("msiserver");
    let svc = unsafe {
        OpenServiceW(
            scm,
            wname.as_ptr(),
            SERVICE_QUERY_STATUS | if start { SERVICE_START } else { SERVICE_STOP },
        )
    };
    if svc.is_null() {
        unsafe { CloseServiceHandle(scm) };
        return Err("无法打开 Windows Installer 服务进行控制。".to_string());
    }
    let ctrl = if start {
        if unsafe { StartServiceW(svc, 0, std::ptr::null()) } != 0 {
            Ok(())
        } else {
            let e = std::io::Error::last_os_error();
            if e.raw_os_error() == Some(ERROR_SERVICE_ALREADY_RUNNING as i32) {
                Ok(())
            } else {
                Err(format!("启动 Windows Installer 失败：{e}"))
            }
        }
    } else {
        let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
        if unsafe { ControlService(svc, SERVICE_CONTROL_STOP, &mut st) } != 0 {
            Ok(())
        } else {
            let e = std::io::Error::last_os_error();
            if e.raw_os_error() == Some(ERROR_SERVICE_NOT_ACTIVE as i32) {
                Ok(())
            } else {
                Err(format!("停止 Windows Installer 失败：{e}"))
            }
        }
    };
    if let Err(e) = ctrl {
        unsafe {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
        return Err(e);
    }
    let target = if start {
        SERVICE_RUNNING
    } else {
        SERVICE_STOPPED
    };
    let deadline = Instant::now() + Duration::from_secs(12);
    let mut reached = false;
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
            && ssp.dwCurrentState == target
        {
            reached = true;
            break;
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    if reached {
        Ok(())
    } else {
        Err("等待 Windows Installer 服务状态切换超时。".to_string())
    }
}

fn read_safeboot_entry(mode: i32) -> Result<SafeInstallerEntry, String> {
    let key_path = safe_boot_msiserver_key(mode)?;
    let wsub = to_wide(key_path);
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc == ERROR_FILE_NOT_FOUND {
        return Ok(SafeInstallerEntry {
            exists: false,
            has_default: false,
            default: None,
            kind: 0,
            other_hash: sha256_bytes(b"[]"),
            subkeys: 0,
            owner: None,
        });
    }
    if rc != ERROR_SUCCESS {
        return Err(format!("读取 SafeBoot\\MSIServer 失败（Win32 {rc}）"));
    }
    let mut subkeys = 0u32;
    let mut val_count = 0u32;
    let _ = unsafe {
        RegQueryInfoKeyW(
            hkey,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut subkeys,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut val_count,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };

    let mut has_default = false;
    let mut default_val: Option<String> = None;
    let mut default_kind = 0i32;
    let mut owner: Option<String> = None;
    let mut other_vals: Vec<(String, u32, String)> = Vec::new();

    for idx in 0..val_count {
        let mut nbuf = [0u16; 256];
        let mut nlen = nbuf.len() as u32;
        let mut ty = 0u32;
        let mut dlen = 0u32;
        if unsafe {
            RegEnumValueW(
                hkey,
                idx,
                nbuf.as_mut_ptr(),
                &mut nlen,
                std::ptr::null_mut(),
                &mut ty,
                std::ptr::null_mut(),
                &mut dlen,
            )
        } != ERROR_SUCCESS
        {
            continue;
        }
        let mut dbuf = vec![0u8; dlen as usize];
        let mut nlen2 = nbuf.len() as u32;
        let mut dlen2 = dlen;
        if unsafe {
            RegEnumValueW(
                hkey,
                idx,
                nbuf.as_mut_ptr(),
                &mut nlen2,
                std::ptr::null_mut(),
                &mut ty,
                dbuf.as_mut_ptr(),
                &mut dlen2,
            )
        } != ERROR_SUCCESS
        {
            continue;
        }
        let vname = String::from_utf16_lossy(&nbuf[..nlen2 as usize]);
        let decode_str = |b: &[u8]| -> String {
            let u16s: Vec<u16> = b
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
            String::from_utf16_lossy(&u16s[..end])
        };
        if vname.is_empty() {
            has_default = true;
            default_kind = if ty == REG_SZ { 1 } else { ty as i32 };
            default_val = if ty == REG_SZ || ty == REG_EXPAND_SZ {
                Some(decode_str(&dbuf))
            } else {
                None
            };
        } else if vname == SAFE_INSTALLER_MARKER {
            owner = if ty == REG_SZ {
                Some(decode_str(&dbuf))
            } else {
                Some("<unknown>".to_string())
            };
        } else {
            other_vals.push((vname, ty, hex_upper(&dbuf)));
        }
    }
    unsafe {
        RegCloseKey(hkey);
    }
    other_vals.sort_by(|a, b| a.0.cmp(&b.0));
    let other_json = serde_json::to_vec(&other_vals).unwrap_or_else(|_| b"[]".to_vec());
    Ok(SafeInstallerEntry {
        exists: true,
        has_default,
        default: default_val,
        kind: default_kind,
        other_hash: sha256_bytes(&other_json),
        subkeys: subkeys as i32,
        owner,
    })
}

fn capture_safe_installer_state(override_mode: Option<i32>) -> Result<SafeInstallerState, String> {
    let actual_mode = unsafe { GetSystemMetrics(67) };
    let leaf_mode = override_mode.unwrap_or(if actual_mode == 1 || actual_mode == 2 {
        actual_mode
    } else {
        1
    });
    let entry = read_safeboot_entry(leaf_mode)?;
    match query_msiserver_state() {
        Ok((svc_state, pid)) => {
            let svc_pid = if svc_state == 4 { pid as i32 } else { 0 };
            let svc_ticks = if svc_pid > 0 {
                read_process_start_utc_ticks(pid)
            } else {
                0
            };
            Ok(SafeInstallerState {
                mode: actual_mode,
                elevated: is_elevated(),
                service_exists: true,
                disabled: is_msiserver_disabled(),
                service_state: svc_state,
                entry,
                service_pid: svc_pid,
                service_start_ticks: svc_ticks,
            })
        }
        Err(_) => Ok(SafeInstallerState {
            mode: actual_mode,
            elevated: is_elevated(),
            service_exists: false,
            disabled: false,
            service_state: 0,
            entry,
            service_pid: 0,
            service_start_ticks: 0,
        }),
    }
}

fn preview_safe_installer() -> SafeInstallerPreparation {
    if safe_installer_journal_path().exists() {
        return SafeInstallerPreparation {
            required: true,
            can_enable: false,
            fingerprint: String::new(),
            detail: "上次临时 Installer 设置仍待恢复，请先点击“恢复临时 Installer 设置”。".to_string(),
        };
    }
    let state = match capture_safe_installer_state(None) {
        Ok(s) => s,
        Err(e) => {
            return SafeInstallerPreparation {
                required: true,
                can_enable: false,
                fingerprint: String::new(),
                detail: format!("Installer 准备状态无法核对：{e}"),
            };
        }
    };
    if !(state.mode == 1 || state.mode == 2) || state.service_state == 4 {
        return SafeInstallerPreparation {
            required: false,
            can_enable: false,
            fingerprint: String::new(),
            detail: "当前无需临时启用 Installer。".to_string(),
        };
    }
    let reason = if !state.elevated {
        "需要管理员权限。"
    } else if !state.service_exists {
        "Windows Installer 服务不存在或不可查询。"
    } else if state.disabled {
        "服务被禁用，请在正常模式核对；不会修改服务启动类型。"
    } else if state.service_state != 1 {
        "Installer 服务正处于过渡状态，请稍后重试。"
    } else if state.entry.owner.is_some() {
        "SafeBoot 项带有未知临时归属，保留并拒绝覆盖。"
    } else if state.entry.has_default
        && (state.entry.kind != 1
            || !state
                .entry
                .default
                .as_deref()
                .is_some_and(|d| d.eq_ignore_ascii_case("Service")))
    {
        "现有 SafeBoot 默认值不是预期的 Service，保留并拒绝覆盖。"
    } else if installer_busy() || has_pending_installation_review().is_some() {
        "安装事务或安装器状态未确认，不能临时修改服务。"
    } else {
        ""
    };
    let fp = sha256_bytes(serde_json::to_vec(&state).unwrap_or_default().as_slice());
    let detail = if !reason.is_empty() {
        reason.to_string()
    } else {
        format!(
            "将备份当前值，仅临时设置 SafeBoot\\{}\\MSIServer 的服务准入并尝试启动 Windows Installer。卸载结束后恢复；不会更改 BCD 或服务启动类型。",
            if state.mode == 1 { "Minimal" } else { "Network" }
        )
    };
    SafeInstallerPreparation {
        required: true,
        can_enable: reason.is_empty(),
        fingerprint: fp,
        detail,
    }
}

fn persist_safe_journal(path: &Path, journal: &SafeInstallerJournal, initial: bool) -> Result<(), String> {
    use std::io::Write;
    let bytes = serde_json::to_vec_pretty(journal).map_err(|e| e.to_string())?;
    let tmp = path.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
    let result = (|| -> Result<(), String> {
        let mut f = std::fs::OpenOptions::new().write(true).create_new(true).open(&tmp).map_err(|e| e.to_string())?;
        f.write_all(&bytes).and_then(|_| f.sync_all()).map_err(|e| e.to_string())?;
        drop(f);
        let src = to_wide(&tmp.to_string_lossy());
        let dst = to_wide(&path.to_string_lossy());
        let flags = if initial { 0 } else { MOVEFILE_REPLACE_EXISTING };
        if unsafe { MoveFileExW(src.as_ptr(), dst.as_ptr(), flags) } == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        Ok(())
    })();
    if result.is_err() { let _ = std::fs::remove_file(&tmp); }
    result.map_err(|e| format!("保存临时 Installer 恢复记录失败，停止后续操作：{e}"))
}

fn enable_temp_safe_installer(expected_fp: &str) -> Result<(), String> {
    let prep = preview_safe_installer();
    if !prep.required || !prep.can_enable || !prep.fingerprint.eq_ignore_ascii_case(expected_fp) {
        return Err(format!("Installer 准备状态已变化，请重新预览确认。{}", prep.detail));
    }
    let state = capture_safe_installer_state(None)?;
    let id = uuid::Uuid::new_v4().hyphenated().to_string();
    let mut journal = SafeInstallerJournal {
        id: id.clone(),
        mode: state.mode,
        before: state.entry,
        was_running: false,
        owner_pid: std::process::id() as i32,
        owner_start_ticks: current_process_start_utc_ticks()?,
        write_intent: true,
        start_intent: false,
        service_pid: 0,
        service_start_ticks: 0,
    };
    let jp = safe_installer_journal_path();
    if let Some(p) = jp.parent() {
        let _ = std::fs::create_dir_all(p);
    }
    persist_safe_journal(&jp, &journal, true)?;
    write_safeboot_temp_msiserver(state.mode, &id)?;
    journal.start_intent = true;
    persist_safe_journal(&jp, &journal, false)?;
    control_msiserver(true)?;
    let started = capture_safe_installer_state(Some(state.mode))?;
    if started.service_state != 4 || started.service_pid <= 0 || started.service_start_ticks <= 0 {
        return Err("Windows Installer 未进入已确认的运行状态，未启动卸载。".to_string());
    }
    journal.service_pid = started.service_pid;
    journal.service_start_ticks = started.service_start_ticks;
    persist_safe_journal(&jp, &journal, false)?;
    Ok(())
}

fn write_safeboot_temp_msiserver(mode: i32, owner_id: &str) -> Result<(), String> {
    let key_path = safe_boot_msiserver_key(mode)?;
    let wsub = to_wide(key_path);
    let mut hkey: HKEY = std::ptr::null_mut();
    let mut disp = 0u32;
    let rc = unsafe {
        RegCreateKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            std::ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if rc != ERROR_SUCCESS {
        return Err(format!("写入 SafeBoot\\MSIServer 失败（Win32 {rc}）"));
    }
    let empty_w = to_wide("");
    let svc_w = to_wide("Service");
    let marker_w = to_wide(SAFE_INSTALLER_MARKER);
    let id_w = to_wide(owner_id);
    let r1 = unsafe {
        RegSetValueExW(
            hkey,
            marker_w.as_ptr(),
            0,
            REG_SZ,
            id_w.as_ptr() as *const u8,
            (id_w.len() * 2) as u32,
        )
    };
    let r2 = unsafe {
        RegSetValueExW(
            hkey,
            empty_w.as_ptr(),
            0,
            REG_SZ,
            svc_w.as_ptr() as *const u8,
            (svc_w.len() * 2) as u32,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if r1 == ERROR_SUCCESS && r2 == ERROR_SUCCESS {
        Ok(())
    } else {
        Err(format!("写入 SafeBoot\\MSIServer 值失败（{r1}/{r2}）"))
    }
}

fn restore_safeboot_entry(mode: i32, before: &SafeInstallerEntry, id: &str) -> Result<(), String> {
    let now = read_safeboot_entry(mode)?;
    if now == *before {
        return Ok(());
    }
    let ours = now.owner.as_deref() == Some(id)
        && (!now.has_default
            || (now.kind == 1
                && now
                    .default
                    .as_deref()
                    .is_some_and(|d| d.eq_ignore_ascii_case("Service"))));
    let empty_create = !before.exists && now.exists && now.owner.is_none() && !now.has_default;
    if (!ours && !empty_create) || now.other_hash != before.other_hash || now.subkeys != before.subkeys
    {
        return Err("SafeBoot 项发生外部变化或归属不匹配，未覆盖或删除。".to_string());
    }
    let key_path = safe_boot_msiserver_key(mode)?;
    let wsub = to_wide(key_path);
    if !before.exists {
        let rc = unsafe { RegDeleteKeyW(HKEY_LOCAL_MACHINE, wsub.as_ptr()) };
        if rc == ERROR_SUCCESS || rc == ERROR_FILE_NOT_FOUND {
            return Ok(());
        }
        return Err(format!("删除临时 SafeBoot\\MSIServer 键失败（Win32 {rc}）"));
    }
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
            &mut hkey,
        )
    };
    if rc != ERROR_SUCCESS {
        return Err(format!("打开 SafeBoot\\MSIServer 恢复原值失败（Win32 {rc}）"));
    }
    let marker_w = to_wide(SAFE_INSTALLER_MARKER);
    unsafe {
        let _ = RegDeleteValueW(hkey, marker_w.as_ptr());
    }
    let empty_w = to_wide("");
    if before.has_default {
        if let Some(ref val) = before.default {
            let vw = to_wide(val);
            let _ = unsafe {
                RegSetValueExW(
                    hkey,
                    empty_w.as_ptr(),
                    0,
                    REG_SZ,
                    vw.as_ptr() as *const u8,
                    (vw.len() * 2) as u32,
                )
            };
        }
    } else {
        unsafe {
            let _ = RegDeleteValueW(hkey, empty_w.as_ptr());
        }
    }
    unsafe { RegCloseKey(hkey) };
    Ok(())
}

pub fn recover_safe_installer() -> OperationResult {
    let path = safe_installer_journal_path();
    if !path.exists() {
        return OperationResult::ok("核对完成：当前无挂起的临时 Windows Installer 修改记录。");
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(reason) = has_pending_installation_review() {
        return OperationResult::unknown(format!("{reason} 未停止服务，临时 Installer 恢复记录保留。"));
    }
    let bytes = match std::fs::read(&path) {
        Ok(b) => b,
        Err(e) => return OperationResult::unknown(format!("临时 Installer 记录不可读，已保留：{e}")),
    };
    let journal: SafeInstallerJournal = match serde_json::from_slice(delta_v1_backend_sdk::strip_utf8_bom_bytes(&bytes)) {
        Ok(j) => j,
        Err(e) => return OperationResult::unknown(format!("临时 Installer 记录格式无效，已保留：{e}")),
    };
    if uuid::Uuid::parse_str(&journal.id).is_err() || !matches!(journal.mode, 1 | 2) {
        return OperationResult::unknown("临时 Installer 记录中的安全模式值无效，已保留记录。");
    }
    if !journal.was_running && journal.start_intent {
        {
            let cur = match capture_safe_installer_state(Some(journal.mode)) {
                Ok(s) if s.service_exists => s,
                _ => return OperationResult::unknown("无法确认临时 Installer 状态，保留恢复记录。"),
            };
            if cur.service_state != 1 {
                if cur.service_state != 4 {
                    return OperationResult::unknown(
                        "Installer 服务处于过渡状态，恢复记录保留，请稍后重试。",
                    );
                }
                if journal.service_pid <= 0
                    || journal.service_start_ticks <= 0
                    || (cur.service_pid != journal.service_pid
                        || cur.service_start_ticks != journal.service_start_ticks)
                {
                    return OperationResult::unknown(
                        "Installer 运行身份不是已记录的临时实例，未停止服务；记录保留。",
                    );
                }
                if let Err(e) = control_msiserver(false) {
                    return OperationResult::unknown(format!(
                        "停止临时 Windows Installer 未确认，恢复记录保留：{e}"
                    ));
                }
            }
        }
    }
    if let Err(e) = restore_safeboot_entry(journal.mode, &journal.before, &journal.id) {
        return OperationResult::unknown(format!("恢复 SafeBoot\\MSIServer 原值失败，记录保留：{e}"));
    }
    if !read_safeboot_entry(journal.mode).is_ok_and(|v| v == journal.before) {
        return OperationResult::unknown("临时 Installer 恢复回读未通过，记录保留。");
    }
    let history_dir = app_data_root().join("runtime-repair-history");
    let _ = std::fs::create_dir_all(&history_dir);
    let archived = history_dir.join(format!("{}-safe-installer-restored.json", journal.id));
    if let Err(e) = std::fs::rename(&path, &archived) {
        return OperationResult::unknown(format!("临时 Installer 记录归档失败，保留记录：{e}"));
    }
    OperationResult::ok("已恢复临时 Windows Installer 服务状态与 SafeBoot 原值；未更改系统启动模式。")
}

fn enumerate_legacy_cpp_msi_products() -> Vec<(String, String, String, String)> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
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
            if unsafe {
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
            } != ERROR_SUCCESS
            {
                break;
            }
            idx += 1;
            let sub_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            if !is_braced_non_empty_guid(&sub_name) {
                continue;
            }
            let sub_w = to_wide(&sub_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let dn = read_reg_string(hsub, "DisplayName").unwrap_or_default();
            let dv = registration_version_from_key(hsub);
            unsafe { RegCloseKey(hsub) };
            let low = dn.to_ascii_lowercase();
            let is_legacy_vc = low.contains("microsoft visual c++")
                && (low.contains("2005")
                    || low.contains("2008")
                    || low.contains("2010")
                    || low.contains("2012")
                    || low.contains("2013"));
            if !is_legacy_vc || !low.starts_with("microsoft visual c++ ")
                || !(low.contains("redistributable") || low.contains("minimum runtime") || low.contains("additional runtime"))
                || ["debug", " sdk", " tools"].iter().any(|s| low.contains(s))
                || unsafe { MsiQueryProductStateW(to_wide(&sub_name).as_ptr()) } != 5
                || !msi_get_prop(&sub_name, "Publisher").is_some_and(|p| p.eq_ignore_ascii_case("Microsoft Corporation"))
                || !msi_get_prop(&sub_name, "InstalledProductName").is_some_and(|p| p.eq_ignore_ascii_case(&dn)) {
                continue;
            }
            let upper = sub_name.to_ascii_uppercase();
            if seen.insert(upper.clone()) {
                let arch = infer_arch_from_name(&dn);
                out.push((upper, dn, dv, arch.to_string()));
            }
        }
        unsafe { RegCloseKey(hroot) };
    }
    out
}

pub fn preview_safe_uninstall() -> Value {
    let scan = scan_vc14();
    let legacy = enumerate_legacy_cpp_msi_products();
    let mut entries: Vec<Value> = scan
        .products
        .iter()
        .map(|p| {
            json!({
                "code": p.code,
                "name": p.name,
                "architecture": p.architecture,
                "version": p.version,
                "kind": "msi"
            })
        })
        .collect();
    for (code, name, ver, arch) in legacy {
        if !scan
            .products
            .iter()
            .any(|p| p.code.eq_ignore_ascii_case(&code))
        {
            entries.push(json!({
                "code": code,
                "name": name,
                "architecture": arch,
                "version": ver,
                "kind": "msi"
            }));
        }
    }
    let boot_mode = unsafe { GetSystemMetrics(67) };
    let safe = boot_mode == 1 || boot_mode == 2;
    let prep = preview_safe_installer();
    let blocker = if !safe {
        "安全模式全量卸载仅在 Windows 安全模式下开放。".to_string()
    } else if entries.is_empty() {
        "未发现可安全核验的 C++ 运行库登记，未执行卸载。".to_string()
    } else if prep.required && !prep.can_enable {
        prep.detail.clone()
    } else if let Some(b) = repair_blocker() {
        b
    } else if let Some(p) = has_pending_installation_review() {
        p
    } else {
        String::new()
    };
    let fp = sha256_bytes(
        json!({
            "entries": entries,
            "required": prep.required,
            "canEnable": prep.can_enable,
            "prepFp": prep.fingerprint
        })
        .to_string()
        .as_bytes(),
    );
    json!({
        "canRun": blocker.is_empty(),
        "blocker": blocker,
        "fingerprint": fp,
        "entries": entries,
        "requiresTemporaryInstaller": prep.required,
        "temporaryInstallerCanEnable": prep.can_enable,
        "temporaryInstallerDetail": prep.detail
    })
}

fn check_safe_uninstall_temp_installer_permission(
    requires_temp_installer: bool,
    allow_temp_installer: bool,
) -> Result<(), String> {
    if requires_temp_installer && !allow_temp_installer {
        Err("必须明确同意临时启用 Windows Installer 后才能安全模式卸载全部 C++。".to_string())
    } else {
        Ok(())
    }
}

pub fn run_safe_uninstall(
    ctx: &BackendCommandContext,
    fingerprint: &str,
    allow_temp_installer: bool,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let preview = preview_safe_uninstall();
    if !preview
        .get("canRun")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail(
            preview
                .get("blocker")
                .and_then(Value::as_str)
                .unwrap_or("安全模式卸载条件未满足。"),
        );
    }
    let expected = preview
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if fingerprint.is_empty() || !fingerprint.eq_ignore_ascii_case(expected) {
        return OperationResult::fail("预览指纹已变化，请重新预览。");
    }
    let boot_mode = unsafe { GetSystemMetrics(67) };
    if boot_mode != 1 && boot_mode != 2 {
        return OperationResult::fail("当前不在 Windows 安全模式下，已拒绝执行。");
    }

    let prep = preview_safe_installer();
    // STRICT: NEVER write SafeBoot\MSIServer when allowTemporaryInstaller == false!
    if let Err(e) = check_safe_uninstall_temp_installer_permission(prep.required, allow_temp_installer)
    {
        return OperationResult::fail(e);
    }

    let mut temp_enabled = false;
    if prep.required {
        if let Err(e) = enable_temp_safe_installer(&prep.fingerprint) {
            let _ = recover_safe_installer();
            return OperationResult::fail(e);
        }
        temp_enabled = true;
    }

    let entries = preview
        .get("entries")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let mut removed = 0usize;
    let mut any_reboot = false;
    let mut err_msg: Option<String> = None;
    for item in &entries {
        if ctx.is_cancelled() {
            err_msg = Some("安全模式卸载已取消。".to_string());
            break;
        }
        let code = item.get("code").and_then(Value::as_str).unwrap_or("");
        let name = item.get("name").and_then(Value::as_str).unwrap_or(code);
        if code.is_empty() {
            continue;
        }
        ctx.report_progress(format!("正在安全卸载 {name}…"), None, "safe-uninstall");
        match run_tracked_installer_process(ctx,
            Path::new("msiexec.exe"),
            &["/x", code, "/qn", "/norestart"],
            None,
        ) {
            Ok(Some(3010 | 1641)) => {
                any_reboot = true;
                removed += 1;
                err_msg = Some("卸载要求重启，已停止后续操作。".into());
                break;
            }
            Ok(Some(0)) | Ok(Some(1605)) => {
                removed += 1;
            }
            Ok(c) => {
                err_msg = Some(format!("卸载 {name} 失败（退出码 {c:?}）。"));
                break;
            }
            Err(e) => {
                err_msg = Some(e);
                break;
            }
        }
    }

    let restore_res = if temp_enabled {
        recover_safe_installer()
    } else {
        OperationResult::ok("")
    };

    if let Some(err) = err_msg {
        let mut op = OperationResult::fail(format!("{err} {}", restore_res.message));
        op.requires_reboot = any_reboot;
        op.is_partial = removed > 0 || !restore_res.success;
        op.outcome_unknown = !restore_res.success;
        return op;
    }
    if !restore_res.success {
        return OperationResult::unknown(format!(
            "已卸载 {removed} 项 C++ 运行库，但临时 Installer 恢复未确认：{}",
            restore_res.message
        ));
    }
    let msg = format!(
        "安全模式 C++ 全量卸载完成（已卸载 {removed} 项，含 2005–2013 与 14.x）。{}",
        restore_res.message
    );
    if any_reboot {
        OperationResult::ok_reboot(msg)
    } else {
        OperationResult::ok(msg)
    }
}

#[cfg(test)]
mod runtime_fix_tests {
    use super::*;

    #[test]
    fn find_embedded_cab_ranges_detects_synthetic_mscf_headers() {
        let mut blob = vec![0x90u8; 64];
        let mut cab = vec![0u8; 64];
        cab[0..8].copy_from_slice(b"MSCF\0\0\0\0");
        cab[8..12].copy_from_slice(&(64u32).to_le_bytes());
        cab[16..20].copy_from_slice(&(44u32).to_le_bytes());
        cab[24] = 3;
        cab[25] = 1;
        cab[26..28].copy_from_slice(&(1u16).to_le_bytes());
        cab[28..30].copy_from_slice(&(1u16).to_le_bytes());
        blob.extend_from_slice(&cab);
        blob.extend_from_slice(&[0u8; 32]);
        let ranges = find_embedded_cab_ranges(&blob);
        assert_eq!(ranges, vec![(64, 128)]);
    }

    #[test]
    fn pinned_vc14_baseline_specs_match_official_microsoft_hashes() {
        assert_eq!(pinned_vc14_baseline_spec(1, "x64").unwrap().0, 25_635_768);
        assert_eq!(pinned_vc14_baseline_spec(1, "x86").unwrap().0, 13_953_392);
        assert_eq!(pinned_vc14_baseline_spec(3, "x64").unwrap().0, 18_863_624);
        assert_eq!(pinned_vc14_baseline_spec(3, "x86").unwrap().0, 6_919_464);
        assert!(pinned_vc14_baseline_spec(0, "x64").is_none());
    }

    #[test]
    fn p0_11_nested_cab_discovery_and_dll_only_indexing() {
        let tmp = std::env::temp_dir().join(format!(
            "deltanfd-p0-11-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let min_dir = tmp
            .join("x64")
            .join("packages")
            .join("vcRuntimeMinimum_amd64");
        let add_dir = tmp
            .join("x64")
            .join("packages")
            .join("vcRuntimeAdditional_amd64");
        std::fs::create_dir_all(&min_dir).unwrap();
        std::fs::create_dir_all(&add_dir).unwrap();

        let min_cab = min_dir.join("cab1.cab");
        let add_cab = add_dir.join("cab1.cab");
        let min_msi = min_dir.join("vc_runtimeMinimum_x64.msi");
        let dll_loose = tmp.join("x64").join("vcruntime140.dll");
        let dll_cab_name = tmp.join("x64").join("msvcp140.dll_amd64");

        std::fs::write(&min_cab, b"FAKE_MIN_CAB").unwrap();
        std::fs::write(&add_cab, b"FAKE_ADD_CAB").unwrap();
        std::fs::write(&min_msi, b"FAKE_MSI").unwrap();
        std::fs::write(&dll_loose, b"DLL_BYTES_1").unwrap();
        std::fs::write(&dll_cab_name, b"DLL_BYTES_2").unwrap();

        // 1) Recursive CAB discovery MUST find both nested packages/*/cab1.cab files
        let mut cabs = Vec::new();
        discover_cab_files_recursive(&tmp.join("x64"), &mut cabs);
        assert_eq!(cabs.len(), 2);
        assert!(cabs.contains(&min_cab));
        assert!(cabs.contains(&add_cab));

        // 2) index_dir_by_size_and_sha MUST NEVER index .cab or .msi files, ONLY DLL payloads
        let mut index = HashMap::new();
        index_dir_by_size_and_sha(&tmp.join("x64"), &mut index);
        assert_eq!(index.len(), 2, "must index only the 2 DLL payloads, never .cab/.msi");
        for p in index.values() {
            assert!(is_indexable_dll_payload(p));
            assert!(!p.to_string_lossy().ends_with(".cab"));
            assert!(!p.to_string_lossy().ends_with(".msi"));
        }

        // 3) Missing-catalog-DLL check MUST detect missing entries even when index is non-empty!
        let fake_entries = vec![
            ForceReplacePayloadEntry {
                architecture: "x64".to_string(),
                file: "vcruntime140.dll".to_string(),
                bytes: 11,
                sha256: sha256_bytes(b"DLL_BYTES_1"),
            },
            ForceReplacePayloadEntry {
                architecture: "x64".to_string(),
                file: "concrt140.dll".to_string(),
                bytes: 999,
                sha256: "A".repeat(64),
            },
        ];
        assert!(
            has_missing_catalog_dlls(&fake_entries, "x64", &index),
            "must trigger fallback whenever ANY catalog DLL is missing"
        );

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn p0_12_staging_preserves_subdirectories_for_2012_2013_cab1() {
        let tmp = std::env::temp_dir().join(format!(
            "deltanfd-p0-12-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let src_root = tmp.join("src");
        let stage_dir = tmp.join("stage");
        let add_rel = "2012/x64/packages/vcRuntimeAdditional_amd64/cab1.cab";
        let min_rel = "2012/x64/packages/vcRuntimeMinimum_amd64/cab1.cab";
        let add_msi_rel = "2012/x64/packages/vcRuntimeAdditional_amd64/vc_runtimeAdditional_x64.msi";
        let min_msi_rel = "2012/x64/packages/vcRuntimeMinimum_amd64/vc_runtimeMinimum_x64.msi";

        let add_bytes = b"ADDITIONAL_CAB_PAYLOAD_BYTES";
        let min_bytes = b"MINIMUM_CAB_PAYLOAD";
        let add_msi_bytes = b"ADD_MSI";
        let min_msi_bytes = b"MIN_MSI";

        for (rel, data) in [
            (add_rel, add_bytes.as_slice()),
            (min_rel, min_bytes.as_slice()),
            (add_msi_rel, add_msi_bytes.as_slice()),
            (min_msi_rel, min_msi_bytes.as_slice()),
        ] {
            let p = src_root.join(rel.replace('/', "\\"));
            std::fs::create_dir_all(p.parent().unwrap()).unwrap();
            std::fs::write(&p, data).unwrap();
        }

        let files = vec![
            OfficialCppFile {
                path: add_rel.to_string(),
                bytes: add_bytes.len() as u64,
                sha256: sha256_bytes(add_bytes),
            },
            OfficialCppFile {
                path: add_msi_rel.to_string(),
                bytes: add_msi_bytes.len() as u64,
                sha256: sha256_bytes(add_msi_bytes),
            },
            OfficialCppFile {
                path: min_rel.to_string(),
                bytes: min_bytes.len() as u64,
                sha256: sha256_bytes(min_bytes),
            },
            OfficialCppFile {
                path: min_msi_rel.to_string(),
                bytes: min_msi_bytes.len() as u64,
                sha256: sha256_bytes(min_msi_bytes),
            },
        ];

        let msis = stage_official_cpp_package_files(&src_root, &stage_dir, &files)
            .expect("staging 2012/2013 must preserve subdirs without cab1.cab overwrite");
        assert_eq!(msis.len(), 2);
        // Both cab1.cab files must coexist intact at their distinct relative paths!
        assert_eq!(
            std::fs::read(stage_dir.join(add_rel.replace('/', "\\"))).unwrap(),
            add_bytes
        );
        assert_eq!(
            std::fs::read(stage_dir.join(min_rel.replace('/', "\\"))).unwrap(),
            min_bytes
        );
        // Minimum MSI ordered before Additional MSI
        assert!(msis[0]
            .to_string_lossy()
            .to_ascii_lowercase()
            .contains("minimum"));

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn p0_14_registration_cleanup_mode_3_never_uninstalls_healthy_vc14() {
        // Mode 3 MUST NEVER uninstall MSIs or install baselines!
        assert!(!vc14_mode_should_uninstall_msi(3));
        assert!(!vc14_mode_should_install_baseline(3));
        assert!(vc14_mode_should_uninstall_msi(0));
        assert!(vc14_mode_should_install_baseline(0));
        assert!(vc14_mode_should_uninstall_msi(1));
        assert!(!vc14_mode_should_install_baseline(1));
        assert!(!vc14_mode_should_uninstall_msi(2));
        assert!(vc14_mode_should_install_baseline(2));

        let healthy_code = "{11111111-2222-3333-4444-555555555555}";
        let orphan_code = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
        let scan = Vc14Scan {
            products: vec![Vc14Entry {
                code: healthy_code.to_string(),
                name: "Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.44.35211".to_string(),
                version: "14.44.35211".to_string(),
                architecture: "x64".to_string(),
                role: "Minimum".to_string(),
                upgrade_code: "{36F68A90-239C-34DF-B58C-64B30153CE35}".to_string(),
            }],
            notices: Vec::new(),
            issues: Vec::new(),
            msi_state_diagnostics: Vec::new(),
            msi_state_diagnostics_truncated: false,
        };

        let healthy_reg = Vc14MsiRegistrationInfo {
            hive_name: "LocalMachine".to_string(),
            view_name: "Registry64".to_string(),
            key_name: healthy_code.to_string(),
            name: "Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.44.35211".to_string(),
            version: "14.44.35211".to_string(),
            publisher: "Microsoft Corporation".to_string(),
            windows_installer: Some(1),
            uninstall: format!("MsiExec.exe /X{healthy_code}"),
            quiet_uninstall: String::new(),
            simple_shape: true,
            values_fingerprint: "A".repeat(64),
        };
        let orphan_reg = Vc14MsiRegistrationInfo {
            hive_name: "LocalMachine".to_string(),
            view_name: "Registry64".to_string(),
            key_name: orphan_code.to_string(),
            name: "Microsoft Visual C++ 2022 X64 Additional Runtime - 14.42.34433".to_string(),
            version: "14.42.34433".to_string(),
            publisher: "Microsoft Corporation".to_string(),
            windows_installer: Some(1),
            uninstall: format!("MsiExec.exe /X{orphan_code}"),
            quiet_uninstall: String::new(),
            simple_shape: true,
            values_fingerprint: "B".repeat(64),
        };

        let always_absent = |_: &str| (true, "absent".to_string());
        let still_present = |_: &str| (false, "state=5".to_string());

        // Healthy VC14 MUST ALWAYS be classified as "keep", even if absence_fn says absent!
        let r_healthy = classify_vc14_msi_orphan(&healthy_reg, &scan, &always_absent).unwrap();
        assert_eq!(r_healthy.kind, "keep");

        // Orphan candidate whose MSI is still present in another context MUST be "keep"!
        let r_present = classify_vc14_msi_orphan(&orphan_reg, &scan, &still_present).unwrap();
        assert_eq!(r_present.kind, "keep");

        // Genuinely orphaned ARP leaf is classified as "msi-orphan"
        let r_orphan = classify_vc14_msi_orphan(&orphan_reg, &scan, &always_absent).unwrap();
        assert_eq!(r_orphan.kind, "msi-orphan");

        // Cleanup plan ONLY includes "msi-orphan", NEVER healthy products!
        let plan = registration_cleanup_plan(&[r_healthy, r_orphan]);
        assert_eq!(plan.len(), 1);
        assert_eq!(plan[0]["key"], orphan_code);
        assert_eq!(plan[0]["kind"], "msi-orphan");
    }

    #[test]
    fn p1_18_legacy_args_and_exit_code_1638_and_temp_installer_gate() {
        assert_eq!(classify_vc14_severity("Microsoft Visual C++ 2022 X64 Minimum Runtime", "14.52.37029"), 3);
        assert!(reboot_pending().requires_reboot && reboot_pending().is_partial);
        let dir = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        std::fs::create_dir_all(&dir).unwrap();
        let mut packages = official_cpp_catalog().unwrap();
        let pkg = &mut packages[0];
        for f in &mut pkg.files {
            let path = dir.join(&f.path);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(&path, b"fixture").unwrap();
            f.bytes = 7;
            f.sha256 = sha256_file(&path).unwrap();
        }
        assert!(complete_msi_media(&dir, pkg));
        let cab = pkg.files.iter().find(|f| f.path.ends_with(".cab")).unwrap();
        std::fs::remove_file(dir.join(&cab.path)).unwrap();
        assert!(!complete_msi_media(&dir, pkg));
        std::fs::remove_dir_all(dir).unwrap();
        assert_eq!(legacy_exe_install_args("2005"), &["/Q", "/C:msiexec.exe /i vcredist.msi /qn /norestart"]);
        assert_eq!(legacy_exe_install_args("2008"), &["/Q", "/norestart"]);
        assert_eq!(legacy_exe_install_args("2010"), &["/q", "/norestart"]);
        assert_eq!(
            legacy_exe_install_args("2013"),
            &["/install", "/quiet", "/norestart"]
        );

        assert_eq!(is_install_exit_code_success(Some(0)), (true, false));
        assert_eq!(is_install_exit_code_success(Some(3010)), (true, true));
        // 1638 MUST NEVER be treated as silent success!
        assert_eq!(is_install_exit_code_success(Some(1638)), (false, false));

        // allowTemporaryInstaller == false MUST block when temp installer is required!
        assert!(check_safe_uninstall_temp_installer_permission(true, false).is_err());
        assert!(check_safe_uninstall_temp_installer_permission(true, true).is_ok());
        assert!(check_safe_uninstall_temp_installer_permission(false, false).is_ok());
    }

    #[test]
    fn p1_18_force_replace_acl_classification_emits_pure_acl_when_hash_matches() {
        assert_eq!(force_replace_item_classification(true, false, false), "ok");
        assert_eq!(force_replace_item_classification(true, true, false), "acl");
        assert_eq!(force_replace_item_classification(false, true, true), "acl");
        assert_eq!(force_replace_item_classification(false, false, false), "replace");
        assert_eq!(force_replace_item_classification(false, true, false), "replace");
    }

    #[test]
    fn p1_18_non_cpp_journal_schema_and_hash_verify_before_delete() {
        let j = NonCppJournal {
            complete: true,
            files: vec![NonCppBackup {
                name: "d3dx9_43.dll".to_string(),
                architecture: "x64".to_string(),
                before_hash: "missing".to_string(),
                applied_hash: "A".repeat(64),
                acl: String::new(),
                registration_attempted: false,
            }],
        };
        let raw = serde_json::to_string(&j).unwrap();
        let v: Value = serde_json::from_str(&raw).unwrap();
        assert_eq!(v["Complete"], true);
        assert_eq!(v["Files"][0]["Name"], "d3dx9_43.dll");
        assert_eq!(v["Files"][0]["Architecture"], "x64");
        assert_eq!(v["Files"][0]["BeforeHash"], "missing");
        assert_eq!(v["Files"][0]["AppliedHash"], "A".repeat(64));
        assert_eq!(v["Files"][0]["Acl"], "");
        assert_eq!(v["Files"][0]["RegistrationAttempted"], false);

        // Verify restore_non_cpp_in REFUSES to delete a newly created DLL if its hash was modified externally!
        let tmp = std::env::temp_dir().join(format!(
            "deltanfd-noncpp-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let state_dir = tmp.join("non-cpp-runtime");
        let sys32 = tmp.join("System32");
        std::fs::create_dir_all(&state_dir).unwrap();
        std::fs::create_dir_all(&sys32).unwrap();

        let catalog: NonCppCatalog = serde_json::from_str(NON_CPP_CATALOG_JSON).unwrap();
        let sample = catalog
            .files
            .iter()
            .find(|f| !f.os_managed && f.architecture == "x64")
            .unwrap();
        let target = sys32.join(&sample.name);
        std::fs::write(&target, b"EXTERNAL_NEWER_OR_MODIFIED_DLL").unwrap();

        let journal = NonCppJournal {
            complete: true,
            files: vec![NonCppBackup {
                name: sample.name.clone(),
                architecture: sample.architecture.clone(),
                before_hash: "missing".to_string(),
                applied_hash: sample.sha256.to_ascii_uppercase(),
                acl: String::new(),
                registration_attempted: false,
            }],
        };
        write_non_cpp_journal(&state_dir.join("journal.json"), &journal).unwrap();

        let res = restore_non_cpp_in(&state_dir, &tmp, &catalog);
        assert!(!res.success, "must refuse to delete externally modified DLL");
        assert!(res.outcome_unknown);
        assert!(target.is_file(), "externally modified DLL must NOT be deleted");

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn p1_18_asset_fallback_uses_valid_cache_when_bundled_is_partial() {
        let tmp = std::env::temp_dir().join(format!(
            "deltanfd-asset-fb-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let bundled = tmp.join("bundled");
        let cached = tmp.join("cache");
        // Bundled dir exists with partial/invalid content (missing x86)
        std::fs::create_dir_all(bundled.join("Vc14FileRepair14.44").join("x64")).unwrap();
        std::fs::write(
            bundled.join("Vc14FileRepair14.44").join("x64").join("cab1.cab"),
            b"cab",
        )
        .unwrap();
        // Cached dir has both x64 and x86 CABs
        std::fs::create_dir_all(cached.join("Vc14FileRepair14.44").join("x64")).unwrap();
        std::fs::create_dir_all(cached.join("Vc14FileRepair14.44").join("x86")).unwrap();
        std::fs::write(
            cached.join("Vc14FileRepair14.44").join("x64").join("cab1.cab"),
            b"cab",
        )
        .unwrap();
        std::fs::write(
            cached.join("Vc14FileRepair14.44").join("x86").join("cab1.cab"),
            b"cab",
        )
        .unwrap();

        let resolved = resolve_runtime_asset_dir_validated(
            &bundled,
            &cached,
            "Vc14FileRepair14.44",
            is_valid_file_repair_dir,
        );
        assert_eq!(resolved, cached.join("Vc14FileRepair14.44"));

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn p0_11_real_bundled_vc14_file_repair_extracts_all_51_catalog_dlls() {
        let repo_assets = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("..")
            .join("DeltaNFD")
            .join("Assets")
            .join("Vc14FileRepair14.44");
        if !repo_assets.is_dir() {
            return;
        }
        let entries = force_replace_catalog(1).expect("14.44 force replace catalog");
        assert_eq!(entries.len(), 51);

        let stage_dir = std::env::temp_dir().join(format!(
            "deltanfd-p0-11-real-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&stage_dir).unwrap();
        let mut x64_index = HashMap::new();
        let mut x86_index = HashMap::new();
        populate_force_replace_index_from_dir(&repo_assets, &stage_dir, "x64", &mut x64_index);
        populate_force_replace_index_from_dir(&repo_assets, &stage_dir, "x86", &mut x86_index);

        assert!(
            !has_missing_catalog_dlls(&entries, "x64", &x64_index),
            "all 26 x64 DLLs from nested Vc14FileRepair14.44 CABs must match"
        );
        assert!(
            !has_missing_catalog_dlls(&entries, "x86", &x86_index),
            "all 25 x86 DLLs from nested Vc14FileRepair14.44 CABs must match"
        );
        assert_eq!(x64_index.len(), 26);
        assert_eq!(x86_index.len(), 25);

        let _ = std::fs::remove_dir_all(&stage_dir);
    }

    #[test]
    fn p1_18_inspect_file_acl_distinguishes_acl_broken_vs_locked() {
        let tmp = std::env::temp_dir().join(format!(
            "deltanfd-acl-inspect-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&tmp).unwrap();
        let file = tmp.join("msvcp140.dll");
        std::fs::write(&file, b"MZ").unwrap();

        // 1) Broken ACL: Administrators/SYSTEM full access, NO Users/Everyone read -> aclBroken=true, locked=false
        apply_dacl_from_sddl(&file, "D:P(A;;FA;;;SY)(A;;FA;;;BA)").unwrap();
        let snap1 = inspect_file_acl(&file).unwrap();
        assert!(!snap1.users_can_read, "Users cannot read -> aclBroken=true");
        assert!(snap1.admins_can_write, "Admins can write -> locked=false");

        // 2) Locked ACL: Users & Admins have ReadAndExecute only (like TrustedInstaller-owned DLL) -> aclBroken=false, locked=true
        apply_dacl_from_sddl(&file, "D:P(A;;FA;;;SY)(A;;0x1200a9;;;BA)(A;;0x1200a9;;;BU)").unwrap();
        let snap2 = inspect_file_acl(&file).unwrap();
        assert!(snap2.users_can_read, "Users can read -> aclBroken=false");
        assert!(!snap2.admins_can_write, "Admins cannot write -> locked=true");

        // 3) Reset to inherited restores readable & writable ACL cleanly
        reset_file_dacl_inherited(&file).unwrap();
        let snap3 = inspect_file_acl(&file).unwrap();
        assert!(snap3.users_can_read);

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn msi_uninstall_cmd_matches_handles_multibyte_utf8_without_panic() {
        let code = "{11111111-2222-3333-4444-555555555555}";
        // Must not panic when '/' is followed by multi-byte UTF-8 where byte index 2 is inside a char
        assert!(!msi_uninstall_cmd_matches("msiexec.exe /中", code));
        assert!(!msi_uninstall_cmd_matches("msiexec.exe /x中 /qn", code));
        assert!(msi_uninstall_cmd_matches(
            "msiexec.exe /X{11111111-2222-3333-4444-555555555555} /qn /norestart",
            code
        ));
        assert!(msi_uninstall_cmd_matches(
            "msiexec.exe /i {11111111-2222-3333-4444-555555555555} /quiet",
            code
        ));
    }
}
