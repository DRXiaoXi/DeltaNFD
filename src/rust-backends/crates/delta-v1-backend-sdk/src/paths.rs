use crate::json_strict::{is_windows_fully_qualified_path, parse_uuid_d};
use std::path::{Path, PathBuf};
use std::sync::OnceLock;
use uuid::Uuid;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileAttributesW, FILE_ATTRIBUTE_REPARSE_POINT, INVALID_FILE_ATTRIBUTES,
};

pub const APP_DATA_DIR_NAME: &str = "Delta NFD";
pub const LEGACY_APP_DATA_DIR_NAME: &str = "DeltaOptimizer";

static ISOLATED_ROOT: OnceLock<PathBuf> = OnceLock::new();
static HOST_DATA_DIR: OnceLock<PathBuf> = OnceLock::new();

pub fn set_host_data_directory(path: &str) {
    let trimmed = path.trim();
    if !trimmed.is_empty() && is_windows_fully_qualified_path(trimmed) {
        let _ = HOST_DATA_DIR.set(PathBuf::from(trimmed));
    }
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn is_reparse_point(path: &Path) -> std::io::Result<bool> {
    let wide = to_wide_null(&path.to_string_lossy());
    let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
    if attrs == INVALID_FILE_ATTRIBUTES {
        return Err(std::io::Error::last_os_error());
    }
    Ok((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
}

/// Validates and activates `DELTANFD_BACKEND_ISOLATED_ROOT` + `DELTANFD_BACKEND_ISOLATED_ID`.
/// Mirrors V1 `AppDataPaths.ConfigureIsolatedDataRoot` + `BackendHost.RunAsync`:
/// - If neither env var is set, returns `Ok(None)`.
/// - If only one is set, or ID is not a valid non-nil UUID, returns `Err(...)` (exit code 2).
/// - Rejects any ancestor directory with `FILE_ATTRIBUTE_REPARSE_POINT`.
/// - Requires `<root>\isolated-test.marker` to exist, not be a reparse point, and match `testId:D` exactly.
pub fn configure_isolated_from_env() -> Result<Option<PathBuf>, String> {
    let root_env = std::env::var("DELTANFD_BACKEND_ISOLATED_ROOT").ok();
    let id_env = std::env::var("DELTANFD_BACKEND_ISOLATED_ID").ok();

    let has_root = root_env.as_deref().is_some_and(|s| !s.trim().is_empty());
    let has_id = id_env.as_deref().is_some_and(|s| !s.trim().is_empty());

    if !has_root && !has_id {
        return Ok(None);
    }
    if !has_root || !has_id {
        return Err("隔离测试数据根和代次必须同时提供。".to_string());
    }

    let root_str = root_env.unwrap();
    let id_str = id_env.unwrap();
    let test_id = parse_uuid_d(id_str.trim())
        .or_else(|| Uuid::try_parse(id_str.trim()).ok().filter(|u| !u.is_nil()))
        .ok_or_else(|| "测试数据根代次 UUID 无效。".to_string())?;

    if !is_windows_fully_qualified_path(&root_str) {
        return Err("测试数据根必须是绝对路径。".to_string());
    }

    let full = PathBuf::from(&root_str);
    // Walk directory and every ancestor rejecting reparse points.
    let mut cur: Option<&Path> = Some(full.as_path());
    while let Some(dir) = cur {
        // Stop before empty prefix or bare drive root if GetFileAttributesW returns valid attrs
        if let Ok(true) = is_reparse_point(dir) {
            return Err("测试数据根不允许重解析父目录。".to_string());
        }
        cur = dir.parent();
    }

    let marker = full.join("isolated-test.marker");
    if is_reparse_point(&marker).unwrap_or(true) {
        return Err("测试数据根标记缺失或为重解析点。".to_string());
    }
    let marker_content = std::fs::read_to_string(&marker)
        .map_err(|e| format!("无法读取测试数据根标记：{e}"))?;
    if marker_content != test_id.hyphenated().to_string() {
        return Err("测试数据根缺少匹配的标记。".to_string());
    }

    let _ = ISOLATED_ROOT.set(full.clone());
    Ok(Some(full))
}

pub fn app_data_root() -> PathBuf {
    if let Some(isolated) = ISOLATED_ROOT.get() {
        return isolated.clone();
    }
    if let Some(host_dir) = HOST_DATA_DIR.get() {
        return host_dir.clone();
    }
    if let Ok(appdata) = std::env::var("APPDATA") {
        let current = PathBuf::from(&appdata).join(APP_DATA_DIR_NAME);
        if current.exists() {
            return current;
        }
        let legacy = PathBuf::from(&appdata).join(LEGACY_APP_DATA_DIR_NAME);
        if legacy.exists() {
            return legacy;
        }
        let _ = std::fs::create_dir_all(&current);
        return current;
    }
    PathBuf::from(".")
}

/// Machine-wide data root for records that must remain readable by a SYSTEM boot task.
/// Isolated test runs are redirected under the isolated root so no real ProgramData is touched.
pub fn machine_data_root() -> PathBuf {
    if let Some(isolated) = ISOLATED_ROOT.get() {
        return isolated.join("machine");
    }
    if let Ok(program_data) = std::env::var("ProgramData") {
        let trimmed = program_data.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("DeltaNFD");
        }
    }
    PathBuf::from(r"C:\ProgramData").join("DeltaNFD")
}
