use crate::win_helpers::{
    file_attributes_strict, fixed_drive_roots, full_path_string, is_local_drive, is_safe_directory,
    reg_enum_subkeys, reg_read_string, RegHive,
};
use delta_v1_backend_sdk::app_data_root;
use serde::Deserialize;
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT,
};

pub const GAME_PROCESS_NAME: &str = "DeltaForceClient-Win64-Shipping";
pub const DELTA_ONLY_MESSAGE: &str = "当前已切换为其他自定义目标进程，本项功能仅适用于默认《三角洲行动》。";
pub const MAX_MANUAL_ROOTS: usize = 32;
const MANUAL_MAX_DEPTH: usize = 6;
const MANUAL_MAX_DIRS: usize = 2048;

const KNOWN_ACE_COMPONENT_NAMES: &[&str] = &[
    "ACE-BASE.sys",
    "ACE-BOOT.sys",
    "ACE-GAME.sys",
    "ACE-SSC-DRV64.sys",
    "ACE-BASE.dll",
    "ACE-Service64.exe",
    "ACE-Service32.exe",
    "ACE-Setup64.exe",
    "ACE-Setup32.exe",
    "ACE-Tray.exe",
];

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct AppSettingsPartial {
    #[serde(default, alias = "customGameModeEnabled")]
    pub custom_game_mode_enabled: Option<bool>,
    #[serde(default, alias = "gameTargetMode")]
    pub game_target_mode: Option<String>,
    #[serde(default, alias = "gameRootOverride")]
    pub game_root_override: Option<String>,
    #[serde(default, alias = "gameInstallRoots")]
    pub game_install_roots: Option<Vec<String>>,
    #[serde(default, alias = "aceGameSearchRoots")]
    pub ace_game_search_roots: Option<Vec<String>>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GameInstallationSelection {
    #[serde(default)]
    pub inventory_id: String,
    #[serde(default)]
    pub roots: Vec<String>,
    #[serde(default)]
    pub all_installations: bool,
    #[serde(default)]
    pub shared_cleanup_confirmed: bool,
}

#[derive(Debug, Clone)]
pub struct ResolvedScope {
    pub roots: Vec<String>,
    pub inventory: Vec<String>,
    pub all_installations: bool,
    pub allows_shared: bool,
}

pub fn parse_settings_bytes(bytes: &[u8]) -> AppSettingsPartial {
    let Ok(val) = serde_json::from_slice::<Value>(delta_v1_backend_sdk::strip_utf8_bom_bytes(bytes)) else {
        return AppSettingsPartial::default();
    };
    let Some(obj) = val.as_object() else {
        return AppSettingsPartial::default();
    };
    let read_vec = |k1: &str, k2: &str| {
        obj.get(k1)
            .or_else(|| obj.get(k2))
            .and_then(Value::as_array)
            .map(|a| {
                a.iter()
                    .filter_map(Value::as_str)
                    .map(String::from)
                    .collect()
            })
    };
    AppSettingsPartial {
        custom_game_mode_enabled: obj
            .get("CustomGameModeEnabled")
            .or_else(|| obj.get("customGameModeEnabled"))
            .and_then(Value::as_bool),
        game_target_mode: obj
            .get("GameTargetMode")
            .or_else(|| obj.get("gameTargetMode"))
            .and_then(Value::as_str)
            .map(String::from),
        game_root_override: obj
            .get("GameRootOverride")
            .or_else(|| obj.get("gameRootOverride"))
            .and_then(Value::as_str)
            .map(String::from),
        game_install_roots: read_vec("GameInstallRoots", "gameInstallRoots"),
        ace_game_search_roots: read_vec("AceGameSearchRoots", "aceGameSearchRoots"),
    }
}

pub fn read_settings() -> AppSettingsPartial {
    let path = app_data_root().join("settings.json");
    let Ok(bytes) = std::fs::read(&path) else {
        return AppSettingsPartial::default();
    };
    parse_settings_bytes(&bytes)
}

pub fn is_custom_target(settings: &AppSettingsPartial) -> bool {
    if let Some(enabled) = settings.custom_game_mode_enabled {
        return enabled;
    }
    settings
        .game_target_mode
        .as_deref()
        .is_some_and(|m| m.eq_ignore_ascii_case("Custom"))
}

pub fn parse_selection(args: &Value) -> Result<Option<GameInstallationSelection>, String> {
    let Some(sel) = args.get("selection") else {
        return Ok(None);
    };
    if sel.is_null() {
        return Ok(None);
    }
    serde_json::from_value::<GameInstallationSelection>(sel.clone())
        .map(Some)
        .map_err(|e| format!("安装目录选择参数无效：{e}"))
}

#[cfg_attr(not(test), allow(dead_code))]
pub fn allows_shared_cleanup(selection: Option<&GameInstallationSelection>) -> bool {
    match selection {
        None => false,
        Some(sel) => sel.all_installations && sel.shared_cleanup_confirmed,
    }
}

pub fn trim_trailing_sep(p: &str) -> String {
    let s = p.trim().trim_matches('"');
    let trimmed = s.trim_end_matches(['\\', '/']);
    if trimmed.len() == 2 && trimmed.ends_with(':') {
        format!("{trimmed}\\")
    } else {
        trimmed.to_string()
    }
}

pub fn is_local_absolute_path(path: &str) -> bool {
    let s = path.trim();
    if s.is_empty()
        || s.len() > 1024
        || s.starts_with(r"\\")
        || s.starts_with("//")
        || s.contains('\0')
    {
        return false;
    }
    let b = s.as_bytes();
    if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || (b[2] != b'\\' && b[2] != b'/')
    {
        return false;
    }
    // Reject additional colons (e.g. NTFS alternate data streams)
    !s[2..].contains(':')
}

pub fn normalize_local_root(path: &str) -> Result<String, String> {
    let trimmed = path.trim();
    if !is_local_absolute_path(trimmed) {
        return Err("安装目录必须是已识别的本地绝对路径，不允许 UNC 或相对路径。".to_string());
    }
    let full = full_path_string(Path::new(trimmed));
    if !is_local_absolute_path(&full) {
        return Err("安装目录规范化后不是有效的本地路径。".to_string());
    }
    Ok(trim_trailing_sep(&full))
}

fn looks_like_game_payload(path: &Path) -> bool {
    if !path.is_dir() {
        return false;
    }
    path.join("Binaries")
        .join("Win64")
        .join(format!("{GAME_PROCESS_NAME}.exe"))
        .is_file()
        || path.join("Content").join("Paks").is_dir()
}

pub fn payload_key(root: &str) -> String {
    let norm = normalize_local_root(root).unwrap_or_else(|_| trim_trailing_sep(root));
    let nested = Path::new(&norm).join("DeltaForce");
    if looks_like_game_payload(&nested) {
        nested.to_string_lossy().into_owned()
    } else {
        norm
    }
}

pub fn try_get_valid_game_root(candidate: &str) -> Option<String> {
    let norm = normalize_local_root(candidate).ok()?;
    let path = Path::new(&norm);
    if !path.is_dir() {
        return None;
    }
    if looks_like_game_payload(path) || looks_like_game_payload(&path.join("DeltaForce")) {
        return Some(norm);
    }
    None
}

/// Normalizes discovered game installation roots identically to `GameInstallationScope.NormalizeInventory`.
pub fn normalize_inventory(roots: &[String]) -> Vec<String> {
    let mut distinct: Vec<String> = Vec::new();
    let mut seen = HashSet::<String>::new();
    for r in roots {
        if let Ok(norm) = normalize_local_root(r) {
            if seen.insert(norm.to_ascii_lowercase()) {
                distinct.push(norm);
            }
        }
    }
    let mut by_payload: HashMap<String, Vec<String>> = HashMap::new();
    for r in distinct {
        let key = payload_key(&r).to_ascii_lowercase();
        by_payload.entry(key).or_default().push(r);
    }
    let mut out: Vec<String> = by_payload
        .into_values()
        .map(|mut group| {
            group.sort_by(|a, b| {
                a.len()
                    .cmp(&b.len())
                    .then_with(|| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()))
            });
            group.into_iter().next().unwrap()
        })
        .collect();
    out.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
    out
}

/// Matches `GameInstallationScope.InventoryId` (`SHA256_UPPER(join("\n", upper(known)))`).
pub fn compute_inventory_id(known: &[String]) -> String {
    let normalized = normalize_inventory(known);
    let joined = normalized
        .iter()
        .map(|p| p.to_uppercase())
        .collect::<Vec<_>>()
        .join("\n");
    let digest = Sha256::digest(joined.as_bytes());
    let mut hex = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut hex, "{b:02X}");
    }
    hex
}

pub fn find_all_game_roots(settings: &AppSettingsPartial) -> Vec<String> {
    let mut roots: Vec<String> = Vec::new();
    let mut add = |cand: &str| {
        if let Some(norm) = try_get_valid_game_root(cand) {
            if !roots.iter().any(|r| r.eq_ignore_ascii_case(&norm)) {
                roots.push(norm);
            }
        }
    };

    if let Some(ref reg) = settings.game_install_roots {
        for r in reg {
            add(r);
        }
    }
    if let Some(ref ov) = settings.game_root_override {
        add(ov);
    }

    // WeGame registry
    let base = r"SOFTWARE\WOW6432Node\Tencent\WeGame\Games";
    for sub in reg_enum_subkeys(RegHive::Hklm, base) {
        if let Some(loc) =
            reg_read_string(RegHive::Hklm, &format!("{base}\\{sub}"), "InstallLocation")
        {
            if loc.to_ascii_lowercase().contains("deltaforce") || loc.contains("三角洲") {
                add(&loc);
            }
        }
    }

    // Fixed drive WeGameApps\rail_apps\DeltaForce*
    for drive in fixed_drive_roots() {
        for lib in [
            drive.join("WeGameApps"),
            drive.join("Program Files (x86)").join("WeGameApps"),
            drive.join("Games").join("WeGameApps"),
        ] {
            let rail = lib.join("rail_apps");
            if let Ok(rd) = std::fs::read_dir(&rail) {
                for entry in rd.flatten() {
                    let name = entry.file_name().to_string_lossy().into_owned();
                    if name.to_ascii_lowercase().starts_with("deltaforce") {
                        add(&entry.path().to_string_lossy());
                    }
                }
            }
        }
    }

    normalize_inventory(&roots)
}

/// Validates and resolves `GameInstallationSelection` against discovered inventory (matching
/// `GameInstallationScope.Enter`). Rejects UNC/arbitrary roots, validates `inventoryId` when
/// provided, and returns an empty `roots` Vec (NEVER all installs!) when
/// `all_installations == false && roots.is_empty()`.
pub fn resolve_scope_against_inventory(
    known: Vec<String>,
    selection: Option<&GameInstallationSelection>,
    require_choice: bool,
) -> Result<ResolvedScope, String> {
    let known = normalize_inventory(&known);
    let expected_id = compute_inventory_id(&known);

    let Some(sel) = selection else {
        if require_choice && known.len() > 1 {
            return Err(
                "识别到多个三角洲安装目录，请先选择一个目录或全部目录，再执行操作。".to_string(),
            );
        }
        return Ok(ResolvedScope {
            roots: known.clone(),
            inventory: known,
            all_installations: true,
            allows_shared: true,
        });
    };

    if sel.roots.len() > 64 {
        return Err("安装目录选择数量超出上限，未执行操作。".to_string());
    }
    if !sel.inventory_id.trim().is_empty()
        && !sel.inventory_id.trim().eq_ignore_ascii_case(&expected_id)
    {
        return Err("安装目录清单已变化，请重新选择操作目录。".to_string());
    }
    if !sel.all_installations && sel.shared_cleanup_confirmed {
        return Err("操作目录选择无效，单目录选择不能确认共享清理。".to_string());
    }

    let mut requested: Vec<String> = Vec::new();
    let mut seen = HashSet::<String>::new();
    for raw in &sel.roots {
        let norm = normalize_local_root(raw)?;
        if !seen.insert(norm.to_ascii_lowercase()) {
            return Err("安装目录选择包含重复路径，未执行操作。".to_string());
        }
        if !known.iter().any(|k| k.eq_ignore_ascii_case(&norm)) {
            return Err(format!(
                "所选目录不在已识别的本地三角洲安装清单中，已拒绝操作：{raw}"
            ));
        }
        requested.push(norm);
    }

    if !sel.all_installations {
        // Explicit subset selection: if `roots` is empty, return empty Vec (NEVER fall back to all installs!).
        if require_choice && requested.len() != 1 {
            return Err("操作目录选择无效，请重新选择一个目录或全部目录。".to_string());
        }
        return Ok(ResolvedScope {
            roots: requested,
            inventory: known,
            all_installations: false,
            allows_shared: false,
        });
    }

    if !sel.inventory_id.trim().is_empty() && requested.len() != known.len() {
        return Err("安装目录清单与全部目录选择不一致，请重新选择操作目录。".to_string());
    }
    let effective_roots = if requested.is_empty() {
        known.clone()
    } else {
        requested
    };
    Ok(ResolvedScope {
        roots: effective_roots,
        inventory: known,
        all_installations: true,
        allows_shared: sel.shared_cleanup_confirmed,
    })
}

pub fn resolve_scope(
    settings: &AppSettingsPartial,
    selection: Option<&GameInstallationSelection>,
    require_choice: bool,
) -> Result<ResolvedScope, String> {
    let known = find_all_game_roots(settings);
    resolve_scope_against_inventory(known, selection, require_choice)
}

pub fn find_game_ace_directories(roots: &[String]) -> Vec<String> {
    let mut dirs: Vec<String> = Vec::new();
    for root in roots {
        for cand in [
            Path::new(root)
                .join("DeltaForce")
                .join("Binaries")
                .join("Win64")
                .join("AntiCheatExpert"),
            Path::new(root)
                .join("Binaries")
                .join("Win64")
                .join("AntiCheatExpert"),
        ] {
            let s = cand.to_string_lossy().into_owned();
            if !dirs.iter().any(|d| d.eq_ignore_ascii_case(&s)) {
                dirs.push(s);
            }
        }
    }
    dirs
}

pub fn ace_system_install_dir() -> PathBuf {
    let pf = std::env::var("ProgramFiles").unwrap_or_else(|_| r"C:\Program Files".to_string());
    PathBuf::from(pf).join("AntiCheatExpert")
}

pub fn is_allowed_ace_dir(path: &Path) -> bool {
    let s = path.to_string_lossy();
    if !is_local_absolute_path(&s) {
        return false;
    }
    path.file_name()
        .and_then(|n| n.to_str())
        .is_some_and(|n| n.eq_ignore_ascii_case("AntiCheatExpert"))
}

pub fn is_forbidden_system_or_container_root(normalized: &str) -> bool {
    let trimmed = normalized.trim_end_matches('\\');
    // Drive root like "C:" (from "C:\")
    if trimmed.len() == 2 && trimmed.ends_with(':') {
        return true;
    }
    if Path::new(trimmed)
        .file_name()
        .and_then(|s| s.to_str())
        .is_some_and(|n| n.eq_ignore_ascii_case("AntiCheatExpert"))
    {
        return true;
    }
    let sys_vars = [
        "SystemRoot",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "ProgramData",
        "USERPROFILE",
        "LOCALAPPDATA",
        "APPDATA",
    ];
    for var in sys_vars {
        if let Ok(val) = std::env::var(var) {
            let v = val.trim().trim_end_matches('\\');
            if v.is_empty() {
                continue;
            }
            if trimmed.eq_ignore_ascii_case(v) {
                return true;
            }
            if var == "SystemRoot" {
                let prefix = format!("{v}\\");
                if trimmed.len() > prefix.len()
                    && trimmed
                        .get(..prefix.len())
                        .is_some_and(|p| p.eq_ignore_ascii_case(&prefix))
                {
                    return true;
                }
            }
        }
    }
    false
}

/// Validates a manual ACE game search root (matching `AceManualGameInspection.ValidateRoot`).
pub fn validate_manual_ace_root(raw: &str) -> Result<String, String> {
    let norm = normalize_local_root(raw).map_err(|_| "请选择本地游戏安装目录。".to_string())?;
    if is_forbidden_system_or_container_root(&norm) {
        return Err("请选择具体游戏的安装目录，不能选择磁盘根目录、系统目录或 AntiCheatExpert 目录。".to_string());
    }
    let p = Path::new(&norm);
    if !is_local_drive(p) {
        return Err("仅支持本地磁盘上的游戏目录，不检索网络映射盘。".to_string());
    }
    if !is_safe_directory(p) {
        return Err("目录不存在、不可访问或含有链接，请选择实际游戏目录。".to_string());
    }
    Ok(norm)
}

fn is_known_ace_binary_name(name: &str, in_ace_folder: bool) -> bool {
    let low = name.to_ascii_lowercase();
    if low.starts_with("ace-core") && low.ends_with(".sys") {
        return true;
    }
    if KNOWN_ACE_COMPONENT_NAMES
        .iter()
        .any(|k| k.eq_ignore_ascii_case(name))
    {
        return true;
    }
    if in_ace_folder
        && low.starts_with("ace")
        && (low.ends_with(".exe") || low.ends_with(".dll") || low.ends_with(".sys"))
    {
        return true;
    }
    false
}

fn dir_contains_ace_binary(
    dir: &Path,
    in_ace_folder: bool,
    notes: &mut Vec<String>,
) -> Result<bool, String> {
    let rd = std::fs::read_dir(dir).map_err(|e| format!("读取目录失败（{}）：{e}", dir.display()))?;
    let mut checked = 0usize;
    for entry_res in rd {
        let entry = entry_res.map_err(|e| format!("枚举目录项失败（{}）：{e}", dir.display()))?;
        let fname = entry.file_name().to_string_lossy().into_owned();
        if !fname.to_ascii_lowercase().starts_with("ace") {
            continue;
        }
        checked += 1;
        if checked > 256 {
            notes.push(format!("ACE 组件目录条目超过识别上限：{}", dir.display()));
            break;
        }
        let ep = entry.path();
        let Ok(attrs) = file_attributes_strict(&ep) else {
            continue;
        };
        if (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0 {
            continue;
        }
        if is_known_ace_binary_name(&fname, in_ace_folder) {
            return Ok(true);
        }
    }
    Ok(false)
}

/// Bounded depth-6 BFS for manual ACE game search roots (matching `AceManualGameInspection.FindAceDirectories`).
/// Verifies non-empty real `ACE*.{exe,dll,sys}` binaries (empty folders never count!).
pub fn find_ace_dirs_under_root_bfs<F>(
    root: &Path,
    mut check_blocked: F,
    notes: &mut Vec<String>,
    total_deadline: Instant,
) -> Result<Vec<String>, String>
where
    F: FnMut() -> Result<bool, String>,
{
    let mut found: Vec<String> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    let mut queue: VecDeque<(PathBuf, usize)> = VecDeque::new();
    queue.push_back((root.to_path_buf(), 0));
    let local_start = Instant::now();
    let mut entries = 0usize;

    while let Some((dir, depth)) = queue.pop_front() {
        if check_blocked()? {
            return Err("__BLOCKED__".to_string());
        }
        entries += 1;
        if entries > MANUAL_MAX_DIRS
            || local_start.elapsed() >= Duration::from_secs(3)
            || Instant::now() >= total_deadline
        {
            notes.push(format!(
                "手动目录检索达到数量或时间上限，结果可能不完整：{}",
                root.display()
            ));
            break;
        }
        if !is_safe_directory(&dir) {
            notes.push(format!("手动检索跳过链接或不可访问目录：{}", dir.display()));
            continue;
        }
        let is_ace_folder = dir
            .file_name()
            .and_then(|s| s.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("AntiCheatExpert"));
        match dir_contains_ace_binary(&dir, is_ace_folder, notes) {
            Ok(true) => {
                let s = trim_trailing_sep(&full_path_string(&dir));
                if seen.insert(s.to_ascii_lowercase()) {
                    found.push(s);
                }
            }
            Ok(false) => {}
            Err(e) => {
                notes.push(format!("手动目录检索不完整（{}）：{e}", dir.display()));
                continue;
            }
        }
        if is_ace_folder {
            continue;
        }
        let rd = match std::fs::read_dir(&dir) {
            Ok(r) => r,
            Err(e) => {
                notes.push(format!("手动目录检索不完整（{}）：{e}", dir.display()));
                continue;
            }
        };
        for entry_res in rd {
            if check_blocked()? {
                return Err("__BLOCKED__".to_string());
            }
            entries += 1;
            if entries > MANUAL_MAX_DIRS
                || local_start.elapsed() >= Duration::from_secs(3)
                || Instant::now() >= total_deadline
            {
                notes.push(format!(
                    "手动目录检索达到数量或时间上限，结果可能不完整：{}",
                    root.display()
                ));
                found.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
                return Ok(found);
            }
            let Ok(entry) = entry_res else {
                notes.push(format!("手动目录读取项失败：{}", dir.display()));
                continue;
            };
            let child = entry.path();
            let Ok(attrs) = file_attributes_strict(&child) else {
                continue;
            };
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0 {
                continue;
            }
            let name = entry.file_name().to_string_lossy().into_owned();
            if name.eq_ignore_ascii_case("Content")
                || name.eq_ignore_ascii_case("Saved")
                || name.eq_ignore_ascii_case(".git")
                || name.eq_ignore_ascii_case("node_modules")
            {
                continue;
            }
            if depth >= MANUAL_MAX_DEPTH {
                notes.push(format!(
                    "手动目录检索达到 {MANUAL_MAX_DEPTH} 层上限，部分位置未读取：{}",
                    root.display()
                ));
                break;
            }
            if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || !is_safe_directory(&child) {
                notes.push(format!("手动检索跳过链接或不可访问目录：{}", child.display()));
                continue;
            }
            queue.push_back((child, depth + 1));
        }
    }

    found.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
    Ok(found)
}

/// Probes a discovered Delta Force installation root for non-empty `AntiCheatExpert` folders
/// (matching `AceGameDiscovery.FindAceDirectories`).
pub fn find_ace_dirs_for_delta_root<F>(
    root: &Path,
    mut check_blocked: F,
    notes: &mut Vec<String>,
) -> Result<Vec<String>, String>
where
    F: FnMut() -> Result<bool, String>,
{
    let mut found: Vec<String> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    if !is_safe_directory(root) {
        return Ok(found);
    }

    let probe = |parent: &Path,
                     check_blocked: &mut F,
                     notes: &mut Vec<String>,
                     found: &mut Vec<String>,
                     seen: &mut HashSet<String>|
     -> Result<(), String> {
        for rel in [
            "AntiCheatExpert",
            r"Binaries\Win64\AntiCheatExpert",
            r"Binaries\Win32\AntiCheatExpert",
        ] {
            if check_blocked()? {
                return Err("__BLOCKED__".to_string());
            }
            let cand = parent.join(rel);
            if !is_safe_directory(&cand) {
                continue;
            }
            match dir_contains_ace_binary(&cand, true, notes) {
                Ok(true) => {
                    let s = trim_trailing_sep(&full_path_string(&cand));
                    if seen.insert(s.to_ascii_lowercase()) {
                        found.push(s);
                    }
                }
                Ok(false) => {}
                Err(e) => notes.push(e),
            }
        }
        Ok(())
    };

    probe(root, &mut check_blocked, notes, &mut found, &mut seen)?;

    if let Ok(rd) = std::fs::read_dir(root) {
        let mut children = 0usize;
        for entry_res in rd {
            if check_blocked()? {
                return Err("__BLOCKED__".to_string());
            }
            let Ok(entry) = entry_res else {
                continue;
            };
            let child = entry.path();
            let Ok(attrs) = file_attributes_strict(&child) else {
                continue;
            };
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0 || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
            {
                continue;
            }
            children += 1;
            if children > 128 {
                notes.push(format!("游戏子目录超过识别上限：{}", root.display()));
                break;
            }
            let name = entry.file_name().to_string_lossy().into_owned();
            if name.eq_ignore_ascii_case("Content")
                || name.eq_ignore_ascii_case("Saved")
                || name.eq_ignore_ascii_case("steamapps")
                || name.eq_ignore_ascii_case("common")
                || name.eq_ignore_ascii_case("rail_apps")
            {
                continue;
            }
            if is_safe_directory(&child) {
                probe(&child, &mut check_blocked, notes, &mut found, &mut seen)?;
            }
        }
    }

    found.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
    Ok(found)
}

#[cfg(test)]
mod tests {
    use super::*;
    use uuid::Uuid;

    #[test]
    fn shared_cleanup_requires_explicit_selection() {
        assert!(!allows_shared_cleanup(None));
        let sel_partial = GameInstallationSelection {
            inventory_id: "abc".into(),
            roots: vec![r"D:\DeltaForce".into()],
            all_installations: false,
            shared_cleanup_confirmed: true,
        };
        assert!(!allows_shared_cleanup(Some(&sel_partial)));
        let sel_unconfirmed = GameInstallationSelection {
            all_installations: true,
            shared_cleanup_confirmed: false,
            ..sel_partial.clone()
        };
        assert!(!allows_shared_cleanup(Some(&sel_unconfirmed)));
        let sel_ok = GameInstallationSelection {
            all_installations: true,
            shared_cleanup_confirmed: true,
            ..sel_partial
        };
        assert!(allows_shared_cleanup(Some(&sel_ok)));
    }

    #[test]
    fn settings_parser_handles_both_pascal_and_camel_case() {
        let camel = br#"{"customGameModeEnabled":true,"gameRootOverride":"D:\\Delta","aceGameSearchRoots":["E:\\GameA"]}"#;
        let parsed = parse_settings_bytes(camel);
        assert_eq!(parsed.custom_game_mode_enabled, Some(true));
        assert_eq!(parsed.game_root_override.as_deref(), Some(r"D:\Delta"));
        assert_eq!(parsed.ace_game_search_roots, Some(vec![r"E:\GameA".to_string()]));

        let pascal = br#"{"CustomGameModeEnabled":false,"GameInstallRoots":["D:\\DF1"]}"#;
        let parsed2 = parse_settings_bytes(pascal);
        assert_eq!(parsed2.custom_game_mode_enabled, Some(false));
        assert_eq!(parsed2.game_install_roots, Some(vec![r"D:\DF1".to_string()]));

        // UTF-8 BOM must be stripped cleanly
        let mut bom = vec![0xEF, 0xBB, 0xBF];
        bom.extend_from_slice(br#"{"CustomGameModeEnabled":true,"GameRootOverride":"F:\\Delta"}"#);
        let parsed3 = parse_settings_bytes(&bom);
        assert_eq!(parsed3.custom_game_mode_enabled, Some(true));
        assert_eq!(parsed3.game_root_override.as_deref(), Some(r"F:\Delta"));
    }

    #[test]
    fn scope_rejects_unc_arbitrary_roots_and_empty_subset_returns_empty() {
        let known = vec![r"D:\Games\DF1".to_string(), r"E:\Games\DF2".to_string()];
        let inv_id = compute_inventory_id(&known);

        // all_installations == false && roots.is_empty() -> returns empty Vec (NOT all installs!)
        let empty_subset = GameInstallationSelection {
            inventory_id: inv_id.clone(),
            roots: vec![],
            all_installations: false,
            shared_cleanup_confirmed: false,
        };
        let resolved = resolve_scope_against_inventory(known.clone(), Some(&empty_subset), false).unwrap();
        assert!(resolved.roots.is_empty());
        assert!(!resolved.allows_shared);

        // UNC root rejected
        let unc = GameInstallationSelection {
            inventory_id: inv_id.clone(),
            roots: vec![r"\\server\share\DF".to_string()],
            all_installations: false,
            shared_cleanup_confirmed: false,
        };
        assert!(resolve_scope_against_inventory(known.clone(), Some(&unc), false).is_err());

        // Arbitrary unverified root rejected
        let arbitrary = GameInstallationSelection {
            inventory_id: inv_id.clone(),
            roots: vec![r"C:\Temp\Evil".to_string()],
            all_installations: false,
            shared_cleanup_confirmed: false,
        };
        assert!(resolve_scope_against_inventory(known.clone(), Some(&arbitrary), false).is_err());

        // Wrong inventoryId rejected
        let wrong_inv = GameInstallationSelection {
            inventory_id: "0".repeat(64),
            roots: vec![r"D:\Games\DF1".to_string()],
            all_installations: false,
            shared_cleanup_confirmed: false,
        };
        assert!(resolve_scope_against_inventory(known.clone(), Some(&wrong_inv), false).is_err());

        // Multi-install with None + require_choice == true rejected
        assert!(resolve_scope_against_inventory(known, None, true).is_err());
    }

    #[test]
    fn bfs_finds_nested_ace_binary_and_ignores_empty_folder() {
        let root = std::env::temp_dir().join(format!("dnfd-ace-bfs-{}", Uuid::new_v4().simple()));
        let empty_ace = root.join("GameEmpty").join("AntiCheatExpert");
        let deep_ace = root
            .join("Client")
            .join("Binaries")
            .join("Win32")
            .join("AntiCheatExpert");
        std::fs::create_dir_all(&empty_ace).unwrap();
        std::fs::create_dir_all(&deep_ace).unwrap();
        std::fs::write(deep_ace.join("ACE-BASE.dll"), b"stub").unwrap();

        let mut notes = Vec::new();
        let found = find_ace_dirs_under_root_bfs(
            &root,
            || Ok(false),
            &mut notes,
            Instant::now() + Duration::from_secs(5),
        )
        .unwrap();
        assert_eq!(found.len(), 1);
        assert!(found[0].to_ascii_lowercase().ends_with(r"\client\binaries\win32\anticheatexpert"));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn forbidden_system_root_check_handles_multibyte_utf8_without_panic() {
        assert!(!is_forbidden_system_or_container_root(r"C:\中中中中\game"));
        assert!(!is_forbidden_system_or_container_root(r"D:\游戏目录\三角洲行动"));
    }
}
