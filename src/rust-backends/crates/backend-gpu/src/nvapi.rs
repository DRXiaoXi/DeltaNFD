use crate::spoof::{
    detect_nvidia_from_display_class, from_wide_nul, full_path_string, is_delta_force_running,
    is_elevated, sha256_hex_upper, to_wide_null, utc_filename_stamp, NOT_ELEVATED_MESSAGE,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::ffi::c_void;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use uuid::Uuid;
use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_MORE_DATA, ERROR_SUCCESS};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, SetFileAttributesW, FILE_ATTRIBUTE_READONLY, INVALID_FILE_ATTRIBUTES,
};
use windows_sys::Win32::System::LibraryLoader::{
    GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_LOCAL_MACHINE,
    KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD,
};

// ---- NVAPI interface IDs (verified in V1 NvApiDrs.cs & NvApiDrs.ProfileReset.cs) ----
const ID_NVAPI_INITIALIZE: u32 = 0x0150E828;
const ID_SYS_GET_DRIVER_AND_BRANCH_VERSION: u32 = 0x2926AAAD;
const ID_DRS_CREATE_SESSION: u32 = 0x0694D52E;
const ID_DRS_DESTROY_SESSION: u32 = 0xDAD9CFF8;
const ID_DRS_LOAD_SETTINGS: u32 = 0x375DBD6B;
const ID_DRS_SAVE_SETTINGS: u32 = 0xFCBC7E14;
const ID_DRS_FIND_APPLICATION_BY_NAME: u32 = 0xEEE566B2;
const ID_DRS_FIND_PROFILE_BY_NAME: u32 = 0x7E4A9A0B;
const ID_DRS_GET_PROFILE_INFO: u32 = 0x61CD6FD6;
const ID_DRS_GET_BASE_PROFILE: u32 = 0xDA8466A0;
const ID_DRS_GET_CURRENT_GLOBAL_PROFILE: u32 = 0x617BFF9F;
const ID_DRS_GET_SETTING: u32 = 0xEA99498D;
const ID_DRS_GET_SETTING_OLD: u32 = 0x73BF8338;
const ID_DRS_SET_SETTING: u32 = 0x8A2CF5F5;
const ID_DRS_SET_SETTING_OLD: u32 = 0x577DD202;
const ID_DRS_DELETE_PROFILE_SETTING: u32 = 0xD20D29DF;
const ID_DRS_DELETE_PROFILE_SETTING_OLD: u32 = 0xE4A26362;
const ID_DRS_RESTORE_PROFILE_DEFAULT: u32 = 0xFA5F6134;
const ID_DRS_RESTORE_PROFILE_DEFAULT_SETTING: u32 = 0x53F0381E;
const ID_DRS_ENUM_SETTINGS: u32 = 0xAE3039DA;
const ID_DRS_ENUM_APPLICATIONS: u32 = 0x7FA2173A;
const ID_DRS_CREATE_PROFILE: u32 = 0xCC176068;
const ID_DRS_CREATE_APPLICATION: u32 = 0x4347A9DE;

const NVAPI_OK: i32 = 0;
const NVAPI_END_ENUMERATION: i32 = -7;
const NVAPI_SETTING_NOT_FOUND: i32 = -160;
const NVAPI_PROFILE_NOT_FOUND: i32 = -163;
const NVAPI_EXECUTABLE_NOT_FOUND: i32 = -166;
const NVAPI_PROFILE_REMOVED: i32 = -169;

const DEFAULT_PROFILE_NAME: &str = "Delta NFD - 三角洲行动";
const LEGACY_PROFILE_NAME: &str = "DeltaOptimizer DeltaForce";
const DELTA_EXE_NAME: &str = "DeltaForceClient-Win64-Shipping.exe";

pub const SHADER_DISK_CACHE_SIZE_ID: u32 = 0x00AC8497;
pub const REBAR_ID: u32 = 0x000F00BA;
pub const REBAR_POLICY_ID: u32 = 0x000BFA21;
pub const REBAR_V2_AUTO: u32 = 1;
pub const REBAR_MIN_DRIVER: u32 = 61656;
pub const REBAR_RECOMMENDED_DRIVER: u32 = 62101;
pub const ANISO_LEVEL_ID: u32 = 0x101E61A9;
pub const ANISO_MODE_ID: u32 = 0x10D2BB16;
pub const MONITOR_REQUESTED_ID: u32 = 0x10A879AC;
pub const MONITOR_EFFECTIVE_ID: u32 = 0x10A879CF;

const DLSS_SR_ENABLE_ID: u32 = 0x10E41E01;
const DLSS_FG_ENABLE_ID: u32 = 0x10E41E03;

pub const MANAGED_CATALOG_IDS: &[u32] = &[
    0x10E41DF3, // DLSS SR Preset
    0x10E41DF5, // DLSS SR Scale
    0x10E41DF1, // DLSS FG Preset
    0x10308298, // Smooth Motion / FG Mode
    0x10D48A85, // AA Transparency
    0x10ECECC9, // CUDA Sysmem Fallback
    0x1057EB71, // Power Management
    ANISO_LEVEL_ID,
    0x0084CD70, // Aniso Optimization
    MONITOR_REQUESTED_ID,
    REBAR_ID,
    REBAR_POLICY_ID,
];

const COMPANION_IDS: &[u32] = &[
    DLSS_SR_ENABLE_ID,
    DLSS_FG_ENABLE_ID,
    ANISO_MODE_ID,
    MONITOR_EFFECTIVE_ID,
];
const RETIRED_MANAGED_IDS: &[u32] = &[0x00E73211];

const DLSS_INDICATOR_KEY: &str = r"SOFTWARE\NVIDIA Corporation\Global\NGXCore";
const DLSS_INDICATOR_VAL: &str = "ShowDlssIndicator";
const DLSS_RELEASE_ENABLED: u32 = 1024;

#[repr(C)]
#[derive(Clone)]
struct NvDrsSettingV1 {
    version: u32,
    setting_name: [u16; 2048],
    setting_id: u32,
    setting_type: i32,
    setting_location: i32,
    is_current_predefined: u32,
    is_predefined_valid: u32,
    predefined_value: [u8; 4100],
    current_value: [u8; 4100],
}

impl NvDrsSettingV1 {
    fn new_zeroed() -> Box<Self> {
        let mut s: Box<Self> = unsafe {
            let layout = std::alloc::Layout::new::<Self>();
            let ptr = std::alloc::alloc_zeroed(layout) as *mut Self;
            Box::from_raw(ptr)
        };
        s.version = Self::expected_version();
        s
    }

    fn expected_version() -> u32 {
        (std::mem::size_of::<Self>() as u32) | (1u32 << 16)
    }

    fn current_u32(&self) -> u32 {
        u32::from_le_bytes(self.current_value[0..4].try_into().unwrap())
    }

    fn predefined_u32(&self) -> u32 {
        u32::from_le_bytes(self.predefined_value[0..4].try_into().unwrap())
    }

    fn set_current_u32(&mut self, v: u32) {
        self.setting_type = 0; // NVDRS_DWORD_TYPE
        self.current_value[0..4].copy_from_slice(&v.to_le_bytes());
    }

    fn is_valid_dword(&self) -> bool {
        self.setting_type == 0
            && (0..=3).contains(&self.setting_location)
            && self.is_current_predefined <= 1
    }

    fn name_string(&self) -> String {
        from_wide_nul(&self.setting_name)
    }
}

#[repr(C)]
#[derive(Clone)]
struct NvDrsProfileV1 {
    version: u32,
    profile_name: [u16; 2048],
    gpu_support: u32,
    is_predefined: u32,
    num_of_apps: u32,
    num_of_settings: u32,
}

impl NvDrsProfileV1 {
    fn new_named(name: &str) -> Box<Self> {
        let mut p: Box<Self> = unsafe {
            let layout = std::alloc::Layout::new::<Self>();
            let ptr = std::alloc::alloc_zeroed(layout) as *mut Self;
            Box::from_raw(ptr)
        };
        p.version = (std::mem::size_of::<Self>() as u32) | (1u32 << 16);
        for (i, c) in name.encode_utf16().take(2047).enumerate() {
            p.profile_name[i] = c;
        }
        p
    }

    fn name_string(&self) -> String {
        from_wide_nul(&self.profile_name)
    }
}

#[repr(C)]
#[derive(Clone)]
struct NvDrsApplicationV4 {
    version: u32,
    is_predefined: u32,
    app_name: [u16; 2048],
    user_friendly_name: [u16; 2048],
    launcher: [u16; 2048],
    file_in_folder: [u16; 2048],
    bitvector1: u32,
    command_line: [u16; 2048],
}

impl NvDrsApplicationV4 {
    fn new_for_app(app_name: &str) -> Box<Self> {
        let mut a: Box<Self> = unsafe {
            let layout = std::alloc::Layout::new::<Self>();
            let ptr = std::alloc::alloc_zeroed(layout) as *mut Self;
            Box::from_raw(ptr)
        };
        a.version = (std::mem::size_of::<Self>() as u32) | (4u32 << 16);
        for (i, c) in app_name.encode_utf16().take(2047).enumerate() {
            a.app_name[i] = c;
            a.user_friendly_name[i] = c;
        }
        a
    }

    fn app_name_string(&self) -> String {
        from_wide_nul(&self.app_name)
    }

    fn file_in_folder_string(&self) -> String {
        from_wide_nul(&self.file_in_folder)
    }

    fn command_line_string(&self) -> String {
        from_wide_nul(&self.command_line)
    }
}

type QueryInterfaceFn = unsafe extern "C" fn(u32) -> *const c_void;
type InitFn = unsafe extern "C" fn() -> i32;
type DriverVersionFn = unsafe extern "C" fn(*mut u32, *mut u8) -> i32;
type CreateSessionFn = unsafe extern "C" fn(*mut *mut c_void) -> i32;
type SessionFn = unsafe extern "C" fn(*mut c_void) -> i32;
type GetGlobalProfileFn = unsafe extern "C" fn(*mut c_void, *mut *mut c_void) -> i32;
type FindAppFn =
    unsafe extern "C" fn(*mut c_void, *const u16, *mut *mut c_void, *mut NvDrsApplicationV4) -> i32;
type FindProfileFn = unsafe extern "C" fn(*mut c_void, *const u16, *mut *mut c_void) -> i32;
type GetProfileInfoFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsProfileV1) -> i32;
type CreateProfileFn =
    unsafe extern "C" fn(*mut c_void, *mut NvDrsProfileV1, *mut *mut c_void) -> i32;
type CreateAppFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsApplicationV4) -> i32;
type GetSettingNewFn =
    unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut NvDrsSettingV1, *mut u32) -> i32;
type GetSettingOldFn =
    unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut NvDrsSettingV1) -> i32;
type SetSettingNewFn =
    unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsSettingV1, u32, u32) -> i32;
type SetSettingOldFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsSettingV1) -> i32;
type DeleteSettingFn = unsafe extern "C" fn(*mut c_void, *mut c_void, u32) -> i32;
type RestoreProfileDefaultFn = unsafe extern "C" fn(*mut c_void, *mut c_void) -> i32;
type EnumSettingsFn =
    unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut u32, *mut NvDrsSettingV1) -> i32;
type EnumAppsFn =
    unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut u32, *mut NvDrsApplicationV4) -> i32;

struct NvApiVtable {
    driver_version: Option<DriverVersionFn>,
    create_session: CreateSessionFn,
    destroy_session: SessionFn,
    load_settings: SessionFn,
    save_settings: SessionFn,
    find_app: FindAppFn,
    find_profile: Option<FindProfileFn>,
    get_profile_info: Option<GetProfileInfoFn>,
    get_base_profile: Option<GetGlobalProfileFn>,
    get_global_profile: GetGlobalProfileFn,
    create_profile: Option<CreateProfileFn>,
    create_app: Option<CreateAppFn>,
    get_setting_new: Option<GetSettingNewFn>,
    get_setting_old: Option<GetSettingOldFn>,
    set_setting_new: Option<SetSettingNewFn>,
    set_setting_old: Option<SetSettingOldFn>,
    del_setting_new: Option<DeleteSettingFn>,
    del_setting_old: Option<DeleteSettingFn>,
    restore_profile_default: Option<RestoreProfileDefaultFn>,
    restore_profile_default_setting: Option<DeleteSettingFn>,
    enum_settings: Option<EnumSettingsFn>,
    enum_apps: Option<EnumAppsFn>,
}

unsafe impl Send for NvApiVtable {}
unsafe impl Sync for NvApiVtable {}

static NVAPI_GATE: Mutex<()> = Mutex::new(());
static NVAPI_VT: OnceLock<Option<NvApiVtable>> = OnceLock::new();

fn nvapi() -> Option<&'static NvApiVtable> {
    NVAPI_VT
        .get_or_init(|| unsafe {
            let dll = to_wide_null("nvapi64.dll");
            let hmod =
                LoadLibraryExW(dll.as_ptr(), std::ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32);
            if hmod.is_null() {
                return None;
            }
            let qi_raw = GetProcAddress(hmod, b"nvapi_QueryInterface\0".as_ptr());
            let qi_fn = qi_raw?;
            let qi: QueryInterfaceFn = std::mem::transmute(qi_fn);

            let resolve = |id: u32| -> Option<*const c_void> {
                let p = qi(id);
                if p.is_null() { None } else { Some(p) }
            };

            let init: InitFn = std::mem::transmute(resolve(ID_NVAPI_INITIALIZE)?);
            if init() != NVAPI_OK {
                return None;
            }

            Some(NvApiVtable {
                driver_version: resolve(ID_SYS_GET_DRIVER_AND_BRANCH_VERSION)
                    .map(|p| std::mem::transmute(p)),
                create_session: std::mem::transmute(resolve(ID_DRS_CREATE_SESSION)?),
                destroy_session: std::mem::transmute(resolve(ID_DRS_DESTROY_SESSION)?),
                load_settings: std::mem::transmute(resolve(ID_DRS_LOAD_SETTINGS)?),
                save_settings: std::mem::transmute(resolve(ID_DRS_SAVE_SETTINGS)?),
                find_app: std::mem::transmute(resolve(ID_DRS_FIND_APPLICATION_BY_NAME)?),
                find_profile: resolve(ID_DRS_FIND_PROFILE_BY_NAME)
                    .map(|p| std::mem::transmute(p)),
                get_profile_info: resolve(ID_DRS_GET_PROFILE_INFO)
                    .map(|p| std::mem::transmute(p)),
                get_base_profile: resolve(ID_DRS_GET_BASE_PROFILE)
                    .map(|p| std::mem::transmute(p)),
                get_global_profile: std::mem::transmute(resolve(ID_DRS_GET_CURRENT_GLOBAL_PROFILE)?),
                create_profile: resolve(ID_DRS_CREATE_PROFILE).map(|p| std::mem::transmute(p)),
                create_app: resolve(ID_DRS_CREATE_APPLICATION).map(|p| std::mem::transmute(p)),
                get_setting_new: resolve(ID_DRS_GET_SETTING).map(|p| std::mem::transmute(p)),
                get_setting_old: resolve(ID_DRS_GET_SETTING_OLD).map(|p| std::mem::transmute(p)),
                set_setting_new: resolve(ID_DRS_SET_SETTING).map(|p| std::mem::transmute(p)),
                set_setting_old: resolve(ID_DRS_SET_SETTING_OLD).map(|p| std::mem::transmute(p)),
                del_setting_new: resolve(ID_DRS_DELETE_PROFILE_SETTING)
                    .map(|p| std::mem::transmute(p)),
                del_setting_old: resolve(ID_DRS_DELETE_PROFILE_SETTING_OLD)
                    .map(|p| std::mem::transmute(p)),
                restore_profile_default: resolve(ID_DRS_RESTORE_PROFILE_DEFAULT)
                    .map(|p| std::mem::transmute(p)),
                restore_profile_default_setting: resolve(ID_DRS_RESTORE_PROFILE_DEFAULT_SETTING)
                    .map(|p| std::mem::transmute(p)),
                enum_settings: resolve(ID_DRS_ENUM_SETTINGS).map(|p| std::mem::transmute(p)),
                enum_apps: resolve(ID_DRS_ENUM_APPLICATIONS).map(|p| std::mem::transmute(p)),
            })
        })
        .as_ref()
}

impl NvApiVtable {
    fn open_loaded_session(&self) -> Result<*mut c_void, String> {
        let mut session: *mut c_void = std::ptr::null_mut();
        let crc = unsafe { (self.create_session)(&mut session) };
        if crc != NVAPI_OK || session.is_null() {
            return Err(format!("创建 NVAPI DRS 会话失败（NVAPI {crc}）。"));
        }
        let lrc = unsafe { (self.load_settings)(session) };
        if lrc != NVAPI_OK {
            unsafe { (self.destroy_session)(session) };
            return Err(format!("读取驱动配置数据库失败（NVAPI {lrc}）。"));
        }
        Ok(session)
    }

    fn get_setting(
        &self,
        session: *mut c_void,
        profile: *mut c_void,
        id: u32,
        out: &mut NvDrsSettingV1,
    ) -> i32 {
        if let Some(f) = self.get_setting_new {
            let mut reserved = 0u32;
            unsafe { f(session, profile, id, out as *mut _, &mut reserved) }
        } else if let Some(f) = self.get_setting_old {
            unsafe { f(session, profile, id, out as *mut _) }
        } else {
            -1
        }
    }

    fn set_setting(&self, session: *mut c_void, profile: *mut c_void, val: &mut NvDrsSettingV1) -> i32 {
        if let Some(f) = self.set_setting_new {
            unsafe { f(session, profile, val as *mut _, 0, 0) }
        } else if let Some(f) = self.set_setting_old {
            unsafe { f(session, profile, val as *mut _) }
        } else {
            -1
        }
    }

    fn delete_setting(&self, session: *mut c_void, profile: *mut c_void, id: u32) -> i32 {
        if let Some(f) = self.del_setting_new {
            unsafe { f(session, profile, id) }
        } else if let Some(f) = self.del_setting_old {
            unsafe { f(session, profile, id) }
        } else {
            -1
        }
    }

    fn restore_default_setting(&self, session: *mut c_void, profile: *mut c_void, id: u32) -> i32 {
        if let Some(f) = self.restore_profile_default_setting {
            let rc = unsafe { f(session, profile, id) };
            if rc == NVAPI_OK || rc == NVAPI_SETTING_NOT_FOUND {
                return rc;
            }
        }
        self.delete_setting(session, profile, id)
    }

    fn require_global_profile(&self, session: *mut c_void) -> Result<*mut c_void, String> {
        let mut h: *mut c_void = std::ptr::null_mut();
        let rc = unsafe { (self.get_global_profile)(session, &mut h) };
        if rc != NVAPI_OK || h.is_null() {
            return Err(format!("无法核对全局驱动配置（NVAPI {rc}）。"));
        }
        Ok(h)
    }

    fn require_base_profile(&self, session: *mut c_void) -> Result<*mut c_void, String> {
        let Some(f) = self.get_base_profile else {
            return Err("无法核对基础驱动配置（驱动未提供接口）。".to_string());
        };
        let mut h: *mut c_void = std::ptr::null_mut();
        let rc = unsafe { f(session, &mut h) };
        if rc != NVAPI_OK || h.is_null() {
            return Err(format!("无法核对基础驱动配置（NVAPI {rc}）。"));
        }
        Ok(h)
    }
}

pub fn drs_file_paths() -> [PathBuf; 2] {
    let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    let base = PathBuf::from(pd).join("NVIDIA Corporation").join("Drs");
    [base.join("nvdrsdb0.bin"), base.join("nvdrsdb1.bin")]
}

pub fn drs_files_status() -> (bool, bool) {
    let files = drs_file_paths();
    let mut any_exist = false;
    let mut any_locked = false;
    for f in &files {
        let w = to_wide_null(&f.to_string_lossy());
        let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
        if attrs != INVALID_FILE_ATTRIBUTES {
            any_exist = true;
            if (attrs & FILE_ATTRIBUTE_READONLY) != 0 {
                any_locked = true;
            }
        }
    }
    (any_exist, any_locked)
}

fn drs_all_files_writable() -> bool {
    drs_file_paths().iter().all(|f| {
        let w = to_wide_null(&f.to_string_lossy());
        let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
        attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_READONLY) == 0
    })
}

pub fn set_drs_files_readonly(read_only: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    let files = drs_file_paths();
    let mut touched = 0usize;
    for f in &files {
        let w = to_wide_null(&f.to_string_lossy());
        let attrs = unsafe { GetFileAttributesW(w.as_ptr()) };
        if attrs == INVALID_FILE_ATTRIBUTES {
            continue;
        }
        let next = if read_only {
            attrs | FILE_ATTRIBUTE_READONLY
        } else {
            attrs & !FILE_ATTRIBUTE_READONLY
        };
        if unsafe { SetFileAttributesW(w.as_ptr(), next) } == 0 {
            return OperationResult::fail(format!(
                "修改 {} 只读属性失败：{}",
                f.display(),
                std::io::Error::last_os_error()
            ));
        }
        touched += 1;
    }
    if touched == 0 {
        return OperationResult::fail("未找到驱动配置数据库文件（nvdrsdb0/1.bin）。");
    }
    if read_only {
        OperationResult::ok(format!("已将 {touched} 个驱动配置数据库文件设为只读锁定。"))
    } else {
        OperationResult::ok(format!("已解除 {touched} 个驱动配置数据库文件的只读锁定。"))
    }
}

pub fn read_driver_version() -> Option<u32> {
    let _g = NVAPI_GATE.lock().ok()?;
    let vt = nvapi()?;
    let f = vt.driver_version?;
    let mut ver = 0u32;
    let mut branch = [0u8; 64];
    let rc = unsafe { f(&mut ver, branch.as_mut_ptr()) };
    if rc == NVAPI_OK && ver > 0 { Some(ver) } else { None }
}

fn parse_target_game_exe_name_bytes(bytes: &[u8]) -> (bool, String) {
    if let Ok(val) =
        serde_json::from_slice::<Value>(delta_v1_backend_sdk::strip_utf8_bom_bytes(bytes))
    {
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
        let exe = val
            .get("CustomGameExecutablePath")
            .or_else(|| val.get("customGameExecutablePath"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim();
        if custom && !exe.is_empty() {
            return (true, exe.to_string());
        }
    }
    (false, DELTA_EXE_NAME.to_string())
}

fn target_game_exe_name() -> (bool, String) {
    let p = app_data_root().join("settings.json");
    if let Ok(bytes) = std::fs::read(&p) {
        return parse_target_game_exe_name_bytes(&bytes);
    }
    (false, DELTA_EXE_NAME.to_string())
}

fn custom_profile_name(exe_path: &str) -> String {
    let upper = exe_path.to_uppercase();
    let hex = sha256_hex_upper(upper.as_bytes());
    format!("Delta NFD - {}", &hex[..24])
}

fn is_path_fully_qualified(s: &str) -> bool {
    let b = s.as_bytes();
    (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/'))
        || s.starts_with(r"\\")
}

fn is_exact_custom_application(requested: &str, registered: &str) -> bool {
    is_path_fully_qualified(registered)
        && full_path_string(Path::new(requested))
            .eq_ignore_ascii_case(&full_path_string(Path::new(registered)))
}

fn is_delta_application(name: &str) -> bool {
    Path::new(name)
        .file_name()
        .and_then(|s| s.to_str())
        .is_some_and(|n| n.eq_ignore_ascii_case(DELTA_EXE_NAME))
}

fn missing_setting_value(id: u32) -> u32 {
    match id {
        REBAR_POLICY_ID => REBAR_V2_AUTO,
        REBAR_ID => u32::MAX,
        _ => 0,
    }
}

fn is_rebar_setting(id: u32) -> bool {
    id == REBAR_ID || id == REBAR_POLICY_ID
}

fn is_rebar_enable(id: u32, val: Option<u32>) -> bool {
    (id == REBAR_ID && val == Some(1)) || (id == REBAR_POLICY_ID && val == Some(2))
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NvShaderCacheScope {
    pub scope: String,
    pub state: String,
    pub value: Option<u32>,
    pub detail: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NvShaderCacheReport {
    pub scopes: Vec<NvShaderCacheScope>,
}

fn format_shader_cache_label(v: u32) -> String {
    if v == u32::MAX {
        "无限制".to_string()
    } else if v == 0 {
        "禁用".to_string()
    } else if v >= 1024 {
        let gb = v as f64 / 1024.0;
        let s = format!("{gb:.3}");
        let trimmed = s.trim_end_matches('0').trim_end_matches('.');
        format!("{trimmed} GB")
    } else {
        format!("{v} MB")
    }
}

fn classify_shader_cache(scope: &str, status: i32, st: &NvDrsSettingV1) -> NvShaderCacheScope {
    if status != NVAPI_OK {
        return NvShaderCacheScope {
            scope: scope.to_string(),
            state: "unknown".to_string(),
            value: None,
            detail: if status == NVAPI_SETTING_NOT_FOUND {
                "当前驱动未提供该设置，无法确认。".to_string()
            } else {
                format!("读取失败（NVAPI {status}）")
            },
        };
    }
    if !st.is_valid_dword() || st.is_predefined_valid > 1 {
        return NvShaderCacheScope {
            scope: scope.to_string(),
            state: "unknown".to_string(),
            value: None,
            detail: "驱动返回的设置类型、来源或值格式无法确认。".to_string(),
        };
    }
    let value = st.current_u32();
    let label = format_shader_cache_label(value);
    let matches_default = st.is_predefined_valid == 1 && value == st.predefined_u32();
    let custom = st.is_current_predefined == 0 && st.setting_location != 3 && !matches_default;
    let inherited = matches!(st.setting_location, 1 | 2);
    let state = if custom {
        "custom"
    } else if inherited {
        "inherited"
    } else {
        "default"
    };
    let detail = format!(
        "{}{}，当前值 {label}（0x{value:08X}）。",
        if custom { "非默认" } else { "驱动默认" },
        if inherited { "（继承全局/基础设置）" } else { "" }
    );
    NvShaderCacheScope {
        scope: scope.to_string(),
        state: state.to_string(),
        value: Some(value),
        detail,
    }
}

fn read_shader_cache_report_unlocked(vt: &NvApiVtable) -> NvShaderCacheReport {
    let session = match vt.open_loaded_session() {
        Ok(s) => s,
        Err(e) => {
            return NvShaderCacheReport {
                scopes: vec![NvShaderCacheScope {
                    scope: "全局与三角洲".to_string(),
                    state: "unknown".to_string(),
                    value: None,
                    detail: e,
                }],
            };
        }
    };

    let mut scopes = Vec::new();
    let read_scope = |profile: *mut c_void, name: &str| -> NvShaderCacheScope {
        let mut st = NvDrsSettingV1::new_zeroed();
        st.setting_id = SHADER_DISK_CACHE_SIZE_ID;
        let rc = vt.get_setting(session, profile, SHADER_DISK_CACHE_SIZE_ID, &mut st);
        classify_shader_cache(name, rc, &st)
    };

    // 1) Global profile
    let mut global_prof: *mut c_void = std::ptr::null_mut();
    let grc = unsafe { (vt.get_global_profile)(session, &mut global_prof) };
    if grc == NVAPI_OK && !global_prof.is_null() {
        scopes.push(read_scope(global_prof, "全局设置"));
    } else {
        scopes.push(NvShaderCacheScope {
            scope: "全局设置".to_string(),
            state: "unknown".to_string(),
            value: None,
            detail: format!("读取配置失败（NVAPI {grc}）"),
        });
    }

    // 2) Base profile (if distinct from global)
    let mut base_prof: *mut c_void = std::ptr::null_mut();
    if let Some(get_base) = vt.get_base_profile {
        let brc = unsafe { get_base(session, &mut base_prof) };
        if brc != NVAPI_OK || base_prof.is_null() {
            scopes.push(NvShaderCacheScope {
                scope: "全局基础设置".to_string(),
                state: "unknown".to_string(),
                value: None,
                detail: format!("读取配置失败（NVAPI {brc}）"),
            });
        } else if base_prof != global_prof {
            scopes.push(read_scope(base_prof, "全局基础设置"));
        }
    } else {
        scopes.push(NvShaderCacheScope {
            scope: "全局基础设置".to_string(),
            state: "unknown".to_string(),
            value: None,
            detail: "读取配置失败（驱动未提供基础配置接口）".to_string(),
        });
    }

    // 3) Delta Force profile
    let wapp = to_wide_null(DELTA_EXE_NAME);
    let mut game_prof: *mut c_void = std::ptr::null_mut();
    let mut app = NvDrsApplicationV4::new_for_app(DELTA_EXE_NAME);
    let find_rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut game_prof, app.as_mut()) };
    if find_rc == NVAPI_EXECUTABLE_NOT_FOUND || find_rc == NVAPI_PROFILE_NOT_FOUND {
        scopes.push(NvShaderCacheScope {
            scope: "三角洲程序设置".to_string(),
            state: "inherited".to_string(),
            value: None,
            detail: "没有专用配置，沿用全局设置。".to_string(),
        });
    } else if find_rc != NVAPI_OK || game_prof.is_null() {
        scopes.push(NvShaderCacheScope {
            scope: "三角洲程序设置".to_string(),
            state: "unknown".to_string(),
            value: None,
            detail: format!("读取配置失败（NVAPI {find_rc}）"),
        });
    } else {
        scopes.push(read_scope(game_prof, "三角洲程序设置"));
    }

    unsafe { (vt.destroy_session)(session) };
    NvShaderCacheReport { scopes }
}

pub fn read_shader_cache_report() -> NvShaderCacheReport {
    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return NvShaderCacheReport {
            scopes: vec![NvShaderCacheScope {
                scope: "全局与三角洲".to_string(),
                state: "unknown".to_string(),
                value: None,
                detail: "NVAPI 不可用".to_string(),
            }],
        };
    };
    read_shader_cache_report_unlocked(vt)
}

pub fn get_environment() -> Value {
    let (is_nvidia, gpu_name) = detect_nvidia_from_display_class();
    let nvapi_avail = nvapi().is_some();
    let (drs_exist, drs_locked) = drs_files_status();
    let driver_ver = if nvapi_avail {
        read_driver_version()
    } else {
        None
    };
    let shader_cache = if nvapi_avail {
        Some(read_shader_cache_report())
    } else {
        None
    };
    json!({
        "isNvidia": is_nvidia,
        "gpuName": gpu_name,
        "nvApiAvailable": nvapi_avail,
        "drsFilesExist": drs_exist,
        "drsFilesLocked": drs_locked,
        "driverVersion": driver_ver,
        "shaderCache": shader_cache,
    })
}

// ---- Profile ownership & isolation helpers (matching NvApiDrs.cs:703-791) ----

fn require_independent_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
) -> Result<(), String> {
    let sentinel = (-1isize) as *mut c_void;
    let base = vt.require_base_profile(session)?;
    let global = vt.require_global_profile(session)?;
    if profile.is_null() || profile == sentinel || profile == base || profile == global {
        return Err("目标不是独立游戏配置，已拒绝使用全局或基础配置。".to_string());
    }
    Ok(())
}

fn require_owned_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
    expected_name: &str,
    expected_app_count: u32,
) -> Result<(), String> {
    let Some(get_info) = vt.get_profile_info else {
        return Err("驱动未提供配置元数据接口，无法确认独立的程序专用配置。".to_string());
    };
    let mut info = NvDrsProfileV1::new_named("");
    let rc = unsafe { get_info(session, profile, info.as_mut()) };
    if rc != NVAPI_OK
        || !info.name_string().eq_ignore_ascii_case(expected_name)
        || info.is_predefined != 0
        || info.num_of_apps != expected_app_count
    {
        return Err("无法确认独立的程序专用配置；未复用同名或已关联其他应用的配置。".to_string());
    }
    Ok(())
}

fn find_bound_application_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
    app_exe_name: &str,
) -> Result<Option<*mut c_void>, String> {
    let wapp = to_wide_null(app_exe_name);
    let mut prof: *mut c_void = std::ptr::null_mut();
    let mut app = NvDrsApplicationV4::new_for_app(app_exe_name);
    let rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
    if rc == NVAPI_EXECUTABLE_NOT_FOUND {
        return Ok(None);
    }
    if rc != NVAPI_OK || prof.is_null() {
        return Err(format!("查询目标 EXE 的驱动关联失败（NVAPI {rc}）。"));
    }
    require_independent_profile(vt, session, prof)?;
    let registered_name = app.app_name_string();
    if is_path_fully_qualified(app_exe_name) {
        if !is_exact_custom_application(app_exe_name, &registered_name) {
            return Err("驱动未返回与完整 EXE 路径一致的关联，已拒绝使用同名应用配置。".to_string());
        }
        require_owned_profile(vt, session, prof, &custom_profile_name(app_exe_name), 1)?;
    } else {
        let reg_fname = Path::new(&registered_name)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("");
        if !reg_fname.eq_ignore_ascii_case(app_exe_name) {
            return Err("驱动返回的应用关联与目标 EXE 不一致。".to_string());
        }
    }
    Ok(Some(prof))
}

fn find_named_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
    name: &str,
) -> Result<Option<*mut c_void>, String> {
    let Some(find_p) = vt.find_profile else {
        return Ok(None);
    };
    let wname = to_wide_null(name);
    let mut prof: *mut c_void = std::ptr::null_mut();
    let rc = unsafe { find_p(session, wname.as_ptr(), &mut prof) };
    if rc == NVAPI_PROFILE_NOT_FOUND {
        return Ok(None);
    }
    if rc != NVAPI_OK || prof.is_null() {
        return Err(format!("查询驱动配置失败（NVAPI {rc}）。"));
    }
    Ok(Some(prof))
}

fn create_bound_application_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
    app_exe_name: &str,
) -> Result<*mut c_void, String> {
    let (Some(cp), Some(ca)) = (vt.create_profile, vt.create_app) else {
        return Err("驱动未提供创建程序配置接口。".to_string());
    };
    let custom = is_path_fully_qualified(app_exe_name);
    let mut name = if custom {
        custom_profile_name(app_exe_name)
    } else {
        DEFAULT_PROFILE_NAME.to_string()
    };
    let mut prof_opt = find_named_profile(vt, session, &name)?;
    if prof_opt.is_none() && !custom {
        if let Some(legacy) = find_named_profile(vt, session, LEGACY_PROFILE_NAME)? {
            name = LEGACY_PROFILE_NAME.to_string();
            prof_opt = Some(legacy);
        }
    }
    let prof = match prof_opt {
        Some(p) => p,
        None => {
            let mut pinfo = NvDrsProfileV1::new_named(&name);
            let mut created: *mut c_void = std::ptr::null_mut();
            let crc = unsafe { cp(session, pinfo.as_mut(), &mut created) };
            if crc != NVAPI_OK || created.is_null() {
                return Err(format!("创建游戏驱动配置失败（NVAPI {crc}）。"));
            }
            created
        }
    };
    require_independent_profile(vt, session, prof)?;
    require_owned_profile(vt, session, prof, &name, 0)?;
    let mut new_app = NvDrsApplicationV4::new_for_app(app_exe_name);
    let arc = unsafe { ca(session, prof, new_app.as_mut()) };
    if arc != NVAPI_OK {
        return Err(format!("登记目标 EXE 失败（NVAPI {arc}）。"));
    }
    if find_bound_application_profile(vt, session, app_exe_name)? != Some(prof) {
        return Err("登记后无法确认目标 EXE 与该驱动配置的关联。".to_string());
    }
    Ok(prof)
}

#[derive(Clone, Copy)]
struct RawSettingRead {
    status: i32,
    is_dword: bool,
    has_override: bool,
    value: u32,
}

fn read_single_setting(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
    id: u32,
) -> RawSettingRead {
    let mut st = NvDrsSettingV1::new_zeroed();
    st.setting_id = id;
    let status = vt.get_setting(session, profile, id, &mut st);
    let is_dword = st.is_valid_dword();
    let has_override = st.setting_location == 0 && st.is_current_predefined == 0;
    RawSettingRead {
        status,
        is_dword,
        has_override,
        value: if is_dword { st.current_u32() } else { 0 },
    }
}

fn read_application_settings_in_session(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
    ids: &[u32],
) -> Result<HashMap<u32, (bool, u32)>, String> {
    let mut out = HashMap::new();
    for &id in ids {
        let cur = read_single_setting(vt, session, profile, id);
        if cur.status == NVAPI_SETTING_NOT_FOUND {
            out.insert(id, (false, missing_setting_value(id)));
        } else if cur.status == NVAPI_OK && cur.is_dword {
            out.insert(id, (cur.has_override, cur.value));
        } else {
            return Err(format!(
                "设置 0x{id:08X} 无法读取为 DWORD（NVAPI {}）。",
                cur.status
            ));
        }
    }
    Ok(out)
}

fn all_read_ids() -> Vec<u32> {
    MANAGED_CATALOG_IDS
        .iter()
        .chain(COMPANION_IDS.iter())
        .copied()
        .collect()
}

/// Reads current settings for the target game.
/// Returns `Ok(None)` ONLY when Custom Game Mode is active and the target EXE does not exist.
/// Returns `Err(...)` on NVAPI / session / read failure (never silently converting errors to `None` or defaults).
pub fn read_game_settings() -> Result<Option<HashMap<u32, (bool, u32)>>, String> {
    let (is_custom, exe_name) = target_game_exe_name();
    if is_custom && !Path::new(&exe_name).is_file() {
        return Ok(None);
    }
    let _g = NVAPI_GATE
        .lock()
        .map_err(|_| "NVAPI 并发锁异常。".to_string())?;
    let Some(vt) = nvapi() else {
        return Err("本机无法使用 NVIDIA NVAPI（未检测到 N 卡或 nvapi64.dll 不可用）。".to_string());
    };
    let session = vt.open_loaded_session()?;
    let read_res = (|| -> Result<HashMap<u32, (bool, u32)>, String> {
        let ids = all_read_ids();
        let raw = match find_bound_application_profile(vt, session, &exe_name)? {
            Some(prof) => read_application_settings_in_session(vt, session, prof, &ids)?,
            None => {
                // Confirmed absence can still inherit a global ReBAR policy (NvApiDrs.cs:429-438).
                let mut map = HashMap::new();
                for &id in &ids {
                    if !is_rebar_setting(id) {
                        map.insert(id, (false, 0u32));
                    }
                }
                let global = vt.require_global_profile(session)?;
                let rebar_global = read_application_settings_in_session(
                    vt,
                    session,
                    global,
                    &[REBAR_ID, REBAR_POLICY_ID],
                )?;
                for (id, (_, val)) in rebar_global {
                    map.insert(id, (false, val));
                }
                map
            }
        };

        Ok(project_game_settings(&raw))
    })();
    unsafe { (vt.destroy_session)(session) };
    read_res.map(Some)
}

fn project_game_settings(raw: &HashMap<u32, (bool, u32)>) -> HashMap<u32, (bool, u32)> {
    // Project companions (matching NvDriverSettingPolicy.Project)
    let mut projected = HashMap::new();
    for &id in MANAGED_CATALOG_IDS {
        if let Some(&entry) = raw.get(&id) {
            projected.insert(id, entry);
        }
    }
    if let (Some(&p), Some(&c)) = (raw.get(&ANISO_LEVEL_ID), raw.get(&ANISO_MODE_ID)) {
        if ((p.0 || c.0) && c.1 != 1) || (c.0 && !p.0) {
            projected.insert(ANISO_LEVEL_ID, (true, u32::MAX));
        }
    }
    if let (Some(&p), Some(&c)) = (
        raw.get(&MONITOR_REQUESTED_ID),
        raw.get(&MONITOR_EFFECTIVE_ID),
    ) {
        if p.0 && c.0 {
            projected.insert(
                MONITOR_REQUESTED_ID,
                if c.1 == p.1 { (true, p.1) } else { (true, u32::MAX) },
            );
        } else if c.0 {
            // NVIDIA Control Panel / Profile Inspector commonly overrides only MONITOR_EFFECTIVE_ID (0x10A879CF).
            projected.insert(MONITOR_REQUESTED_ID, (true, c.1));
        } else if p.0 {
            projected.insert(
                MONITOR_REQUESTED_ID,
                if c.1 == p.1 { (true, p.1) } else { (true, u32::MAX) },
            );
        } else {
            projected.insert(MONITOR_REQUESTED_ID, (false, p.1));
        }
    }
    projected
}

fn validate_changes(
    changes: &[(u32, Option<u32>)],
    driver: Option<u32>,
    rebar_warning_accepted: bool,
) -> Option<String> {
    let mut seen = HashSet::new();
    for &(id, _) in changes {
        if !seen.insert(id) {
            return Some("设置 ID 重复，未写入。".to_string());
        }
    }
    if changes.iter().filter(|&&(id, v)| is_rebar_enable(id, v)).count() > 1 {
        return Some(
            "Resizable BAR V1 与 V2 不能同时开启，请选择其中一种策略。未写入任何设置。".to_string(),
        );
    }
    if changes.iter().any(|&(id, v)| id == REBAR_ID && v == Some(1))
        && changes
            .iter()
            .any(|&(id, v)| id == REBAR_POLICY_ID && v == Some(0))
    {
        return Some(
            "V2 显式关闭会覆盖 V1。要启用 V1，请将 V2 设为自动；要关闭策略，请只关闭 V2。未写入任何设置。"
                .to_string(),
        );
    }
    for &(id, val) in changes {
        if !MANAGED_CATALOG_IDS.contains(&id) {
            if val.is_none()
                && (COMPANION_IDS.contains(&id) || RETIRED_MANAGED_IDS.contains(&id))
            {
                continue;
            }
            return Some(format!("不允许写入设置 0x{id:08X}。"));
        }
        if let Some(v) = val {
            if id == REBAR_POLICY_ID && driver.unwrap_or(0) < REBAR_MIN_DRIVER {
                return Some(
                    "Resizable BAR V2 需要确认的 616.56 及以上驱动，仅允许恢复驱动默认。未写入任何设置。"
                        .to_string(),
                );
            }
            let allowed = match id {
                0x10E41DF3 => matches!(v, 6 | 10 | 11 | 12 | 13),
                0x10E41DF5 => (33..=100).contains(&v),
                0x10E41DF1 => matches!(v, 1 | 2 | 3),
                0x10308298 => matches!(v, 1 | 2 | 3 | 4),
                0x10D48A85 => matches!(
                    v,
                    0x02 | 0x04 | 0x08 | 0x10 | 0x14 | 0x20 | 0x24 | 0x30 | 0x34
                ),
                0x10ECECC9 => matches!(v, 1 | 2),
                0x1057EB71 => matches!(v, 0 | 1 | 2 | 5),
                ANISO_LEVEL_ID => matches!(v, 1 | 2 | 4 | 8 | 16),
                0x0084CD70 => matches!(v, 0 | 1),
                MONITOR_REQUESTED_ID => matches!(v, 0 | 3 | 4),
                REBAR_ID => matches!(v, 0 | 1),
                REBAR_POLICY_ID => matches!(v, 0 | 1 | 2),
                _ => false,
            };
            if !allowed {
                return Some(format!(
                    "设置 0x{id:08X} 取值（{v}）不在允许白名单内，未写入任何设置。"
                ));
            }
        }
    }
    if !rebar_warning_accepted
        && changes.iter().any(|&(id, v)| is_rebar_enable(id, v))
        && driver.unwrap_or(0) < REBAR_RECOMMENDED_DRIVER
    {
        return Some("请先在 N 卡设置页确认 ReBAR 驱动版本警告；未写入任何设置。".to_string());
    }
    None
}

fn expand_changes_deterministic(
    changes: &[(u32, Option<u32>)],
    current: &HashMap<u32, (bool, u32)>,
) -> Vec<(u32, Option<u32>)> {
    let mut expanded: BTreeMap<u32, Option<u32>> = changes.iter().copied().collect();

    let expand_dlss = |map: &mut BTreeMap<u32, Option<u32>>, enable_id: u32, deps: &[u32]| {
        if !deps.iter().any(|d| map.contains_key(d)) {
            return;
        }
        let enabled = deps.iter().any(|d| match map.get(d) {
            Some(Some(v)) => *v > 0,
            Some(None) => false,
            None => current.get(d).is_some_and(|&(ovr, v)| ovr && v != 0),
        });
        map.insert(enable_id, if enabled { Some(1) } else { None });
    };
    expand_dlss(&mut expanded, DLSS_SR_ENABLE_ID, &[0x10E41DF3, 0x10E41DF5]);
    expand_dlss(&mut expanded, DLSS_FG_ENABLE_ID, &[0x10E41DF1]);
    if let Some(&lvl) = expanded.get(&ANISO_LEVEL_ID) {
        expanded.insert(ANISO_MODE_ID, lvl.map(|_| 1u32));
    }
    if let Some(&tech) = expanded.get(&MONITOR_REQUESTED_ID) {
        expanded.insert(MONITOR_EFFECTIVE_ID, tech);
    }
    for &(id, val) in changes {
        if is_rebar_enable(id, val) {
            let (other, expected) = if id == REBAR_ID {
                (REBAR_POLICY_ID, REBAR_V2_AUTO)
            } else {
                (REBAR_ID, 0)
            };
            if !expanded.contains_key(&other) && current.get(&other).map(|x| x.1) != Some(expected)
            {
                expanded.insert(other, Some(expected));
            }
        }
    }

    // Deterministic order: stage disable / auto / delete BEFORE ReBAR enable, sorted by setting ID.
    let mut plan: Vec<(u32, Option<u32>)> = expanded.into_iter().collect();
    plan.sort_by_key(|&(id, val)| (is_rebar_enable(id, val), id));
    plan
}

fn check_effective_rebar_pair(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
    enabling_v1: bool,
) -> Option<String> {
    let val_of = |id: u32| -> Option<u32> {
        let st = read_single_setting(vt, session, profile, id);
        if st.status == NVAPI_SETTING_NOT_FOUND {
            Some(missing_setting_value(id))
        } else if st.status == NVAPI_OK && st.is_dword {
            Some(st.value)
        } else {
            None
        }
    };
    let (Some(v1), Some(v2)) = (val_of(REBAR_ID), val_of(REBAR_POLICY_ID)) else {
        return Some("无法确认 ReBAR V1 或 V2 的有效值。".to_string());
    };
    if v2 > 2 {
        return Some("无法确认 ReBAR V1 或 V2 的有效值。".to_string());
    }
    if v1 == 1 && v2 == 2 {
        return Some("Resizable BAR V1 与 V2 不能同时开启，请选择其中一种策略。".to_string());
    }
    if enabling_v1 && (v1 != 1 || v2 != REBAR_V2_AUTO) {
        return Some("开启 V1 需要 V2 为自动，当前组合未达到所选策略。".to_string());
    }
    None
}

pub fn apply_game_settings(
    changes: &[(u32, Option<u32>)],
    rebar_warning_accepted: bool,
) -> OperationResult {
    if changes.is_empty() {
        return OperationResult::fail("没有要应用的设置。");
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    let (is_custom, exe_name) = target_game_exe_name();
    if is_custom && !Path::new(&exe_name).is_file() {
        return OperationResult::fail("目标 EXE 不存在，请重新选择。");
    }
    let driver = read_driver_version();
    if let Some(err) = validate_changes(changes, driver, rebar_warning_accepted) {
        return OperationResult::fail(err);
    }
    let (_, locked) = drs_files_status();
    if locked {
        return OperationResult::fail(
            "驱动配置数据库（nvdrsdb）处于只读锁定状态——请先在上方解除只读锁定，再应用设置。",
        );
    }

    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return OperationResult::fail("未检测到可用的 NVIDIA NVAPI，无法写入驱动设置。");
    };
    let mut session = match vt.open_loaded_session() {
        Ok(s) => s,
        Err(e) => return OperationResult::fail(e),
    };

    let mut verify_session: *mut c_void = std::ptr::null_mut();
    let res = (|| -> OperationResult {
        let prof = match find_bound_application_profile(vt, session, &exe_name) {
            Ok(Some(p)) => p,
            Ok(None) => {
                // Do NOT create a dummy profile on restore-only when absent!
                if changes.iter().all(|&(_, v)| v.is_none()) {
                    return OperationResult {
                        success: true,
                        is_skipped: true,
                        message: "目标 EXE 未登记游戏配置，没有本游戏覆盖可删除；未写入驱动数据库。"
                            .to_string(),
                        ..Default::default()
                    };
                }
                match create_bound_application_profile(vt, session, &exe_name) {
                    Ok(p) => p,
                    Err(e) => return OperationResult::fail(format!("驱动配置未保存：{e}")),
                }
            }
            Err(e) => return OperationResult::fail(format!("驱动配置未保存：{e}")),
        };

        let ids = all_read_ids();
        let current = match read_application_settings_in_session(vt, session, prof, &ids) {
            Ok(m) => m,
            Err(e) => return OperationResult::fail(format!("读取当前驱动设置失败，未保存：{e}")),
        };

        let plan = expand_changes_deterministic(changes, &current);
        // Re-validate expanded ReBAR writes (e.g. enabling V1 may add V2 Auto, which requires >= 616.56!)
        let rebar_plan: Vec<(u32, Option<u32>)> = plan
            .iter()
            .copied()
            .filter(|&(id, _)| is_rebar_setting(id))
            .collect();
        if let Some(err) = validate_changes(&rebar_plan, driver, true) {
            return OperationResult::fail(err);
        }

        let check_rebar = !rebar_plan.is_empty();
        let enabling_v1 = plan.iter().any(|&(id, v)| id == REBAR_ID && v == Some(1));

        for &(id, val) in &plan {
            if let Some(v) = val {
                let mut st = NvDrsSettingV1::new_zeroed();
                st.setting_id = id;
                st.set_current_u32(v);
                let src = vt.set_setting(session, prof, &mut st);
                if src != NVAPI_OK {
                    return OperationResult::fail(format!(
                        "0x{id:08X} 写入失败（NVAPI {src}）。本次会话未保存。"
                    ));
                }
            } else {
                let drc = vt.delete_setting(session, prof, id);
                if drc != NVAPI_OK && drc != NVAPI_SETTING_NOT_FOUND {
                    return OperationResult::fail(format!(
                        "0x{id:08X} 恢复默认失败（NVAPI {drc}）。本次会话未保存。"
                    ));
                }
            }
        }

        if check_rebar {
            if let Some(err) = check_effective_rebar_pair(vt, session, prof, enabling_v1) {
                return OperationResult::fail(format!("{err}本次更改未保存。"));
            }
        }
        if drs_files_status().1 {
            return OperationResult::fail("驱动数据库已变为只读，本次更改未保存。");
        }

        let save_rc = unsafe { (vt.save_settings)(session) };
        if save_rc != NVAPI_OK {
            return OperationResult::unknown(format!(
                "驱动保存未确认（NVAPI {save_rc}）。请核对实际状态，不要重复提交。"
            ));
        }

        // Destroy write session and open a FRESH verification session (matching NvApiDrs.cs:507-514).
        let destroy_rc = unsafe { (vt.destroy_session)(session) };
        session = std::ptr::null_mut();
        if destroy_rc != NVAPI_OK {
            return OperationResult::unknown(format!(
                "驱动已接受保存，但释放写会话返回异常（NVAPI {destroy_rc}），请核对实际状态。"
            ));
        }
        verify_session = match vt.open_loaded_session() {
            Ok(s) => s,
            Err(e) => {
                return OperationResult::unknown(format!(
                    "驱动已接受保存，但新会话回读失败：{e} 请核对实际状态。"
                ));
            }
        };
        let verify_prof = match find_bound_application_profile(vt, verify_session, &exe_name) {
            Ok(Some(p)) => p,
            Ok(None) => {
                return OperationResult::unknown(
                    "驱动已接受保存，但新会话中未定位到目标游戏配置，请核对实际状态。",
                );
            }
            Err(e) => {
                return OperationResult::unknown(format!(
                    "驱动已接受保存，但新会话定位目标配置失败：{e} 请核对实际状态。"
                ));
            }
        };

        let mut differences = Vec::new();
        for &(id, expected) in &plan {
            let actual = read_single_setting(vt, verify_session, verify_prof, id);
            if actual.status != NVAPI_SETTING_NOT_FOUND
                && (actual.status != NVAPI_OK || !actual.is_dword)
            {
                return OperationResult::unknown(format!(
                    "驱动已接受保存，但无法读取设置 0x{id:08X} 的当前覆盖值（NVAPI {}）。请核对实际状态。",
                    actual.status
                ));
            }
            let persisted = if actual.status == NVAPI_OK && actual.has_override {
                Some(actual.value)
            } else {
                None
            };
            if persisted != expected {
                let fmt_val = |v: Option<u32>| match v {
                    Some(raw) => format!("0x{raw:08X}"),
                    None => "继承驱动默认".to_string(),
                };
                differences.push(format!(
                    "0x{id:08X}：请求 {}，驱动实际 {}",
                    fmt_val(expected),
                    fmt_val(persisted)
                ));
            }
        }
        if check_rebar {
            if let Some(err) = check_effective_rebar_pair(vt, verify_session, verify_prof, enabling_v1) {
                return OperationResult::unknown(format!(
                    "驱动已接受保存，但 ReBAR 回读未通过。{err} 请核对实际状态。"
                ));
            }
        }
        if !differences.is_empty() {
            return OperationResult {
                success: false,
                is_partial: true,
                message: format!(
                    "已回读 {} 项驱动配置，其中 {} 项未保存为所请求的值。\n{}",
                    plan.len(),
                    differences.len(),
                    differences.join("\n")
                ),
                ..Default::default()
            };
        }
        OperationResult::ok(format!(
            "已保存并回读核验 {} 项驱动配置。请重新启动游戏后确认实际效果。",
            plan.len()
        ))
    })();

    if !verify_session.is_null() {
        unsafe { (vt.destroy_session)(verify_session) };
    }
    if !session.is_null() {
        unsafe { (vt.destroy_session)(session) };
    }
    res
}

// ---- Full Delta Force profile reset (matching NvApiDrs.ProfileReset.cs) ----

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct ResetAppSnapshot {
    is_predefined: u32,
    app_name: String,
    file_in_folder: String,
    command_line: String,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct ResetSettingSnapshot {
    setting_id: u32,
    setting_name: String,
    setting_type: i32,
    setting_location: i32,
    is_current_predefined: u32,
    is_predefined_valid: u32,
    current_value_hex: String,
    predefined_value_hex: String,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct ProfileResetSnapshot {
    present: bool,
    profile_name: String,
    is_predefined: u32,
    num_of_apps: u32,
    num_of_settings: u32,
    applications: Vec<ResetAppSnapshot>,
    settings: Vec<ResetSettingSnapshot>,
}

impl ProfileResetSnapshot {
    fn user_setting_ids(&self) -> Vec<u32> {
        let mut ids: Vec<u32> = self
            .settings
            .iter()
            .filter(|s| s.setting_location == 0 && s.is_current_predefined == 0)
            .map(|s| s.setting_id)
            .collect();
        ids.sort_unstable();
        ids.dedup();
        ids
    }

    fn user_application_count(&self) -> usize {
        self.applications.iter().filter(|a| a.is_predefined == 0).count()
    }

    fn has_predefined_delta_app(&self) -> bool {
        self.applications
            .iter()
            .any(|a| a.is_predefined == 1 && is_delta_application(&a.app_name))
    }

    fn serialize_bytes(&self) -> Result<Vec<u8>, String> {
        serde_json::to_vec_pretty(self).map_err(|e| format!("序列化配置备份失败：{e}"))
    }
}

fn bytes_to_hex(bytes: &[u8]) -> String {
    let mut s = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write as _;
        let _ = write!(&mut s, "{b:02X}");
    }
    s
}

fn read_reset_settings(
    vt: &NvApiVtable,
    session: *mut c_void,
    profile: *mut c_void,
    reported_count: u32,
) -> Result<Vec<ResetSettingSnapshot>, String> {
    let Some(enum_fn) = vt.enum_settings else {
        return Err("驱动未提供配置设置枚举接口。".to_string());
    };
    const LIMIT: u32 = 4096;
    let mut capacity = 16u32.max(reported_count.saturating_add(1));
    loop {
        let expected_ver = NvDrsSettingV1::expected_version();
        let mut buf: Vec<NvDrsSettingV1> = Vec::with_capacity(capacity as usize);
        unsafe {
            std::ptr::write_bytes(buf.as_mut_ptr(), 0, capacity as usize);
            buf.set_len(capacity as usize);
        }
        for s in &mut buf {
            s.version = expected_ver;
            s.current_value[0..4].copy_from_slice(&4096u32.to_le_bytes());
            s.predefined_value[0..4].copy_from_slice(&4096u32.to_le_bytes());
        }
        let mut count = capacity;
        let rc = unsafe { enum_fn(session, profile, 0, &mut count, buf.as_mut_ptr()) };
        if rc == NVAPI_END_ENUMERATION && reported_count == 0 {
            return Ok(Vec::new());
        }
        if rc != NVAPI_OK {
            return Err(format!("游戏设置读取未完成（NVAPI {rc}）。"));
        }
        if count > capacity || count > LIMIT {
            return Err("返回设置数量超出安全范围，未重置。".to_string());
        }
        if count == 0 && reported_count != 0 {
            return Err("有配置记录但未返回设置，未重置。".to_string());
        }
        if count == capacity {
            capacity = (LIMIT + 1).min(capacity.saturating_mul(2));
            continue;
        }

        let mut seen: HashMap<u32, (i32, i32, u32, u32, String, String)> = HashMap::new();
        let mut out = Vec::with_capacity(count as usize);
        for (idx, entry) in buf.iter().take(count as usize).enumerate() {
            if entry.version != expected_ver
                || !(0..=4).contains(&entry.setting_type)
                || !(0..=3).contains(&entry.setting_location)
                || entry.is_current_predefined > 1
                || entry.is_predefined_valid > 1
            {
                return Err(format!("游戏设置第 {} 项格式异常，未重置。", idx + 1));
            }
            let cur_len = match entry.setting_type {
                0 => 4,
                1 => {
                    let n = entry.current_u32();
                    if n > 4096 {
                        return Err(format!("游戏设置第 {} 项二进制长度异常，未重置。", idx + 1));
                    }
                    4 + n as usize
                }
                4 => 8,
                _ => 4100,
            };
            let pre_len = if entry.is_predefined_valid == 1 {
                match entry.setting_type {
                    0 => 4,
                    1 => {
                        let n = entry.predefined_u32();
                        if n > 4096 {
                            return Err(format!(
                                "游戏设置第 {} 项预设二进制长度异常，未重置。",
                                idx + 1
                            ));
                        }
                        4 + n as usize
                    }
                    4 => 8,
                    _ => 4100,
                }
            } else {
                0
            };
            let cur_hex = bytes_to_hex(&entry.current_value[..cur_len.min(4100)]);
            let pre_hex = bytes_to_hex(&entry.predefined_value[..pre_len.min(4100)]);
            let sig = (
                entry.setting_type,
                entry.setting_location,
                entry.is_current_predefined,
                entry.is_predefined_valid,
                cur_hex.clone(),
                pre_hex.clone(),
            );
            if let Some(prev) = seen.get(&entry.setting_id) {
                if prev != &sig {
                    return Err(format!(
                        "设置 {:08X} 存在冲突记录，未重置。",
                        entry.setting_id
                    ));
                }
            } else {
                seen.insert(entry.setting_id, sig);
            }
            out.push(ResetSettingSnapshot {
                setting_id: entry.setting_id,
                setting_name: entry.name_string(),
                setting_type: entry.setting_type,
                setting_location: entry.setting_location,
                is_current_predefined: entry.is_current_predefined,
                is_predefined_valid: entry.is_predefined_valid,
                current_value_hex: cur_hex,
                predefined_value_hex: pre_hex,
            });
        }
        out.sort_by_key(|s| s.setting_id);
        return Ok(out);
    }
}

fn read_reset_profile(
    vt: &NvApiVtable,
    session: *mut c_void,
) -> Result<(ProfileResetSnapshot, *mut c_void), String> {
    let wapp = to_wide_null(DELTA_EXE_NAME);
    let mut prof: *mut c_void = std::ptr::null_mut();
    let mut app = NvDrsApplicationV4::new_for_app(DELTA_EXE_NAME);
    let rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
    if rc == NVAPI_EXECUTABLE_NOT_FOUND || rc == NVAPI_PROFILE_NOT_FOUND {
        return Ok((
            ProfileResetSnapshot {
                present: false,
                profile_name: String::new(),
                is_predefined: 0,
                num_of_apps: 0,
                num_of_settings: 0,
                applications: Vec::new(),
                settings: Vec::new(),
            },
            std::ptr::null_mut(),
        ));
    }
    if rc != NVAPI_OK || prof.is_null() {
        return Err(format!("无法确定三角洲驱动配置（NVAPI {rc}）。"));
    }
    // Guard against resetting global / base / sentinel profiles
    require_independent_profile(vt, session, prof)?;

    let (Some(get_info), Some(enum_apps)) = (vt.get_profile_info, vt.enum_apps) else {
        return Err("当前驱动未提供完整配置信息接口，未重置。".to_string());
    };
    let mut info = NvDrsProfileV1::new_named("");
    let irc = unsafe { get_info(session, prof, info.as_mut()) };
    if irc != NVAPI_OK
        || info.is_predefined > 1
        || info.num_of_apps == 0
        || info.num_of_apps > 256
        || info.num_of_settings > 4096
    {
        return Err("游戏配置元数据不完整或超出范围，未重置。".to_string());
    }

    // Enumerate ALL applications to guard against shared multi-game profiles!
    let mut apps: Vec<ResetAppSnapshot> = Vec::new();
    for i in 0..=info.num_of_apps {
        let mut entry = NvDrsApplicationV4::new_for_app("");
        let mut count = 1u32;
        let arc = unsafe { enum_apps(session, prof, i, &mut count, entry.as_mut()) };
        if i == info.num_of_apps
            && (arc == NVAPI_END_ENUMERATION || (arc == NVAPI_OK && count == 0))
        {
            break;
        }
        let app_name = entry.app_name_string();
        let file_in_folder = entry.file_in_folder_string();
        let command_line = entry.command_line_string();
        if arc != NVAPI_OK
            || count != 1
            || i == info.num_of_apps
            || app_name.trim().is_empty()
            || entry.is_predefined > 1
            || apps.iter().any(|a| {
                a.app_name.eq_ignore_ascii_case(&app_name)
                    && a.file_in_folder == file_in_folder
                    && a.command_line == command_line
            })
        {
            return Err("游戏程序关联枚举不完整，未重置。".to_string());
        }
        apps.push(ResetAppSnapshot {
            is_predefined: entry.is_predefined,
            app_name,
            file_in_folder,
            command_line,
        });
    }

    let driver_owned_game_profile = info.is_predefined == 1
        && apps
            .iter()
            .any(|a| a.is_predefined == 1 && is_delta_application(&a.app_name));
    let has_delta = apps.iter().any(|a| is_delta_application(&a.app_name));
    let has_foreign = apps.iter().any(|a| {
        !is_delta_application(&a.app_name) && !(a.is_predefined == 1 && driver_owned_game_profile)
    });
    if !has_delta || has_foreign {
        return Err(
            "此配置还关联了无法确认归属的程序，请先在 NVIDIA 设置工具中拆分游戏配置。".to_string(),
        );
    }

    let settings = read_reset_settings(vt, session, prof, info.num_of_settings)?;
    apps.sort_by(|a, b| {
        a.app_name
            .cmp(&b.app_name)
            .then_with(|| a.file_in_folder.cmp(&b.file_in_folder))
            .then_with(|| a.command_line.cmp(&b.command_line))
    });
    Ok((
        ProfileResetSnapshot {
            present: true,
            profile_name: info.name_string(),
            is_predefined: info.is_predefined,
            num_of_apps: info.num_of_apps,
            num_of_settings: info.num_of_settings,
            applications: apps,
            settings,
        },
        prof,
    ))
}

fn can_write_delta_profile_reset() -> Result<(), String> {
    if target_game_exe_name().0 {
        return Err("当前已切换为其他自定义目标进程，本项功能仅适用于默认《三角洲行动》。".to_string());
    }
    match is_delta_force_running() {
        Ok(true) => return Err("请先退出三角洲，再重置驱动配置。".to_string()),
        Err(e) => return Err(format!("无法确认三角洲运行状态，已拒绝重置：{e}")),
        Ok(false) => {}
    }
    if !drs_all_files_writable() {
        return Err("请退出三角洲，并解除驱动配置数据库只读锁定后再重置。".to_string());
    }
    Ok(())
}

pub fn reset_delta_profile() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    if let Err(e) = can_write_delta_profile_reset() {
        return OperationResult::fail(e);
    }

    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return OperationResult::fail("未检测到可用 NVIDIA NVAPI。");
    };
    if vt.restore_profile_default.is_none()
        || vt.enum_settings.is_none()
        || vt.enum_apps.is_none()
        || vt.get_profile_info.is_none()
        || vt.get_base_profile.is_none()
    {
        return OperationResult::fail("当前驱动未提供完整配置重置接口，请更新驱动后再试。");
    }

    let mut session = match vt.open_loaded_session() {
        Ok(s) => s,
        Err(e) => return OperationResult::fail(e),
    };

    let read_fresh = |vt: &NvApiVtable| -> Result<ProfileResetSnapshot, String> {
        let fresh = vt.open_loaded_session()?;
        let res = read_reset_profile(vt, fresh).map(|(snap, _)| snap);
        unsafe { (vt.destroy_session)(fresh) };
        res
    };

    let folder = app_data_root().join("logs").join("nv-profile-reset");
    let bpath = folder.join(format!(
        "{}-{}.json",
        utc_filename_stamp(),
        Uuid::new_v4().simple()
    ));

    let res = (|| -> OperationResult {
        let (before, prof) = match read_reset_profile(vt, session) {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(format!("未重置驱动配置：{e}")),
        };
        if !before.present {
            return OperationResult {
                success: true,
                is_skipped: true,
                message: "未找到三角洲专用驱动配置，无需重置；当前继承全局设置。".to_string(),
                ..Default::default()
            };
        }
        let before_bytes = match before.serialize_bytes() {
            Ok(b) => b,
            Err(e) => return OperationResult::fail(e),
        };
        let before_sha = sha256_hex_upper(&before_bytes);
        if let Err(e) = std::fs::create_dir_all(&folder) {
            return OperationResult::fail(format!("创建重置备份目录失败：{e}"));
        }
        let write_ok = (|| -> Result<(), String> {
            let mut f = std::fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&bpath)
                .map_err(|e| e.to_string())?;
            f.write_all(&before_bytes).map_err(|e| e.to_string())?;
            f.sync_all().map_err(|e| e.to_string())?;
            drop(f);
            let readback = std::fs::read(&bpath).map_err(|e| e.to_string())?;
            if sha256_hex_upper(&readback) != before_sha {
                return Err("备份写后核对不一致。".to_string());
            }
            Ok(())
        })();
        if let Err(e) = write_ok {
            return OperationResult::fail(format!("保存重置前备份失败：{e}"));
        }
        let diag_dir = Some(folder.to_string_lossy().into_owned());

        let unchanged = || -> Result<bool, String> {
            let fresh = read_fresh(vt)?;
            let fresh_bytes = fresh.serialize_bytes()?;
            Ok(sha256_hex_upper(&fresh_bytes) == before_sha)
        };

        match unchanged() {
            Ok(true) => {}
            Ok(false) => {
                return OperationResult {
                    success: false,
                    diagnostics_directory: diag_dir,
                    message: format!(
                        "备份后驱动配置发生变化，未保存重置。请关闭其他驱动设置工具后重试。\n原值备份：{}",
                        bpath.display()
                    ),
                    ..Default::default()
                };
            }
            Err(e) => {
                return OperationResult {
                    success: false,
                    diagnostics_directory: diag_dir,
                    message: format!("备份后复核配置失败，未保存重置：{e}"),
                    ..Default::default()
                };
            }
        }
        if let Err(e) = can_write_delta_profile_reset() {
            return OperationResult {
                success: false,
                diagnostics_directory: diag_dir,
                message: e,
                ..Default::default()
            };
        }

        // RestoreProfileDefault: accept NVAPI_OK or NVAPI_PROFILE_REMOVED (-169 for custom profiles).
        // If NVAPI_SETTING_NOT_FOUND (-160), fall back to restoring/deleting each user setting.
        let restore_fn = vt.restore_profile_default.unwrap();
        let rrc = unsafe { restore_fn(session, prof) };
        if rrc != NVAPI_OK && rrc != NVAPI_PROFILE_REMOVED {
            if rrc == NVAPI_SETTING_NOT_FOUND {
                for id in before.user_setting_ids() {
                    let drc = vt.restore_default_setting(session, prof, id);
                    if drc != NVAPI_OK && drc != NVAPI_SETTING_NOT_FOUND {
                        return OperationResult {
                            success: false,
                            diagnostics_directory: diag_dir,
                            message: format!("逐项恢复设置 0x{id:08X} 失败（NVAPI {drc}），未保存。"),
                            ..Default::default()
                        };
                    }
                }
            } else {
                return OperationResult {
                    success: false,
                    diagnostics_directory: diag_dir,
                    message: format!("驱动未接受完整重置，未保存（NVAPI {rrc}）。"),
                    ..Default::default()
                };
            }
        }

        match unchanged() {
            Ok(true) => {}
            _ => {
                return OperationResult {
                    success: false,
                    diagnostics_directory: diag_dir,
                    message: "保存前配置发生变化，未保存重置。".to_string(),
                    ..Default::default()
                };
            }
        }
        if let Err(e) = can_write_delta_profile_reset() {
            return OperationResult {
                success: false,
                diagnostics_directory: diag_dir,
                message: e,
                ..Default::default()
            };
        }

        let src = unsafe { (vt.save_settings)(session) };
        unsafe { (vt.destroy_session)(session) };
        session = std::ptr::null_mut();
        if src != NVAPI_OK {
            return OperationResult {
                success: false,
                outcome_unknown: true,
                diagnostics_directory: diag_dir,
                message: format!(
                    "尚未确认重置完成。驱动保存返回异常（NVAPI {src}）。原始备份已保留，请核对驱动设置，勿连续重复操作。\n原值备份：{}",
                    bpath.display()
                ),
                ..Default::default()
            };
        }

        // Fresh-session verification
        let after = match read_fresh(vt) {
            Ok(a) => a,
            Err(e) => {
                return OperationResult {
                    success: false,
                    outcome_unknown: true,
                    diagnostics_directory: diag_dir,
                    message: format!(
                        "尚未确认重置完成。保存后的核对未完成：{e} 原始备份已保留，请核对驱动设置。\n原值备份：{}",
                        bpath.display()
                    ),
                    ..Default::default()
                };
            }
        };
        if after.present
            && (!after.user_setting_ids().is_empty()
                || after.user_application_count() != 0
                || after.is_predefined == 0)
        {
            return OperationResult {
                success: false,
                outcome_unknown: true,
                diagnostics_directory: diag_dir,
                message: format!(
                    "尚未确认重置完成。重新读取后仍有用户覆盖，或被其他工具重新写入。原始备份已保留。\n原值备份：{}",
                    bpath.display()
                ),
                ..Default::default()
            };
        }
        if !after.present && before.is_predefined == 1 && before.has_predefined_delta_app() {
            return OperationResult {
                success: false,
                outcome_unknown: true,
                diagnostics_directory: diag_dir,
                message: format!(
                    "尚未确认重置完成。重新读取后未找到原有的驱动预设游戏关联。原始备份已保留。\n原值备份：{}",
                    bpath.display()
                ),
                ..Default::default()
            };
        }

        OperationResult {
            success: true,
            diagnostics_directory: diag_dir,
            message: format!(
                "防闪屏性重置已保存并复核：原 {} 项用户设置覆盖已清除。请重新启动三角洲，在原问题位置确认画面；全局设置仍会被继承。\n原值备份：{}",
                before.user_setting_ids().len(),
                bpath.display()
            ),
            ..Default::default()
        }
    })();

    if !session.is_null() {
        unsafe { (vt.destroy_session)(session) };
    }
    res
}

// ---- Shader cache size setting (matching NvApiDrs.cs:323-410 & NvProfileService.cs:63-88) ----

pub fn set_shader_cache_size(scope: &str, value: Option<u32>) -> OperationResult {
    const VALID_VALUES: &[Option<u32>] = &[
        None,
        Some(0),
        Some(128),
        Some(256),
        Some(512),
        Some(1024),
        Some(4096),
        Some(5120),
        Some(10240),
        Some(102400),
        Some(u32::MAX),
    ];
    if !matches!(scope, "global" | "game") || !VALID_VALUES.contains(&value) {
        return OperationResult::fail("缓存范围或大小不合法。");
    }
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    let can_write = || -> bool {
        matches!(is_delta_force_running(), Ok(false)) && !drs_files_status().1
    };
    if !can_write() {
        return OperationResult::fail("请先退出三角洲，并在 N 卡设置页解除数据库只读锁定。");
    }

    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return OperationResult::fail("NVAPI 不可用。");
    };
    if value.is_none() && vt.restore_profile_default_setting.is_none() {
        return OperationResult::fail("当前驱动不支持按单项恢复默认。");
    }

    let mut session = match vt.open_loaded_session() {
        Ok(s) => s,
        Err(e) => return OperationResult::fail(e),
    };

    let folder = app_data_root().join("logs").join("nv-shader-cache");
    let bpath = folder.join(format!(
        "{}-{}.json",
        utc_filename_stamp(),
        Uuid::new_v4().simple()
    ));

    let res = (|| -> OperationResult {
        let mut profiles: Vec<*mut c_void> = Vec::new();
        if scope == "global" {
            // Write BOTH global_profile and base_profile (matching NvApiDrs.cs:334-343)!
            let global_prof = match vt.require_global_profile(session) {
                Ok(p) => p,
                Err(_) => return OperationResult::fail("全局配置无法完整核对，未保存任何修改。"),
            };
            let base_prof = match vt.require_base_profile(session) {
                Ok(p) => p,
                Err(_) => return OperationResult::fail("全局配置无法完整核对，未保存任何修改。"),
            };
            profiles.push(global_prof);
            if base_prof != global_prof {
                profiles.push(base_prof);
            }
        } else {
            let wapp = to_wide_null(DELTA_EXE_NAME);
            let mut prof: *mut c_void = std::ptr::null_mut();
            let mut app = NvDrsApplicationV4::new_for_app(DELTA_EXE_NAME);
            let mut rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
            if rc == NVAPI_EXECUTABLE_NOT_FOUND || rc == NVAPI_PROFILE_NOT_FOUND {
                if value.is_none() {
                    return OperationResult::ok(
                        "三角洲没有专用覆盖，已沿用全局；请同时确认全局为默认。",
                    );
                }
                if let (Some(cp), Some(ca)) = (vt.create_profile, vt.create_app) {
                    let pname = format!("Delta NFD Shader Cache - {}", Uuid::new_v4().simple());
                    let mut pinfo = NvDrsProfileV1::new_named(&pname);
                    if unsafe { cp(session, pinfo.as_mut(), &mut prof) } != NVAPI_OK
                        || prof.is_null()
                    {
                        return OperationResult::fail("无法建立三角洲专用配置，未保存修改。");
                    }
                    let mut new_app = NvDrsApplicationV4::new_for_app(DELTA_EXE_NAME);
                    rc = unsafe { ca(session, prof, new_app.as_mut()) };
                }
            }
            if rc != NVAPI_OK || prof.is_null() {
                return OperationResult::fail(format!("三角洲配置无法读取，未保存修改（NVAPI {rc}）。"));
            }
            // Reject if game profile collides with global, base, or sentinel!
            if require_independent_profile(vt, session, prof).is_err() {
                return OperationResult::fail(
                    "无法确认三角洲使用独立程序配置，拒绝以单游戏操作修改全局。",
                );
            }
            profiles.push(prof);
        }

        // Capture & persist pre-change values before any mutation
        let mut before_entries = Vec::new();
        for &p in &profiles {
            let mut st = NvDrsSettingV1::new_zeroed();
            st.setting_id = SHADER_DISK_CACHE_SIZE_ID;
            let grc = vt.get_setting(session, p, SHADER_DISK_CACHE_SIZE_ID, &mut st);
            if grc != NVAPI_OK && grc != NVAPI_SETTING_NOT_FOUND {
                return OperationResult::fail(format!("原值读取失败，未保存修改（NVAPI {grc}）。"));
            }
            if grc == NVAPI_OK && classify_shader_cache(scope, grc, &st).state == "unknown" {
                return OperationResult::fail("原值类型或来源无法确认，未保存修改。");
            }
            before_entries.push(json!({
                "scope": scope,
                "SettingId": SHADER_DISK_CACHE_SIZE_ID,
                "Status": grc,
                "settingLocation": st.setting_location,
                "isCurrentPredefined": st.is_current_predefined,
                "isPredefinedValid": st.is_predefined_valid,
                "Value": if grc == NVAPI_OK { Some(st.current_u32()) } else { None },
                "Predefined": if grc == NVAPI_OK && st.is_predefined_valid == 1 { Some(st.predefined_u32()) } else { None },
            }));
        }
        if let Err(e) = std::fs::create_dir_all(&folder) {
            return OperationResult::fail(format!("创建缓存原值记录目录失败：{e}"));
        }
        let before_payload = json!({
            "Scope": scope,
            "RequestedValue": value,
            "Before": before_entries,
        });
        let write_before = (|| -> Result<(), String> {
            let bytes = serde_json::to_vec_pretty(&before_payload).map_err(|e| e.to_string())?;
            let mut f = std::fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&bpath)
                .map_err(|e| e.to_string())?;
            f.write_all(&bytes).map_err(|e| e.to_string())?;
            f.sync_all().map_err(|e| e.to_string())
        })();
        if let Err(e) = write_before {
            return OperationResult::fail(format!("保存操作前原值记录失败：{e}"));
        }

        for &p in &profiles {
            if !can_write() {
                return OperationResult::fail("游戏启动或写入条件变化，未保存修改。");
            }
            let rc = if let Some(v) = value {
                let mut st = NvDrsSettingV1::new_zeroed();
                st.setting_id = SHADER_DISK_CACHE_SIZE_ID;
                st.set_current_u32(v);
                vt.set_setting(session, p, &mut st)
            } else {
                let restore_setting = vt.restore_profile_default_setting.unwrap();
                unsafe { restore_setting(session, p, SHADER_DISK_CACHE_SIZE_ID) }
            };
            if rc != NVAPI_OK && !(value.is_none() && rc == NVAPI_SETTING_NOT_FOUND) {
                return OperationResult::fail(format!(
                    "缓存大小设置未完成，未保存当前会话（NVAPI {rc}）。"
                ));
            }
        }
        if !can_write() {
            return OperationResult::fail("保存前条件变化，未保存修改。");
        }
        let save_rc = unsafe { (vt.save_settings)(session) };
        unsafe { (vt.destroy_session)(session) };
        session = std::ptr::null_mut();
        if save_rc != NVAPI_OK {
            return OperationResult::unknown(format!(
                "驱动保存未成功（NVAPI {save_rc}），请重新检测实际状态。\n操作前原值记录：{}",
                bpath.display()
            ));
        }

        // Fresh-session readback verification — MUST fail (outcome_unknown) if reload or lookup fails!
        let report = read_shader_cache_report_unlocked(vt);
        let targets: Vec<&NvShaderCacheScope> = report
            .scopes
            .iter()
            .filter(|s| {
                if scope == "game" {
                    s.scope.starts_with("三角洲")
                } else {
                    s.scope.starts_with("全局")
                }
            })
            .collect();
        let verified = !targets.is_empty()
            && targets.iter().all(|s| {
                if s.state == "unknown" {
                    return false;
                }
                match value {
                    None => {
                        s.state == "default"
                            || s.state == "inherited"
                            || (scope == "game" && s.detail.contains("继承"))
                    }
                    Some(v) => s.value == Some(v),
                }
            });
        let details = report
            .scopes
            .iter()
            .map(|s| format!("{}：{}", s.scope, s.detail))
            .collect::<Vec<_>>()
            .join("\n");
        if verified {
            OperationResult::ok(format!(
                "设置及只读复检通过。\n{details}\n操作前原值记录：{}",
                bpath.display()
            ))
        } else {
            OperationResult::unknown(format!(
                "未确认设置完整生效，请核对实际状态。\n{details}\n操作前原值记录：{}",
                bpath.display()
            ))
        }
    })();

    if !session.is_null() {
        unsafe { (vt.destroy_session)(session) };
    }
    res
}

// ---- DLSS indicator (matching NvDlssIndicatorInspection.cs & NvDlssIndicatorService.cs) ----

fn read_dlss_indicator_from_hkey(hkey: HKEY) -> (Option<bool>, bool, String, Option<u32>) {
    let wval = to_wide_null(DLSS_INDICATOR_VAL);
    let mut ty = 0u32;
    let mut data = 0u32;
    let mut len = 4u32;
    let rc = unsafe {
        RegQueryValueExW(
            hkey,
            wval.as_ptr(),
            std::ptr::null_mut(),
            &mut ty,
            &mut data as *mut u32 as *mut u8,
            &mut len,
        )
    };
    if rc == ERROR_FILE_NOT_FOUND {
        return (
            Some(false),
            true,
            "当前：关闭（未设置，使用驱动默认）。".to_string(),
            None,
        );
    }
    if rc == ERROR_MORE_DATA || (rc == ERROR_SUCCESS && (ty != REG_DWORD || len != 4)) {
        return (
            None,
            false,
            "指示器的注册表值不是可识别的 DWORD；未按已关闭处理，也不会覆盖该值。".to_string(),
            None,
        );
    }
    if rc != ERROR_SUCCESS {
        return (
            None,
            false,
            format!("无法读取 ShowDlssIndicator 注册表值（Win32 {rc}）。"),
            None,
        );
    }
    if data == DLSS_RELEASE_ENABLED {
        (
            Some(true),
            true,
            "当前：已开启（正式版 DLSS 指示器）。".to_string(),
            Some(data),
        )
    } else if data == 0 {
        (Some(false), true, "当前：已关闭。".to_string(), Some(0))
    } else {
        (
            None,
            true,
            format!("当前：非标准值（0x{data:08X}），无法确认正式版是否显示。可重新设置。"),
            Some(data),
        )
    }
}

pub fn read_dlss_indicator() -> (Option<bool>, bool, String, Option<u32>) {
    let wsub = to_wide_null(DLSS_INDICATOR_KEY);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } != ERROR_SUCCESS
    {
        return (
            None,
            false,
            "未找到 NVIDIA NGXCore 注册表项，不能确认指示器支持情况。".to_string(),
            None,
        );
    }
    let res = read_dlss_indicator_from_hkey(hkey);
    unsafe { RegCloseKey(hkey) };
    res
}

pub fn set_dlss_indicator(enabled: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MESSAGE);
    }
    let wsub = to_wide_null(DLSS_INDICATOR_KEY);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            wsub.as_ptr(),
            0,
            KEY_WRITE | KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } != ERROR_SUCCESS
    {
        return OperationResult::fail("未找到 NVIDIA NGXCore 注册表项，未写入。");
    }
    let (before_en, can_set, before_detail, _) = read_dlss_indicator_from_hkey(hkey);
    if !can_set {
        unsafe { RegCloseKey(hkey) };
        return OperationResult::fail(format!("{before_detail} 未写入。"));
    }
    let label = if enabled { "开启" } else { "关闭" };
    if before_en == Some(enabled) {
        unsafe { RegCloseKey(hkey) };
        return OperationResult {
            success: true,
            is_skipped: true,
            message: format!("DLSS 指示器已{label}，未重复写入。若游戏已打开，请完整退出后重进。"),
            ..Default::default()
        };
    }

    let raw = if enabled { DLSS_RELEASE_ENABLED } else { 0u32 };
    let wval = to_wide_null(DLSS_INDICATOR_VAL);
    let rc = unsafe {
        RegSetValueExW(
            hkey,
            wval.as_ptr(),
            0,
            REG_DWORD,
            &raw as *const u32 as *const u8,
            4,
        )
    };
    unsafe { RegCloseKey(hkey) };
    if rc != ERROR_SUCCESS {
        return OperationResult::unknown(format!(
            "未能确认 DLSS 指示器保存结果。请刷新核对，不要重复提交。写入失败（Win32 {rc}）。"
        ));
    }
    let (actual_en, _, detail, actual_raw) = read_dlss_indicator();
    if actual_en != Some(enabled) || actual_raw != Some(raw) {
        return OperationResult::unknown(format!(
            "未能确认 DLSS 指示器保存结果。请刷新核对，不要重复提交。{detail}"
        ));
    }
    OperationResult::ok(format!(
        "已保存并核验 DLSS 指示器：{label}。若游戏已打开，请完整退出后重进。"
    ))
}

#[cfg(test)]
mod abi_tests {
    use super::*;

    #[test]
    fn nvapi_drs_structs_match_exact_windows_abi_sizes() {
        // NVDRS_PROFILE_V1: 4 + 4096 + 16 = 4116 bytes (pack 8, max member align 4)
        assert_eq!(std::mem::size_of::<NvDrsProfileV1>(), 4116);
        // NVDRS_APPLICATION_V4: 4 + 4 + 4*4096 + 4 + 4096 = 20492 bytes
        assert_eq!(std::mem::size_of::<NvDrsApplicationV4>(), 20492);
        // NVDRS_SETTING_V1: 4 + 4096 + 20 + 4100 + 4100 = 12320 bytes
        assert_eq!(std::mem::size_of::<NvDrsSettingV1>(), 12320);
    }

    #[test]
    fn validate_changes_enforces_option_allowlist_and_rebar_driver_floor() {
        assert!(validate_changes(&[(0x1057EB71, Some(1))], Some(62200), true).is_none());
        assert!(validate_changes(&[(0x1057EB71, Some(99))], Some(62200), true).is_some());
        assert!(validate_changes(&[(0x10E41DF3, Some(11))], Some(62200), true).is_none());
        assert!(validate_changes(&[(0x10E41DF3, Some(99))], Some(62200), true).is_some());
        // ReBAR V2 blocked on driver < 616.56
        assert!(validate_changes(&[(REBAR_POLICY_ID, Some(1))], Some(61655), true).is_some());
        assert!(validate_changes(&[(REBAR_POLICY_ID, Some(1))], Some(61656), true).is_none());
        // Expanded ReBAR V1 on driver < 616.56 when V2 is not Auto gets blocked after expansion
        let mut current = HashMap::new();
        current.insert(REBAR_POLICY_ID, (true, 0u32));
        let plan = expand_changes_deterministic(&[(REBAR_ID, Some(1))], &current);
        let rebar_plan: Vec<_> = plan.iter().copied().filter(|&(id, _)| is_rebar_setting(id)).collect();
        // V2 Auto must be staged BEFORE V1 enable
        assert_eq!(rebar_plan[0], (REBAR_POLICY_ID, Some(REBAR_V2_AUTO)));
        assert_eq!(rebar_plan[1], (REBAR_ID, Some(1)));
        assert!(validate_changes(&rebar_plan, Some(61655), true).is_some());
        assert!(validate_changes(&rebar_plan, Some(61656), true).is_none());
    }

    #[test]
    fn classify_shader_cache_honors_is_current_predefined_and_not_found() {
        let mut st = NvDrsSettingV1::new_zeroed();
        st.setting_id = SHADER_DISK_CACHE_SIZE_ID;
        st.setting_location = 0;
        st.is_current_predefined = 1;
        st.set_current_u32(4096);
        let sc = classify_shader_cache("全局设置", NVAPI_OK, &st);
        assert_eq!(sc.state, "default");

        let missing = classify_shader_cache("全局设置", NVAPI_SETTING_NOT_FOUND, &st);
        assert_eq!(missing.state, "unknown");
    }

    #[test]
    fn aa_transparency_and_monitor_tech_compatibility_rules() {
        // NVCP 2x/4x/8x Supersampling values (0x14, 0x24, 0x34) are accepted alongside legacy values.
        for valid in [0x02u32, 0x04, 0x08, 0x10, 0x14, 0x20, 0x24, 0x30, 0x34] {
            assert!(
                validate_changes(&[(0x10D48A85, Some(valid))], Some(62147), true).is_none(),
                "AA transparency 0x{valid:X} should be accepted"
            );
        }
        assert!(validate_changes(&[(0x10D48A85, Some(0x77))], Some(62147), true).is_some());

        // Monitor technology projection:
        // 1. Single-key NVCP/NPI effective override (0x10A879CF=4, 0x10A879AC unset) -> (true, 4)
        let mut raw = HashMap::new();
        raw.insert(MONITOR_REQUESTED_ID, (false, 0u32));
        raw.insert(MONITOR_EFFECTIVE_ID, (true, 4u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(true, 4u32))
        );

        // 2. Single-key NVCP effective G-SYNC override (0x10A879CF=0, 0x10A879AC unset) -> (true, 0)
        raw.insert(MONITOR_EFFECTIVE_ID, (true, 0u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(true, 0u32))
        );

        // 3. Genuine conflict (both overridden to different values) -> (true, u32::MAX)
        raw.insert(MONITOR_REQUESTED_ID, (true, 4u32));
        raw.insert(MONITOR_EFFECTIVE_ID, (true, 0u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(true, u32::MAX))
        );

        // 4. Half-applied requested-only override when effective differs -> (true, u32::MAX)
        raw.insert(MONITOR_REQUESTED_ID, (true, 4u32));
        raw.insert(MONITOR_EFFECTIVE_ID, (false, 0u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(true, u32::MAX))
        );

        // 5. Both matched overrides -> preserved
        raw.insert(MONITOR_REQUESTED_ID, (true, 4u32));
        raw.insert(MONITOR_EFFECTIVE_ID, (true, 4u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(true, 4u32))
        );

        // 6. Neither overridden -> (false, 0)
        raw.insert(MONITOR_REQUESTED_ID, (false, 0u32));
        raw.insert(MONITOR_EFFECTIVE_ID, (false, 0u32));
        assert_eq!(
            project_game_settings(&raw).get(&MONITOR_REQUESTED_ID),
            Some(&(false, 0u32))
        );
    }

    #[test]
    fn target_game_exe_name_strips_utf8_bom() {
        let mut bom_json = vec![0xEF, 0xBB, 0xBF];
        bom_json.extend_from_slice(
            br#"{"CustomGameModeEnabled":true,"CustomGameExecutablePath":"D:\\Games\\Custom.exe"}"#,
        );
        assert_eq!(
            parse_target_game_exe_name_bytes(&bom_json),
            (true, r"D:\Games\Custom.exe".to_string())
        );

        let mut bom_mode = vec![0xEF, 0xBB, 0xBF];
        bom_mode.extend_from_slice(
            br#"{"GameTargetMode":"Custom","CustomGameExecutablePath":"D:\\Games\\Alt.exe"}"#,
        );
        assert_eq!(
            parse_target_game_exe_name_bytes(&bom_mode),
            (true, r"D:\Games\Alt.exe".to_string())
        );
    }
}
