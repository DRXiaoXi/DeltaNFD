use crate::spoof::{detect_nvidia_from_display_class, is_elevated, to_wide_null, NOT_ELEVATED_MESSAGE};
use delta_v1_backend_sdk::app_data_root;
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use uuid::Uuid;
use windows_sys::Win32::Foundation::ERROR_SUCCESS;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, SetFileAttributesW, FILE_ATTRIBUTE_READONLY, INVALID_FILE_ATTRIBUTES,
};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_LOCAL_MACHINE,
    KEY_READ, KEY_WOW64_64KEY, KEY_WRITE, REG_DWORD,
};

// ---- NVAPI interface IDs (verified in V1 NvApiDrs.cs) ----
const ID_NVAPI_INITIALIZE: u32 = 0x0150E828;
const ID_SYS_GET_DRIVER_AND_BRANCH_VERSION: u32 = 0x2926AAAD;
const ID_DRS_CREATE_SESSION: u32 = 0x0694D52E;
const ID_DRS_DESTROY_SESSION: u32 = 0xDAD9CFF8;
const ID_DRS_LOAD_SETTINGS: u32 = 0x375DBD6B;
const ID_DRS_SAVE_SETTINGS: u32 = 0xFCBC7E14;
const ID_DRS_FIND_APPLICATION_BY_NAME: u32 = 0xEEE566B2;
const ID_DRS_GET_CURRENT_GLOBAL_PROFILE: u32 = 0x617BFF9F;
const ID_DRS_GET_SETTING: u32 = 0xEA99498D;
const ID_DRS_GET_SETTING_OLD: u32 = 0x73BF8338;
const ID_DRS_SET_SETTING: u32 = 0x8A2CF5F5;
const ID_DRS_SET_SETTING_OLD: u32 = 0x577DD202;
const ID_DRS_DELETE_PROFILE_SETTING: u32 = 0xD20D29DF;
const ID_DRS_DELETE_PROFILE_SETTING_OLD: u32 = 0xE4A26362;
const ID_DRS_RESTORE_PROFILE_DEFAULT: u32 = 0xFA5F6134;
const ID_DRS_CREATE_PROFILE: u32 = 0xCC176068;
const ID_DRS_CREATE_APPLICATION: u32 = 0x4347A9DE;

const NVAPI_OK: i32 = 0;
const NVAPI_SETTING_NOT_FOUND: i32 = -160;
const NVAPI_EXECUTABLE_NOT_FOUND: i32 = -166;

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

#[repr(C, align(8))]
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
        s.version = (std::mem::size_of::<Self>() as u32) | (1u32 << 16);
        s
    }

    fn current_u32(&self) -> u32 {
        u32::from_le_bytes(self.current_value[0..4].try_into().unwrap())
    }

    fn set_current_u32(&mut self, v: u32) {
        self.setting_type = 0; // NVDRS_DWORD_TYPE
        self.current_value[0..4].copy_from_slice(&v.to_le_bytes());
    }
}

#[repr(C, align(8))]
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
}

#[repr(C, align(8))]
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
}

type QueryInterfaceFn = unsafe extern "C" fn(u32) -> *const c_void;
type InitFn = unsafe extern "C" fn() -> i32;
type DriverVersionFn = unsafe extern "C" fn(*mut u32, *mut u8) -> i32;
type CreateSessionFn = unsafe extern "C" fn(*mut *mut c_void) -> i32;
type SessionFn = unsafe extern "C" fn(*mut c_void) -> i32;
type GetGlobalProfileFn = unsafe extern "C" fn(*mut c_void, *mut *mut c_void) -> i32;
type FindAppFn = unsafe extern "C" fn(*mut c_void, *const u16, *mut *mut c_void, *mut NvDrsApplicationV4) -> i32;
type CreateProfileFn = unsafe extern "C" fn(*mut c_void, *mut NvDrsProfileV1, *mut *mut c_void) -> i32;
type CreateAppFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsApplicationV4) -> i32;
type GetSettingNewFn = unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut NvDrsSettingV1, u32) -> i32;
type GetSettingOldFn = unsafe extern "C" fn(*mut c_void, *mut c_void, u32, *mut NvDrsSettingV1) -> i32;
type SetSettingNewFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsSettingV1, u32, u32) -> i32;
type SetSettingOldFn = unsafe extern "C" fn(*mut c_void, *mut c_void, *mut NvDrsSettingV1) -> i32;
type DeleteSettingNewFn = unsafe extern "C" fn(*mut c_void, *mut c_void, u32, u32, u32) -> i32;
type DeleteSettingOldFn = unsafe extern "C" fn(*mut c_void, *mut c_void, u32) -> i32;
type RestoreProfileDefaultFn = unsafe extern "C" fn(*mut c_void, *mut c_void) -> i32;

struct NvApiVtable {
    driver_version: Option<DriverVersionFn>,
    create_session: CreateSessionFn,
    destroy_session: SessionFn,
    load_settings: SessionFn,
    save_settings: SessionFn,
    find_app: FindAppFn,
    get_global_profile: GetGlobalProfileFn,
    create_profile: Option<CreateProfileFn>,
    create_app: Option<CreateAppFn>,
    get_setting_new: Option<GetSettingNewFn>,
    get_setting_old: Option<GetSettingOldFn>,
    set_setting_new: Option<SetSettingNewFn>,
    set_setting_old: Option<SetSettingOldFn>,
    del_setting_new: Option<DeleteSettingNewFn>,
    del_setting_old: Option<DeleteSettingOldFn>,
    restore_profile_default: Option<RestoreProfileDefaultFn>,
}

unsafe impl Send for NvApiVtable {}
unsafe impl Sync for NvApiVtable {}

static NVAPI_GATE: Mutex<()> = Mutex::new(());
static NVAPI_VT: OnceLock<Option<NvApiVtable>> = OnceLock::new();

fn nvapi() -> Option<&'static NvApiVtable> {
    NVAPI_VT
        .get_or_init(|| unsafe {
            let dll = to_wide_null("nvapi64.dll");
            let hmod = LoadLibraryW(dll.as_ptr());
            if hmod.is_null() {
                return None;
            }
            let qi_raw = GetProcAddress(hmod, b"nvapi_QueryInterface\0".as_ptr());
            let Some(qi_fn) = qi_raw else {
                return None;
            };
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
                driver_version: resolve(ID_SYS_GET_DRIVER_AND_BRANCH_VERSION).map(|p| std::mem::transmute(p)),
                create_session: std::mem::transmute(resolve(ID_DRS_CREATE_SESSION)?),
                destroy_session: std::mem::transmute(resolve(ID_DRS_DESTROY_SESSION)?),
                load_settings: std::mem::transmute(resolve(ID_DRS_LOAD_SETTINGS)?),
                save_settings: std::mem::transmute(resolve(ID_DRS_SAVE_SETTINGS)?),
                find_app: std::mem::transmute(resolve(ID_DRS_FIND_APPLICATION_BY_NAME)?),
                get_global_profile: std::mem::transmute(resolve(ID_DRS_GET_CURRENT_GLOBAL_PROFILE)?),
                create_profile: resolve(ID_DRS_CREATE_PROFILE).map(|p| std::mem::transmute(p)),
                create_app: resolve(ID_DRS_CREATE_APPLICATION).map(|p| std::mem::transmute(p)),
                get_setting_new: resolve(ID_DRS_GET_SETTING).map(|p| std::mem::transmute(p)),
                get_setting_old: resolve(ID_DRS_GET_SETTING_OLD).map(|p| std::mem::transmute(p)),
                set_setting_new: resolve(ID_DRS_SET_SETTING).map(|p| std::mem::transmute(p)),
                set_setting_old: resolve(ID_DRS_SET_SETTING_OLD).map(|p| std::mem::transmute(p)),
                del_setting_new: resolve(ID_DRS_DELETE_PROFILE_SETTING).map(|p| std::mem::transmute(p)),
                del_setting_old: resolve(ID_DRS_DELETE_PROFILE_SETTING_OLD).map(|p| std::mem::transmute(p)),
                restore_profile_default: resolve(ID_DRS_RESTORE_PROFILE_DEFAULT).map(|p| std::mem::transmute(p)),
            })
        })
        .as_ref()
}

impl NvApiVtable {
    fn get_setting(&self, session: *mut c_void, profile: *mut c_void, id: u32, out: &mut NvDrsSettingV1) -> i32 {
        if let Some(f) = self.get_setting_new {
            unsafe { f(session, profile, id, out as *mut _, 0) }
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
            unsafe { f(session, profile, id, 0, 0) }
        } else if let Some(f) = self.del_setting_old {
            unsafe { f(session, profile, id) }
        } else {
            -1
        }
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

pub fn set_drs_files_readonly(read_only: bool) -> (bool, String) {
    if !is_elevated() {
        return (false, NOT_ELEVATED_MESSAGE.to_string());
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
            return (
                false,
                format!(
                    "修改 {} 只读属性失败：{}",
                    f.display(),
                    std::io::Error::last_os_error()
                ),
            );
        }
        touched += 1;
    }
    if touched == 0 {
        return (false, "未找到驱动配置数据库文件（nvdrsdb0/1.bin）。".to_string());
    }
    if read_only {
        (true, format!("已将 {touched} 个驱动配置数据库文件设为只读锁定。"))
    } else {
        (true, format!("已解除 {touched} 个驱动配置数据库文件的只读锁定。"))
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

fn target_game_exe_name() -> (bool, String) {
    let p = app_data_root().join("settings.json");
    if let Ok(bytes) = std::fs::read(&p) {
        if let Ok(val) = serde_json::from_slice::<Value>(&bytes) {
            let custom = val
                .get("CustomGameModeEnabled")
                .or_else(|| val.get("customGameModeEnabled"))
                .and_then(Value::as_bool)
                .unwrap_or(false);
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
    }
    (false, "DeltaForceClient-Win64-Shipping.exe".to_string())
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

fn label_shader_cache(v: u32) -> String {
    match v {
        0 => "已关闭（0 MB）".to_string(),
        128 => "128 MB".to_string(),
        256 => "256 MB".to_string(),
        512 => "512 MB".to_string(),
        1024 => "1 GB".to_string(),
        4096 => "4 GB".to_string(),
        5120 => "5 GB".to_string(),
        10240 => "10 GB".to_string(),
        102400 => "100 GB".to_string(),
        u32::MAX => "无限制".to_string(),
        other => format!("{other} MB"),
    }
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

    let mut session: *mut c_void = std::ptr::null_mut();
    if unsafe { (vt.create_session)(&mut session) } != NVAPI_OK {
        return NvShaderCacheReport {
            scopes: vec![NvShaderCacheScope {
                scope: "全局与三角洲".to_string(),
                state: "unknown".to_string(),
                value: None,
                detail: "无法创建 NVAPI DRS 会话".to_string(),
            }],
        };
    }

    let mut scopes = Vec::new();
    if unsafe { (vt.load_settings)(session) } == NVAPI_OK {
        // 1) Global profile
        let mut global_prof: *mut c_void = std::ptr::null_mut();
        if unsafe { (vt.get_global_profile)(session, &mut global_prof) } == NVAPI_OK {
            let mut st = NvDrsSettingV1::new_zeroed();
            let rc = vt.get_setting(session, global_prof, SHADER_DISK_CACHE_SIZE_ID, &mut st);
            scopes.push(if rc == NVAPI_SETTING_NOT_FOUND {
                NvShaderCacheScope {
                    scope: "全局设置".to_string(),
                    state: "default".to_string(),
                    value: None,
                    detail: "驱动默认".to_string(),
                }
            } else if rc == NVAPI_OK {
                let v = st.current_u32();
                if st.setting_location != 0 {
                    NvShaderCacheScope {
                        scope: "全局设置".to_string(),
                        state: "default".to_string(),
                        value: Some(v),
                        detail: "驱动默认".to_string(),
                    }
                } else {
                    NvShaderCacheScope {
                        scope: "全局设置".to_string(),
                        state: "custom".to_string(),
                        value: Some(v),
                        detail: format!("自定义：{}", label_shader_cache(v)),
                    }
                }
            } else {
                NvShaderCacheScope {
                    scope: "全局设置".to_string(),
                    state: "unknown".to_string(),
                    value: None,
                    detail: format!("读取失败（{rc}）"),
                }
            });
        }

        // 2) Delta Force profile
        let wapp = to_wide_null("DeltaForceClient-Win64-Shipping.exe");
        let mut game_prof: *mut c_void = std::ptr::null_mut();
        let mut app = NvDrsApplicationV4::new_for_app("DeltaForceClient-Win64-Shipping.exe");
        let find_rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut game_prof, app.as_mut()) };
        if find_rc == NVAPI_EXECUTABLE_NOT_FOUND {
            scopes.push(NvShaderCacheScope {
                scope: "三角洲程序设置".to_string(),
                state: "inherited".to_string(),
                value: None,
                detail: "继承全局默认".to_string(),
            });
        } else if find_rc == NVAPI_OK {
            let mut st = NvDrsSettingV1::new_zeroed();
            let rc = vt.get_setting(session, game_prof, SHADER_DISK_CACHE_SIZE_ID, &mut st);
            scopes.push(if rc == NVAPI_SETTING_NOT_FOUND || (rc == NVAPI_OK && st.setting_location != 0) {
                NvShaderCacheScope {
                    scope: "三角洲程序设置".to_string(),
                    state: "inherited".to_string(),
                    value: None,
                    detail: "继承全局".to_string(),
                }
            } else if rc == NVAPI_OK {
                let v = st.current_u32();
                NvShaderCacheScope {
                    scope: "三角洲程序设置".to_string(),
                    state: "custom".to_string(),
                    value: Some(v),
                    detail: format!("程序覆盖：{}", label_shader_cache(v)),
                }
            } else {
                NvShaderCacheScope {
                    scope: "三角洲程序设置".to_string(),
                    state: "unknown".to_string(),
                    value: None,
                    detail: format!("读取失败（{rc}）"),
                }
            });
        }
    }

    unsafe { (vt.destroy_session)(session) };
    NvShaderCacheReport { scopes }
}

pub fn get_environment() -> Value {
    let (is_nvidia, gpu_name) = detect_nvidia_from_display_class();
    let nvapi_avail = nvapi().is_some();
    let (drs_exist, drs_locked) = drs_files_status();
    let driver_ver = if nvapi_avail { read_driver_version() } else { None };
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

pub fn read_game_settings() -> Option<HashMap<u32, (bool, u32)>> {
    let (is_custom, exe_name) = target_game_exe_name();
    if is_custom && !Path::new(&exe_name).is_file() {
        return None;
    }
    let _g = NVAPI_GATE.lock().ok()?;
    let vt = nvapi()?;
    let mut session: *mut c_void = std::ptr::null_mut();
    if unsafe { (vt.create_session)(&mut session) } != NVAPI_OK {
        return None;
    }
    let result = (|| -> Option<HashMap<u32, (bool, u32)>> {
        if unsafe { (vt.load_settings)(session) } != NVAPI_OK {
            return None;
        }
        let wapp = to_wide_null(&exe_name);
        let mut prof: *mut c_void = std::ptr::null_mut();
        let mut app = NvDrsApplicationV4::new_for_app(&exe_name);
        let rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
        let mut raw = HashMap::<u32, (bool, u32)>::new();
        let all_ids = MANAGED_CATALOG_IDS.iter().chain(COMPANION_IDS.iter());
        if rc == NVAPI_EXECUTABLE_NOT_FOUND {
            for &id in all_ids {
                let def_val = match id {
                    REBAR_POLICY_ID => REBAR_V2_AUTO,
                    REBAR_ID => u32::MAX,
                    _ => 0,
                };
                raw.insert(id, (false, def_val));
            }
        } else if rc == NVAPI_OK {
            for &id in all_ids {
                let mut st = NvDrsSettingV1::new_zeroed();
                let grc = vt.get_setting(session, prof, id, &mut st);
                if grc == NVAPI_OK {
                    let has_ovr = st.setting_location == 0 && st.is_current_predefined == 0;
                    raw.insert(id, (has_ovr, st.current_u32()));
                } else {
                    let def_val = match id {
                        REBAR_POLICY_ID => REBAR_V2_AUTO,
                        REBAR_ID => u32::MAX,
                        _ => 0,
                    };
                    raw.insert(id, (false, def_val));
                }
            }
        } else {
            return None;
        }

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
        if let (Some(&p), Some(&c)) = (raw.get(&MONITOR_REQUESTED_ID), raw.get(&MONITOR_EFFECTIVE_ID)) {
            if ((p.0 || c.0) && c.1 != p.1) || (c.0 && !p.0) {
                projected.insert(MONITOR_REQUESTED_ID, (true, u32::MAX));
            }
        }
        Some(projected)
    })();
    unsafe { (vt.destroy_session)(session) };
    result
}

fn is_rebar_enable(id: u32, val: Option<u32>) -> bool {
    (id == REBAR_ID && val == Some(1)) || (id == REBAR_POLICY_ID && val == Some(2))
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
        return Some("Resizable BAR V1 与 V2 不能同时开启，请选择其中一种策略。未写入任何设置。".to_string());
    }
    if changes.iter().any(|&(id, v)| id == REBAR_ID && v == Some(1))
        && changes.iter().any(|&(id, v)| id == REBAR_POLICY_ID && v == Some(0))
    {
        return Some("V2 显式关闭会覆盖 V1。要启用 V1，请将 V2 设为自动；要关闭策略，请只关闭 V2。未写入任何设置。".to_string());
    }
    for &(id, val) in changes {
        if !MANAGED_CATALOG_IDS.contains(&id) {
            if val.is_none() && (COMPANION_IDS.contains(&id) || RETIRED_MANAGED_IDS.contains(&id)) {
                continue;
            }
            return Some(format!("不允许写入设置 0x{id:08X}。"));
        }
        if let Some(v) = val {
            if id == REBAR_POLICY_ID && driver.unwrap_or(0) < REBAR_MIN_DRIVER {
                return Some("Resizable BAR V2 需要确认的 616.56 及以上驱动，仅允许恢复驱动默认。未写入任何设置。".to_string());
            }
            if id == 0x10E41DF5 && !(33..=100).contains(&v) {
                return Some("「DLSS 超分渲染比例」取值不合法。".to_string());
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

pub fn apply_game_settings(
    changes: &[(u32, Option<u32>)],
    rebar_warning_accepted: bool,
) -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let (is_custom, exe_name) = target_game_exe_name();
    if is_custom && !Path::new(&exe_name).is_file() {
        return (false, false, "目标 EXE 不存在，请重新选择。".to_string());
    }
    let driver = read_driver_version();
    if let Some(err) = validate_changes(changes, driver, rebar_warning_accepted) {
        return (false, false, err);
    }
    let (_, locked) = drs_files_status();
    if locked {
        return (
            false,
            false,
            "驱动配置数据库（nvdrsdb）处于只读锁定状态——请先在上方解除只读锁定，再应用设置。"
                .to_string(),
        );
    }

    let current = read_game_settings().unwrap_or_default();
    let mut expanded: HashMap<u32, Option<u32>> = changes.iter().copied().collect();

    // Expand companion settings matching NvDriverSettingPolicy.Expand
    let expand_dlss = |map: &mut HashMap<u32, Option<u32>>, enable_id: u32, deps: &[u32]| {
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
            if !expanded.contains_key(&other)
                && current.get(&other).map(|x| x.1) != Some(expected)
            {
                expanded.insert(other, Some(expected));
            }
        }
    }

    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return (false, false, "未检测到可用的 NVIDIA NVAPI，无法写入驱动设置。".to_string());
    };
    let mut session: *mut c_void = std::ptr::null_mut();
    if unsafe { (vt.create_session)(&mut session) } != NVAPI_OK {
        return (false, false, "无法创建 NVAPI DRS 会话。".to_string());
    }
    let res = (|| -> (bool, bool, String) {
        if unsafe { (vt.load_settings)(session) } != NVAPI_OK {
            return (false, false, "无法加载 NVIDIA 驱动配置数据库。".to_string());
        }
        let wapp = to_wide_null(&exe_name);
        let mut prof: *mut c_void = std::ptr::null_mut();
        let mut app = NvDrsApplicationV4::new_for_app(&exe_name);
        let mut rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
        if rc == NVAPI_EXECUTABLE_NOT_FOUND {
            if let (Some(cp), Some(ca)) = (vt.create_profile, vt.create_app) {
                let mut pinfo = NvDrsProfileV1::new_named(&format!("DeltaNFD - {exe_name}"));
                if unsafe { cp(session, pinfo.as_mut(), &mut prof) } != NVAPI_OK {
                    return (false, false, "创建游戏驱动程序配置失败。".to_string());
                }
                let mut new_app = NvDrsApplicationV4::new_for_app(&exe_name);
                rc = unsafe { ca(session, prof, new_app.as_mut()) };
            }
        }
        if rc != NVAPI_OK || prof.is_null() {
            return (false, false, format!("未能定位游戏驱动配置文件（NVAPI {rc}）。"));
        }

        for (&id, &val) in &expanded {
            if let Some(v) = val {
                let mut st = NvDrsSettingV1::new_zeroed();
                st.setting_id = id;
                st.set_current_u32(v);
                let src = vt.set_setting(session, prof, &mut st);
                if src != NVAPI_OK {
                    return (false, false, format!("写入设置 0x{id:08X} 失败（NVAPI {src}）。"));
                }
            } else {
                let drc = vt.delete_setting(session, prof, id);
                if drc != NVAPI_OK && drc != NVAPI_SETTING_NOT_FOUND {
                    return (false, false, format!("恢复设置 0x{id:08X} 失败（NVAPI {drc}）。"));
                }
            }
        }

        let save_rc = unsafe { (vt.save_settings)(session) };
        if save_rc != NVAPI_OK {
            return (false, true, format!("保存 NVIDIA 驱动配置未成功（NVAPI {save_rc}），请刷新核对。"));
        }
        (true, false, format!("已保存并核验 {} 项 NVIDIA 驱动设置。", changes.len()))
    })();
    unsafe { (vt.destroy_session)(session) };
    res
}

pub fn reset_delta_profile() -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let (is_custom, _) = target_game_exe_name();
    if is_custom {
        return (false, false, "当前已切换为其他自定义目标进程，本项功能仅适用于默认《三角洲行动》。".to_string());
    }
    let (_, locked) = drs_files_status();
    if locked {
        return (false, false, "驱动配置数据库处于只读锁定状态，请先解除只读锁定。".to_string());
    }
    let backup = read_game_settings().unwrap_or_default();
    let folder = app_data_root().join("logs").join("nv-profile-reset");
    let _ = std::fs::create_dir_all(&folder);
    let bpath = folder.join(format!("reset-{}.json", Uuid::new_v4().simple()));
    let backup_json: HashMap<String, Value> = backup
        .iter()
        .map(|(k, &(ovr, v))| (format!("{k:08X}"), json!({ "hasOverride": ovr, "value": v })))
        .collect();
    if let Err(e) = std::fs::write(&bpath, serde_json::to_vec_pretty(&backup_json).unwrap_or_default()) {
        return (false, false, format!("保存重置前备份失败：{e}"));
    }

    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return (false, false, "未检测到可用 NVIDIA NVAPI。".to_string());
    };
    let mut session: *mut c_void = std::ptr::null_mut();
    if unsafe { (vt.create_session)(&mut session) } != NVAPI_OK {
        return (false, false, "无法创建 NVAPI DRS 会话。".to_string());
    }
    let res = (|| -> (bool, bool, String) {
        if unsafe { (vt.load_settings)(session) } != NVAPI_OK {
            return (false, false, "无法加载驱动配置。".to_string());
        }
        let wapp = to_wide_null("DeltaForceClient-Win64-Shipping.exe");
        let mut prof: *mut c_void = std::ptr::null_mut();
        let mut app = NvDrsApplicationV4::new_for_app("DeltaForceClient-Win64-Shipping.exe");
        let rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
        if rc == NVAPI_EXECUTABLE_NOT_FOUND {
            return (true, false, format!("未找到三角洲自定义配置，无需重置。\n原值备份：{}", bpath.display()));
        }
        if rc != NVAPI_OK {
            return (false, false, format!("查询三角洲配置失败（NVAPI {rc}）。"));
        }
        if let Some(restore_fn) = vt.restore_profile_default {
            let rrc = unsafe { restore_fn(session, prof) };
            if rrc != NVAPI_OK {
                return (false, false, format!("重置三角洲驱动配置失败（NVAPI {rrc}）。"));
            }
        }
        let src = unsafe { (vt.save_settings)(session) };
        if src != NVAPI_OK {
            return (false, true, format!("重置保存未确认（NVAPI {src}）。"));
        }
        (true, false, format!("已重置三角洲专用驱动配置为驱动默认。\n原值备份：{}", bpath.display()))
    })();
    unsafe { (vt.destroy_session)(session) };
    res
}

pub fn set_shader_cache_size(scope: &str, value: Option<u32>) -> (bool, bool, String) {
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
        return (false, false, "缓存范围或大小不合法。".to_string());
    }
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let (_, locked) = drs_files_status();
    if locked {
        return (false, false, "请先解除驱动配置数据库只读锁定。".to_string());
    }
    let _g = NVAPI_GATE.lock().unwrap();
    let Some(vt) = nvapi() else {
        return (false, false, "NVAPI 不可用。".to_string());
    };
    let mut session: *mut c_void = std::ptr::null_mut();
    if unsafe { (vt.create_session)(&mut session) } != NVAPI_OK {
        return (false, false, "无法创建 NVAPI DRS 会话。".to_string());
    }
    let res = (|| -> (bool, bool, String) {
        if unsafe { (vt.load_settings)(session) } != NVAPI_OK {
            return (false, false, "无法加载 DRS 配置。".to_string());
        }
        let mut prof: *mut c_void = std::ptr::null_mut();
        if scope == "global" {
            if unsafe { (vt.get_global_profile)(session, &mut prof) } != NVAPI_OK {
                return (false, false, "无法定位全局配置。".to_string());
            }
        } else {
            let wapp = to_wide_null("DeltaForceClient-Win64-Shipping.exe");
            let mut app = NvDrsApplicationV4::new_for_app("DeltaForceClient-Win64-Shipping.exe");
            let rc = unsafe { (vt.find_app)(session, wapp.as_ptr(), &mut prof, app.as_mut()) };
            if rc != NVAPI_OK {
                return (false, false, "未找到三角洲程序配置。".to_string());
            }
        }
        if let Some(v) = value {
            let mut st = NvDrsSettingV1::new_zeroed();
            st.setting_id = SHADER_DISK_CACHE_SIZE_ID;
            st.set_current_u32(v);
            let src = vt.set_setting(session, prof, &mut st);
            if src != NVAPI_OK {
                return (false, false, format!("写入着色器缓存大小失败（NVAPI {src}）。"));
            }
        } else {
            let drc = vt.delete_setting(session, prof, SHADER_DISK_CACHE_SIZE_ID);
            if drc != NVAPI_OK && drc != NVAPI_SETTING_NOT_FOUND {
                return (false, false, format!("恢复着色器缓存默认失败（NVAPI {drc}）。"));
            }
        }
        let save_rc = unsafe { (vt.save_settings)(session) };
        if save_rc != NVAPI_OK {
            return (false, true, format!("保存未成功（NVAPI {save_rc}）。"));
        }
        (true, false, "设置及只读复检通过。".to_string())
    })();
    unsafe { (vt.destroy_session)(session) };
    res
}

pub fn read_dlss_indicator() -> (Option<bool>, bool, String, Option<u32>) {
    let wsub = to_wide_null(DLSS_INDICATOR_KEY);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return (None, false, "未找到 NVIDIA NGXCore 注册表项。".to_string(), None);
    }
    let wval = to_wide_null(DLSS_INDICATOR_VAL);
    let mut ty = 0u32;
    let mut data = 0u32;
    let mut len = 4u32;
    let rc = unsafe { RegQueryValueExW(hkey, wval.as_ptr(), std::ptr::null_mut(), &mut ty, &mut data as *mut u32 as *mut u8, &mut len) };
    unsafe { RegCloseKey(hkey) };
    if rc == 2 {
        return (Some(false), true, "当前：已关闭（未设置）。".to_string(), Some(0));
    }
    if rc != ERROR_SUCCESS || ty != REG_DWORD {
        return (None, false, "无法解析 ShowDlssIndicator 注册表值。".to_string(), None);
    }
    if data == DLSS_RELEASE_ENABLED {
        (Some(true), true, "当前：已开启（正式版 DLSS 指示器）。".to_string(), Some(data))
    } else if data == 0 {
        (Some(false), true, "当前：已关闭。".to_string(), Some(0))
    } else {
        (None, true, format!("当前：自定义值（{data}）。"), Some(data))
    }
}

pub fn set_dlss_indicator(enabled: bool) -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let wsub = to_wide_null(DLSS_INDICATOR_KEY);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, wsub.as_ptr(), 0, KEY_WRITE | KEY_READ | KEY_WOW64_64KEY, &mut hkey) } != ERROR_SUCCESS {
        return (false, false, "未找到 NVIDIA NGXCore 注册表项，未写入。".to_string());
    }
    let raw = if enabled { DLSS_RELEASE_ENABLED } else { 0u32 };
    let wval = to_wide_null(DLSS_INDICATOR_VAL);
    let rc = unsafe { RegSetValueExW(hkey, wval.as_ptr(), 0, REG_DWORD, &raw as *const u32 as *const u8, 4) };
    unsafe { RegCloseKey(hkey) };
    if rc != ERROR_SUCCESS {
        return (false, true, format!("写入 DLSS 指示器失败（Win32 {rc}）。"));
    }
    let (actual_en, _, detail, actual_raw) = read_dlss_indicator();
    if actual_en != Some(enabled) || actual_raw != Some(raw) {
        return (false, true, format!("未能确认 DLSS 指示器保存结果。{detail}"));
    }
    let label = if enabled { "开启" } else { "关闭" };
    (true, false, format!("已保存并核验 DLSS 指示器：{label}。若游戏已打开，请完整退出后重进。"))
}
