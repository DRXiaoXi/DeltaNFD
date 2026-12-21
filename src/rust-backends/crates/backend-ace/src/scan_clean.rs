use crate::locator::{
    ace_system_install_dir, find_ace_dirs_for_delta_root, find_ace_dirs_under_root_bfs,
    find_game_ace_directories, is_allowed_ace_dir, is_custom_target, is_local_absolute_path,
    parse_selection, payload_key, read_settings, resolve_scope, trim_trailing_sep,
    try_get_valid_game_root, validate_manual_ace_root, DELTA_ONLY_MESSAGE, GAME_PROCESS_NAME,
    MAX_MANUAL_ROOTS,
};
use crate::win_helpers::{
    dir_size_mb, ensure_no_reparse_in_chain, expand_env_vars, file_attributes,
    file_attributes_strict, full_path_string, is_elevated, is_process_running, is_reparse_point,
    is_safe_directory, list_processes_by_name, reg_delete_tree, reg_delete_tree_verified,
    reg_enum_subkeys, reg_key_exists, reg_key_exists_strict, reg_read_dword, reg_read_string,
    run_hidden_command, schedule_delete_on_reboot, terminate_process, utc_filename_stamp,
    utc_iso8601_now, validate_directory_chain_strict, RegHive,
};
use delta_v1_backend_sdk::{
    app_data_root, BackendCommandContext, BackendResult, BackendResultItem, OperationResult,
};
use serde::Serialize;
use serde_json::json;
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT,
};

const ACE_SERVICES: &[&str] = &[
    "ACE-BASE",
    "ACE-GAME",
    "ACE-BOOT",
    "ACE-CORE",
    "ACE-SSC-DRV64",
    "ACE-ADVT",
];

const ACE_PROCESSES: &[&str] = &[
    "ACE-Tray",
    "ACE-Service64",
    "ACE-Service32",
    "ACE-Setup64",
    "ACE-Setup32",
];

const BLOCKING_PROCESSES: &[&str] = &["sguard64", "sguard32", GAME_PROCESS_NAME];

const UNINSTALL_KEY_PATH: &str =
    r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{141E7813-148F-4451-A632-2DA347859F5D}";

const TAKEOVER_SDDL: &str =
    "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)";

const NOT_ELEVATED_MESSAGE: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

const REG_SHARED_ROOTS: &[(RegHive, &str)] = &[
    (RegHive::Hklm, r"SOFTWARE\AppDataLow"),
    (RegHive::Hku, r".DEFAULT\SOFTWARE\AppDataLow"),
];

const REG_PARENTS: &[&str] = &["", "Software", r"Software\Tencent"];

/// Exact registry value names authorized to prove ACE installation ownership (depth 0 only;
/// matches `AceCleanupEnvironment.HasAceRegistryOwnership` / `AceReadEnvironment.cs`).
const ACE_OWNERSHIP_VALUE_NAMES: &[&str] = &[
    "InstallLocation",
    "InstallPath",
    "InstallDir",
    "BasePath",
];

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceServiceInfo {
    pub name: String,
    pub exists: bool,
    pub start_mode: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AcePathInfo {
    pub name: String,
    pub path: String,
    pub exists: bool,
    pub size_mb: f64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceScanResult {
    pub blocked_by_game: bool,
    pub running_processes: Vec<String>,
    pub blocking_processes: Vec<String>,
    pub services: Vec<AceServiceInfo>,
    pub paths: Vec<AcePathInfo>,
    pub registry_keys: Vec<String>,
    pub can_clean: bool,
    pub anything_found: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[allow(dead_code)]
pub enum AceCoreCheckLevel {
    None,
    Normal,
    Abnormal,
    Failed,
    Blocked,
    NeedsReview,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceGameInstallation {
    pub name: String,
    pub install_directory: String,
    pub source: String,
    pub ace_directories: Vec<String>,
    pub manually_associated: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceCoreCheckResult {
    pub level: AceCoreCheckLevel,
    pub sys_count: usize,
    pub files: Vec<String>,
    pub summary: String,
    pub advice: String,
    pub games: Vec<AceGameInstallation>,
    pub associations: Vec<serde_json::Value>,
    pub notes: Vec<String>,
    pub manually_associated_game_count: usize,
    pub has_excess_core_files: bool,
    pub installation_scope_limited: bool,
    pub ace_directory_count: usize,
    pub core_inventory_complete: bool,
    pub disk_scan: Option<serde_json::Value>,
}

fn is_ace_reg_leaf(name: &str) -> bool {
    name.eq_ignore_ascii_case("AntiCheatExpert")
        || name.eq_ignore_ascii_case("ACE")
        || name.to_ascii_lowercase().starts_with("ace-")
}

fn is_candidate_shared_reg_path(hive: RegHive, path: &str) -> bool {
    if path.contains(['"', '\r', '\n', '\0']) {
        return false;
    }
    for &(root_hive, root_path) in REG_SHARED_ROOTS {
        if root_hive != hive {
            continue;
        }
        for parent in REG_PARENTS {
            let prefix = if parent.is_empty() {
                format!("{root_path}\\")
            } else {
                format!("{root_path}\\{parent}\\")
            };
            if path.len() > prefix.len()
                && path
                    .get(..prefix.len())
                    .is_some_and(|p| p.eq_ignore_ascii_case(&prefix))
            {
                if let Some(leaf) = path.get(prefix.len()..) {
                    if !leaf.contains('\\') && is_ace_reg_leaf(leaf) {
                        return true;
                    }
                }
            }
        }
    }
    false
}

fn shared_registry_candidates(hive: RegHive, root: &str) -> Vec<String> {
    let mut out = Vec::new();
    for parent in REG_PARENTS {
        let base = if parent.is_empty() {
            root.to_string()
        } else {
            format!("{root}\\{parent}")
        };
        for child in reg_enum_subkeys(hive, &base) {
            if is_ace_reg_leaf(&child) {
                let full = format!("{base}\\{child}");
                if is_candidate_shared_reg_path(hive, &full)
                    && !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&full))
                {
                    out.push(full);
                }
            }
        }
    }
    out
}

fn matches_ace_install_root(raw_value: &str, allowed_roots: &[String]) -> bool {
    let trimmed = raw_value.trim();
    if trimmed.is_empty() || trimmed.contains(['"', '\r', '\n', '\0']) {
        return false;
    }
    let expanded = expand_env_vars(trimmed);
    if !is_local_absolute_path(&expanded) {
        return false;
    }
    let actual = trim_trailing_sep(&full_path_string(Path::new(&expanded)));
    allowed_roots.iter().any(|root| {
        if !is_local_absolute_path(root) {
            return false;
        }
        let norm_root = trim_trailing_sep(&full_path_string(Path::new(root)));
        is_allowed_ace_dir(Path::new(&norm_root)) && actual.eq_ignore_ascii_case(&norm_root)
    })
}

/// Strict ACE registry ownership check (matching `AceCleanupEnvironment.HasAceRegistryOwnership`):
/// - Key must be in the restricted shared AppDataLow candidate whitelist.
/// - ONLY checks the 4 known install-path value names (`InstallLocation`, `InstallPath`,
///   `InstallDir`, `BasePath`) directly on the candidate key (depth 0 — NO recursive subkey walk!).
fn has_ace_registry_ownership(hive: RegHive, path: &str, allowed_roots: &[String]) -> bool {
    if !is_candidate_shared_reg_path(hive, path) {
        return false;
    }
    for &value_name in ACE_OWNERSHIP_VALUE_NAMES {
        if let Some(raw) = reg_read_string(hive, path, value_name) {
            if matches_ace_install_root(&raw, allowed_roots) {
                return true;
            }
        }
    }
    false
}

fn blocked_scan() -> AceScanResult {
    AceScanResult {
        blocked_by_game: true,
        running_processes: vec![GAME_PROCESS_NAME.to_string()],
        blocking_processes: vec![GAME_PROCESS_NAME.to_string()],
        services: vec![],
        paths: vec![],
        registry_keys: vec![],
        can_clean: false,
        anything_found: false,
    }
}

fn perform_scan_strict(ctx: &BackendCommandContext) -> Result<AceScanResult, String> {
    let settings = read_settings();
    if is_custom_target(&settings) {
        return Ok(AceScanResult {
            blocked_by_game: false,
            running_processes: vec![],
            blocking_processes: vec![DELTA_ONLY_MESSAGE.to_string()],
            services: vec![],
            paths: vec![],
            registry_keys: vec![],
            can_clean: false,
            anything_found: false,
        });
    }

    // Fail-closed on Toolhelp32 process snapshot errors (NEVER `.unwrap_or(false)`!).
    if is_process_running(GAME_PROCESS_NAME)? {
        return Ok(blocked_scan());
    }

    let mut running = Vec::new();
    let mut blocking = Vec::new();
    for &name in BLOCKING_PROCESSES {
        if is_process_running(name)? {
            running.push(name.to_string());
            blocking.push(name.to_string());
        }
    }
    for &name in ACE_PROCESSES {
        if is_process_running(name)? {
            running.push(name.to_string());
        }
    }

    let services: Vec<AceServiceInfo> = ACE_SERVICES
        .iter()
        .map(|&name| {
            let subkey = format!(r"SYSTEM\CurrentControlSet\Services\{name}");
            let exists = reg_key_exists(RegHive::Hklm, &subkey);
            let start_mode = if !exists {
                "未安装"
            } else {
                match reg_read_dword(RegHive::Hklm, &subkey, "Start") {
                    Some(0) => "引导启动",
                    Some(1) => "系统启动",
                    Some(2) => "自动",
                    Some(3) => "手动/按需",
                    Some(4) => "已禁用",
                    _ => "存在",
                }
            };
            AceServiceInfo {
                name: name.to_string(),
                exists,
                start_mode: start_mode.to_string(),
            }
        })
        .collect();

    // Re-check before directory traversal (fail-closed)
    if is_process_running(GAME_PROCESS_NAME)? {
        return Ok(blocked_scan());
    }

    let selection = parse_selection(&ctx.args)?;
    let scope = resolve_scope(&settings, selection.as_ref(), false)?;
    let install_dir = ace_system_install_dir();
    let install_str = install_dir.to_string_lossy().into_owned();
    let game_ace_dirs = find_game_ace_directories(&scope.roots);

    let mut paths = Vec::new();
    let mut add_path = |name: &str, p: &str| {
        let pb = Path::new(p);
        let exists = pb.is_dir();
        paths.push(AcePathInfo {
            name: name.to_string(),
            path: p.to_string(),
            exists,
            size_mb: if exists { dir_size_mb(pb) } else { 0.0 },
        });
    };
    add_path("系统安装目录", &install_str);
    for d in &game_ace_dirs {
        add_path("游戏目录 ACE", d);
    }

    let mut allowed_roots = vec![install_str];
    allowed_roots.extend(game_ace_dirs);

    let mut registry_keys = Vec::new();
    if reg_key_exists(RegHive::Hklm, UNINSTALL_KEY_PATH) {
        registry_keys.push(
            r"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{141E7813-...}（卸载项）"
                .to_string(),
        );
    }
    for &(hive, root) in REG_SHARED_ROOTS {
        for cand in shared_registry_candidates(hive, root) {
            let owned = has_ace_registry_ownership(hive, &cand, &allowed_roots);
            let suffix = if owned { "" } else { "（归属未确认，将保留）" };
            registry_keys.push(format!("{}\\{cand}{suffix}", hive.label()));
        }
    }

    let can_clean = blocking.is_empty();
    let anything_found = services.iter().any(|s| s.exists)
        || paths.iter().any(|p| p.exists)
        || !registry_keys.is_empty();

    Ok(AceScanResult {
        blocked_by_game: false,
        running_processes: running,
        blocking_processes: blocking,
        services,
        paths,
        registry_keys,
        can_clean,
        anything_found,
    })
}

pub fn handle_scan(ctx: &BackendCommandContext) -> BackendResult {
    ctx.report_progress("正在扫描 ACE 组件…", None, "scan");
    let scan = match perform_scan_strict(ctx) {
        Ok(s) => s,
        Err(e) => {
            return BackendResult::failed(
                "ace.state-unknown",
                format!("无法确认进程或目录状态，已暂停 ACE 扫描：{e}"),
            );
        }
    };
    let svc_count = scan.services.iter().filter(|s| s.exists).count();
    let path_count = scan.paths.iter().filter(|p| p.exists).count();
    let msg = if scan.blocked_by_game {
        "三角洲进程运行中：已暂停 ACE 检测。".to_string()
    } else if scan.anything_found {
        format!("发现 ACE 组件：服务 {svc_count} 项、目录 {path_count} 项。")
    } else {
        "未发现 ACE 组件。".to_string()
    };
    BackendResult::ok("ace.scan", msg, serde_json::to_value(&scan).ok(), false)
}

pub fn handle_reconcile(ctx: &BackendCommandContext) -> BackendResult {
    ctx.report_progress("正在只读核对 ACE 状态…", None, "reconcile");
    let settings = read_settings();
    let scan = match perform_scan_strict(ctx) {
        Ok(s) => s,
        Err(e) => {
            let summary = format!("无法确认游戏/守卫进程状态，ACE 只读核对未完成：{e}");
            let snapshot = json!({
                "module": "ace",
                "summary": summary,
                "complete": false,
                "items": [],
                "recoveryScopes": [{
                    "id": "none",
                    "description": "ACE 清理无可信备份，无法自动还原",
                    "available": false,
                    "reason": "清理不可逆，设计如此；只能继续核对或保留当前状态。",
                    "affectedCount": 0,
                    "fingerprint": null
                }]
            });
            return BackendResult::ok("ace.reconcile", summary, Some(snapshot), false);
        }
    };
    let mut items = Vec::new();
    for svc in &scan.services {
        items.push(json!({
            "id": svc.name,
            "kind": "service",
            "state": if scan.blocked_by_game {
                "状态未知（游戏运行中，已跳过读取）".to_string()
            } else if svc.exists {
                svc.start_mode.clone()
            } else {
                "未安装".to_string()
            },
            "hasBackup": false,
            "detail": "",
        }));
    }
    for p in &scan.paths {
        items.push(json!({
            "id": p.name,
            "kind": "path",
            "state": if scan.blocked_by_game {
                "状态未知（游戏运行中，已跳过读取）"
            } else if p.exists {
                "存在"
            } else {
                "不存在"
            },
            "hasBackup": false,
            "detail": p.path,
        }));
    }
    let summary_head = if scan.blocked_by_game {
        "三角洲进程运行中：已暂停 ACE 读取，无法确认当前状态。".to_string()
    } else {
        let svc_c = scan.services.iter().filter(|s| s.exists).count();
        let path_c = scan.paths.iter().filter(|p| p.exists).count();
        format!(
            "ACE 组件：服务 {svc_c} 项、目录 {path_c} 项、注册表 {} 项。",
            scan.registry_keys.len()
        )
    };
    let summary = format!(
        "{summary_head}ACE 清理不可逆，本工具不保留原值备份；如已执行清理，请用游戏启动器执行一次「修复」重装干净组件。"
    );
    let complete = !scan.blocked_by_game && !is_custom_target(&settings);
    let snapshot = json!({
        "module": "ace",
        "summary": summary,
        "complete": complete,
        "items": items,
        "recoveryScopes": [{
            "id": "none",
            "description": "ACE 清理无可信备份，无法自动还原",
            "available": false,
            "reason": "清理不可逆，设计如此；只能继续核对或保留当前状态。",
            "affectedCount": 0,
            "fingerprint": null
        }]
    });
    BackendResult::ok("ace.reconcile", summary, Some(snapshot), false)
}

fn is_core_sys_file(path: &Path) -> bool {
    let Some(name) = path.file_name().and_then(|n| n.to_str()) else {
        return false;
    };
    let lower = name.to_ascii_lowercase();
    lower.starts_with("ace-core") && lower.ends_with(".sys")
}

fn blocked_core_result(summary: &str, advice: &str) -> BackendResult {
    let res = AceCoreCheckResult {
        level: AceCoreCheckLevel::Blocked,
        sys_count: 0,
        files: vec![],
        summary: summary.to_string(),
        advice: advice.to_string(),
        games: vec![],
        associations: vec![],
        notes: vec![],
        manually_associated_game_count: 0,
        has_excess_core_files: false,
        installation_scope_limited: false,
        ace_directory_count: 0,
        core_inventory_complete: true,
        disk_scan: None,
    };
    BackendResult::ok(
        "ace.core",
        res.summary.clone(),
        serde_json::to_value(&res).ok(),
        false,
    )
}

fn failed_core_result(err: String) -> BackendResult {
    let res = AceCoreCheckResult {
        level: AceCoreCheckLevel::Failed,
        sys_count: 0,
        files: vec![],
        summary: "ACE 游戏与 CORE 数量检测未完成。".to_string(),
        advice: "请稍后重试，读取失败不代表组件异常。".to_string(),
        games: vec![],
        associations: vec![],
        notes: vec![err],
        manually_associated_game_count: 0,
        has_excess_core_files: false,
        installation_scope_limited: false,
        ace_directory_count: 0,
        core_inventory_complete: false,
        disk_scan: None,
    };
    BackendResult::ok(
        "ace.core",
        res.summary.clone(),
        serde_json::to_value(&res).ok(),
        false,
    )
}

pub fn handle_core_check(ctx: &BackendCommandContext) -> BackendResult {
    ctx.report_progress("正在检测 ACE-CORE 冗余文件…", None, "core");
    let settings = read_settings();
    if is_custom_target(&settings) {
        let res = AceCoreCheckResult {
            level: AceCoreCheckLevel::None,
            sys_count: 0,
            files: vec![],
            summary: DELTA_ONLY_MESSAGE.to_string(),
            advice: String::new(),
            games: vec![],
            associations: vec![],
            notes: vec![],
            manually_associated_game_count: 0,
            has_excess_core_files: false,
            installation_scope_limited: false,
            ace_directory_count: 0,
            core_inventory_complete: true,
            disk_scan: None,
        };
        return BackendResult::ok(
            "ace.core",
            res.summary.clone(),
            serde_json::to_value(&res).ok(),
            false,
        );
    }

    match is_process_running(GAME_PROCESS_NAME) {
        Ok(true) => {
            return blocked_core_result(
                "三角洲进程正在运行——已暂停 ACE 检测，未读取 ACE 安装目录。",
                "请完全退出三角洲后再重新检测；检测与清理会在游戏退出后自动恢复。",
            );
        }
        Err(e) => return failed_core_result(format!("无法确认三角洲运行状态：{e}")),
        Ok(false) => {}
    }

    let selection = match parse_selection(&ctx.args) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed("ace.core", e),
    };
    let scope = match resolve_scope(&settings, selection.as_ref(), false) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed("ace.core", e),
    };

    let root = ace_system_install_dir();
    let mut notes: Vec<String> = Vec::new();
    let mut shared_files: Vec<PathBuf> = Vec::new();
    let mut budget: i32 = 20_000;

    // Distinguish missing root (2/3) from access-denied / reparse point (records note -> incomplete!)
    match validate_directory_chain_strict(&root) {
        Err((ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND, _)) => {}
        Err((_, msg)) => {
            notes.push(format!("组件目录无法读取或包含链接：{}（{msg}）", root.display()));
        }
        Ok(()) => {
            let mut stack = vec![(root.clone(), 0usize)];
            while let Some((dir, depth)) = stack.pop() {
                if budget < 0 {
                    notes.push("达到目录读取上限，部分数量待核对。".to_string());
                    break;
                }
                match is_process_running(GAME_PROCESS_NAME) {
                    Ok(true) => {
                        return blocked_core_result(
                            "三角洲正在运行，已暂停 ACE 游戏与 CORE 数量检测。",
                            "退出游戏后重新检测。",
                        );
                    }
                    Err(e) => return failed_core_result(format!("无法确认三角洲运行状态：{e}")),
                    Ok(false) => {}
                }
                if let Err((_, msg)) = validate_directory_chain_strict(&dir) {
                    notes.push(format!("跳过链接或不可访问目录：{}（{msg}）", dir.display()));
                    continue;
                }
                match std::fs::read_dir(&dir) {
                    Ok(rd) => {
                        for entry_res in rd {
                            budget -= 1;
                            if budget < 0 {
                                notes.push("达到目录读取上限，部分数量待核对。".to_string());
                                break;
                            }
                            let entry = match entry_res {
                                Ok(e) => e,
                                Err(e) => {
                                    notes.push(format!(
                                        "组件目录项读取失败：{}（{e}）",
                                        dir.display()
                                    ));
                                    continue;
                                }
                            };
                            let p = entry.path();
                            let attrs = match file_attributes_strict(&p) {
                                Ok(a) => a,
                                Err(code) => {
                                    notes.push(format!(
                                        "无法读取组件条目属性（Win32 {code}）：{}",
                                        p.display()
                                    ));
                                    continue;
                                }
                            };
                            if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                                notes.push(format!("跳过链接：{}", p.display()));
                                continue;
                            }
                            if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                                if depth >= 16 {
                                    notes.push(format!("目录层级超过读取上限：{}", p.display()));
                                } else {
                                    stack.push((p, depth + 1));
                                }
                            } else if is_core_sys_file(&p) {
                                if !is_safe_directory(&dir) {
                                    notes.push(format!(
                                        "读取期间目录路径发生变化，数量待核对：{}",
                                        dir.display()
                                    ));
                                    break;
                                }
                                shared_files.push(p);
                            }
                        }
                    }
                    Err(e) => notes.push(format!("组件目录读取不完整：{}（{e}）", dir.display())),
                }
            }
        }
    }
    shared_files.sort_by(|a, b| {
        a.to_string_lossy()
            .to_ascii_lowercase()
            .cmp(&b.to_string_lossy().to_ascii_lowercase())
    });

    let core_count_incomplete = !notes.is_empty();
    let limited = !scope.all_installations;

    // Excluded unselected Delta Force payload keys when limited scope is active
    let excluded_payloads: HashSet<String> = if limited {
        scope
            .inventory
            .iter()
            .filter(|inv| !scope.roots.iter().any(|r| r.eq_ignore_ascii_case(inv)))
            .map(|p| payload_key(p).to_ascii_lowercase())
            .collect()
    } else {
        HashSet::new()
    };

    let mut games: Vec<AceGameInstallation> = Vec::new();
    let mut visited_dirs: HashSet<String> = HashSet::new();
    let merge_or_add = |games: &mut Vec<AceGameInstallation>,
                        name: String,
                        install_directory: String,
                        source: String,
                        ace_dirs: Vec<String>,
                        manually_associated: bool| {
        // Merge duplicate games sharing any ACE directory (matching AceCoreOwnershipInspection.cs:77-86)
        if let Some(existing) = games.iter_mut().find(|g| {
            g.ace_directories.iter().any(|ed| {
                ace_dirs
                    .iter()
                    .any(|nd| ed.eq_ignore_ascii_case(nd))
            })
        }) {
            if manually_associated {
                existing.manually_associated = true;
            }
            for d in ace_dirs {
                if !existing
                    .ace_directories
                    .iter()
                    .any(|ed| ed.eq_ignore_ascii_case(&d))
                {
                    existing.ace_directories.push(d);
                }
            }
            return;
        }
        games.push(AceGameInstallation {
            name,
            install_directory,
            source,
            ace_directories: ace_dirs,
            manually_associated,
        });
    };

    // 1. Known Delta Force installations in scope
    for r in &scope.roots {
        if try_get_valid_game_root(r).is_none() {
            continue;
        }
        let key = r.to_ascii_lowercase();
        if !visited_dirs.insert(key) {
            continue;
        }
        let ace_dirs = match find_ace_dirs_for_delta_root(
            Path::new(r),
            || is_process_running(GAME_PROCESS_NAME),
            &mut notes,
        ) {
            Ok(d) => d,
            Err(e) if e == "__BLOCKED__" => {
                return blocked_core_result(
                    "三角洲正在运行，已暂停 ACE 游戏与 CORE 数量检测。",
                    "退出游戏后重新检测。",
                );
            }
            Err(e) => return failed_core_result(format!("无法确认三角洲运行状态：{e}")),
        };
        if ace_dirs.is_empty() {
            notes.push(format!(
                "已识别三角洲目录中未发现可识别的 ACE 组件，未计入 ACE 游戏数：{r}"
            ));
            continue;
        }
        merge_or_add(
            &mut games,
            "三角洲行动".to_string(),
            r.clone(),
            "软件已识别的三角洲".to_string(),
            ace_dirs,
            false,
        );
    }

    // 2. Manual ACE search roots (validated + depth-6 BFS + non-empty binary check)
    if let Some(ref manual_roots) = settings.ace_game_search_roots {
        let manual_deadline = Instant::now() + Duration::from_secs(5);
        for (idx, mr) in manual_roots.iter().enumerate() {
            if idx >= MAX_MANUAL_ROOTS {
                notes.push(format!("手动检索目录超过 {MAX_MANUAL_ROOTS} 个，超出部分未扫描。"));
                break;
            }
            if Instant::now() >= manual_deadline {
                notes.push("手动目录检索达到累计时间预算，部分游戏目录未读全。".to_string());
                break;
            }
            let norm = match validate_manual_ace_root(mr) {
                Ok(n) => n,
                Err(reason) => {
                    notes.push(format!("手动检索目录待核对（{mr}）：{reason}"));
                    continue;
                }
            };
            // Exclude unselected Delta Force roots when limited scope is active
            if limited && excluded_payloads.contains(&payload_key(&norm).to_ascii_lowercase()) {
                continue;
            }
            if let Some(existing) = games
                .iter_mut()
                .find(|g| g.install_directory.eq_ignore_ascii_case(&norm))
            {
                existing.manually_associated = true;
                continue;
            }
            if !visited_dirs.insert(norm.to_ascii_lowercase()) {
                continue;
            }
            let ace_dirs = match find_ace_dirs_under_root_bfs(
                Path::new(&norm),
                || is_process_running(GAME_PROCESS_NAME),
                &mut notes,
                manual_deadline,
            ) {
                Ok(d) => d,
                Err(e) if e == "__BLOCKED__" => {
                    return blocked_core_result(
                        "三角洲正在运行，已暂停 ACE 游戏与 CORE 数量检测。",
                        "退出游戏后重新检测。",
                    );
                }
                Err(e) => return failed_core_result(format!("无法确认三角洲运行状态：{e}")),
            };
            if ace_dirs.is_empty() {
                notes.push(format!(
                    "手动目录未发现可识别的 ACE 组件；可能未安装或超出检索范围，未据此判定异常：{norm}"
                ));
                continue;
            }
            let name = Path::new(&norm)
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("手动添加的游戏")
                .to_string();
            merge_or_add(
                &mut games,
                name,
                norm,
                "手动添加的目录".to_string(),
                ace_dirs,
                true,
            );
        }
    }

    // Final game-running check before publishing inventory (matching AceCoreOwnershipInspection.cs:93)
    match is_process_running(GAME_PROCESS_NAME) {
        Ok(true) => {
            return blocked_core_result(
                "三角洲正在运行，已暂停 ACE 游戏与 CORE 数量检测。",
                "退出游戏后重新检测。",
            );
        }
        Err(e) => return failed_core_result(format!("无法确认三角洲运行状态：{e}")),
        Ok(false) => {}
    }

    let manual_count = games.iter().filter(|g| g.manually_associated).count();
    let sys_count = shared_files.len();
    let excess = !limited && sys_count > games.len();
    let level = if limited {
        AceCoreCheckLevel::NeedsReview
    } else if excess && manual_count > 0 {
        AceCoreCheckLevel::Abnormal
    } else if excess || core_count_incomplete {
        AceCoreCheckLevel::NeedsReview
    } else if sys_count == 0 {
        AceCoreCheckLevel::None
    } else {
        AceCoreCheckLevel::Normal
    };

    let count_summary = format!(
        "检测到 {} 个包含 ACE 组件的游戏安装目录、{sys_count} 个共享 ACE-CORE 驱动文件；已手动关联 {manual_count} 个游戏。",
        games.len()
    );
    let mut detail = if limited {
        "本次只检测所选安装，共享 CORE 数量仅作参考，不与所选游戏数比较，也不据此报冗余。选择全部目录可进行完整数量核对。".to_string()
    } else if level == AceCoreCheckLevel::Abnormal {
        format!(
            "手动关联后 CORE 数量仍偏多（{sys_count} > {}），按本工具计数规则判定异常。",
            games.len()
        )
    } else if excess {
        format!(
            "CORE 数量偏多（{sys_count} > {}），尚未完成有效手动关联，请先添加/关联 ACE 游戏。",
            games.len()
        )
    } else if level == AceCoreCheckLevel::NeedsReview {
        format!(
            "当前已读 CORE 数量未超出已识别游戏数（{sys_count} ≤ {}）；共享 CORE 目录尚未读全，驱动总数待核对。",
            games.len()
        )
    } else if sys_count > 0 {
        "CORE 数量未超过已识别的 ACE 游戏数量，数量核对正常。".to_string()
    } else {
        "未发现共享 ACE-CORE 文件，不代表游戏内没有 ACE。".to_string()
    };
    if level == AceCoreCheckLevel::Abnormal && !notes.is_empty() {
        detail.push_str("部分目录或安装信息仍待核对，请查看明细。");
    }

    let advice = if limited {
        "共享 CORE 无法按安装目录隔离；仅清理所选目录本地 ACE 时保留共享组件，需共享清理时请选择全部目录并再次确认。"
    } else if excess {
        "请确认所有含 ACE 的游戏均已添加/关联，并重新检测。计数提醒不证明多余文件已失效或可删除，目录读取缺口请查看明细。"
    } else if core_count_incomplete {
        "共享 CORE 目录未读全，不能确认驱动总数，请查看读取明细后重试。检测不会自动删除组件。"
    } else {
        "默认检查软件已识别的三角洲及玩家手动添加的游戏目录，并按去重游戏数核对共享 CORE 数量；其他游戏仍需手动添加。检测不会自动删除组件。"
    }
    .to_string();

    let files: Vec<String> = shared_files
        .iter()
        .map(|p| {
            let rel = p.strip_prefix(&root).unwrap_or(p);
            format!("· {}", rel.display())
        })
        .collect();

    let mut distinct_ace_dirs = HashSet::<String>::new();
    for g in &games {
        for d in &g.ace_directories {
            distinct_ace_dirs.insert(d.to_ascii_lowercase());
        }
    }

    // Deduplicate notes preserving order
    let mut seen_notes = HashSet::new();
    let dedup_notes: Vec<String> = notes
        .into_iter()
        .filter(|n| seen_notes.insert(n.clone()))
        .take(32)
        .collect();

    let summary = format!("{count_summary}{detail}");
    let res = AceCoreCheckResult {
        level,
        sys_count,
        files,
        summary: summary.clone(),
        advice,
        games,
        associations: vec![],
        notes: dedup_notes,
        manually_associated_game_count: manual_count,
        has_excess_core_files: excess,
        installation_scope_limited: limited,
        ace_directory_count: distinct_ace_dirs.len(),
        core_inventory_complete: !core_count_incomplete,
        disk_scan: None,
    };
    BackendResult::ok("ace.core", summary, serde_json::to_value(&res).ok(), false)
}

fn guard_check(
    ctx: &BackendCommandContext,
    is_custom: bool,
    stage: &str,
    done: &[BackendResultItem],
) -> Option<BackendResult> {
    if ctx.is_cancelled() {
        let msg = format!("阶段 {stage} 已取消，已完成 {} 项；不表示已还原。", done.len());
        return Some(if done.is_empty() {
            BackendResult::cancelled("ace.cancelled", msg, vec![])
        } else {
            BackendResult::partial("ace.cancelled", msg, done.to_vec(), None, false, true)
        });
    }
    let stop = |code: &str, msg: String| {
        if done.is_empty() {
            BackendResult::failed(code, msg)
        } else {
            BackendResult::partial(code, msg, done.to_vec(), None, false, true)
        }
    };
    if is_custom {
        return Some(stop("ace.custom-target", DELTA_ONLY_MESSAGE.to_string()));
    }
    if !is_elevated() {
        return Some(stop("ace.not-elevated", NOT_ELEVATED_MESSAGE.to_string()));
    }
    let mut active = Vec::new();
    for &b in BLOCKING_PROCESSES {
        match is_process_running(b) {
            Ok(true) => active.push(b),
            Ok(false) => {}
            Err(e) => {
                return Some(stop(
                    "ace.state-unknown",
                    format!(
                        "阶段 {stage} 状态无法确认，未继续清理；已完成 {} 项：{e}",
                        done.len()
                    ),
                ));
            }
        }
    }
    if !active.is_empty() {
        return Some(stop(
            "ace.blocked",
            format!(
                "阶段 {stage} 检测到游戏/守卫（{}），停止后续清理；已完成 {} 项。",
                active.join("、"),
                done.len()
            ),
        ));
    }
    None
}

/// Backs up a shared ACE registry key matching `AceCleanupEnvironment.cs:142` & `AceRegistrySafety.cs:60-111`:
/// - Folder: `<AppDataRoot>\ace-registry-backup\<yyyyMMdd-HHmmss>-<guid>`
/// - Ancestor reparse point checks before `create_dir_all`, after `create_dir_all`, and after `reg export`
/// - Writes `entry.json` with `CreatedUtc` and flushes to disk.
fn backup_registry_key(hive: RegHive, path: &str) -> Result<String, String> {
    if !is_candidate_shared_reg_path(hive, path) {
        return Err("拒绝备份白名单外的共享注册表路径。".to_string());
    }
    let backup_root = app_data_root().join("ace-registry-backup");
    let dir = backup_root.join(format!(
        "{}-{}",
        utc_filename_stamp(),
        Uuid::new_v4().simple()
    ));
    ensure_no_reparse_in_chain(&dir)?;
    std::fs::create_dir_all(&dir).map_err(|e| format!("创建注册表备份目录失败：{e}"))?;
    ensure_no_reparse_in_chain(&dir)?;
    let reg_file = dir.join("registry.reg");
    let full_key = format!("{}\\{path}", hive.full_name());
    let sysdir = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let reg_exe = format!(r"{sysdir}\System32\reg.exe");
    let reg_file_str = reg_file.to_string_lossy().into_owned();
    let (code, _, stderr) = run_hidden_command(
        &reg_exe,
        &["export", &full_key, &reg_file_str, "/y"],
        Duration::from_secs(30),
    );
    if code != 0 {
        return Err(format!("注册表导出失败：{}", stderr.trim()));
    }
    ensure_no_reparse_in_chain(&dir)?;
    let reg_attrs = file_attributes_strict(&reg_file)
        .map_err(|c| format!("无法核验备份文件属性（Win32 {c}）。"))?;
    if (reg_attrs & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0 {
        return Err("备份文件是链接或非普通文件，已拒绝删除原键。".to_string());
    }
    let mut raw = Vec::new();
    std::fs::File::open(&reg_file)
        .and_then(|mut f| f.read_to_end(&mut raw))
        .map_err(|e| format!("读取备份文件失败：{e}"))?;
    if raw.len() < 32 {
        return Err("备份文件为空或不完整。".to_string());
    }
    // Decode UTF-16LE with BOM
    let decoded = if raw.len() >= 2 && raw[0] == 0xFF && raw[1] == 0xFE {
        let u16s: Vec<u16> = raw[2..]
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        String::from_utf16_lossy(&u16s)
    } else {
        String::from_utf8_lossy(&raw).into_owned()
    };
    let mut lines = decoded.lines();
    if lines.next().map(str::trim) != Some("Windows Registry Editor Version 5.00") {
        return Err("备份文件格式无法确认。".to_string());
    }
    let expected_header = format!("[{full_key}]");
    let found = lines
        .take(16)
        .any(|l| l.trim().eq_ignore_ascii_case(&expected_header));
    if !found {
        return Err("备份文件的注册表路径不符。".to_string());
    }
    let digest = Sha256::digest(&raw);
    let mut sha = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut sha, "{b:02x}");
    }
    let evidence = json!({
        "SchemaVersion": 1,
        "Hive": hive.dotnet_name(),
        "Path": path,
        "RegistryView": "Registry64",
        "ExportFile": "registry.reg",
        "Sha256": sha,
        "LengthBytes": raw.len(),
        "CreatedUtc": utc_iso8601_now(),
    });
    let evidence_bytes =
        serde_json::to_vec_pretty(&evidence).map_err(|e| format!("序列化备份证据失败：{e}"))?;
    let mut index = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(dir.join("entry.json"))
        .map_err(|e| format!("创建备份证据文件失败：{e}"))?;
    index
        .write_all(&evidence_bytes)
        .map_err(|e| format!("写入备份证据失败：{e}"))?;
    index
        .sync_all()
        .map_err(|e| format!("刷盘备份证据失败：{e}"))?;
    Ok(format!("注册表备份已核验：{}", dir.display()))
}

enum TreeDeleteOutcome {
    Completed {
        #[allow(dead_code)]
        deleted: usize,
        reboot_pending: usize,
    },
    Interrupted {
        deleted: usize,
        reboot_pending: usize,
        blocked: BackendResult,
    },
}

fn delete_directory_tree_with_guard<F>(root: &Path, mut check_guard: F) -> TreeDeleteOutcome
where
    F: FnMut() -> Option<BackendResult>,
{
    let mut deleted = 0usize;
    let mut reboot_pending = 0usize;
    let mut dirs_postorder: Vec<PathBuf> = Vec::new();
    let mut stack = vec![root.to_path_buf()];

    if let Some(blocked) = check_guard() {
        return TreeDeleteOutcome::Interrupted {
            deleted,
            reboot_pending,
            blocked,
        };
    }

    while let Some(dir) = stack.pop() {
        if let Some(blocked) = check_guard() {
            return TreeDeleteOutcome::Interrupted {
                deleted,
                reboot_pending,
                blocked,
            };
        }
        if !is_safe_directory(&dir) {
            continue;
        }
        dirs_postorder.push(dir.clone());
        let Ok(rd) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in rd.flatten() {
            if let Some(blocked) = check_guard() {
                return TreeDeleteOutcome::Interrupted {
                    deleted,
                    reboot_pending,
                    blocked,
                };
            }
            let p = entry.path();
            let Some(attrs) = file_attributes(&p) else {
                continue;
            };
            if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                continue;
            }
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                stack.push(p);
            } else if std::fs::remove_file(&p).is_ok() {
                deleted += 1;
            } else {
                if let Some(blocked) = check_guard() {
                    return TreeDeleteOutcome::Interrupted {
                        deleted,
                        reboot_pending,
                        blocked,
                    };
                }
                if schedule_delete_on_reboot(&p) {
                    reboot_pending += 1;
                }
            }
        }
    }

    for dir in dirs_postorder.into_iter().rev() {
        if let Some(blocked) = check_guard() {
            return TreeDeleteOutcome::Interrupted {
                deleted,
                reboot_pending,
                blocked,
            };
        }
        if std::fs::remove_dir(&dir).is_err() && dir.exists() {
            if let Some(blocked) = check_guard() {
                return TreeDeleteOutcome::Interrupted {
                    deleted,
                    reboot_pending,
                    blocked,
                };
            }
            let _ = schedule_delete_on_reboot(&dir);
        }
    }
    TreeDeleteOutcome::Completed {
        deleted,
        reboot_pending,
    }
}

/// Recursive local ACE directory cleanup matching `AceLocalFileCleanup.Delete`:
/// - Full ancestor reparse chain check before EVERY directory visit, file deletion, and `remove_dir`.
/// - Immediately aborts on `guard_check` WITHOUT calling `remove_dir` on any directory!
/// - Propagates ALL `read_dir` / `file_attributes_strict` / `remove_file` / `remove_dir` errors!
fn visit_local_dir_strict<G>(
    check_guard: &mut G,
    dir: &Path,
    done: &[BackendResultItem],
    deleted_files: &mut usize,
    problems: &mut Vec<String>,
) -> Result<(), BackendResult>
where
    G: FnMut(&str, &[BackendResultItem]) -> Option<BackendResult>,
{
    if let Some(blocked) = check_guard("local-file", done) {
        return Err(blocked);
    }
    if let Err((_, msg)) = validate_directory_chain_strict(dir) {
        problems.push(msg);
        return Ok(());
    }
    let rd = match std::fs::read_dir(dir) {
        Ok(r) => r,
        Err(e) => {
            problems.push(format!("无法读取本地目录 {}：{e}", dir.display()));
            return Ok(());
        }
    };
    let mut had_child_problem = false;
    for entry_res in rd {
        if let Some(blocked) = check_guard("local-file", done) {
            return Err(blocked);
        }
        let entry = match entry_res {
            Ok(e) => e,
            Err(e) => {
                had_child_problem = true;
                problems.push(format!("枚举本地目录项失败（{}）：{e}", dir.display()));
                continue;
            }
        };
        let ep = entry.path();
        if let Err((_, msg)) = validate_directory_chain_strict(dir) {
            problems.push(msg);
            return Ok(());
        }
        let attrs = match file_attributes_strict(&ep) {
            Ok(a) => a,
            Err(code) => {
                had_child_problem = true;
                problems.push(format!("无法读取本地条目属性（Win32 {code}）：{}", ep.display()));
                continue;
            }
        };
        if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
            had_child_problem = true;
            problems.push(format!("本地目录包含链接/重解析点，已停止条目：{}", ep.display()));
            continue;
        }
        if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
            let before_probs = problems.len();
            visit_local_dir_strict(check_guard, &ep, done, deleted_files, problems)?;
            if problems.len() > before_probs {
                had_child_problem = true;
            }
        } else {
            if let Some(blocked) = check_guard("local-file", done) {
                return Err(blocked);
            }
            if let Err((_, msg)) = validate_directory_chain_strict(dir) {
                problems.push(msg);
                return Ok(());
            }
            match std::fs::remove_file(&ep) {
                Ok(()) => *deleted_files += 1,
                Err(e) => {
                    had_child_problem = true;
                    problems.push(format!("无法删除本地文件 {}：{e}", ep.display()));
                }
            }
        }
    }
    // Re-check guard & ancestor chain BEFORE `remove_dir` (NEVER call remove_dir after abort!)
    if let Some(blocked) = check_guard("local-file", done) {
        return Err(blocked);
    }
    if let Err((_, msg)) = validate_directory_chain_strict(dir) {
        problems.push(msg);
        return Ok(());
    }
    if let Err(e) = std::fs::remove_dir(dir) {
        if !had_child_problem {
            problems.push(format!("无法移除本地目录 {}：{e}", dir.display()));
        }
    }
    Ok(())
}

fn clean_local_only_with_hooks<G, P>(
    game_ace_dirs: &[String],
    mut check_guard: G,
    mut report_progress: P,
) -> BackendResult
where
    G: FnMut(&str, &[BackendResultItem]) -> Option<BackendResult>,
    P: FnMut(String),
{
    let mut done = Vec::new();
    let mut problems = Vec::new();

    // Always run guard_check even when `game_ace_dirs` is empty (cancel, elevation, custom target, game running).
    if let Some(blocked) = check_guard("local-files", &done) {
        return blocked;
    }

    let sys_dir_norm = trim_trailing_sep(&full_path_string(&ace_system_install_dir()));

    for dir_str in game_ace_dirs {
        if let Some(blocked) = check_guard("local-files", &done) {
            return blocked;
        }
        let p = Path::new(dir_str);
        let p_norm = trim_trailing_sep(&full_path_string(p));
        if !is_allowed_ace_dir(p) || p_norm.eq_ignore_ascii_case(&sys_dir_norm) {
            return BackendResult::failed(
                "ace.local-scope",
                "本地 ACE 清理范围无效，未执行共享清理。",
            );
        }
        // Full ancestor chain check: distinguish missing (2/3) from access-denied / reparse!
        match validate_directory_chain_strict(p) {
            Err((ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND, _)) => continue,
            Err((_, msg)) => {
                problems.push(format!("{dir_str}：{msg}"));
                continue;
            }
            Ok(()) => {}
        }
        report_progress(format!("仅清理所选安装内 ACE：{dir_str}"));
        let mut deleted_files = 0usize;
        match visit_local_dir_strict(&mut check_guard, p, &done, &mut deleted_files, &mut problems) {
            Ok(()) => {
                if deleted_files > 0 {
                    done.push(BackendResultItem {
                        id: dir_str.clone(),
                        status: "ok".to_string(),
                        message: format!("已删除 {deleted_files} 个本地 ACE 文件"),
                    });
                }
            }
            Err(mut interrupted) => {
                if deleted_files > 0 {
                    done.push(BackendResultItem {
                        id: dir_str.clone(),
                        status: "ok".to_string(),
                        message: format!("已删除 {deleted_files} 个本地 ACE 文件"),
                    });
                    interrupted.items = done;
                    if interrupted.status != "partial" {
                        interrupted.status = "partial".to_string();
                        interrupted.requires_review = true;
                    }
                }
                return interrupted;
            }
        }
    }

    let suffix = if problems.is_empty() {
        "本地文件清理完成或原本不存在。".to_string()
    } else {
        format!(
            "部分文件未完成：{}",
            problems.iter().take(8).cloned().collect::<Vec<_>>().join("；")
        )
    };
    let message = format!(
        "仅处理所选目录内的 AntiCheatExpert；共享 ACE 进程、服务、驱动、注册表和系统安装目录保持。未安排重启删除。{suffix}\n请用所选游戏的启动器执行普通修复后再启动游戏。"
    );
    let outcome = OperationResult {
        success: problems.is_empty(),
        is_partial: !problems.is_empty() && !done.is_empty(),
        requires_reboot: false,
        message: message.clone(),
        ..Default::default()
    };
    let data = serde_json::to_value(&outcome).ok();
    if problems.is_empty() {
        BackendResult::ok("ace.local-clean", message, data, false)
    } else if !done.is_empty() {
        BackendResult::partial("ace.local-clean", message, done, data, false, true)
    } else {
        let mut r = BackendResult::failed("ace.local-clean", message);
        r.data = data;
        r
    }
}

fn clean_local_only(
    ctx: &BackendCommandContext,
    is_custom: bool,
    game_ace_dirs: &[String],
) -> BackendResult {
    clean_local_only_with_hooks(
        game_ace_dirs,
        |stage, done| guard_check(ctx, is_custom, stage, done),
        |msg| ctx.report_progress(msg, None, "clean"),
    )
}

pub fn handle_clean(ctx: &BackendCommandContext) -> BackendResult {
    let settings = read_settings();
    let is_custom = is_custom_target(&settings);
    let selection = match parse_selection(&ctx.args) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed("ace.clean", e),
    };
    let scope = match resolve_scope(&settings, selection.as_ref(), true) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed("ace.clean", e),
    };
    let game_ace_dirs = find_game_ace_directories(&scope.roots);

    if !scope.allows_shared {
        return clean_local_only(ctx, is_custom, &game_ace_dirs);
    }

    if is_custom {
        return BackendResult::failed("ace.custom-target", DELTA_ONLY_MESSAGE);
    }
    if !is_elevated() {
        return BackendResult::failed("ace.not-elevated", NOT_ELEVATED_MESSAGE);
    }

    let mut done: Vec<BackendResultItem> = Vec::new();
    let mut problems: Vec<String> = Vec::new();
    let mut preserved: Vec<String> = Vec::new();

    // Stage 1: terminate ACE processes
    if let Some(b) = guard_check(ctx, is_custom, "terminate-processes", &done) {
        return b;
    }
    ctx.report_progress("正在结束 ACE 进程…", None, "clean");
    for &name in ACE_PROCESSES {
        let pids = match list_processes_by_name(name) {
            Ok(p) => p,
            Err(e) => {
                let msg = format!("阶段 terminate:{name} 无法枚举进程状态，已停止后续清理：{e}");
                return if done.is_empty() {
                    BackendResult::failed("ace.state-unknown", msg)
                } else {
                    BackendResult::partial("ace.state-unknown", msg, done, None, false, true)
                };
            }
        };
        for pid in pids {
            if let Some(b) = guard_check(ctx, is_custom, &format!("terminate:{name}"), &done) {
                return b;
            }
            if terminate_process(pid) {
                done.push(BackendResultItem {
                    id: format!("kill:{name}"),
                    status: "ok".to_string(),
                    message: format!("已结束 {name}"),
                });
            }
        }
    }

    // Stage 2: services SDDL takeover -> stop -> delete
    for &svc in ACE_SERVICES {
        if let Some(b) = guard_check(ctx, is_custom, &format!("service:{svc}"), &done) {
            return b;
        }
        ctx.report_progress(format!("正在处理服务 {svc}…"), None, "clean");
        let subkey = format!(r"SYSTEM\CurrentControlSet\Services\{svc}");
        if !reg_key_exists(RegHive::Hklm, &subkey) {
            continue;
        }
        let (sd_code, sd_out, sd_err) = run_hidden_command(
            "sc.exe",
            &["sdset", svc, TAKEOVER_SDDL],
            Duration::from_secs(20),
        );
        if sd_code != 0 {
            let reason = if !sd_err.trim().is_empty() {
                sd_err.lines().next().unwrap_or("").trim()
            } else {
                sd_out.lines().next().unwrap_or("").trim()
            };
            problems.push(format!("{svc} 接管失败（{reason}）"));
        } else {
            done.push(BackendResultItem {
                id: format!("acl:{svc}"),
                status: "ok".to_string(),
                message: format!("服务 {svc} 权限已修改"),
            });
        }
        if let Some(b) = guard_check(ctx, is_custom, &format!("stop-service:{svc}"), &done) {
            return b;
        }
        let _ = run_hidden_command("sc.exe", &["stop", svc], Duration::from_secs(20));

        if let Some(b) = guard_check(ctx, is_custom, &format!("delete-service:{svc}"), &done) {
            return b;
        }
        let (del_code, del_out, del_err) =
            run_hidden_command("sc.exe", &["delete", svc], Duration::from_secs(20));
        if del_code == 0 {
            done.push(BackendResultItem {
                id: format!("service:{svc}"),
                status: "ok".to_string(),
                message: format!("服务 {svc} 已删除"),
            });
        } else {
            let reason = if !del_err.trim().is_empty() {
                del_err.lines().next().unwrap_or("").trim()
            } else {
                del_out.lines().next().unwrap_or("").trim()
            };
            problems.push(format!("{svc} 删除失败（{reason}）"));
        }
    }

    // Stage 3: explicit ACE-ADVT key cleanup
    if let Some(b) = guard_check(ctx, is_custom, "registry-advt", &done) {
        return b;
    }
    if let Err(e) = reg_delete_tree(RegHive::Hklm, r"SYSTEM\CurrentControlSet\Services\ACE-ADVT") {
        problems.push(format!("注册表 ACE-ADVT：{e}"));
    }

    // Stage 4: registry cleanup (with verified backup for shared AppDataLow)
    if let Some(b) = guard_check(ctx, is_custom, "registry", &done) {
        return b;
    }
    ctx.report_progress("正在清理注册表…", None, "clean");
    let sys_dir = ace_system_install_dir();
    let mut allowed_roots = vec![sys_dir.to_string_lossy().into_owned()];
    allowed_roots.extend(game_ace_dirs.clone());

    let mut reg_targets: Vec<(RegHive, String, bool)> = Vec::new();
    match reg_key_exists_strict(RegHive::Hklm, UNINSTALL_KEY_PATH) {
        Ok(true) => reg_targets.push((RegHive::Hklm, UNINSTALL_KEY_PATH.to_string(), false)),
        Ok(false) => {}
        Err(e) => problems.push(format!("注册表 {UNINSTALL_KEY_PATH}: {e}")),
    }
    for &(hive, root) in REG_SHARED_ROOTS {
        for cand in shared_registry_candidates(hive, root) {
            if let Some(b) = guard_check(ctx, is_custom, &format!("registry-backup:{cand}"), &done)
            {
                return b;
            }
            if !has_ace_registry_ownership(hive, &cand, &allowed_roots) {
                preserved.push(format!(
                    "注册表 {}\\{cand} 归属未确认，已保留",
                    hive.label()
                ));
                continue;
            }
            match backup_registry_key(hive, &cand) {
                Ok(_) => reg_targets.push((hive, cand, true)),
                Err(e) => preserved.push(format!(
                    "注册表 {}\\{cand} 备份未核验，已保留：{e}",
                    hive.label()
                )),
            }
        }
    }

    for (hive, key_path, is_shared) in reg_targets {
        if let Some(b) = guard_check(ctx, is_custom, &format!("registry:{key_path}"), &done) {
            return b;
        }
        if is_shared && !has_ace_registry_ownership(hive, &key_path, &allowed_roots) {
            preserved.push(format!(
                "注册表 {}\\{key_path} 备份后归属变化，已保留",
                hive.label()
            ));
            continue;
        }
        match reg_delete_tree_verified(hive, &key_path) {
            Ok(true) => done.push(BackendResultItem {
                id: format!("registry:{key_path}"),
                status: "ok".to_string(),
                message: format!("注册表 {}\\{key_path} 已删除", hive.label()),
            }),
            Ok(false) => {}
            Err(e) => problems.push(format!("注册表 {key_path}: {e}")),
        }
    }

    // Stage 5: directory tree deletion (full ancestor reparse check + guard polling + reboot-pending fallback)
    if let Some(b) = guard_check(ctx, is_custom, "files", &done) {
        return b;
    }
    let mut reboot_pending = 0usize;
    let mut freed_mb = 0.0f64;
    let mut seen_dirs = HashSet::<String>::new();
    for dir_str in allowed_roots {
        if let Some(b) = guard_check(ctx, is_custom, &format!("files:{dir_str}"), &done) {
            return b;
        }
        if !seen_dirs.insert(dir_str.to_ascii_lowercase()) {
            continue;
        }
        let p = Path::new(&dir_str);
        match validate_directory_chain_strict(p) {
            Err((ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND, _)) => continue,
            Err((_, msg)) => {
                preserved.push(format!("{dir_str} 包含链接或不可核验，已拒绝删除（{msg}）"));
                continue;
            }
            Ok(()) => {}
        }
        if !is_allowed_ace_dir(p) || is_reparse_point(p) {
            preserved.push(format!("{dir_str} 不是已知 ACE 目录或含重解析点，已拒绝删除"));
            continue;
        }
        if let Some(b) = guard_check(ctx, is_custom, &format!("files:{dir_str}"), &done) {
            return b;
        }
        ctx.report_progress(format!("正在删除 {dir_str}…"), None, "clean");
        let before = dir_size_mb(p);
        let pending = match delete_directory_tree_with_guard(p, || {
            guard_check(ctx, is_custom, &format!("files:{dir_str}"), &done)
        }) {
            TreeDeleteOutcome::Completed { reboot_pending, .. } => reboot_pending,
            TreeDeleteOutcome::Interrupted {
                deleted,
                reboot_pending: pending,
                mut blocked,
            } => {
                if deleted > 0 || pending > 0 {
                    done.push(BackendResultItem {
                        id: format!("files:{dir_str}"),
                        status: "partial".to_string(),
                        message: format!(
                            "目录 {dir_str} 中途停止（已删 {deleted} 个文件，待重启删除 {pending} 个）"
                        ),
                    });
                    blocked.items = done;
                    if blocked.status != "partial" {
                        blocked.status = "partial".to_string();
                        blocked.requires_review = true;
                    }
                }
                return blocked;
            }
        };
        reboot_pending += pending;
        let after = if p.is_dir() { dir_size_mb(p) } else { 0.0 };
        let freed = (before - after).max(0.0);
        freed_mb += freed;
        if p.is_dir() {
            problems.push(format!(
                "{dir_str} 仍有被占用文件（{pending} 个已登记重启后删除）"
            ));
        } else {
            done.push(BackendResultItem {
                id: format!("files:{dir_str}"),
                status: "ok".to_string(),
                message: format!("已删除 {dir_str}（释放 {freed:.1} MB）"),
            });
        }
    }

    let issues: Vec<String> = problems.iter().chain(preserved.iter()).cloned().collect();
    let needs_review = !problems.is_empty() || reboot_pending > 0;
    let mut summary = format!(
        "ACE 清理{}：{} 步操作，释放 {freed_mb:.1} MB。",
        if issues.is_empty() { "完成" } else { "部分完成" },
        done.len()
    );
    if reboot_pending > 0 {
        summary.push_str(&format!(
            "有 {reboot_pending} 个被占用文件将在重启电脑后自动删除。"
        ));
    }
    let reboot_note = "下次启动游戏时 ACE 会自动重新安装。请用 WeGame / 游戏启动器对三角洲执行一次「修复」（普通修复即可，不要使用深度修复），以重新安装干净的 ACE 组件。";

    if !issues.is_empty() {
        let preview = issues.iter().take(2).cloned().collect::<Vec<_>>().join("；");
        let tail = if issues.len() > 2 { " 等" } else { "" };
        let message = format!("{summary}未完成项目（{preview}{tail}）。{reboot_note}");
        let data = json!({
            "success": false,
            "isPartial": true,
            "requiresReboot": reboot_pending > 0,
            "message": message,
        });
        BackendResult::partial(
            "ace.clean-partial",
            message,
            done,
            Some(data),
            false,
            needs_review,
        )
    } else {
        let message = format!("{summary}{reboot_note}");
        let data = json!({
            "success": true,
            "isPartial": false,
            "requiresReboot": reboot_pending > 0,
            "message": message,
        });
        BackendResult::ok("ace.clean", message, Some(data), false)
    }
}

pub fn handle_core_clean(ctx: &BackendCommandContext) -> BackendResult {
    let settings = read_settings();
    let is_custom = is_custom_target(&settings);
    let selection = match parse_selection(&ctx.args) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed(&ctx.command, e),
    };
    let scope = match resolve_scope(&settings, selection.as_ref(), true) {
        Ok(s) => s,
        Err(e) => return BackendResult::failed(&ctx.command, e),
    };
    if !scope.allows_shared {
        return BackendResult::failed(
            &ctx.command,
            "ACE-CORE SYS 属于共享组件，请选择全部目录并确认共享清理。",
        );
    }

    let mut done: Vec<BackendResultItem> = Vec::new();
    if let Some(b) = guard_check(ctx, is_custom, "core-scan", &done) {
        return b;
    }

    let root_buf = ace_system_install_dir();
    let root = root_buf.as_path();
    let root_norm = trim_trailing_sep(&full_path_string(root));
    let root_prefix = format!("{root_norm}\\");

    // Validate root chain strictly: ONLY ERROR_FILE_NOT_FOUND(2)/ERROR_PATH_NOT_FOUND(3) -> skipped!
    match validate_directory_chain_strict(root) {
        Err((ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND, _)) => {
            let skip = OperationResult {
                success: true,
                is_skipped: true,
                message: "未找到 ACE 安装目录，无需清理。".to_string(),
                ..Default::default()
            };
            return BackendResult::ok(
                "ace.core-clean",
                format!("未找到 {}，无需清理。", root.display()),
                serde_json::to_value(&skip).ok(),
                false,
            );
        }
        Err((_, msg)) => {
            return BackendResult::failed("ace.core-clean-failed", msg);
        }
        Ok(()) => {}
    }

    let fail_or_partial = |done_items: &[BackendResultItem],
                           err_msg: String,
                           pending_restore: bool|
     -> BackendResult {
        let message = format!(
            "ACE-CORE SYS 清理未完成，已确认删除 {} 个文件。\n{err_msg}\n未安排重启删除。文件被占用时，请退出游戏和守卫，必要时重启电脑后重新清理。",
            done_items.len()
        );
        if done_items.is_empty() {
            let mut r = BackendResult::failed("ace.core-clean-failed", message);
            r.pending_restore = pending_restore;
            r.requires_review = pending_restore;
            r
        } else {
            BackendResult::partial(
                "ace.core-clean-partial",
                message,
                done_items.to_vec(),
                None,
                pending_restore,
                true,
            )
        }
    };

    ctx.report_progress("正在查找 ACE-CORE SYS 文件…", None, "clean");
    let find_targets = |done_ref: &[BackendResultItem]| -> Result<Vec<PathBuf>, BackendResult> {
        let mut targets = Vec::new();
        let mut stack = vec![(PathBuf::from(&root_norm), 0usize)];
        let mut count = 0usize;
        while let Some((dir, depth)) = stack.pop() {
            if let Some(b) = guard_check(ctx, is_custom, "core-scan", done_ref) {
                return Err(b);
            }
            if let Err((_, msg)) = validate_directory_chain_strict(&dir) {
                return Err(fail_or_partial(done_ref, msg, false));
            }
            let dir_norm = trim_trailing_sep(&full_path_string(&dir));
            let rd = std::fs::read_dir(&dir).map_err(|e| {
                fail_or_partial(done_ref, format!("ACE-CORE SYS 目录读取失败：{e}"), false)
            })?;
            for entry in rd {
                if let Some(b) = guard_check(ctx, is_custom, "core-scan", done_ref) {
                    return Err(b);
                }
                let entry = entry.map_err(|e| {
                    fail_or_partial(done_ref, format!("读取目录项失败：{e}"), false)
                })?;
                count += 1;
                if count > 20_000 {
                    return Err(fail_or_partial(
                        done_ref,
                        "ACE 目录条目超过扫描上限，已停止清理。".to_string(),
                        false,
                    ));
                }
                let p = entry.path();
                let p_norm = trim_trailing_sep(&full_path_string(&p));
                let parent_matches = Path::new(&p_norm)
                    .parent()
                    .map(|pr| trim_trailing_sep(&pr.to_string_lossy()).eq_ignore_ascii_case(&dir_norm))
                    .unwrap_or(false);
                if p_norm.len() <= root_prefix.len()
                    || !p_norm
                        .get(..root_prefix.len())
                        .is_some_and(|pr| pr.eq_ignore_ascii_case(&root_prefix))
                    || !parent_matches
                {
                    return Err(fail_or_partial(
                        done_ref,
                        format!("文件路径超出当前 ACE 目录，已停止清理：{}", p.display()),
                        false,
                    ));
                }
                // NEVER swallow ERROR_ACCESS_DENIED on entry attributes!
                let attrs = file_attributes_strict(&p).map_err(|code| {
                    fail_or_partial(
                        done_ref,
                        format!("无法读取条目属性（Win32 {code}），已停止清理：{}", p.display()),
                        false,
                    )
                })?;
                let is_dir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                    if is_dir || is_core_sys_file(&p) {
                        return Err(fail_or_partial(
                            done_ref,
                            format!("ACE 目录或目标文件包含链接，已停止清理：{}", p.display()),
                            false,
                        ));
                    }
                    continue;
                }
                if is_dir {
                    if depth >= 32 {
                        return Err(fail_or_partial(
                            done_ref,
                            "ACE 目录层级超过扫描上限，已停止清理。".to_string(),
                            false,
                        ));
                    }
                    stack.push((PathBuf::from(p_norm), depth + 1));
                } else if is_core_sys_file(&p) {
                    targets.push(PathBuf::from(p_norm));
                }
            }
        }
        targets.sort_by(|a, b| {
            a.to_string_lossy()
                .to_ascii_lowercase()
                .cmp(&b.to_string_lossy().to_ascii_lowercase())
        });
        Ok(targets)
    };

    let files = match find_targets(&done) {
        Ok(f) => f,
        Err(res) => return res,
    };
    if files.is_empty() {
        let msg = "未找到 ACE-CORE*.sys 文件，无需清理。".to_string();
        let skip = OperationResult {
            success: true,
            is_skipped: true,
            message: msg.clone(),
            ..Default::default()
        };
        return BackendResult::ok(
            "ace.core-clean",
            msg,
            serde_json::to_value(&skip).ok(),
            false,
        );
    }

    for file in &files {
        if let Some(b) = guard_check(ctx, is_custom, "core-delete", &done) {
            return b;
        }
        let Some(parent) = file.parent() else {
            return fail_or_partial(&done, format!("文件路径无效：{}", file.display()), false);
        };
        if let Err((_, msg)) = validate_directory_chain_strict(parent) {
            return fail_or_partial(&done, msg, false);
        }
        let attrs = match file_attributes_strict(file) {
            Ok(a) => a,
            Err(code) => {
                return fail_or_partial(
                    &done,
                    format!("删除前无法核验文件属性（Win32 {code}）：{}", file.display()),
                    false,
                );
            }
        };
        if (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0
            || !is_core_sys_file(file)
        {
            return fail_or_partial(
                &done,
                format!("目标文件已变为目录或链接，已停止清理：{}", file.display()),
                false,
            );
        }
        ctx.report_progress(
            format!(
                "仅清理 ACE-CORE SYS [{}/{}]：{}",
                done.len() + 1,
                files.len(),
                file.display()
            ),
            None,
            "clean",
        );
        if let Err(e) = std::fs::remove_file(file) {
            return fail_or_partial(&done, e.to_string(), false);
        }
        // Strictly confirm deletion: ONLY ERROR_FILE_NOT_FOUND(2) or ERROR_PATH_NOT_FOUND(3) confirms removal!
        // ERROR_ACCESS_DENIED(5) / ERROR_DELETE_PENDING(303) MUST NOT be treated as confirmed deletion!
        match file_attributes_strict(file) {
            Err(ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND) => {}
            Ok(_) => {
                return fail_or_partial(
                    &done,
                    format!("删除后文件仍存在，未确认成功：{}", file.display()),
                    false,
                );
            }
            Err(code) => {
                return fail_or_partial(
                    &done,
                    format!(
                        "删除后无法确认文件状态（Win32 {code}，可能为拒绝访问或挂起删除）：{}",
                        file.display()
                    ),
                    true,
                );
            }
        }
        let fstr = file.to_string_lossy().into_owned();
        done.push(BackendResultItem {
            id: fstr.clone(),
            status: "ok".to_string(),
            message: format!("已删除：{fstr}"),
        });
    }

    if let Some(b) = guard_check(ctx, is_custom, "core-postcheck", &done) {
        return b;
    }
    // PROPAGATE post-check errors (game launch, cancel, symlink, access denied)!
    let rem = match find_targets(&done) {
        Ok(r) => r,
        Err(err_res) => return err_res,
    };
    if !rem.is_empty() {
        return fail_or_partial(
            &done,
            "复检仍有 ACE-CORE SYS 文件，可能有其他程序重新生成文件。".to_string(),
            false,
        );
    }

    let message = format!(
        "已删除并复检 {} 个 ACE-CORE SYS 文件。\n请通过游戏启动器执行普通修复，再启动游戏。",
        done.len()
    );
    let outcome = OperationResult::ok(message.clone());
    let mut ok = BackendResult::ok(
        "ace.core-clean",
        message,
        serde_json::to_value(&outcome).ok(),
        false,
    );
    ok.items = done;
    ok
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_reg_candidate_whitelist_is_strict() {
        assert!(is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\AppDataLow\AntiCheatExpert"
        ));
        assert!(is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\AppDataLow\Software\Tencent\ACE-BASE"
        ));
        assert!(is_candidate_shared_reg_path(
            RegHive::Hku,
            r".DEFAULT\SOFTWARE\AppDataLow\Software\ACE"
        ));
        // Nested subkey or non-ACE leaf rejected
        assert!(!is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\AppDataLow\AntiCheatExpert\SubKey"
        ));
        assert!(!is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\AppDataLow\SomeThirdPartyApp"
        ));
        assert!(!is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\Microsoft\Windows\ACE"
        ));
    }

    #[test]
    fn matches_ace_install_root_requires_exact_allowed_dir() {
        let allowed = vec![r"C:\Program Files\AntiCheatExpert".to_string()];
        assert!(matches_ace_install_root(
            r"C:\Program Files\AntiCheatExpert\",
            &allowed
        ));
        assert!(!matches_ace_install_root(
            r"C:\Program Files\OtherApp",
            &allowed
        ));
        assert!(!matches_ace_install_root(
            r"\\server\share\AntiCheatExpert",
            &allowed
        ));
    }

    #[test]
    fn shared_reg_and_dir_prefix_checks_handle_multibyte_utf8_without_panic() {
        // Multibyte chars crossing prefix.len() boundary must return false, never panic
        assert!(!is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\中中中中中中中中\AntiCheatExpert"
        ));
        assert!(!is_candidate_shared_reg_path(
            RegHive::Hklm,
            r"SOFTWARE\AppDataLow\AntiCheatExpert"
                .replace("AppDataLow", "中中中中")
                .as_str()
        ));

        let dir = std::env::temp_dir().join(format!("dnfd-ace-mb-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("中文文件.dat"), b"test").unwrap();
        let outcome = delete_directory_tree_with_guard(&dir, || None);
        assert!(matches!(
            outcome,
            TreeDeleteOutcome::Completed { deleted: 1, reboot_pending: 0 }
        ));
        assert!(!dir.exists());
    }

    #[test]
    fn clean_local_only_invokes_guard_check_even_on_empty_dirs() {
        let mut guard_called = false;
        let res = clean_local_only_with_hooks(
            &[],
            |stage, _done| {
                guard_called = true;
                Some(BackendResult::cancelled(
                    "ace.cancelled",
                    format!("cancelled at {stage}"),
                    vec![],
                ))
            },
            |_| {},
        );
        assert!(guard_called, "guard_check must run even when game_ace_dirs is empty");
        assert_eq!(res.status, "cancelled");
        assert_eq!(res.code, "ace.cancelled");
    }

    #[test]
    fn stage5_tree_delete_stops_immediately_on_guard_interrupt() {
        let dir = std::env::temp_dir().join(format!("dnfd-ace-guard-{}", Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let f1 = dir.join("a.bin");
        let f2 = dir.join("b.bin");
        std::fs::write(&f1, b"1").unwrap();
        std::fs::write(&f2, b"2").unwrap();

        let mut calls = 0usize;
        let outcome = delete_directory_tree_with_guard(&dir, || {
            calls += 1;
            if calls == 1 {
                Some(BackendResult::failed("ace.blocked", "game launched"))
            } else {
                None
            }
        });
        assert!(matches!(
            outcome,
            TreeDeleteOutcome::Interrupted {
                deleted: 0,
                reboot_pending: 0,
                ..
            }
        ));
        assert!(f1.exists());
        assert!(f2.exists());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
