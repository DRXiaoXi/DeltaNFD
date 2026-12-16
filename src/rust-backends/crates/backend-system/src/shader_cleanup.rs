use crate::clock_startup_gpu::is_reparse_point;
use crate::win_util::{atomic_write, reg_enum_subkeys, reg_read_string, utc_now_iso};
use delta_v1_backend_sdk::{app_data_root, BackendCommandContext, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32EmptyWorkingSet, K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;
use windows_sys::Win32::System::Threading::{
    GetProcessTimes, OpenProcess, QueryFullProcessImageNameW, TerminateProcess,
    PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE,
};

const DISPLAY_CLASS_PATH: &str =
    r"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const GAME_EXE_NAME: &str = "DeltaForceClient-Win64-Shipping.exe";
const NVPH_MIN_BYTES: u64 = 256 * 1024 * 1024;
const MIN_DRIVER_VERSION: u32 = 57688;
const DRIVER_621_VERSION: u32 = 62100;
const GAME_VER_ABNORMAL_THRESHOLD: usize = 2;

const RECORDING_COMPONENTS: &[(&str, &str, &str)] = &[
    ("icreate", "洲洲时刻界面 · icreateDF.exe", r"icreate\icreate-df\icreateDF.exe"),
    ("recorder", "录制组件 · recorder.exe", r"icreate\recorder-release\recorder.exe"),
];

fn dir_size_bytes(path: &Path) -> u64 {
    if !path.is_dir() || is_reparse_point(path) {
        return 0;
    }
    let mut total = 0u64;
    let Ok(rd) = std::fs::read_dir(path) else {
        return 0;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if is_reparse_point(&p) {
            continue;
        }
        if let Ok(meta) = entry.metadata() {
            if meta.is_dir() {
                total = total.saturating_add(dir_size_bytes(&p));
            } else {
                total = total.saturating_add(meta.len());
            }
        }
    }
    total
}

fn clean_dir_contents(
    path: &Path,
    deleted_files: &mut i32,
    failed_items: &mut i32,
    skipped_links: &mut i32,
    freed_bytes: &mut u64,
    skipped_msgs: &mut Vec<String>,
) {
    if !path.exists() {
        return;
    }
    if is_reparse_point(path) {
        *skipped_links += 1;
        skipped_msgs.push(format!("跳过重解析点/链接：{}", path.display()));
        return;
    }
    let Ok(rd) = std::fs::read_dir(path) else {
        *failed_items += 1;
        return;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if is_reparse_point(&p) {
            *skipped_links += 1;
            skipped_msgs.push(format!("跳过重解析点/链接：{}", p.display()));
            continue;
        }
        let Ok(meta) = entry.metadata() else {
            *failed_items += 1;
            continue;
        };
        if meta.is_dir() {
            clean_dir_contents(
                &p,
                deleted_files,
                failed_items,
                skipped_links,
                freed_bytes,
                skipped_msgs,
            );
            let _ = std::fs::remove_dir(&p);
        } else {
            let len = meta.len();
            match std::fs::remove_file(&p) {
                Ok(()) => {
                    *deleted_files += 1;
                    *freed_bytes = freed_bytes.saturating_add(len);
                }
                Err(_) => {
                    *failed_items += 1;
                }
            }
        }
    }
}

fn cleanup_targets_list() -> Vec<(&'static str, Vec<PathBuf>, &'static str)> {
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    let temp = std::env::var("TEMP").unwrap_or_default();
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let mut list = Vec::new();
    if !temp.is_empty() {
        list.push((
            "用户临时文件",
            vec![PathBuf::from(&temp)],
            "清理用户临时目录中的未占用文件。",
        ));
    }
    list.push((
        "Windows 临时文件",
        vec![PathBuf::from(&win).join("Temp")],
        "清理系统 Temp 目录中的未占用文件。",
    ));
    if !local.is_empty() {
        list.push((
            "DirectX 着色器缓存",
            vec![PathBuf::from(&local).join("D3DSCache")],
            "清理系统 DirectX 着色器缓存，首次进图将重新编译。",
        ));
        list.push((
            "NVIDIA 着色器缓存",
            vec![
                PathBuf::from(&local).join("NVIDIA").join("DXCache"),
                PathBuf::from(&local).join("NVIDIA").join("GLCache"),
            ],
            "清理 NVIDIA 驱动着色器缓存。",
        ));
        list.push((
            "AMD 着色器缓存",
            vec![
                PathBuf::from(&local).join("AMD").join("DxCache"),
                PathBuf::from(&local).join("AMD").join("DxcCache"),
                PathBuf::from(&local).join("AMD").join("GLCache"),
            ],
            "清理 AMD 驱动着色器缓存。",
        ));
    }
    list
}

pub fn scan_cleanup() -> Vec<Value> {
    cleanup_targets_list()
        .into_iter()
        .map(|(name, paths, note)| {
            let size_bytes: u64 = paths.iter().map(|p| dir_size_bytes(p)).sum();
            let joined = paths
                .iter()
                .map(|p| p.to_string_lossy().into_owned())
                .collect::<Vec<_>>()
                .join(";");
            json!({
                "name": name,
                "path": joined,
                "sizeMb": ((size_bytes as f64) / (1024.0 * 1024.0) * 100.0).round() / 100.0,
                "note": note
            })
        })
        .collect()
}

pub fn run_cleanup(ctx: &BackendCommandContext) -> Value {
    let mut deleted = 0i32;
    let mut failed = 0i32;
    let mut links = 0i32;
    let mut freed = 0u64;
    let mut skipped = Vec::new();
    for (name, paths, _) in cleanup_targets_list() {
        ctx.report_progress(format!("正在清理 {name}…"), None, "cleanup");
        for p in paths {
            clean_dir_contents(&p, &mut deleted, &mut failed, &mut links, &mut freed, &mut skipped);
        }
    }
    json!({
        "freedMb": ((freed as f64) / (1024.0 * 1024.0) * 100.0).round() / 100.0,
        "skipped": skipped
    })
}

pub fn clean_system_shader_caches(ctx: &BackendCommandContext) -> Value {
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    let dirs = [
        PathBuf::from(&local).join("D3DSCache"),
        PathBuf::from(&local).join("NVIDIA").join("DXCache"),
        PathBuf::from(&local).join("NVIDIA").join("GLCache"),
        PathBuf::from(&local).join("AMD").join("DxCache"),
        PathBuf::from(&local).join("AMD").join("DxcCache"),
        PathBuf::from(&local).join("AMD").join("GLCache"),
    ];
    let mut deleted = 0i32;
    let mut failed = 0i32;
    let mut links = 0i32;
    let mut freed = 0u64;
    let mut skipped = Vec::new();
    for d in &dirs {
        if ctx.is_cancelled() {
            return json!({
                "freedMb": (freed as f64) / (1024.0 * 1024.0),
                "deletedFiles": deleted,
                "failedItems": failed,
                "skippedLinks": links,
                "remainingFiles": 0,
                "verificationComplete": false,
                "gameStarted": false,
                "cancelled": true,
                "partial": true,
                "message": "系统着色器缓存清理已取消。",
                "skipped": skipped
            });
        }
        clean_dir_contents(d, &mut deleted, &mut failed, &mut links, &mut freed, &mut skipped);
    }
    let freed_mb = ((freed as f64) / (1024.0 * 1024.0) * 100.0).round() / 100.0;
    let partial = failed > 0 || links > 0;
    json!({
        "freedMb": freed_mb,
        "deletedFiles": deleted,
        "failedItems": failed,
        "skippedLinks": links,
        "remainingFiles": 0,
        "verificationComplete": true,
        "gameStarted": false,
        "cancelled": false,
        "partial": partial,
        "message": format!("系统着色器缓存清理完成：删除 {deleted} 个文件，释放 {freed_mb:.2} MB。"),
        "skipped": skipped
    })
}

// ---------------- Shader Status & Diagnosis ----------------

fn format_nv_driver_version(raw: &str) -> String {
    let parts: Vec<&str> = raw.split('.').collect();
    if parts.len() == 4 {
        let p2 = parts[2];
        let p3 = parts[3];
        if let (Ok(v2), Ok(v3)) = (p2.parse::<u32>(), p3.parse::<u32>()) {
            let combined = (v2 % 10) * 10000 + v3;
            let major = combined / 100;
            let minor = combined % 100;
            return format!("{major}.{minor:02}");
        }
    }
    String::new()
}

fn detect_nvidia_driver() -> (bool, String, String, String) {
    for sub in reg_enum_subkeys(HKEY_LOCAL_MACHINE, DISPLAY_CLASS_PATH) {
        if sub.len() != 4 || !sub.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        let full = format!(r"{DISPLAY_CLASS_PATH}\{sub}");
        let desc = reg_read_string(HKEY_LOCAL_MACHINE, &full, "DriverDesc").unwrap_or_default();
        let prov = reg_read_string(HKEY_LOCAL_MACHINE, &full, "ProviderName").unwrap_or_default();
        if desc.to_ascii_lowercase().contains("nvidia")
            || prov.to_ascii_lowercase().contains("nvidia")
        {
            let raw = reg_read_string(HKEY_LOCAL_MACHINE, &full, "DriverVersion").unwrap_or_default();
            let friendly = format_nv_driver_version(&raw);
            return (true, friendly, raw, desc);
        }
    }
    (false, String::new(), String::new(), String::new())
}

fn is_process_running_any(targets: &[&str]) -> Option<String> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return None;
    }
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let mut found = None;
    if unsafe { Process32FirstW(snap, &mut entry) } != 0 {
        loop {
            let end = entry
                .szExeFile
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(entry.szExeFile.len());
            let name = String::from_utf16_lossy(&entry.szExeFile[..end]);
            if targets.iter().any(|t| name.eq_ignore_ascii_case(t)) {
                found = Some(name);
                break;
            }
            if unsafe { Process32NextW(snap, &mut entry) } == 0 {
                break;
            }
        }
    }
    unsafe {
        CloseHandle(snap);
    }
    found
}

fn is_delta_game_running() -> bool {
    is_process_running_any(&[GAME_EXE_NAME]).is_some()
}

fn looks_like_game_payload(path: &Path) -> bool {
    if !path.is_dir() || is_reparse_point(path) {
        return false;
    }
    path.join("Binaries")
        .join("Win64")
        .join(GAME_EXE_NAME)
        .is_file()
        || path.join("Content").join("Paks").is_dir()
}

fn try_normalize_game_root(raw: &str) -> Option<PathBuf> {
    let trimmed = raw.trim().trim_matches('"').trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        return None;
    }
    let p = PathBuf::from(trimmed);
    if !p.is_dir() || is_reparse_point(&p) {
        return None;
    }
    if looks_like_game_payload(&p) || looks_like_game_payload(&p.join("DeltaForce")) {
        Some(p)
    } else {
        None
    }
}

fn push_unique_root(roots: &mut Vec<PathBuf>, seen: &mut HashSet<String>, cand: &str) {
    if let Some(norm) = try_normalize_game_root(cand) {
        let key = norm.to_string_lossy().to_ascii_lowercase();
        if seen.insert(key) {
            roots.push(norm);
        }
    }
}

fn discover_all_game_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    let mut seen = HashSet::new();

    // 1. User settings (GameInstallRoots & GameRootOverride)
    let settings_path = app_data_root().join("settings.json");
    if let Ok(raw) = std::fs::read_to_string(&settings_path) {
        if let Ok(v) = serde_json::from_str::<Value>(&raw) {
            if let Some(arr) = v
                .get("GameInstallRoots")
                .or_else(|| v.get("gameInstallRoots"))
                .and_then(Value::as_array)
            {
                for item in arr {
                    if let Some(s) = item.as_str() {
                        push_unique_root(&mut roots, &mut seen, s);
                    }
                }
            }
            if let Some(s) = v
                .get("GameRootOverride")
                .or_else(|| v.get("gameRootOverride"))
                .and_then(Value::as_str)
            {
                push_unique_root(&mut roots, &mut seen, s);
            }
        }
    }

    // 2. WeGame registry
    let wegame_key = r"SOFTWARE\WOW6432Node\Tencent\WeGame\Games";
    for sub in reg_enum_subkeys(HKEY_LOCAL_MACHINE, wegame_key) {
        let full = format!(r"{wegame_key}\{sub}");
        if let Some(loc) = reg_read_string(HKEY_LOCAL_MACHINE, &full, "InstallLocation") {
            let low = loc.to_ascii_lowercase();
            if low.contains("deltaforce") || loc.contains("三角洲") {
                push_unique_root(&mut roots, &mut seen, &loc);
            }
        }
    }

    // 3. Steam registry & libraryfolders.vdf
    if let Some(steam_path) =
        reg_read_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
    {
        let mut steam_libs = vec![PathBuf::from(&steam_path)];
        let vdf_path = PathBuf::from(&steam_path)
            .join("steamapps")
            .join("libraryfolders.vdf");
        if let Ok(vdf) = std::fs::read_to_string(&vdf_path) {
            for line in vdf.lines() {
                let t = line.trim();
                if t.starts_with("\"path\"") {
                    let parts: Vec<&str> = t.split('"').collect();
                    if parts.len() >= 4 {
                        let lib = parts[3].replace("\\\\", "\\");
                        steam_libs.push(PathBuf::from(lib));
                    }
                }
            }
        }
        for lib in steam_libs {
            let df = lib.join("steamapps").join("common").join("Delta Force");
            push_unique_root(&mut roots, &mut seen, &df.to_string_lossy());
        }
    }

    // 4. Common WeGame / Launcher paths across drives C..Z
    for drive_byte in b'C'..=b'Z' {
        let drv = format!("{}:\\", drive_byte as char);
        let drv_path = PathBuf::from(&drv);
        if !drv_path.is_dir() {
            continue;
        }
        for rel in [
            r"WeGameApps\rail_apps",
            r"Program Files\WeGameApps\rail_apps",
            r"Program Files (x86)\WeGameApps\rail_apps",
            r"Games",
        ] {
            let base = drv_path.join(rel);
            if let Ok(rd) = std::fs::read_dir(&base) {
                for entry in rd.flatten() {
                    let name = entry.file_name().to_string_lossy().into_owned();
                    let low = name.to_ascii_lowercase();
                    if low.contains("deltaforce") || low.contains("delta force") || name.contains("三角洲") {
                        push_unique_root(&mut roots, &mut seen, &entry.path().to_string_lossy());
                    }
                }
            }
        }
    }

    roots
}

pub fn resolve_game_roots(selection: Option<&Value>) -> Vec<PathBuf> {
    if let Some(sel) = selection {
        if let Some(arr) = sel.get("roots").and_then(Value::as_array) {
            if !arr.is_empty() {
                let mut roots = Vec::new();
                let mut seen = HashSet::new();
                for item in arr {
                    if let Some(s) = item.as_str() {
                        push_unique_root(&mut roots, &mut seen, s);
                    }
                }
                return roots;
            }
        }
    }
    discover_all_game_roots()
}

fn find_pso_cache_paths(roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for root in roots {
        for cand in [
            root.join("DeltaForce").join("Saved").join("PSOCache"),
            root.join("Saved").join("PSOCache"),
        ] {
            if cand.is_dir() && !is_reparse_point(&cand) {
                let key = cand.to_string_lossy().to_ascii_lowercase();
                if seen.insert(key) {
                    out.push(cand);
                }
            }
        }
    }
    out
}

fn to_version_number(friendly: &str) -> Option<u32> {
    let parts: Vec<&str> = friendly.split('.').collect();
    if parts.len() != 2 {
        return None;
    }
    let maj = parts[0].parse::<u32>().ok()?;
    let min = parts[1].parse::<u32>().ok()?;
    if maj > 9999 || min > 99 {
        return None;
    }
    Some(maj * 100 + min)
}

pub fn get_shader_status(selection: Option<&Value>) -> Value {
    let (is_nv, friendly, raw, adapter) = detect_nvidia_driver();
    let (driver_state, advice) = if !is_nv {
        ("NotApplicable", "未检测到 N 卡，无需驱动适配检查（AMD / Intel 显卡可忽略本项）。".to_string())
    } else if friendly.is_empty() {
        ("NotApplicable", "驱动版本读取失败，请通过 GeForce App / nvidia.cn 确认驱动版本。".to_string())
    } else if let Some(num) = to_version_number(&friendly) {
        if num < MIN_DRIVER_VERSION {
            ("TooOld", format!("⚠ 驱动过老（{friendly}）：着色器渲染使用旧方法，不适合现在的三角洲。建议升级到 576.88 或更新的驱动，并在升级后一键清除旧着色器文件重新编译。"))
        } else if num / 100 == 591 {
            ("ProblemSeries", format!("⚠ 591 系问题驱动（{friendly}）：本工具将此系列列为三角洲兼容性问题驱动。建议更换其他系列的合适驱动；更换后清理旧着色器并重新预热。"))
        } else {
            ("Ok", format!("✓ 已读取驱动版本（{friendly}），缓存状态请查看着色器健康检测。"))
        }
    } else {
        ("NotApplicable", "驱动版本读取失败，请通过 GeForce App / nvidia.cn 确认驱动版本。".to_string())
    };

    let roots = resolve_game_roots(selection);
    let pso_paths = find_pso_cache_paths(&roots);
    let pso_strings: Vec<String> = pso_paths
        .iter()
        .map(|p| p.to_string_lossy().into_owned())
        .collect();
    let pso_first = pso_strings.first().cloned().unwrap_or_default();
    let pso_bytes: u64 = pso_paths.iter().map(|p| dir_size_bytes(p)).sum();
    let pso_mb = ((pso_bytes as f64) / (1024.0 * 1024.0) * 10.0).round() / 10.0;

    json!({
        "isNvidia": is_nv,
        "gpuDetectionState": if is_nv { "Nvidia" } else { "NotPresent" },
        "driverVersion": friendly,
        "driverVersionRaw": raw,
        "driverVersionSource": if is_nv { "注册表" } else { "" },
        "driverAdapterName": adapter,
        "driverState": driver_state,
        "driverAdvice": advice,
        "psoCachePath": pso_first,
        "psoCachePaths": pso_strings,
        "psoCacheSizeMb": pso_mb,
        "isGameRunning": is_delta_game_running()
    })
}

fn find_dx_cache_path(game_ver_dir: &Path) -> Option<PathBuf> {
    let sm6 = game_ver_dir.join("SM6").join("DXCache");
    if sm6.is_dir() && !is_reparse_point(&sm6) {
        return Some(sm6);
    }
    let sm5 = game_ver_dir.join("SM5").join("DXCache");
    if sm5.is_dir() && !is_reparse_point(&sm5) {
        return Some(sm5);
    }
    None
}

fn diagnose_pso_at(pso_path: Option<&Path>) -> Value {
    let Some(pso) = pso_path else {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 PSOCache 目录（游戏尚未安装或未生成过着色器缓存）。",
            "details": [],
            "advice": "进入一次游戏让着色器系统初始化后再来检测。"
        });
    };
    if !pso.is_dir() || is_reparse_point(pso) {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 PSOCache 目录（游戏尚未安装或未生成过着色器缓存）。",
            "details": [],
            "advice": "进入一次游戏让着色器系统初始化后再来检测。"
        });
    }

    let mut game_ver_dirs: Vec<PathBuf> = std::fs::read_dir(pso)
        .ok()
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.is_dir() && !is_reparse_point(p))
        .collect();
    game_ver_dirs.sort();

    let mut details = vec![
        format!("GameVer 文件夹：{} 个", game_ver_dirs.len()),
        format!("临时通用判定：GameVer 达到 {GAME_VER_ABNORMAL_THRESHOLD} 个及以上即判异常；AMD / Intel / NVIDIA 均适用。"),
    ];
    for dir in &game_ver_dirs {
        if let Some(name) = dir.file_name().and_then(|n| n.to_str()) {
            details.push(format!("· {name}"));
        }
    }

    if game_ver_dirs.is_empty() {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "PSOCache 下还没有 GameVer 文件夹（游戏尚未生成着色器缓存）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    }

    if game_ver_dirs.len() >= GAME_VER_ABNORMAL_THRESHOLD {
        return json!({
            "level": "Abnormal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("临时通用判定为着色器异常：检测到 {} 个 GameVer 版本文件夹，达到异常阈值（≥{GAME_VER_ABNORMAL_THRESHOLD}；AMD / Intel / NVIDIA 通用）。", game_ver_dirs.len()),
            "details": details,
            "advice": "建议：一键清除旧着色器文件，然后进入游戏重新预热着色器。"
        });
    }

    let (is_nv, friendly, _, _) = detect_nvidia_driver();
    if !is_nv {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("临时通用判定：当前检测到 {} 个 GameVer 版本文件夹，未达到异常阈值（≥{GAME_VER_ABNORMAL_THRESHOLD}）；AMD / Intel 等非 NVIDIA 显卡暂按此规则判定。", game_ver_dirs.len()),
            "details": details,
            "advice": "当前未达到异常阈值。NVPH 文件结构深度检测仅面向 NVIDIA 显卡。"
        });
    }

    let Some(dx_cache) = find_dx_cache_path(&game_ver_dirs[0]) else {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "未找到 SM6\\DXCache 或 SM5\\DXCache 目录（尚未生成可检测的缓存）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    };

    let sm_label = dx_cache
        .parent()
        .and_then(|p| p.file_name())
        .and_then(|n| n.to_str())
        .unwrap_or("SM6");
    details.push(format!("检测路径：{sm_label}\\DXCache"));

    let Some(ver_num) = to_version_number(&friendly) else {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "已检测到 N 卡，但驱动版本读取失败，暂无法判定 NVPH 结构。",
            "details": details,
            "advice": "请通过 GeForce App 确认驱动版本后重新检测。"
        });
    };

    if ver_num < MIN_DRIVER_VERSION {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("驱动 {friendly} 低于 576.88，旧版驱动的 NVPH 结构不同，拒绝判定。"),
            "details": details,
            "advice": "建议先升级到 576.88 或更新驱动，然后一键清除旧着色器文件并进游戏重新预热。"
        });
    }

    details.push(format!("驱动：{friendly}"));
    let mut nvph_files: Vec<(String, i64)> = Vec::new();
    if let Ok(rd) = std::fs::read_dir(&dx_cache) {
        for entry in rd.flatten() {
            let p = entry.path();
            if p.extension()
                .and_then(|e| e.to_str())
                .map(|e| e.eq_ignore_ascii_case("nvph"))
                .unwrap_or(false)
            {
                let name = entry.file_name().to_string_lossy().into_owned();
                let sz = entry.metadata().map(|m| m.len() as i64).unwrap_or(-1);
                nvph_files.push((name, sz));
            }
        }
    }
    nvph_files.sort_by(|a, b| b.1.cmp(&a.1));

    let any_unread = nvph_files.iter().any(|(_, sz)| *sz < 0);
    if any_unread
        && (ver_num < DRIVER_621_VERSION
            || !nvph_files.iter().any(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
            || nvph_files.iter().filter(|(_, sz)| *sz > 0).count() < 2)
    {
        return json!({
            "level": "NotApplicable",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "部分 NVPH 文件大小读取失败，暂无法确认缓存结构。",
            "details": details,
            "advice": "请退出游戏并检查缓存文件访问权限后重新检测。"
        });
    }

    if nvph_files.is_empty() {
        return json!({
            "level": "Info",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": "DXCache 中未找到 NVPH 文件（尚未预热或刚被清理）。",
            "details": details,
            "advice": "进入游戏完成一次着色器预热后再来检测。"
        });
    }

    for (name, sz) in &nvph_files {
        if *sz < 0 {
            details.push(format!("· {name}：大小读取失败，未用于配对。"));
        } else {
            let mb = (*sz as f64) / (1024.0 * 1024.0);
            details.push(format!("· {name}（{mb:.1} MB，{sz} 字节）"));
        }
    }

    if ver_num >= DRIVER_621_VERSION {
        let primary = nvph_files
            .iter()
            .filter(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
            .count();
        let non_empty = nvph_files.iter().filter(|(_, sz)| *sz > 0).count();
        let normal = primary > 0 && non_empty >= 2;
        details.push("621 及以上：至少一个 ≥256MB（268435456 字节）的 NVPH，另有一个非 0KB 的 NVPH；允许额外中间文件。普通检测不判断 ASD 状态。".to_string());
        return json!({
            "level": if normal { "Normal" } else { "Abnormal" },
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": if normal {
                "着色器缓存合格（≥256MB NVPH + 另一个非空 NVPH）。".to_string()
            } else {
                format!("着色器缓存不合格：需要一个 ≥256MB NVPH 和另一个非空 NVPH；实际 ≥256MB 文件 {primary} 个、非空文件 {non_empty} 个。")
            },
            "details": details,
            "advice": if normal {
                "无需处理；如需判断 ASD 是否激活，请使用手动 ASD 判定。"
            } else {
                "请按需清理缓存并进入游戏重新预热。ASD 状态请使用独立手动判定。"
            }
        });
    }

    let zero_files: Vec<&str> = nvph_files
        .iter()
        .filter(|(_, sz)| *sz == 0)
        .map(|(n, _)| n.as_str())
        .collect();
    let large_files: Vec<i64> = nvph_files
        .iter()
        .filter(|(_, sz)| *sz >= NVPH_MIN_BYTES as i64)
        .map(|(_, sz)| *sz)
        .collect();

    let reason = if !zero_files.is_empty() {
        let sample: Vec<&str> = zero_files.iter().take(3).copied().collect();
        Some(format!(
            "存在 {} 个 0 KB 的损坏 NVPH 文件（{}）",
            zero_files.len(),
            sample.join("、")
        ))
    } else if large_files.len() >= 3 {
        Some(format!(
            "检测到 {} 个 ≥256MB 的 NVPH 缓存文件（正常应为 2 个，且至少一个 >256MB），缓存出现膨胀异常",
            large_files.len()
        ))
    } else if large_files.len() < 2 {
        Some(format!(
            "预期 2 个 ≥256MB 的 NVPH 缓存文件，且至少一个 >256MB，实际只找到 {} 个",
            large_files.len()
        ))
    } else if large_files.iter().all(|&sz| sz == NVPH_MIN_BYTES as i64) {
        Some("旧版驱动不再将两个均恰好 256MB 的 NVPH 文件判为合规".to_string())
    } else {
        None
    };

    if let Some(r) = reason {
        json!({
            "level": "Abnormal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("判定为着色器异常：{r}。"),
            "details": details,
            "advice": "建议：一键清除旧着色器文件，然后进入游戏重新预热着色器。"
        })
    } else {
        json!({
            "level": "Normal",
            "cacheLayout": "Unspecified",
            "isLayoutUncertain": false,
            "systemCache": Value::Null,
            "summary": format!("着色器缓存结构正常（{} 个 ≥256MB 的 NVPH 文件，共 {} 个 NVPH）。", large_files.len(), nvph_files.len()),
            "details": details,
            "advice": "无需处理。若游戏中仍出现着色器异常，可尝试一键清除旧着色器文件后重新预热。"
        })
    }
}

fn diag_level_rank(level: &str) -> i32 {
    match level {
        "Abnormal" | "AbnormalDriverIssue" => 5,
        "Warning" => 4,
        "Info" => 3,
        "NotApplicable" => 2,
        _ => 1,
    }
}

pub fn diagnose_shader(selection: Option<&Value>) -> Value {
    let roots = resolve_game_roots(selection);
    if roots.len() < 2 {
        let pso_paths = find_pso_cache_paths(&roots);
        return diagnose_pso_at(pso_paths.first().map(PathBuf::as_path));
    }
    let mut results = Vec::new();
    for root in &roots {
        let pso = find_pso_cache_paths(std::slice::from_ref(root));
        let r = diagnose_pso_at(pso.first().map(PathBuf::as_path));
        results.push((root.clone(), r));
    }
    let worst = results
        .iter()
        .max_by_key(|(_, r)| {
            diag_level_rank(r.get("level").and_then(Value::as_str).unwrap_or("Normal"))
        })
        .map(|(_, r)| r.clone())
        .unwrap_or_else(|| diagnose_pso_at(None));
    let mut details = Vec::new();
    for (root, r) in &results {
        details.push(format!("安装目录：{}", root.display()));
        if let Some(s) = r.get("summary").and_then(Value::as_str) {
            details.push(s.to_string());
        }
        if let Some(arr) = r.get("details").and_then(Value::as_array) {
            for item in arr {
                if let Some(s) = item.as_str() {
                    details.push(s.to_string());
                }
            }
        }
    }
    json!({
        "level": worst.get("level").cloned().unwrap_or_else(|| json!("Info")),
        "cacheLayout": "Unspecified",
        "isLayoutUncertain": false,
        "systemCache": Value::Null,
        "summary": format!(
            "已检测 {} 个所选安装目录：{}",
            results.len(),
            worst.get("summary").and_then(Value::as_str).unwrap_or("")
        ),
        "details": details,
        "advice": worst.get("advice").cloned().unwrap_or_else(|| json!(""))
    })
}

fn has_any_file(roots: &[PathBuf]) -> Result<bool, String> {
    let mut count = 0usize;
    for root in roots {
        if is_reparse_point(root) {
            return Err(format!("检测到重解析点/符号链接，拒绝核对：{}", root.display()));
        }
        if !root.exists() {
            continue;
        }
        let mut stack = vec![root.clone()];
        while let Some(dir) = stack.pop() {
            count += 1;
            if count > 4096 {
                return Err("缓存空目录核对达到上限。".to_string());
            }
            if is_reparse_point(&dir) {
                return Err(format!("检测到重解析点/符号链接：{}", dir.display()));
            }
            let rd = std::fs::read_dir(&dir).map_err(|e| e.to_string())?;
            for entry in rd.flatten() {
                let p = entry.path();
                if is_reparse_point(&p) {
                    return Err(format!("检测到重解析点/符号链接：{}", p.display()));
                }
                if p.is_dir() {
                    stack.push(p);
                } else {
                    return Ok(true);
                }
            }
        }
    }
    Ok(false)
}

fn manual_asd_session_path() -> PathBuf {
    app_data_root().join("manual_asd_session.json")
}

pub fn start_manual_asd(ctx: &BackendCommandContext, args: &Value) -> Result<Value, String> {
    let selection = args.get("selection");
    let all_installations = selection
        .and_then(|s| s.get("allInstallations"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let shared_confirmed = selection
        .and_then(|s| s.get("sharedCleanupConfirmed"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if selection.is_none() || !all_installations || !shared_confirmed {
        return Err("手动 ASD 判定需要选择全部安装目录并确认系统共享缓存清理。".to_string());
    }
    let (is_nv, friendly, _, _) = detect_nvidia_driver();
    let ver_num = to_version_number(&friendly).unwrap_or(0);
    let roots = resolve_game_roots(selection);
    if !is_nv || ver_num < DRIVER_621_VERSION || roots.is_empty() {
        return Err("手动 ASD 判定仅适用于已确认的 NVIDIA 621 及以上驱动和全部已识别安装目录。".to_string());
    }
    if is_delta_game_running() {
        return Err("请完全退出游戏后再开始清理与判定。".to_string());
    }
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    let d3ds = PathBuf::from(&local).join("D3DSCache");
    let pso_paths = find_pso_cache_paths(&roots);
    let id = uuid::Uuid::new_v4().simple().to_string();
    let started_utc = utc_now_iso();
    let owner = std::env::var("USERNAME").unwrap_or_else(|_| "system".to_string());

    let mut session = json!({
        "schema": 1,
        "id": id,
        "owner": owner,
        "driverKey": friendly,
        "selection": selection.cloned().unwrap_or_else(|| json!({})),
        "systemRoot": d3ds.to_string_lossy(),
        "startedUtc": started_utc,
        "cleanedUtc": Value::Null,
        "checkedUtc": Value::Null,
        "stage": "Cleaning",
        "message": "正在清理 PSOCache 和 D3DSCache；尚未允许预热判定。",
        "matchedFile": "",
        "matchedBytes": 0
    });
    let _ = atomic_write(&manual_asd_session_path(), &session.to_string());

    ctx.report_progress("正在清理游戏 PSOCache 与系统 D3DSCache…", Some(25), "manual-asd");
    let mut deleted = 0i32;
    let mut failed = 0i32;
    let mut links = 0i32;
    let mut freed = 0u64;
    let mut skipped = Vec::new();
    let mut all_targets = pso_paths.clone();
    all_targets.push(d3ds.clone());
    for target in &all_targets {
        if ctx.is_cancelled() {
            session["stage"] = json!("Interrupted");
            session["message"] = json!("本次判定已取消。");
            let _ = atomic_write(&manual_asd_session_path(), &session.to_string());
            return Err("手动 ASD 清理已取消。".to_string());
        }
        clean_dir_contents(
            target,
            &mut deleted,
            &mut failed,
            &mut links,
            &mut freed,
            &mut skipped,
        );
    }
    if failed > 0 || links > 0 {
        let msg = format!(
            "缓存清理未完整完成，未进入预热判定（失败 {failed} 项，跳过链接 {links} 项）。{}",
            skipped.iter().take(8).cloned().collect::<Vec<_>>().join("；")
        );
        session["stage"] = json!("Interrupted");
        session["message"] = json!(format!("本次判定未开始：{msg}"));
        let _ = atomic_write(&manual_asd_session_path(), &session.to_string());
        return Err(msg);
    }
    if is_delta_game_running() {
        let msg = "清理期间游戏已启动，请退出游戏后重新开始。".to_string();
        session["stage"] = json!("Interrupted");
        session["message"] = json!(format!("本次判定未开始：{msg}"));
        let _ = atomic_write(&manual_asd_session_path(), &session.to_string());
        return Err(msg);
    }
    if has_any_file(&all_targets)? {
        let msg = "清理后仍有缓存文件或已重新生成，未进入预热判定，请关闭其他图形应用后重试。".to_string();
        session["stage"] = json!("Interrupted");
        session["message"] = json!(format!("本次判定未开始：{msg}"));
        let _ = atomic_write(&manual_asd_session_path(), &session.to_string());
        return Err(msg);
    }

    session["stage"] = json!("Warmup");
    session["cleanedUtc"] = json!(utc_now_iso());
    session["message"] = json!("第 2 步：缓存已清理。请进入三角洲完成着色器预热，然后返回点击“预热完成”。");
    let _ = atomic_write(&manual_asd_session_path(), &session.to_string());
    Ok(session)
}

// ---------------- Game Recording Modification ----------------

fn game_mod_data_root() -> PathBuf {
    app_data_root().join("GameModifications")
}

fn sha256_hex_bytes(data: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(data);
    let digest = h.finalize();
    let mut s = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write;
        let _ = write!(&mut s, "{b:02x}");
    }
    s
}

#[repr(C)]
struct ByHandleFileInformation {
    dw_file_attributes: u32,
    ft_creation_low: u32,
    ft_creation_high: u32,
    ft_last_access_low: u32,
    ft_last_access_high: u32,
    ft_last_write_low: u32,
    ft_last_write_high: u32,
    dw_volume_serial_number: u32,
    n_file_size_high: u32,
    n_file_size_low: u32,
    n_number_of_links: u32,
    n_file_index_high: u32,
    n_file_index_low: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetFileInformationByHandle(
        file: *mut std::ffi::c_void,
        info: *mut ByHandleFileInformation,
    ) -> i32;
}

#[derive(Debug, Clone)]
struct RecordingFileProbe {
    identity: String,
    hash: String,
    length: u64,
    executable: bool,
    attributes: u32,
    creation_time: u64,
    write_time: u64,
}

impl RecordingFileProbe {
    fn stamp(&self) -> String {
        format!(
            "{}|{}|{}|{}|{}",
            self.identity, self.length, self.attributes, self.hash, self.write_time
        )
    }
}

fn identity_after_rename(actual: &str, expected: &str, prior: &str) -> bool {
    if actual == expected {
        return true;
    }
    actual.len() == 43
        && expected.len() == 43
        && prior.len() == 43
        && actual.is_ascii()
        && expected.is_ascii()
        && prior.is_ascii()
        && actual[..26] == expected[..26]
        && actual[27..] == prior[27..]
}

fn probe_recording_file(path: &Path) -> Result<RecordingFileProbe, String> {
    use std::os::windows::io::AsRawHandle;
    if is_reparse_point(path) {
        return Err(format!("拒绝处理符号链接或重解析点：{}", path.display()));
    }
    let meta = std::fs::metadata(path).map_err(|e| e.to_string())?;
    if meta.is_dir() {
        return Err(format!("目标是目录而非普通文件：{}", path.display()));
    }
    if meta.len() > 512 * 1024 * 1024 {
        return Err("组件文件大小异常，未操作。".to_string());
    }
    let file = std::fs::File::open(path).map_err(|e| e.to_string())?;
    let mut info: ByHandleFileInformation = unsafe { std::mem::zeroed() };
    if unsafe { GetFileInformationByHandle(file.as_raw_handle() as *mut _, &mut info) } == 0 {
        return Err("无法读取 NTFS 文件身份信息。".to_string());
    }
    if info.n_number_of_links != 1 {
        return Err(format!("不操作具有硬链接的文件：{}", path.display()));
    }
    drop(file);
    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
    let executable = if bytes.len() >= 64 && bytes[0] == b'M' && bytes[1] == b'Z' {
        let pe_off = u32::from_le_bytes([bytes[0x3C], bytes[0x3D], bytes[0x3E], bytes[0x3F]]) as usize;
        pe_off >= 64 && pe_off + 4 <= bytes.len() && &bytes[pe_off..pe_off + 4] == b"PE\0\0"
    } else {
        false
    };
    let hash = sha256_hex_bytes(&bytes).to_ascii_uppercase();
    let identity = format!(
        "{:08X}-{:08X}-{:08X}-{:08X}{:08X}",
        info.dw_volume_serial_number,
        info.n_file_index_high,
        info.n_file_index_low,
        info.ft_creation_high,
        info.ft_creation_low
    );
    let creation_time = ((info.ft_creation_high as u64) << 32) | (info.ft_creation_low as u64);
    let write_time = ((info.ft_last_write_high as u64) << 32) | (info.ft_last_write_low as u64);
    Ok(RecordingFileProbe {
        identity,
        hash,
        length: meta.len(),
        executable,
        attributes: info.dw_file_attributes,
        creation_time,
        write_time,
    })
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RecordingJournal {
    #[serde(default = "default_journal_ver")]
    version: i32,
    #[serde(default)]
    installation_root: String,
    #[serde(default)]
    component_id: String,
    #[serde(default)]
    token: String,
    #[serde(default)]
    original_identity: String,
    #[serde(default)]
    original_hash: String,
    #[serde(default)]
    original_length: u64,
    #[serde(default)]
    original_attributes: u32,
    #[serde(default)]
    placeholder_identity: String,
    #[serde(default)]
    backup_identity: String,
    #[serde(default)]
    restore_identity: String,
    #[serde(default)]
    original_creation_time: u64,
    #[serde(default)]
    original_write_time: u64,
}

fn default_journal_ver() -> i32 {
    2
}

fn recording_record_path(target: &Path) -> PathBuf {
    let key = target.to_string_lossy().trim_end_matches(['\\', '/']).to_uppercase();
    let hash = sha256_hex_bytes(key.as_bytes());
    game_mod_data_root().join(format!("{hash}.json"))
}

fn recording_backup_path(token: &str) -> PathBuf {
    game_mod_data_root()
        .join("backups")
        .join(token)
        .join("original.bak")
}

fn recording_write_blocker() -> Option<String> {
    if let Some(proc_name) =
        is_process_running_any(&[GAME_EXE_NAME, "icreateDF.exe", "recorder.exe"])
    {
        return Some(format!(
            "请先完全退出三角洲及录制组件（{proc_name}），再进行替换或恢复。"
        ));
    }
    None
}

fn inspect_recording_item(
    root: &Path,
    comp_id: &str,
    comp_title: &str,
    comp_rel: &str,
    blocker: Option<&str>,
) -> Value {
    let target = root.join(comp_rel);
    let record_path = recording_record_path(&target);
    let has_record = record_path.is_file();
    let target_probe = if target.is_file() {
        probe_recording_file(&target).ok()
    } else {
        None
    };

    let mut apply = false;
    let mut restore = false;
    let mut archive_record = false;
    let mut managed = false;
    let mut review = false;
    let mut state: String;
    let mut detail: String;
    let mut rec_hash = String::new();
    let mut saved_stamp = String::new();

    if !has_record {
        apply = matches!(&target_probe, Some(p) if p.executable);
        if apply {
            state = "原文件 · 未替换".to_string();
            detail = format!(
                "可将原件备份到软件数据目录后替换为只读空文件；对应录制功能将无法启动。\n备份目录：{}",
                game_mod_data_root().join("backups").display()
            );
        } else if target_probe.is_none() {
            state = "未安装此组件".to_string();
            detail = "此安装没有该文件，无需替换。".to_string();
        } else {
            state = "文件异常 · 非本工具管理".to_string();
            detail = "没有本工具的可信恢复记录；请用启动器修复游戏，不接管已有空文件。".to_string();
            review = true;
        }
    } else {
        match std::fs::read(&record_path)
            .map_err(|e| e.to_string())
            .and_then(|bytes| {
                rec_hash = sha256_hex_bytes(&bytes).to_ascii_uppercase();
                serde_json::from_slice::<RecordingJournal>(&bytes).map_err(|e| e.to_string())
            }) {
            Ok(j) => {
                let bak_path = if j.version == 1 {
                    PathBuf::from(format!("{}.deltanfd-{}.bak", target.display(), j.token))
                } else {
                    recording_backup_path(&j.token)
                };
                let saved_probe = if bak_path.is_file() {
                    probe_recording_file(&bak_path).ok()
                } else {
                    None
                };
                if let Some(ref sp) = saved_probe {
                    saved_stamp = sp.stamp();
                }
                let expected_saved_id = if j.version == 1 {
                    j.original_identity.as_str()
                } else {
                    j.backup_identity.as_str()
                };
                let saved_valid = matches!(
                    &saved_probe,
                    Some(sp)
                        if sp.executable
                            && sp.hash.eq_ignore_ascii_case(&j.original_hash)
                            && sp.length == j.original_length
                            && (expected_saved_id.is_empty() || sp.identity == expected_saved_id)
                );
                let target_is_placeholder = matches!(
                    &target_probe,
                    Some(tp)
                        if tp.length == 0
                            && (j.placeholder_identity.is_empty()
                                || identity_after_rename(
                                    &tp.identity,
                                    &j.placeholder_identity,
                                    &j.original_identity
                                ))
                );
                let target_is_readonly =
                    matches!(&target_probe, Some(tp) if (tp.attributes & 1) != 0);
                let target_is_orig_bytes = matches!(
                    &target_probe,
                    Some(tp)
                        if tp.executable
                            && tp.hash.eq_ignore_ascii_case(&j.original_hash)
                            && tp.length == j.original_length
                );
                let target_is_orig = target_is_orig_bytes
                    && matches!(
                        &target_probe,
                        Some(tp)
                            if tp.identity == j.original_identity
                                || (!j.restore_identity.is_empty()
                                    && identity_after_rename(
                                        &tp.identity,
                                        &j.restore_identity,
                                        &j.placeholder_identity
                                    ))
                    );

                if saved_valid && (target_probe.is_none() || target_is_placeholder) {
                    managed = target_is_placeholder && target_is_readonly;
                    restore = true;
                    state = if managed {
                        "已替换 · 只读空文件".to_string()
                    } else {
                        "替换/恢复中断 · 可恢复".to_string()
                    };
                    detail = format!(
                        "{}{}\n{}",
                        if j.version == 1 {
                            "旧版同目录备份（恢复后再次替换会使用软件备份目录）："
                        } else {
                            "软件目录中的原件备份："
                        },
                        bak_path.display(),
                        if managed {
                            "恢复原文件后可重新使用录制功能。"
                        } else {
                            "原件完整，点击恢复原文件完成恢复。"
                        }
                    );
                    review = !managed;
                } else if target_is_orig && (saved_probe.is_none() || (j.version == 2 && saved_valid)) {
                    restore = true;
                    review = true;
                    state = "原件在位 · 待清理恢复记录".to_string();
                    detail = "原件未改变；点击恢复原文件清理本工具留下的空文件和记录。".to_string();
                } else {
                    review = true;
                    state = "文件或备份已变化 · 需核对".to_string();
                    detail = format!(
                        "目标文件或备份与恢复记录不符，不覆盖未知文件。\n备份：{}\n记录：{}",
                        bak_path.display(),
                        record_path.display()
                    );
                    if saved_probe.is_none() && target_is_orig_bytes {
                        archive_record = true;
                        state = "原件内容已核对 · 旧记录待归档".to_string();
                        detail = format!(
                            "当前文件的内容哈希和长度与记录中的原件一致，但文件身份已变化，旧备份已缺失。点击“核对处理”可归档旧记录，保留当前文件，然后重新备份并替换。\n旧记录：{}",
                            record_path.display()
                        );
                    }
                }
            }
            Err(e) => {
                review = true;
                state = "无法核对".to_string();
                detail = format!("恢复记录损坏：{e}");
            }
        }
    }

    let target_stamp = target_probe
        .as_ref()
        .map(RecordingFileProbe::stamp)
        .unwrap_or_default();
    let fp_input = format!(
        "{}|{}|{}|{}|{}",
        root.to_string_lossy().to_uppercase(),
        comp_id,
        rec_hash,
        target_stamp,
        saved_stamp
    );
    let fingerprint = sha256_hex_bytes(fp_input.as_bytes());
    if let Some(b) = blocker {
        detail.push('\n');
        detail.push_str(b);
    }

    json!({
        "installationRoot": root.to_string_lossy(),
        "componentId": comp_id,
        "title": comp_title,
        "filePath": target.to_string_lossy(),
        "state": state,
        "detail": detail,
        "fingerprint": fingerprint,
        "canApply": apply && blocker.is_none(),
        "canRestore": restore && blocker.is_none(),
        "canArchiveRecord": archive_record && blocker.is_none(),
        "hasRecord": has_record,
        "isManaged": managed,
        "needsReview": review
    })
}

pub fn get_game_recording_status(selection: Option<&Value>) -> Value {
    let data_root = game_mod_data_root();
    let record_files: Vec<PathBuf> = if data_root.is_dir() {
        std::fs::read_dir(&data_root)
            .ok()
            .into_iter()
            .flatten()
            .flatten()
            .map(|e| e.path())
            .filter(|p| {
                p.extension()
                    .and_then(|e| e.to_str())
                    .map(|e| e.eq_ignore_ascii_case("json"))
                    .unwrap_or(false)
            })
            .collect()
    } else {
        Vec::new()
    };
    let blocker = recording_write_blocker();
    let roots = resolve_game_roots(selection);
    let mut items = Vec::new();
    let mut known_records = HashSet::new();
    for root in &roots {
        for &(cid, title, rel) in RECORDING_COMPONENTS {
            let item = inspect_recording_item(root, cid, title, rel, blocker.as_deref());
            let target = root.join(rel);
            known_records.insert(
                recording_record_path(&target)
                    .to_string_lossy()
                    .to_ascii_lowercase(),
            );
            items.push(item);
        }
    }
    let unmatched = record_files
        .iter()
        .filter(|p| !known_records.contains(&p.to_string_lossy().to_ascii_lowercase()))
        .count();
    let scoped = selection
        .and_then(|s| s.get("allInstallations"))
        .and_then(Value::as_bool)
        == Some(false);
    let complete = unmatched == 0 || scoped;
    let prefix = if unmatched > 0 {
        if scoped {
            format!("另有 {unmatched} 份恢复记录不在本次所选范围内展示，原记录保留。 ")
        } else {
            format!("另有 {unmatched} 份恢复记录未关联当前安装，请在设置中重新登记原游戏目录。 ")
        }
    } else {
        String::new()
    };
    let tail = if let Some(b) = blocker {
        b
    } else if items.is_empty() {
        "未找到三角洲主程序，请先在设置中登记游戏安装目录。".to_string()
    } else {
        "已读取文件和备份的实际状态。".to_string()
    };

    json!({
        "items": items,
        "message": format!("{prefix}{tail}"),
        "complete": complete,
        "unmatchedRecords": unmatched,
        "recordCount": record_files.len(),
        "recoveryReadFailed": false
    })
}

pub fn change_game_recording(args: &Value) -> OperationResult {
    if let Some(b) = recording_write_blocker() {
        return OperationResult::fail(b);
    }
    let restore = args.get("restore").and_then(Value::as_bool).unwrap_or(false);
    let archive = args
        .get("archiveRecord")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if archive && restore {
        return OperationResult::fail("归档旧记录与恢复原文件不能同时执行。");
    }
    let comp_id = args.get("componentId").and_then(Value::as_str).unwrap_or("");
    let Some(&(_, comp_title, comp_rel)) = RECORDING_COMPONENTS.iter().find(|(id, _, _)| *id == comp_id)
    else {
        return OperationResult::fail("未知录制组件，未修改文件。");
    };
    let root_arg = args
        .get("installationRoot")
        .and_then(Value::as_str)
        .unwrap_or("");
    let roots = resolve_game_roots(args.get("selection"));
    let Some(root) = roots.iter().find(|r| {
        r.to_string_lossy()
            .trim_end_matches(['\\', '/'])
            .eq_ignore_ascii_case(root_arg.trim_end_matches(['\\', '/']))
    }) else {
        return OperationResult::fail("安装目录已变更或未登记，请刷新后重试。");
    };

    let current = inspect_recording_item(root, comp_id, comp_title, comp_rel, None);
    let expected_fp = args
        .get("expectedFingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    let actual_fp = current.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if expected_fp.is_empty() || expected_fp != actual_fp {
        return OperationResult::fail("文件或备份已变化，未执行。请刷新状态后重新确认。");
    }

    let target = root.join(comp_rel);
    let record_path = recording_record_path(&target);
    if is_reparse_point(&target) {
        return OperationResult::fail("拒绝操作符号链接或重解析点。");
    }

    if archive {
        if !current.get("canArchiveRecord").and_then(Value::as_bool).unwrap_or(false) {
            return OperationResult::fail(
                current.get("detail").and_then(Value::as_str).unwrap_or("当前状态不可归档旧记录。"),
            );
        }
        let archive_dir = game_mod_data_root().join("archived");
        let _ = std::fs::create_dir_all(&archive_dir);
        let dest = archive_dir.join(format!(
            "{}-{}.json",
            uuid::Uuid::new_v4().simple(),
            record_path.file_name().and_then(|n| n.to_str()).unwrap_or("rec")
        ));
        if let Err(e) = std::fs::rename(&record_path, &dest) {
            return OperationResult::fail(format!("归档旧记录失败：{e}"));
        }
        return OperationResult::ok("已核对当前文件内容并归档旧记录；游戏文件未修改。");
    }

    if restore {
        if !current.get("canRestore").and_then(Value::as_bool).unwrap_or(false) {
            return OperationResult::fail(
                current.get("detail").and_then(Value::as_str).unwrap_or("当前状态不可恢复。"),
            );
        }
        let Ok(raw) = std::fs::read(&record_path) else {
            return OperationResult::fail("无法读取恢复记录。");
        };
        let Ok(journal) = serde_json::from_slice::<RecordingJournal>(&raw) else {
            return OperationResult::fail("恢复记录格式无效。");
        };
        let bak_path = if journal.version == 1 {
            PathBuf::from(format!("{}.deltanfd-{}.bak", target.display(), journal.token))
        } else {
            recording_backup_path(&journal.token)
        };
        if bak_path.is_file() {
            if let Ok(mut perms) = std::fs::metadata(&target).map(|m| m.permissions()) {
                perms.set_readonly(false);
                let _ = std::fs::set_permissions(&target, perms);
            }
            if let Err(e) = std::fs::copy(&bak_path, &target) {
                return OperationResult::fail(format!("恢复原文件失败：{e}"));
            }
            let Ok(after) = probe_recording_file(&target) else {
                return OperationResult::fail("恢复后无法校验原件哈希与 NTFS 身份。");
            };
            if !after.hash.eq_ignore_ascii_case(&journal.original_hash)
                || after.length != journal.original_length
            {
                return OperationResult::fail("恢复后哈希与原件不符，备份保留。");
            }
            let _ = std::fs::remove_file(&bak_path);
            if let Some(p) = bak_path.parent() {
                let _ = std::fs::remove_dir(p);
            }
        }
        let _ = std::fs::remove_file(&record_path);
        return OperationResult::ok("已恢复原文件并核对原件哈希。");
    }

    // Apply: backup original -> create read-only placeholder temp -> probe NTFS identities -> write journal -> swap
    if !current.get("canApply").and_then(Value::as_bool).unwrap_or(false) {
        return OperationResult::fail(
            current.get("detail").and_then(Value::as_str).unwrap_or("当前状态不可替换。"),
        );
    }
    let Ok(orig) = probe_recording_file(&target) else {
        return OperationResult::fail("无法读取目标原文件的 NTFS 身份，拒绝替换。");
    };
    if !orig.executable {
        return OperationResult::fail("目标文件不是有效的可执行原文件，拒绝替换。");
    }
    let token = uuid::Uuid::new_v4().simple().to_string();
    let bak_path = recording_backup_path(&token);
    let temp_placeholder = PathBuf::from(format!("{}.deltanfd-{}.tmp", target.display(), token));
    if let Some(p) = bak_path.parent() {
        if let Err(e) = std::fs::create_dir_all(p) {
            return OperationResult::fail(format!("创建备份目录失败：{e}"));
        }
    }
    if let Err(e) = std::fs::copy(&target, &bak_path) {
        return OperationResult::fail(format!("备份原文件失败：{e}"));
    }
    let Ok(saved) = probe_recording_file(&bak_path) else {
        return OperationResult::fail("备份核对失败，未修改游戏文件。");
    };
    if !saved.hash.eq_ignore_ascii_case(&orig.hash) || saved.length != orig.length {
        return OperationResult::fail("备份哈希与原件不符，未修改游戏文件。");
    }
    if let Err(e) = std::fs::write(&temp_placeholder, b"") {
        let _ = std::fs::remove_file(&bak_path);
        return OperationResult::fail(format!("创建只读占位文件失败：{e}"));
    }
    if let Ok(mut perms) = std::fs::metadata(&temp_placeholder).map(|m| m.permissions()) {
        perms.set_readonly(true);
        let _ = std::fs::set_permissions(&temp_placeholder, perms);
    }
    let Ok(placeholder) = probe_recording_file(&temp_placeholder) else {
        let _ = std::fs::remove_file(&temp_placeholder);
        let _ = std::fs::remove_file(&bak_path);
        return OperationResult::fail("无法核验占位文件 NTFS 身份，未修改游戏文件。");
    };
    let journal = RecordingJournal {
        version: 2,
        installation_root: root.to_string_lossy().into_owned(),
        component_id: comp_id.to_string(),
        token: token.clone(),
        original_identity: orig.identity.clone(),
        original_hash: orig.hash.clone(),
        original_length: orig.length,
        original_attributes: orig.attributes,
        placeholder_identity: placeholder.identity.clone(),
        backup_identity: saved.identity.clone(),
        restore_identity: String::new(),
        original_creation_time: orig.creation_time,
        original_write_time: orig.write_time,
    };
    let Ok(j_text) = serde_json::to_string_pretty(&journal) else {
        return OperationResult::fail("序列化恢复记录失败。");
    };
    if let Err(e) = atomic_write(&record_path, &j_text) {
        let _ = std::fs::remove_file(&temp_placeholder);
        return OperationResult::fail(format!("写入恢复记录失败：{e}"));
    }
    if let Ok(mut perms) = std::fs::metadata(&target).map(|m| m.permissions()) {
        perms.set_readonly(false);
        let _ = std::fs::set_permissions(&target, perms);
    }
    if let Err(e) = std::fs::remove_file(&target) {
        return OperationResult::fail(format!("移除原文件失败（原件备份已保留）：{e}"));
    }
    if let Err(e) = std::fs::rename(&temp_placeholder, &target) {
        return OperationResult::fail(format!("移入只读空文件失败（原件备份已保留）：{e}"));
    }
    OperationResult::ok("已替换为只读空文件；原件及恢复记录已保留。")
}

pub fn restore_all_game_recordings() -> OperationResult {
    let snap = get_game_recording_status(None);
    let items = snap
        .get("items")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let mut restored = 0usize;
    let mut failures = Vec::new();
    for item in items {
        if !item.get("hasRecord").and_then(Value::as_bool).unwrap_or(false) {
            continue;
        }
        let args = json!({
            "installationRoot": item.get("installationRoot").cloned().unwrap_or_default(),
            "componentId": item.get("componentId").cloned().unwrap_or_default(),
            "expectedFingerprint": item.get("fingerprint").cloned().unwrap_or_default(),
            "restore": true
        });
        let r = change_game_recording(&args);
        if r.success {
            restored += 1;
        } else {
            failures.push(r.message);
        }
    }
    if failures.is_empty() {
        OperationResult::ok(if restored == 0 {
            "没有游戏录制组件恢复记录。".to_string()
        } else {
            format!("游戏录制组件的原件恢复及复核完成（共 {restored} 项）。")
        })
    } else {
        OperationResult::fail(format!(
            "仍有录制组件记录需要核对，备份保留：{}",
            failures.join("；")
        ))
    }
}

pub fn count_game_recording_records() -> usize {
    let data_root = game_mod_data_root();
    if !data_root.is_dir() {
        return 0;
    }
    std::fs::read_dir(&data_root)
        .ok()
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| {
            e.path()
                .extension()
                .and_then(|x| x.to_str())
                .map(|x| x.eq_ignore_ascii_case("json"))
                .unwrap_or(false)
        })
        .count()
}

// ---------------- Background Processes Maintenance ----------------

pub fn scan_background_processes() -> Vec<Value> {
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return Vec::new();
    }
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    let mut out = Vec::new();
    let self_pid = std::process::id();
    if unsafe { Process32FirstW(snap, &mut entry) } != 0 {
        loop {
            let pid = entry.th32ProcessID;
            if pid > 4 && pid != self_pid {
                let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
                if !h.is_null() && h != INVALID_HANDLE_VALUE {
                    let mut creation = FILETIME {
                        dwLowDateTime: 0,
                        dwHighDateTime: 0,
                    };
                    let mut z = creation;
                    let mut path_buf = vec![0u16; 2048];
                    let mut path_len = path_buf.len() as u32;
                    let mut mem: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
                    mem.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
                    if unsafe { GetProcessTimes(h, &mut creation, &mut z, &mut z, &mut z) } != 0
                        && unsafe {
                            QueryFullProcessImageNameW(h, 0, path_buf.as_mut_ptr(), &mut path_len)
                        } != 0
                        && unsafe { K32GetProcessMemoryInfo(h, &mut mem, mem.cb) } != 0
                    {
                        let exe = String::from_utf16_lossy(&path_buf[..path_len as usize]);
                        let mem_mb = (mem.WorkingSetSize as f64) / (1024.0 * 1024.0);
                        let raw_ft = ((creation.dwHighDateTime as u64) << 32)
                            | (creation.dwLowDateTime as u64);
                        let ticks = (raw_ft as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS);
                        let name = Path::new(&exe)
                            .file_stem()
                            .and_then(|s| s.to_str())
                            .unwrap_or("")
                            .to_string();
                        if mem_mb >= 50.0 && !exe.to_ascii_lowercase().starts_with(r"c:\windows\") {
                            out.push(json!({
                                "pid": pid as i32,
                                "startTimeUtcTicks": ticks,
                                "executablePath": exe,
                                "name": name,
                                "memoryMb": (mem_mb * 10.0).round() / 10.0,
                                "category": "background"
                            }));
                        }
                    }
                    unsafe {
                        CloseHandle(h);
                    }
                }
            }
            if unsafe { Process32NextW(snap, &mut entry) } == 0 {
                break;
            }
        }
    }
    unsafe {
        CloseHandle(snap);
    }
    out
}

pub fn apply_process_maintenance(args: &Value, trim: bool) -> Value {
    let mut items = Vec::new();
    let procs = args
        .get("processes")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    for p in procs {
        let pid = p.get("pid").and_then(Value::as_i64).unwrap_or(0) as u32;
        let mem_mb = p.get("memoryMb").and_then(Value::as_f64).unwrap_or(0.0);
        if pid <= 4 || pid == std::process::id() {
            items.push(json!({
                "pid": pid as i32,
                "status": "skipped",
                "message": "受保护或自身进程，已跳过。",
                "memoryMb": 0.0
            }));
            continue;
        }
        let access = if trim {
            PROCESS_QUERY_LIMITED_INFORMATION | 0x0100
        } else {
            PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION
        };
        let h = unsafe { OpenProcess(access, 0, pid) };
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            items.push(json!({
                "pid": pid as i32,
                "status": "skipped",
                "message": "进程已退出或权限不足。",
                "memoryMb": 0.0
            }));
            continue;
        }
        let ok = if trim {
            unsafe { K32EmptyWorkingSet(h) != 0 }
        } else {
            unsafe { TerminateProcess(h, 0) != 0 }
        };
        unsafe {
            CloseHandle(h);
        }
        items.push(json!({
            "pid": pid as i32,
            "status": if ok { "ok" } else { "failed" },
            "message": if ok {
                if trim { "工作集已裁剪。" } else { "进程已结束。" }
            } else {
                "操作失败。"
            },
            "memoryMb": if ok { mem_mb } else { 0.0 }
        }));
    }
    json!({
        "items": items,
        "cancelled": false
    })
}

pub fn clear_pso_cache(ctx: &BackendCommandContext, selection: Option<&Value>) -> OperationResult {
    if is_delta_game_running() {
        return OperationResult::fail("检测到三角洲行动正在运行，请先退出游戏再清理着色器缓存。");
    }
    let roots = resolve_game_roots(selection);
    let pso_paths = find_pso_cache_paths(&roots);
    if pso_paths.is_empty() {
        return OperationResult::ok("已核对 PSOCache 目录（未发现需要清理的旧着色器缓存）。");
    }
    let mut deleted = 0i32;
    let mut failed = 0i32;
    let mut links = 0i32;
    let mut freed = 0u64;
    let mut skipped = Vec::new();
    for pso in &pso_paths {
        if ctx.is_cancelled() {
            return OperationResult::fail("PSOCache 清理已取消。");
        }
        ctx.report_progress(
            format!("正在清理 PSOCache：{}…", pso.display()),
            None,
            "shader-clear",
        );
        clean_dir_contents(
            pso,
            &mut deleted,
            &mut failed,
            &mut links,
            &mut freed,
            &mut skipped,
        );
    }
    let freed_mb = ((freed as f64) / (1024.0 * 1024.0) * 100.0).round() / 100.0;
    if failed > 0 || links > 0 {
        OperationResult::fail(format!(
            "PSOCache 清理部分未完成：删除 {deleted} 个文件（释放 {freed_mb:.2} MB），失败 {failed} 项，跳过链接 {links} 项。"
        ))
    } else {
        OperationResult::ok(format!(
            "PSOCache 清理完成：删除 {deleted} 个文件，释放 {freed_mb:.2} MB。"
        ))
    }
}
