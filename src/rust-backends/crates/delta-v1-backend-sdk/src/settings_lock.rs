use crate::paths::app_data_root;
use sha2::{Digest, Sha256};
use std::io::Write;
use std::path::Path;
use std::sync::{Mutex, OnceLock};
use uuid::Uuid;
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, ERROR_ACCESS_DENIED, ERROR_LOCK_VIOLATION,
    ERROR_SHARING_VIOLATION, HANDLE, WAIT_ABANDONED, WAIT_OBJECT_0,
};
use windows_sys::Win32::Storage::FileSystem::{
    GetFullPathNameW, MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
};
use windows_sys::Win32::System::Threading::{
    CreateMutexW, OpenMutexW, ReleaseMutex, WaitForSingleObject,
};

const SYNCHRONIZE: u32 = 0x0010_0000;
const DEFAULT_SETTINGS_LOCK_TIMEOUT_MS: u32 = 30_000;

static IN_PROCESS_SETTINGS_GATE: OnceLock<Mutex<()>> = OnceLock::new();

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Resolves `path` to a normalized full Windows path matching C# `Path.GetFullPath(path)`
/// (without adding `\\?\` prefixes and without requiring the file to exist yet).
pub fn full_windows_path(path: &Path) -> String {
    let raw = path.to_string_lossy();
    if raw.is_empty() {
        return String::new();
    }
    let wide = to_wide_null(&raw);
    let mut buf = vec![0u16; 512];
    loop {
        let len = unsafe {
            GetFullPathNameW(
                wide.as_ptr(),
                buf.len() as u32,
                buf.as_mut_ptr(),
                std::ptr::null_mut(),
            )
        };
        if len == 0 {
            return raw.replace('/', "\\");
        }
        if (len as usize) < buf.len() {
            return String::from_utf16_lossy(&buf[..len as usize]);
        }
        buf.resize((len as usize) + 1, 0);
    }
}

fn settings_path_digest_hex(path: &Path) -> String {
    let full = full_windows_path(path);
    let upper = full.to_uppercase();
    let hash = Sha256::digest(upper.as_bytes());
    let mut hex = String::with_capacity(hash.len() * 2);
    for byte in hash {
        use std::fmt::Write as _;
        let _ = write!(&mut hex, "{byte:02X}");
    }
    hex
}

/// Computes the exact Win32 cross-process named mutex matching C# `AppSettingsStore.cs`:
/// `Global\DeltaNFD.Settings.<SHA256_UPPER(full_path_upper)>`.
pub fn settings_mutex_name(path: &Path) -> String {
    format!("Global\\DeltaNFD.Settings.{}", settings_path_digest_hex(path))
}

pub struct SettingsMutexGuard {
    handle: HANDLE,
}

impl Drop for SettingsMutexGuard {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe {
                ReleaseMutex(self.handle);
                CloseHandle(self.handle);
            }
            self.handle = std::ptr::null_mut();
        }
    }
}

/// Acquires the cross-process named mutex for `settings.json` (waiting up to `timeout_ms`).
pub fn acquire_settings_mutex(path: &Path, timeout_ms: u32) -> Result<SettingsMutexGuard, String> {
    let digest = settings_path_digest_hex(path);
    let global_name = format!("Global\\DeltaNFD.Settings.{digest}");
    let global_w = to_wide_null(&global_name);

    let mut handle = unsafe { CreateMutexW(std::ptr::null(), 0, global_w.as_ptr()) };
    if handle.is_null() {
        let err = unsafe { GetLastError() };
        if err == ERROR_ACCESS_DENIED {
            handle = unsafe { OpenMutexW(SYNCHRONIZE, 0, global_w.as_ptr()) };
            if handle.is_null() {
                let local_name = format!("Local\\DeltaNFD.Settings.{digest}");
                let local_w = to_wide_null(&local_name);
                handle = unsafe { CreateMutexW(std::ptr::null(), 0, local_w.as_ptr()) };
            }
        }
    }
    if handle.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("创建或打开设置文件跨进程互斥锁失败（Win32 {err}）。"));
    }

    let wait = unsafe { WaitForSingleObject(handle, timeout_ms) };
    if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
        Ok(SettingsMutexGuard { handle })
    } else {
        unsafe { CloseHandle(handle) };
        Err(format!(
            "另一进程正在保存设置或互斥锁等待超时（wait=0x{wait:08X}），已中止写入以保护配置。"
        ))
    }
}

fn is_transient_file_lock_os_error(code: u32) -> bool {
    code == ERROR_ACCESS_DENIED || code == ERROR_SHARING_VIOLATION || code == ERROR_LOCK_VIOLATION
}

/// Fail-closed read of a JSON object settings file.
/// Returns `Ok(None)` ONLY when the file does not exist (`NotFound`).
/// Any I/O error, empty file, invalid JSON, or non-object root returns `Err`.
pub fn read_settings_json_object(
    path: &Path,
) -> Result<Option<serde_json::Map<String, serde_json::Value>>, String> {
    let mut attempt = 0u32;
    let raw = loop {
        match std::fs::read_to_string(path) {
            Ok(s) => break s,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(e)
                if attempt < 10
                    && e.raw_os_error()
                        .map(|c| is_transient_file_lock_os_error(c as u32))
                        .unwrap_or(false) =>
            {
                attempt += 1;
                std::thread::sleep(std::time::Duration::from_millis(20 * u64::from(attempt.min(5))));
            }
            Err(e) => return Err(format!("读取设置文件失败，已中止操作：{e}")),
        }
    };
    let trimmed = raw.trim_start_matches('\u{FEFF}').trim();
    if trimmed.is_empty() {
        return Err("设置文件为空，拒绝覆盖原配置。".to_string());
    }
    let val: serde_json::Value = serde_json::from_str(trimmed)
        .map_err(|e| format!("设置文件 JSON 解析失败，已中止操作：{e}"))?;
    match val {
        serde_json::Value::Object(map) => Ok(Some(map)),
        _ => Err("设置文件根节点不是 JSON 对象，已中止操作。".to_string()),
    }
}

/// Atomically updates a JSON object settings file under the shared cross-process mutex.
/// Fails closed if the existing file cannot be read or parsed as a JSON object — never wipes settings.
pub fn update_settings_json_file<F>(path: &Path, mutate: F) -> Result<(), String>
where
    F: FnOnce(&mut serde_json::Map<String, serde_json::Value>),
{
    let _in_proc = IN_PROCESS_SETTINGS_GATE
        .get_or_init(|| Mutex::new(()))
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    let _cross_proc = acquire_settings_mutex(path, DEFAULT_SETTINGS_LOCK_TIMEOUT_MS)?;

    let mut map = read_settings_json_object(path)?.unwrap_or_default();
    mutate(&mut map);

    let json = serde_json::to_string_pretty(&serde_json::Value::Object(map))
        .map_err(|e| format!("序列化设置 JSON 失败：{e}"))?;

    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)
            .map_err(|e| format!("创建设置目录失败：{e}"))?;
    }

    let tmp_name = format!(
        "{}.{}.{}.tmp",
        path.file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("settings.json"),
        std::process::id(),
        Uuid::new_v4().simple()
    );
    let tmp_path = path.with_file_name(tmp_name);

    let write_res = (|| -> Result<(), String> {
        let mut f = std::fs::OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&tmp_path)
            .map_err(|e| format!("创建临时设置文件失败：{e}"))?;
        f.write_all(json.as_bytes())
            .map_err(|e| format!("写入临时设置文件失败：{e}"))?;
        f.sync_all()
            .map_err(|e| format!("刷盘临时设置文件失败：{e}"))?;
        drop(f);

        let src_w = to_wide_null(&tmp_path.to_string_lossy());
        let dst_w = to_wide_null(&path.to_string_lossy());
        let mut last_err = 0u32;
        let mut moved = false;
        for attempt in 0..20u32 {
            let ok = unsafe {
                MoveFileExW(
                    src_w.as_ptr(),
                    dst_w.as_ptr(),
                    MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
                )
            };
            if ok != 0 {
                moved = true;
                break;
            }
            last_err = unsafe { GetLastError() };
            if !is_transient_file_lock_os_error(last_err) || attempt == 19 {
                break;
            }
            let delay_ms = (20u64 * u64::from(attempt + 1)).min(100);
            std::thread::sleep(std::time::Duration::from_millis(delay_ms));
        }
        if !moved {
            return Err(format!("原子替换设置文件失败（Win32 {last_err}）。"));
        }
        Ok(())
    })();

    if write_res.is_err() {
        let _ = std::fs::remove_file(&tmp_path);
    }
    write_res
}

/// Atomically updates `<app_data_root>\settings.json` under the shared cross-process mutex.
pub fn update_app_settings_json<F>(mutate: F) -> Result<(), String>
where
    F: FnOnce(&mut serde_json::Map<String, serde_json::Value>),
{
    let path = app_data_root().join("settings.json");
    update_settings_json_file(&path, mutate)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_mutex_name_matches_csharp_sha256_upper_formula() {
        let p = Path::new(r"C:\Users\Test\AppData\Roaming\Delta NFD\settings.json");
        let name = settings_mutex_name(p);
        let expected_digest = Sha256::digest(
            r"C:\USERS\TEST\APPDATA\ROAMING\DELTA NFD\SETTINGS.JSON".as_bytes(),
        );
        let expected_hex: String = expected_digest.iter().map(|b| format!("{b:02X}")).collect();
        assert_eq!(name, format!("Global\\DeltaNFD.Settings.{expected_hex}"));
    }

    #[test]
    fn update_settings_aborts_on_corrupt_json_without_wiping() {
        let dir = std::env::temp_dir().join(format!("delta-settings-lock-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        std::fs::write(&path, "{not valid json").unwrap();

        let err = update_settings_json_file(&path, |m| {
            m.insert("Key".to_string(), serde_json::Value::Bool(true));
        });
        assert!(err.is_err(), "corrupt settings.json must fail closed");
        assert_eq!(std::fs::read_to_string(&path).unwrap(), "{not valid json");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn update_settings_preserves_existing_keys_and_handles_bom() {
        let dir = std::env::temp_dir().join(format!("delta-settings-lock-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        std::fs::write(&path, "\u{FEFF}{\"Existing\":42}").unwrap();

        update_settings_json_file(&path, |m| {
            m.insert("Added".to_string(), serde_json::Value::String("ok".to_string()));
        })
        .expect("update should succeed");

        let obj = read_settings_json_object(&path).unwrap().unwrap();
        assert_eq!(obj.get("Existing").and_then(|v| v.as_i64()), Some(42));
        assert_eq!(obj.get("Added").and_then(|v| v.as_str()), Some("ok"));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn update_settings_retries_when_concurrent_reader_holds_no_delete_share() {
        use std::os::windows::fs::OpenOptionsExt;

        let dir = std::env::temp_dir().join(format!("delta-settings-race-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        std::fs::write(&path, "{\"Existing\":1}").unwrap();

        // Simulate C# File.OpenRead (FILE_SHARE_READ = 1, without FILE_SHARE_DELETE).
        let reader_handle = std::fs::OpenOptions::new()
            .read(true)
            .share_mode(1)
            .open(&path)
            .unwrap();
        let holder = std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(90));
            drop(reader_handle);
        });

        update_settings_json_file(&path, |m| {
            m.insert("Updated".to_string(), serde_json::Value::Bool(true));
        })
        .expect("MoveFileExW retry should succeed once transient reader releases handle");
        holder.join().unwrap();

        let obj = read_settings_json_object(&path).unwrap().unwrap();
        assert_eq!(obj.get("Updated").and_then(|v| v.as_bool()), Some(true));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
