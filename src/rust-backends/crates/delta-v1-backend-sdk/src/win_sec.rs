use std::ffi::c_void;
use std::path::Path;
use windows_sys::Win32::Foundation::{CloseHandle, LocalFree, ERROR_SUCCESS, HANDLE};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
};

const WTD_UI_NONE: u32 = 2;
const WTD_REVOKE_NONE: u32 = 0;
const WTD_CHOICE_FILE: u32 = 1;
const WTD_STATEACTION_VERIFY: u32 = 1;
const WTD_STATEACTION_CLOSE: u32 = 2;
const WTD_CACHE_ONLY_URL_RETRIEVAL: u32 = 0x1000;
const CERT_NAME_SIMPLE_DISPLAY_TYPE: u32 = 4;
const SE_FILE_OBJECT: u32 = 1;
const OWNER_SECURITY_INFORMATION: u32 = 0x0000_0001;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const PROTECTED_DACL_SECURITY_INFORMATION: u32 = 0x8000_0000;
const SDDL_REVISION_1: u32 = 1;
const ACL_SIZE_INFORMATION_CLASS: u32 = 2;
const ACCESS_ALLOWED_ACE_TYPE: u8 = 0;
const INHERIT_ONLY_ACE: u8 = 0x08;

// Any bit that allows writing, appending, replacing, deleting, or changing ACL/owner.
const WRITE_OR_MODIFY_MASK: u32 = 0x0000_0002 // FILE_WRITE_DATA / FILE_ADD_FILE
    | 0x0000_0004 // FILE_APPEND_DATA / FILE_ADD_SUBDIRECTORY
    | 0x0000_0010 // FILE_WRITE_EA
    | 0x0000_0040 // FILE_DELETE_CHILD
    | 0x0000_0100 // FILE_WRITE_ATTRIBUTES
    | 0x0001_0000 // DELETE
    | 0x0004_0000 // WRITE_DAC
    | 0x0008_0000 // WRITE_OWNER
    | 0x1000_0000 // GENERIC_ALL
    | 0x4000_0000; // GENERIC_WRITE

const TRUSTED_INSTALLER_SID: &str =
    "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

#[repr(C)]
struct WinTrustFileInfo {
    cb_struct: u32,
    pcwsz_file_path: *const u16,
    h_file: HANDLE,
    pg_known_subject: *const c_void,
}

#[repr(C)]
struct WinTrustData {
    cb_struct: u32,
    p_policy_callback_data: *const c_void,
    p_sip_client_data: *const c_void,
    dw_ui_choice: u32,
    fdw_revocation_checks: u32,
    dw_union_choice: u32,
    p_file: *const WinTrustFileInfo,
    dw_state_action: u32,
    h_wvt_state_data: isize,
    pwsz_url_reference: *const u16,
    dw_prov_flags: u32,
    dw_ui_context: u32,
    p_signature_settings: *const c_void,
}

#[repr(C)]
struct CryptProviderCertPrefix {
    cb_struct: u32,
    p_cert: *const c_void,
}

#[repr(C)]
struct VsFixedFileInfo {
    dw_signature: u32,
    dw_struc_version: u32,
    dw_file_version_ms: u32,
    dw_file_version_ls: u32,
    dw_product_version_ms: u32,
    dw_product_version_ls: u32,
    dw_file_flags_mask: u32,
    dw_file_flags: u32,
    dw_file_os: u32,
    dw_file_type: u32,
    dw_file_subtype: u32,
    dw_file_date_ms: u32,
    dw_file_date_ls: u32,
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
struct AccessAllowedAcePrefix {
    header: AceHeader,
    mask: u32,
    sid_start: u32,
}

#[link(name = "wintrust")]
extern "system" {
    fn WinVerifyTrust(hwnd: isize, action_id: *const [u8; 16], data: *mut WinTrustData) -> i32;
    fn WTHelperProvDataFromStateData(h_state_data: isize) -> *mut c_void;
    fn WTHelperGetProvSignerFromChain(
        p_prov_data: *mut c_void,
        idx_signer: u32,
        f_counter_signer: i32,
        idx_counter_signer: u32,
    ) -> *mut c_void;
    fn WTHelperGetProvCertFromChain(p_sgnr: *mut c_void, idx_cert: u32) -> *mut c_void;
}

#[link(name = "crypt32")]
extern "system" {
    fn CertGetNameStringW(
        p_cert_context: *const c_void,
        dw_type: u32,
        dw_flags: u32,
        pv_type_para: *const c_void,
        psz_name_string: *mut u16,
        cch_name_string: u32,
    ) -> u32;
}

#[link(name = "version")]
extern "system" {
    fn GetFileVersionInfoSizeW(lptstr_filename: *const u16, lpdw_handle: *mut u32) -> u32;
    fn GetFileVersionInfoW(
        lptstr_filename: *const u16,
        dw_handle: u32,
        dw_len: u32,
        lp_data: *mut c_void,
    ) -> i32;
    fn VerQueryValueW(
        p_block: *const c_void,
        lp_sub_block: *const u16,
        lplp_buffer: *mut *const c_void,
        pu_len: *mut u32,
    ) -> i32;
}

#[link(name = "advapi32")]
extern "system" {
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
    fn GetSecurityDescriptorDacl(
        p_security_descriptor: *const c_void,
        lpb_dacl_present: *mut i32,
        p_dacl: *mut *mut c_void,
        lpb_dacl_defaulted: *mut i32,
    ) -> i32;
    fn OpenProcessToken(
        process_handle: HANDLE,
        desired_access: u32,
        token_handle: *mut HANDLE,
    ) -> i32;
    fn LookupPrivilegeValueW(
        lp_system_name: *const u16,
        lp_name: *const u16,
        lp_luid: *mut Luid,
    ) -> i32;
    fn AdjustTokenPrivileges(
        token_handle: HANDLE,
        disable_all_privileges: i32,
        new_state: *const TokenPrivileges,
        buffer_length: u32,
        previous_state: *mut c_void,
        return_length: *mut u32,
    ) -> i32;
    fn SetNamedSecurityInfoW(
        p_object_name: *mut u16,
        object_type: u32,
        security_info: u32,
        psid_owner: *mut c_void,
        psid_group: *mut c_void,
        p_dacl: *mut c_void,
        p_sacl: *mut c_void,
    ) -> u32;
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
    fn GetAclInformation(
        p_acl: *const c_void,
        p_acl_information: *mut c_void,
        n_acl_information_length: u32,
        dw_acl_information_class: u32,
    ) -> i32;
    fn GetAce(p_acl: *const c_void, dw_ace_index: u32, p_ace: *mut *mut c_void) -> i32;
    fn ConvertSidToStringSidW(sid: *const c_void, string_sid: *mut *mut u16) -> i32;
}

#[link(name = "wintrust")]
extern "system" {
    fn CryptCATAdminAcquireContext2(
        ph_cat_admin: *mut isize,
        pg_subsystem: *const [u8; 16],
        pwsz_hash_algorithm: *const u16,
        p_strong_hash_policy: *const c_void,
        dw_flags: u32,
    ) -> i32;
    fn CryptCATAdminReleaseContext(h_cat_admin: isize, dw_flags: u32) -> i32;
    fn CryptCATAdminCalcHashFromFileHandle2(
        h_cat_admin: isize,
        h_file: HANDLE,
        pcb_hash: *mut u32,
        pb_hash: *mut u8,
        dw_flags: u32,
    ) -> i32;
    fn CryptCATAdminEnumCatalogFromHash(
        h_cat_admin: isize,
        pb_hash: *const u8,
        cb_hash: u32,
        dw_flags: u32,
        ph_prev_cat_info: *mut isize,
    ) -> isize;
    fn CryptCATAdminReleaseCatalogContext(
        h_cat_admin: isize,
        h_cat_info: isize,
        dw_flags: u32,
    ) -> i32;
    fn CryptCATCatalogInfoFromContext(
        h_cat_info: isize,
        ps_cat_info: *mut CatalogInfo,
        dw_flags: u32,
    ) -> i32;
}

#[repr(C)]
struct CatalogInfo {
    cb_struct: u32,
    wsz_catalog_file: [u16; 260],
}

fn to_wide_null(s: &str) -> Vec<u16> {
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

/// Returns true if `path` or ANY existing ancestor (including directories down to the drive root)
/// has `FILE_ATTRIBUTE_REPARSE_POINT`.
pub fn has_reparse_point_in_chain(path: &Path) -> bool {
    for anc in path.ancestors() {
        let s = anc.to_string_lossy();
        if s.is_empty() {
            continue;
        }
        // Drive roots like "C:\" may not be checked cleanly unless trimmed/kept; GetFileAttributesW handles "C:\" fine.
        let wide = to_wide_null(&s);
        let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
        if attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
            return true;
        }
    }
    false
}

fn verify_wintrust_file_and_extract_signer(path: &Path) -> Result<String, i32> {
    let wide = to_wide_null(&path.to_string_lossy());
    let file_info = WinTrustFileInfo {
        cb_struct: std::mem::size_of::<WinTrustFileInfo>() as u32,
        pcwsz_file_path: wide.as_ptr(),
        h_file: std::ptr::null_mut(),
        pg_known_subject: std::ptr::null(),
    };
    // WINTRUST_ACTION_GENERIC_VERIFY_V2: {00AAC56B-CD44-11D0-8CC2-00C04FC295EE}
    let action: [u8; 16] = [
        0x6B, 0xC5, 0xAA, 0x00, 0x44, 0xCD, 0xD0, 0x11, 0x8C, 0xC2, 0x00, 0xC0, 0x4F, 0xC2, 0x95,
        0xEE,
    ];
    let mut data = WinTrustData {
        cb_struct: std::mem::size_of::<WinTrustData>() as u32,
        p_policy_callback_data: std::ptr::null(),
        p_sip_client_data: std::ptr::null(),
        dw_ui_choice: WTD_UI_NONE,
        fdw_revocation_checks: WTD_REVOKE_NONE,
        dw_union_choice: WTD_CHOICE_FILE,
        p_file: &file_info,
        dw_state_action: WTD_STATEACTION_VERIFY,
        h_wvt_state_data: 0,
        pwsz_url_reference: std::ptr::null(),
        dw_prov_flags: WTD_CACHE_ONLY_URL_RETRIEVAL,
        dw_ui_context: 0,
        p_signature_settings: std::ptr::null(),
    };

    let status = unsafe { WinVerifyTrust(-1, &action, &mut data) };
    let mut signer = String::new();
    if status == 0 && data.h_wvt_state_data != 0 {
        unsafe {
            let pdata = WTHelperProvDataFromStateData(data.h_wvt_state_data);
            if !pdata.is_null() {
                let psigner = WTHelperGetProvSignerFromChain(pdata, 0, 0, 0);
                if !psigner.is_null() {
                    let pcert = WTHelperGetProvCertFromChain(psigner, 0) as *const CryptProviderCertPrefix;
                    if !pcert.is_null() && !(*pcert).p_cert.is_null() {
                        let mut buf = vec![0u16; 512];
                        let n = CertGetNameStringW(
                            (*pcert).p_cert,
                            CERT_NAME_SIMPLE_DISPLAY_TYPE,
                            0,
                            std::ptr::null(),
                            buf.as_mut_ptr(),
                            buf.len() as u32,
                        );
                        if n > 1 {
                            signer = String::from_utf16_lossy(&buf[..(n as usize - 1)]);
                        }
                    }
                }
            }
        }
    }
    if data.h_wvt_state_data != 0 {
        data.dw_state_action = WTD_STATEACTION_CLOSE;
        unsafe {
            WinVerifyTrust(-1, &action, &mut data);
        }
    }
    if status == 0 {
        Ok(signer)
    } else {
        Err(status)
    }
}

fn verify_via_windows_catalog(path: &Path) -> Result<String, String> {
    use std::os::windows::io::IntoRawHandle;
    let file = std::fs::File::open(path).map_err(|e| format!("无法打开待验签文件：{e}"))?;
    let raw_handle = file.into_raw_handle() as HANDLE;
    // DRIVER_ACTION_VERIFY: {F750E6C3-38EE-11D1-85E5-00C04FC295EE}
    let driver_action: [u8; 16] = [
        0xC3, 0xE6, 0x50, 0xF7, 0xEE, 0x38, 0xD1, 0x11, 0x85, 0xE5, 0x00, 0xC0, 0x4F, 0xC2, 0x95,
        0xEE,
    ];
    let sha256_w = to_wide_null("SHA256");
    let mut h_admin: isize = 0;
    let acq = unsafe {
        CryptCATAdminAcquireContext2(
            &mut h_admin,
            &driver_action,
            sha256_w.as_ptr(),
            std::ptr::null(),
            0,
        )
    };
    if acq == 0 || h_admin == 0 {
        unsafe { CloseHandle(raw_handle) };
        return Err("无法打开 Windows 目录签名上下文。".to_string());
    }
    let res = (|| {
        let mut hash_len = 64u32;
        let mut hash = vec![0u8; hash_len as usize];
        if unsafe {
            CryptCATAdminCalcHashFromFileHandle2(
                h_admin,
                raw_handle,
                &mut hash_len,
                hash.as_mut_ptr(),
                0,
            )
        } == 0
        {
            return Err("计算文件目录哈希失败。".to_string());
        }
        hash.truncate(hash_len as usize);
        let h_cat = unsafe {
            CryptCATAdminEnumCatalogFromHash(
                h_admin,
                hash.as_ptr(),
                hash.len() as u32,
                0,
                std::ptr::null_mut(),
            )
        };
        if h_cat == 0 {
            return Err("未在系统签名目录中找到匹配记录。".to_string());
        }
        let mut info = CatalogInfo {
            cb_struct: std::mem::size_of::<CatalogInfo>() as u32,
            wsz_catalog_file: [0; 260],
        };
        let got = unsafe { CryptCATCatalogInfoFromContext(h_cat, &mut info, 0) };
        unsafe { CryptCATAdminReleaseCatalogContext(h_admin, h_cat, 0) };
        if got == 0 {
            return Err("读取匹配目录路径失败。".to_string());
        }
        let end = info
            .wsz_catalog_file
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(info.wsz_catalog_file.len());
        let cat_path = String::from_utf16_lossy(&info.wsz_catalog_file[..end]);
        let signer = verify_wintrust_file_and_extract_signer(Path::new(&cat_path))
            .map_err(|st| format!("目录签名验证失败（0x{:08X}）", st as u32))?;
        if signer.trim().is_empty() {
            return Err("目录签名缺少发布者信息。".to_string());
        }
        Ok(signer)
    })();
    unsafe {
        CryptCATAdminReleaseContext(h_admin, 0);
        CloseHandle(raw_handle);
    }
    res
}

/// Verifies Authenticode trust (embedded first, then Windows catalog fallback) and returns
/// the verified leaf signer simple display name (e.g. `"MICRO-STAR INTERNATIONAL CO., LTD."` or `"NVIDIA Corporation"`).
pub fn verify_authenticode_signer(path: &Path) -> Result<String, String> {
    if has_reparse_point_in_chain(path) {
        return Err("路径包含符号链接或目录联接，已拒绝验签。".to_string());
    }
    if !path.is_file() {
        return Err("目标文件不存在。".to_string());
    }
    match verify_wintrust_file_and_extract_signer(path) {
        Ok(signer) if !signer.trim().is_empty() => Ok(signer),
        Ok(_) => Err("数字签名缺少发布者信息。".to_string()),
        Err(st) => match verify_via_windows_catalog(path) {
            Ok(signer) if !signer.trim().is_empty() => Ok(signer),
            Ok(_) => Err("目录签名缺少发布者信息。".to_string()),
            Err(_) => Err(format!(
                "数字签名未通过 Windows 信任核验（0x{:08X}）。",
                st as u32
            )),
        },
    }
}

#[derive(Debug, Clone, Default)]
pub struct PeVersionDetails {
    pub version: (u16, u16, u16, u16),
    pub product_name: String,
    pub company_name: String,
    pub file_description: String,
    pub original_filename: String,
}

fn query_version_string_field(buf: &[u8], pairs: &[u16], count: usize, field: &str) -> String {
    for i in 0..count {
        let lang = pairs[i * 2];
        let cp = pairs[i * 2 + 1];
        let sub = to_wide_null(&format!(r"\StringFileInfo\{lang:04X}{cp:04X}\{field}"));
        let mut val_ptr: *const c_void = std::ptr::null();
        let mut val_len = 0u32;
        if unsafe {
            VerQueryValueW(
                buf.as_ptr() as *const c_void,
                sub.as_ptr(),
                &mut val_ptr,
                &mut val_len,
            )
        } != 0
            && !val_ptr.is_null()
            && val_len > 0
        {
            let s = from_wide_ptr(val_ptr as *const u16);
            if !s.trim().is_empty() {
                return s.trim().to_string();
            }
        }
    }
    String::new()
}

/// Reads PE file version `(major, minor, build, rev)` and common StringFileInfo fields.
pub fn read_pe_version_details(path: &Path) -> Result<PeVersionDetails, String> {
    let wide = to_wide_null(&path.to_string_lossy());
    let mut handle = 0u32;
    let sz = unsafe { GetFileVersionInfoSizeW(wide.as_ptr(), &mut handle) };
    if sz == 0 || sz > 4 * 1024 * 1024 {
        return Err("无法读取 PE 版本信息。".to_string());
    }
    let mut buf = vec![0u8; sz as usize];
    if unsafe { GetFileVersionInfoW(wide.as_ptr(), 0, sz, buf.as_mut_ptr() as *mut c_void) } == 0 {
        return Err("GetFileVersionInfoW 失败。".to_string());
    }

    let root_q = to_wide_null("\\");
    let mut fixed_ptr: *const c_void = std::ptr::null();
    let mut fixed_len = 0u32;
    if unsafe { VerQueryValueW(buf.as_ptr() as *const c_void, root_q.as_ptr(), &mut fixed_ptr, &mut fixed_len) }
        == 0
        || fixed_ptr.is_null()
        || (fixed_len as usize) < std::mem::size_of::<VsFixedFileInfo>()
    {
        return Err("PE 缺少 VS_FIXEDFILEINFO。".to_string());
    }
    let fi = unsafe { &*(fixed_ptr as *const VsFixedFileInfo) };
    let version = (
        (fi.dw_file_version_ms >> 16) as u16,
        (fi.dw_file_version_ms & 0xFFFF) as u16,
        (fi.dw_file_version_ls >> 16) as u16,
        (fi.dw_file_version_ls & 0xFFFF) as u16,
    );

    let mut details = PeVersionDetails {
        version,
        ..Default::default()
    };

    let trans_q = to_wide_null(r"\VarFileInfo\Translation");
    let mut trans_ptr: *const c_void = std::ptr::null();
    let mut trans_len = 0u32;
    if unsafe { VerQueryValueW(buf.as_ptr() as *const c_void, trans_q.as_ptr(), &mut trans_ptr, &mut trans_len) }
        != 0
        && !trans_ptr.is_null()
        && trans_len >= 4
    {
        let count = (trans_len as usize) / 4;
        let pairs = unsafe { std::slice::from_raw_parts(trans_ptr as *const u16, count * 2) };
        details.product_name = query_version_string_field(&buf, pairs, count, "ProductName");
        details.company_name = query_version_string_field(&buf, pairs, count, "CompanyName");
        details.file_description = query_version_string_field(&buf, pairs, count, "FileDescription");
        details.original_filename = query_version_string_field(&buf, pairs, count, "OriginalFilename");
    }
    Ok(details)
}

/// Reads PE file version `(major, minor, build, rev)` and `ProductName` from Windows VersionInfo.
pub fn read_pe_version_and_product(path: &Path) -> Result<((u16, u16, u16, u16), String), String> {
    let details = read_pe_version_details(path)?;
    Ok((details.version, details.product_name))
}

fn sid_to_string(sid: *const c_void) -> Option<String> {
    if sid.is_null() {
        return None;
    }
    let mut str_ptr: *mut u16 = std::ptr::null_mut();
    if unsafe { ConvertSidToStringSidW(sid, &mut str_ptr) } == 0 || str_ptr.is_null() {
        return None;
    }
    let s = from_wide_ptr(str_ptr);
    unsafe {
        LocalFree(str_ptr as *mut c_void);
    }
    Some(s)
}

fn is_privileged_sid(sid_str: &str) -> bool {
    sid_str.eq_ignore_ascii_case("S-1-5-18") // SYSTEM
        || sid_str.eq_ignore_ascii_case("S-1-5-32-544") // Administrators
        || sid_str.eq_ignore_ascii_case(TRUSTED_INSTALLER_SID)
}

#[repr(C)]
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
struct TokenPrivileges {
    privilege_count: u32,
    privileges: [LuidAndAttributes; 1],
}

fn try_enable_privilege(name: &str) {
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    const TOKEN_ADJUST_PRIVILEGES: u32 = 0x0020;
    const TOKEN_QUERY: u32 = 0x0008;
    const SE_PRIVILEGE_ENABLED: u32 = 0x0000_0002;
    let mut token: HANDLE = std::ptr::null_mut();
    unsafe {
        if OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
            &mut token,
        ) == 0
            || token.is_null()
        {
            return;
        }
        let mut luid = Luid {
            low_part: 0,
            high_part: 0,
        };
        let wide = to_wide_null(name);
        if LookupPrivilegeValueW(std::ptr::null(), wide.as_ptr(), &mut luid) != 0 {
            let tp = TokenPrivileges {
                privilege_count: 1,
                privileges: [LuidAndAttributes {
                    luid,
                    attributes: SE_PRIVILEGE_ENABLED,
                }],
            };
            AdjustTokenPrivileges(
                token,
                0,
                &tp,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            );
        }
        CloseHandle(token);
    }
}

fn is_admin_or_system_sid(sid_str: &str) -> bool {
    sid_str.eq_ignore_ascii_case("S-1-5-18") // SYSTEM
        || sid_str.eq_ignore_ascii_case("S-1-5-32-544") // Administrators
}

fn read_owner_sid_string(path: &Path) -> Result<String, String> {
    let path_w = to_wide_null(&path.to_string_lossy());
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let mut sd: *mut c_void = std::ptr::null_mut();
    let rc = unsafe {
        GetNamedSecurityInfoW(
            path_w.as_ptr(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION,
            &mut owner_sid,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc != ERROR_SUCCESS || sd.is_null() {
        return Err(format!("读取目录所有者失败（Win32 {rc}）。"));
    }
    let sid = sid_to_string(owner_sid);
    unsafe { LocalFree(sd) };
    sid.ok_or_else(|| "无法识别目录所有者 SID。".to_string())
}

/// Ensures `dir` exists (with no reparse points in its chain), is owned by
/// Administrators or SYSTEM, and applies a protected Admin-only DACL:
/// `O:BAD:P(A;OICI;GA;;;SY)(A;OICI;GA;;;BA)`.
pub fn ensure_admin_only_directory(dir: &Path) -> Result<(), String> {
    if let Some(parent) = dir.parent() {
        if has_reparse_point_in_chain(parent) {
            return Err("父目录包含符号链接或目录联接，已拒绝创建受保护目录。".to_string());
        }
    }
    std::fs::create_dir_all(dir).map_err(|e| format!("创建受保护目录失败：{e}"))?;
    if has_reparse_point_in_chain(dir) {
        return Err("受保护目录包含符号链接或目录联接。".to_string());
    }
    let sddl = to_wide_null("O:BAD:P(A;OICI;GA;;;SY)(A;OICI;GA;;;BA)");
    let mut sd: *mut c_void = std::ptr::null_mut();
    if unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl.as_ptr(),
            SDDL_REVISION_1,
            &mut sd,
            std::ptr::null_mut(),
        )
    } == 0
        || sd.is_null()
    {
        return Err("构造管理员专用安全描述符失败。".to_string());
    }
    let mut owner_defaulted = 0i32;
    let mut owner_sid: *mut c_void = std::ptr::null_mut();
    let got_owner = unsafe { GetSecurityDescriptorOwner(sd, &mut owner_sid, &mut owner_defaulted) };
    let mut dacl_present = 0i32;
    let mut dacl_defaulted = 0i32;
    let mut dacl: *mut c_void = std::ptr::null_mut();
    let got_dacl = unsafe { GetSecurityDescriptorDacl(sd, &mut dacl_present, &mut dacl, &mut dacl_defaulted) };
    if got_owner == 0 || owner_sid.is_null() || got_dacl == 0 || dacl_present == 0 || dacl.is_null() {
        unsafe { LocalFree(sd) };
        return Err("提取受保护所有者与 DACL 失败。".to_string());
    }

    let mut path_w = to_wide_null(&dir.to_string_lossy());
    let mut rc = unsafe {
        SetNamedSecurityInfoW(
            path_w.as_mut_ptr(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
            owner_sid,
            std::ptr::null_mut(),
            dacl,
            std::ptr::null_mut(),
        )
    };
    if rc != ERROR_SUCCESS {
        try_enable_privilege("SeTakeOwnershipPrivilege");
        try_enable_privilege("SeRestorePrivilege");
        rc = unsafe {
            SetNamedSecurityInfoW(
                path_w.as_mut_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                owner_sid,
                std::ptr::null_mut(),
                dacl,
                std::ptr::null_mut(),
            )
        };
    }
    if rc != ERROR_SUCCESS {
        // Fallback: if directory is already owned by SYSTEM/Administrators, still enforce protected DACL.
        let existing_owner_ok = read_owner_sid_string(dir)
            .map(|s| is_admin_or_system_sid(&s))
            .unwrap_or(false);
        if existing_owner_ok {
            rc = unsafe {
                SetNamedSecurityInfoW(
                    path_w.as_mut_ptr(),
                    SE_FILE_OBJECT,
                    DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    dacl,
                    std::ptr::null_mut(),
                )
            };
        }
    }
    unsafe { LocalFree(sd) };
    if rc != ERROR_SUCCESS {
        return Err(format!("锁定管理员目录所有者与权限失败（Win32 {rc}）。"));
    }

    let final_owner = read_owner_sid_string(dir)?;
    if !is_admin_or_system_sid(&final_owner) {
        return Err(format!(
            "受保护目录所有者（{final_owner}）不是 Administrators 或 SYSTEM，已拒绝继续。"
        ));
    }
    verify_path_admin_protected(dir)
}

fn ace_grants_unprivileged_write(ace_type: u8, ace_flags: u8, mask: u32, sid_str: &str) -> bool {
    if ace_type != ACCESS_ALLOWED_ACE_TYPE {
        return false;
    }
    if (mask & WRITE_OR_MODIFY_MASK) == 0 {
        return false;
    }
    let is_inherit_only = (ace_flags & INHERIT_ONLY_ACE) != 0;
    if is_inherit_only && sid_str.eq_ignore_ascii_case("S-1-3-0") {
        // CREATOR OWNER (S-1-3-0) inherit-only ACE on standard Windows system directories
        // only applies to the creator of new child objects; since no non-privileged SID
        // holds write/create rights on the directory itself, only privileged SIDs can
        // become CREATOR OWNER of new children.
        return false;
    }
    !is_privileged_sid(sid_str)
}

/// Verifies that `path` has no reparse points, is owned by SYSTEM/Administrators/TrustedInstaller,
/// and grants NO write/modify/delete/DACL rights to any non-privileged SID.
pub fn verify_path_admin_protected(path: &Path) -> Result<(), String> {
    if has_reparse_point_in_chain(path) {
        return Err("路径包含符号链接或目录联接，未通过安全核验。".to_string());
    }
    let path_w = to_wide_null(&path.to_string_lossy());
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
        return Err(format!("读取路径安全描述符失败（Win32 {rc}）。"));
    }
    let res = (|| {
        let owner_str = sid_to_string(owner_sid).ok_or_else(|| "无法识别路径所有者 SID。".to_string())?;
        if !is_privileged_sid(&owner_str) {
            return Err(format!("路径所有者（{owner_str}）不受管理员保护。"));
        }
        if dacl.is_null() {
            return Err("路径 DACL 为空（允许所有人完全访问），未通过安全核验。".to_string());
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
            return Err("无法读取路径 ACL 条目数。".to_string());
        }
        for i in 0..info.ace_count {
            let mut ace_ptr: *mut c_void = std::ptr::null_mut();
            if unsafe { GetAce(dacl, i, &mut ace_ptr) } == 0 || ace_ptr.is_null() {
                return Err("读取 ACL 条目失败。".to_string());
            }
            let header = unsafe { &*(ace_ptr as *const AceHeader) };
            if header.ace_type != ACCESS_ALLOWED_ACE_TYPE {
                continue;
            }
            let allowed = unsafe { &*(ace_ptr as *const AccessAllowedAcePrefix) };
            if (allowed.mask & WRITE_OR_MODIFY_MASK) == 0 {
                continue;
            }
            let sid_ptr = &allowed.sid_start as *const u32 as *const c_void;
            let sid_str = sid_to_string(sid_ptr).ok_or_else(|| "无法解析 ACL 中的 SID。".to_string())?;
            if ace_grants_unprivileged_write(header.ace_type, header.ace_flags, allowed.mask, &sid_str) {
                let is_inherit_only = (header.ace_flags & INHERIT_ONLY_ACE) != 0;
                return Err(format!(
                    "路径对非管理员主体（{sid_str}）开放了{}写权限，已拒绝执行/加载。",
                    if is_inherit_only { "可继承" } else { "" }
                ));
            }
        }
        Ok(())
    })();
    unsafe { LocalFree(sd) };
    res
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn verifies_windows_system_binary_signer_and_acl() {
        let sys_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
        let sys32 = Path::new(&sys_root).join("System32");
        assert!(!has_reparse_point_in_chain(&sys32));
        let k32 = sys32.join("kernel32.dll");
        let signer = verify_authenticode_signer(&k32)
            .expect("kernel32.dll should verify via embedded or Windows catalog signature");
        assert!(
            signer.to_ascii_lowercase().contains("microsoft"),
            "unexpected kernel32 signer: {signer}"
        );
        let (ver, prod) = read_pe_version_and_product(&k32).expect("PE version info");
        assert!(
            ver.0 >= 6 && ver.2 >= 10240,
            "expected Win10+ kernel32 version (6.2.build or 10.0.build), got {ver:?}"
        );
        assert!(!prod.is_empty(), "expected ProductName");
        assert!(
            verify_path_admin_protected(&sys32).is_ok(),
            "System32 should pass admin-protected ACL check"
        );
        let details = read_pe_version_details(&k32).expect("PE version details");
        assert!(!details.company_name.is_empty(), "expected CompanyName");
        assert!(!details.file_description.is_empty(), "expected FileDescription");
        assert!(!details.original_filename.is_empty(), "expected OriginalFilename");
    }

    #[test]
    fn ace_check_rejects_inherit_only_non_privileged_write_and_allows_creator_owner() {
        const GENERIC_WRITE: u32 = 0x4000_0000;
        const GENERIC_READ_EXEC: u32 = 0x0012_00A9;
        // Inherit-only Users write ACE MUST be rejected (M-13).
        assert!(ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            INHERIT_ONLY_ACE,
            GENERIC_WRITE,
            "S-1-5-32-545"
        ));
        // Inherit-only Everyone write ACE MUST be rejected.
        assert!(ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            INHERIT_ONLY_ACE,
            GENERIC_WRITE,
            "S-1-1-0"
        ));
        // Inherit-only CREATOR OWNER is allowed on system directories.
        assert!(!ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            INHERIT_ONLY_ACE,
            GENERIC_WRITE,
            "S-1-3-0"
        ));
        // Non-inherit-only CREATOR OWNER with write is rejected.
        assert!(ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            0,
            GENERIC_WRITE,
            "S-1-3-0"
        ));
        // Privileged SIDs and read-only Users ACEs are allowed.
        assert!(!ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            INHERIT_ONLY_ACE,
            GENERIC_WRITE,
            "S-1-5-32-544"
        ));
        assert!(!ace_grants_unprivileged_write(
            ACCESS_ALLOWED_ACE_TYPE,
            INHERIT_ONLY_ACE,
            GENERIC_READ_EXEC,
            "S-1-5-32-545"
        ));
    }
}
