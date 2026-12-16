use crate::win_helpers::{
    fixed_drive_roots, is_safe_directory, reg_enum_subkeys, reg_read_string, RegHive,
};
use delta_v1_backend_sdk::app_data_root;
use serde::Deserialize;
use serde_json::Value;
use std::path::{Path, PathBuf};

pub const GAME_PROCESS_NAME: &str = "DeltaForceClient-Win64-Shipping";
pub const DELTA_ONLY_MESSAGE: &str = "当前已切换为其他自定义目标进程，本项功能仅适用于默认《三角洲行动》。";

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct AppSettingsPartial {
    #[serde(default)]
    pub custom_game_mode_enabled: Option<bool>,
    #[serde(default)]
    pub game_target_mode: Option<String>,
    #[serde(default)]
    pub game_root_override: Option<String>,
    #[serde(default)]
    pub game_install_roots: Option<Vec<String>>,
    #[serde(default)]
    pub ace_game_search_roots: Option<Vec<String>>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GameInstallationSelection {
    #[serde(default)]
    pub _inventory_id: String,
    #[serde(default)]
    pub roots: Vec<String>,
    #[serde(default)]
    pub all_installations: bool,
    #[serde(default)]
    pub shared_cleanup_confirmed: bool,
}

pub fn read_settings() -> AppSettingsPartial {
    let path = app_data_root().join("settings.json");
    let Ok(bytes) = std::fs::read(&path) else {
        return AppSettingsPartial::default();
    };
    // Support both PascalCase and camelCase settings.json
    if let Ok(parsed) = serde_json::from_slice::<AppSettingsPartial>(&bytes) {
        return parsed;
    }
    if let Ok(val) = serde_json::from_slice::<Value>(&bytes) {
        let mut s = AppSettingsPartial::default();
        if let Some(obj) = val.as_object() {
            s.custom_game_mode_enabled = obj
                .get("CustomGameModeEnabled")
                .or_else(|| obj.get("customGameModeEnabled"))
                .and_then(Value::as_bool);
            s.game_target_mode = obj
                .get("GameTargetMode")
                .or_else(|| obj.get("gameTargetMode"))
                .and_then(Value::as_str)
                .map(String::from);
            s.game_root_override = obj
                .get("GameRootOverride")
                .or_else(|| obj.get("gameRootOverride"))
                .and_then(Value::as_str)
                .map(String::from);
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
            s.game_install_roots = read_vec("GameInstallRoots", "gameInstallRoots");
            s.ace_game_search_roots = read_vec("AceGameSearchRoots", "aceGameSearchRoots");
        }
        return s;
    }
    AppSettingsPartial::default()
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

pub fn parse_selection(args: &Value) -> Option<GameInstallationSelection> {
    let sel = args.get("selection")?;
    if sel.is_null() {
        return None;
    }
    serde_json::from_value::<GameInstallationSelection>(sel.clone()).ok()
}

pub fn allows_shared_cleanup(selection: Option<&GameInstallationSelection>) -> bool {
    match selection {
        None => true,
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

pub fn try_get_valid_game_root(candidate: &str) -> Option<String> {
    let trimmed = trim_trailing_sep(candidate);
    if trimmed.is_empty() {
        return None;
    }
    let path = Path::new(&trimmed);
    if !path.is_dir() {
        return None;
    }
    if looks_like_game_payload(path) || looks_like_game_payload(&path.join("DeltaForce")) {
        return Some(trimmed);
    }
    None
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
        if let Some(loc) = reg_read_string(RegHive::Hklm, &format!("{base}\\{sub}"), "InstallLocation")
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

    roots
}

pub fn scoped_game_roots(
    settings: &AppSettingsPartial,
    selection: Option<&GameInstallationSelection>,
) -> Vec<String> {
    if let Some(sel) = selection {
        if !sel.all_installations && !sel.roots.is_empty() {
            let mut out = Vec::new();
            for r in &sel.roots {
                if let Some(norm) = try_get_valid_game_root(r) {
                    if !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&norm)) {
                        out.push(norm);
                    }
                }
            }
            return out;
        }
    }
    find_all_game_roots(settings)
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
    if !path.is_absolute() {
        return false;
    }
    path.file_name()
        .and_then(|n| n.to_str())
        .is_some_and(|n| n.eq_ignore_ascii_case("AntiCheatExpert"))
}

pub fn find_ace_dirs_under_root(root: &Path) -> Vec<String> {
    let mut found = Vec::new();
    if !is_safe_directory(root) {
        return found;
    }
    for rel in [
        r"DeltaForce\Binaries\Win64\AntiCheatExpert",
        r"Binaries\Win64\AntiCheatExpert",
        r"AntiCheatExpert",
        r"Game\AntiCheatExpert",
        r"Engine\Binaries\Win64\AntiCheatExpert",
    ] {
        let p = root.join(rel);
        if p.is_dir() && is_safe_directory(&p) {
            let s = p.to_string_lossy().into_owned();
            if !found.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
                found.push(s);
            }
        }
    }
    found
}
