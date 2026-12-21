use crate::topology::{detect_memory_limit, read_cpu_topology, remove_memory_limit, CpuTopology};
use crate::tweaks::{
    apply_tweaks, atomic_write_file, discard_power_scheme_snapshot, get_incomplete_power_backups,
    has_corrupt_reg_backup, has_power_scheme_snapshot, is_foreground_boost_applied,
    is_power_save_latency_applied, is_real_scheme_guid, preserve_current_power_values,
    read_existing_snapshot_scheme, read_snapshot_previous_scheme, reg_backup_file_signature,
    revert_tweaks, sha256_upper_hex, snapshot_power_scheme_content,
    verify_and_restore_power_scheme_content, CpuFrameTempArgs, FrameIncompletePowerBackup,
    MISSING_PLAN_RECORD, SCHEME_SNAPSHOT_FILE, ULTIMATE_TEMPLATE_GUID,
};
use crate::win_proc::{
    current_session_id, find_processes_matching, get_priority_class, get_process_cpu_set_ids,
    is_elevated, is_high_priority, list_power_schemes, mask_to_group0_cpu_set_ids,
    query_process_cpu_and_ws, query_process_identity_checked, restore_offline_cpu_set_record,
    restore_process_cpu_sets_verified, run_hidden_command, same_path,
    set_active_power_scheme_native, set_priority_class_verified, set_process_cpu_sets_verified,
    terminate_verified_dwm, utc_now_iso8601, GamePowerHandle, GamePowerState, NamedMutexGuard,
    OfflineRestoreOutcome, ProcIdentity, NOT_ELEVATED_MESSAGE,
};
use delta_v1_backend_sdk::{
    app_data_root, current_emergency_decision, emergency_block_reason, full_windows_path,
    read_settings_json_object, strip_utf8_bom_bytes, update_app_settings_json, CancelToken,
    APP_VERSION_NUMERIC,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::os::windows::fs::OpenOptionsExt;
use std::path::Path;
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::Win32::System::Threading::HIGH_PRIORITY_CLASS;

const DEFAULT_GAME_PROCESS: &str = "DeltaForceClient-Win64-Shipping";
const DEFAULT_GAME_DISPLAY: &str = "三角洲行动";

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DwmMonitorSnapshot {
    pub monitoring: bool,
    pub checking_after_restart: bool,
    pub restarted_this_game: bool,
    pub restart_count: i32,
    pub pid: Option<i32>,
    pub cpu_core_percent: Option<f64>,
    pub working_set_mi_b: Option<f64>,
    pub has_error: bool,
    pub message: String,
    pub updated_utc: String,
}

impl Default for DwmMonitorSnapshot {
    fn default() -> Self {
        Self {
            monitoring: false,
            checking_after_restart: false,
            restarted_this_game: false,
            restart_count: 0,
            pid: None,
            cpu_core_percent: None,
            working_set_mi_b: None,
            has_error: false,
            message: "未启用".to_string(),
            updated_utc: utc_now_iso8601(),
        }
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CpuFrameStatusSnapshot {
    pub module: String,
    pub module_version: String,
    pub monitor_running: bool,
    pub target_generation: i64,
    pub target_display_name: String,
    pub is_custom_target: bool,
    pub target_executable_path: String,
    pub game_running: bool,
    pub delta_force_running: Option<bool>,
    pub delta_force_observed_utc: Option<String>,
    pub delta_force_observation_error: String,
    pub game_pid: Option<i32>,
    pub game_start_time_utc_ticks: i64,
    pub game_executable_path: String,
    pub game_instance_count: i32,
    pub priority_enabled: bool,
    pub priority_applied: String,
    pub priority_applied_count: i32,
    pub affinity_rule_enabled: bool,
    pub affinity_rule_mask: u64,
    pub game_power_applied_count: i32,
    pub game_power_restore_pending: i32,
    pub game_power_has_error: bool,
    pub game_power_status: String,
    pub memory_clean_status: String,
    pub dwm_restarted_this_session: bool,
    pub dwm: DwmMonitorSnapshot,
    pub temp_optimization_applied: bool,
    pub power_lock_active: bool,
    pub power_locked_scheme_guid: String,
    pub last_action: String,
    pub last_error: String,
    pub updated_utc: String,
}

#[derive(Debug, Clone, Default)]
struct SettingsView {
    custom_mode: bool,
    custom_exe: String,
    frame_active: bool,
    dwm_restart_on_game_start: bool,
    game_priority_enabled: bool,
    game_affinity_enabled: bool,
    game_affinity_mask: u64,
    game_power_throttling_disabled: bool,
    power_lock_enabled: bool,
    power_lock_target_guid: String,
    power_prev_guid: String,
    power_locked_guid: String,
    ultimate_power_scheme_guid: String,
    power_restore_pending: bool,
    power_save_latency_enabled: bool,
    usb_suspend_off_enabled: bool,
    pcie_aspm_off_enabled: bool,
    single_ccd_exclude_cpu0: bool,
    dual_ccd_immediate: bool,
    dual_ccd_armed: bool,
    dual_ccd_frame_enabled: bool,
}

fn read_settings_json() -> Map<String, Value> {
    let p = app_data_root().join("settings.json");
    read_settings_json_object(&p)
        .ok()
        .flatten()
        .unwrap_or_default()
}

fn update_settings_json(mutate: impl FnOnce(&mut Map<String, Value>)) -> Result<(), String> {
    update_app_settings_json(mutate)
}

fn offline_mode_blocks_normal_automation() -> bool {
    let state_path = app_data_root().join("offline-mode.json");
    let raw = match std::fs::read(&state_path) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return false,
        Err(_) => return true, // fail-closed if unreadable
    };
    let slice = raw.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&raw);
    let Ok(val) = serde_json::from_slice::<Value>(slice) else {
        return true; // fail-closed if corrupt
    };
    let enabled = val
        .get("OfflineModeEnabled")
        .or_else(|| val.get("offlineModeEnabled"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let cancel_req = val
        .get("CancelRequested")
        .or_else(|| val.get("cancelRequested"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let has_saved_prefs = val
        .get("SavedPreferences")
        .or_else(|| val.get("savedPreferences"))
        .is_some_and(|v| !v.is_null());
    let has_changes = val
        .get("CpuSetChanges")
        .or_else(|| val.get("cpuSetChanges"))
        .and_then(Value::as_array)
        .is_some_and(|a| !a.is_empty());
    let has_helper_pid = val
        .get("HelperProcessId")
        .or_else(|| val.get("helperProcessId"))
        .is_some_and(|v| !v.is_null());
    let status = val
        .get("Status")
        .or_else(|| val.get("status"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let status_blocks = match status {
        "" => true,
        s if s.eq_ignore_ascii_case("Off")
            || s.eq_ignore_ascii_case("Ready")
            || s.eq_ignore_ascii_case("Kept") =>
        {
            false
        }
        _ => true, // Preparing, WaitingForGame, Applying, RestorePending, Failed, or unknown
    };
    enabled || cancel_req || has_saved_prefs || has_changes || has_helper_pid || status_blocks
}

fn load_settings_view() -> SettingsView {
    let map = read_settings_json();
    let b = |k1: &str, k2: &str| {
        map.get(k1)
            .or_else(|| map.get(k2))
            .and_then(Value::as_bool)
            .unwrap_or(false)
    };
    let b_default_true = |k1: &str, k2: &str| {
        map.get(k1)
            .or_else(|| map.get(k2))
            .and_then(Value::as_bool)
            .unwrap_or(true)
    };
    let s = |k1: &str, k2: &str| {
        map.get(k1)
            .or_else(|| map.get(k2))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string()
    };
    let u = |k1: &str, k2: &str| {
        map.get(k1)
            .or_else(|| map.get(k2))
            .and_then(Value::as_u64)
            .unwrap_or(0)
    };
    SettingsView {
        custom_mode: b("CustomGameModeEnabled", "customGameModeEnabled"),
        custom_exe: s("CustomGameExecutablePath", "customGameExecutablePath"),
        frame_active: b("FrameModeActive", "frameModeActive"),
        dwm_restart_on_game_start: b("DwmRestartOnGameStart", "dwmRestartOnGameStart"),
        game_priority_enabled: b("GamePriorityEnabled", "gamePriorityEnabled"),
        game_affinity_enabled: b("GameAffinityRuleEnabled", "gameAffinityRuleEnabled"),
        game_affinity_mask: u("GameAffinityRuleMask", "gameAffinityRuleMask"),
        game_power_throttling_disabled: b(
            "FrameGamePowerThrottlingDisabled",
            "frameGamePowerThrottlingDisabled",
        ),
        power_lock_enabled: b("FramePowerLockEnabled", "framePowerLockEnabled"),
        power_lock_target_guid: s("FramePowerLockTargetGuid", "framePowerLockTargetGuid"),
        power_prev_guid: s("FramePowerPreviousSchemeGuid", "framePowerPreviousSchemeGuid"),
        power_locked_guid: s("FramePowerLockedSchemeGuid", "framePowerLockedSchemeGuid"),
        ultimate_power_scheme_guid: s("UltimatePowerSchemeGuid", "ultimatePowerSchemeGuid"),
        power_restore_pending: b("FramePowerRestorePending", "framePowerRestorePending"),
        power_save_latency_enabled: b("FramePowerSaveLatencyEnabled", "framePowerSaveLatencyEnabled"),
        usb_suspend_off_enabled: b("FrameUsbSuspendOffEnabled", "frameUsbSuspendOffEnabled"),
        pcie_aspm_off_enabled: b("FramePcieAspmOffEnabled", "framePcieAspmOffEnabled"),
        single_ccd_exclude_cpu0: b("SingleCcdExcludeCpu0Enabled", "singleCcdExcludeCpu0Enabled"),
        dual_ccd_immediate: b("DualCcdImmediateEnabled", "dualCcdImmediateEnabled"),
        dual_ccd_armed: b("DualCcdArmed", "dualCcdArmed"),
        dual_ccd_frame_enabled: b_default_true("DualCcdFrameEnabled", "dualCcdFrameEnabled"),
    }
}

fn ccd_owns_affinity(cfg: &SettingsView) -> bool {
    cfg.single_ccd_exclude_cpu0
        || cfg.dual_ccd_immediate
        || (cfg.dual_ccd_armed && cfg.dual_ccd_frame_enabled && cfg.frame_active)
}

fn tweaks_backoff_duration(streak: u32, is_corrupt: bool) -> Duration {
    let shift = streak.saturating_sub(1).min(4);
    if is_corrupt {
        Duration::from_secs((30u64 << shift).min(300))
    } else {
        Duration::from_secs((10u64 << shift).min(60))
    }
}

const DOTNET_TICKS_PER_SECOND: i64 = 10_000_000;
const DOTNET_TICKS_PER_DAY: i64 = 86_400 * DOTNET_TICKS_PER_SECOND;
const DAYS_0001_TO_1970: i64 = 719_162;

fn civil_from_days(z: i64) -> (i32, u32, u32) {
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = y + if m <= 2 { 1 } else { 0 };
    (y as i32, m as u32, d as u32)
}

fn days_from_civil(y: i32, m: u32, d: u32) -> i64 {
    let y = (y as i64) - if m <= 2 { 1 } else { 0 };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = (y - era * 400) as u64;
    let m = m as u64;
    let d = d as u64;
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + (doe as i64) - 719_468
}

pub(crate) fn dotnet_ticks_to_iso8601_utc(ticks: i64) -> String {
    let ticks = ticks.max(0);
    let days_0001 = ticks / DOTNET_TICKS_PER_DAY;
    let rem = ticks % DOTNET_TICKS_PER_DAY;
    let (y, m, d) = civil_from_days(days_0001 - DAYS_0001_TO_1970);
    let secs = rem / DOTNET_TICKS_PER_SECOND;
    let frac = rem % DOTNET_TICKS_PER_SECOND;
    let hh = secs / 3600;
    let mm = (secs % 3600) / 60;
    let ss = secs % 60;
    format!("{y:04}-{m:02}-{d:02}T{hh:02}:{mm:02}:{ss:02}.{frac:07}Z")
}

pub(crate) fn iso8601_utc_to_dotnet_ticks(s: &str) -> Option<i64> {
    let s = s.trim();
    let bytes = s.as_bytes();
    if bytes.len() < 19 {
        return None;
    }
    if bytes[4] != b'-'
        || bytes[7] != b'-'
        || (bytes[10] != b'T' && bytes[10] != b't')
        || bytes[13] != b':'
        || bytes[16] != b':'
    {
        return None;
    }
    let y: i32 = s[0..4].parse().ok()?;
    let m: u32 = s[5..7].parse().ok()?;
    let d: u32 = s[8..10].parse().ok()?;
    let hh: i64 = s[11..13].parse().ok()?;
    let mm: i64 = s[14..16].parse().ok()?;
    let ss: i64 = s[17..19].parse().ok()?;
    if !(1..=12).contains(&m) || !(1..=31).contains(&d) || !(0..24).contains(&hh) || !(0..60).contains(&mm) || !(0..60).contains(&ss) {
        return None;
    }
    let mut rest = &s[19..];
    let mut frac: i64 = 0;
    if let Some(after_dot) = rest.strip_prefix('.') {
        let digits_len = after_dot
            .bytes()
            .take_while(|b| b.is_ascii_digit())
            .count();
        if digits_len == 0 {
            return None;
        }
        let digits = &after_dot[..digits_len];
        let mut mul = 1_000_000i64;
        for b in digits.bytes().take(7) {
            frac += ((b - b'0') as i64) * mul;
            mul /= 10;
        }
        rest = &after_dot[digits_len..];
    }
    let tz_offset_secs: i64 = if rest.is_empty() || rest == "Z" || rest == "z" {
        0
    } else if rest.len() == 6 && (rest.starts_with('+') || rest.starts_with('-')) && rest.as_bytes()[3] == b':' {
        let sign = if rest.starts_with('+') { 1i64 } else { -1i64 };
        let th: i64 = rest[1..3].parse().ok()?;
        let tm: i64 = rest[4..6].parse().ok()?;
        if th > 23 || tm > 59 {
            return None;
        }
        sign * (th * 3600 + tm * 60)
    } else {
        return None;
    };
    let days_0001 = days_from_civil(y, m, d) + DAYS_0001_TO_1970;
    let total = days_0001
        .checked_mul(DOTNET_TICKS_PER_DAY)?
        .checked_add((hh * 3600 + mm * 60 + ss - tz_offset_secs).checked_mul(DOTNET_TICKS_PER_SECOND)?)?
        .checked_add(frac)?;
    if total > 0 {
        Some(total)
    } else {
        None
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct GamePowerBackupEntry {
    pub pid: u32,
    pub start_time_utc_ticks: i64,
    pub executable_path: String,
    pub original: GamePowerState,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct GamePowerIdentityJson {
    pid: u32,
    start_time_utc: String,
    executable_path: String,
    start_time_utc_ticks: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct GamePowerBackupJson {
    identity: GamePowerIdentityJson,
    original: GamePowerState,
}

fn game_power_backup_path() -> std::path::PathBuf {
    app_data_root().join("frame-game-power.json")
}

pub(crate) fn game_power_mutex_names(path: &Path) -> (String, String) {
    let norm = full_windows_path(path).to_uppercase();
    let digest = sha256_upper_hex(norm.as_bytes());
    (
        format!("Global\\DeltaNFD.FrameGamePower.{digest}"),
        format!("Local\\DeltaNFD.FrameGamePower.{digest}"),
    )
}

fn acquire_game_power_mutex(path: &Path) -> Result<NamedMutexGuard, String> {
    let (global_name, local_name) = game_power_mutex_names(path);
    NamedMutexGuard::acquire_with_fallback(
        &global_name,
        Some(&local_name),
        10_000,
        "游戏节能原值记录跨进程锁",
    )
}

pub(crate) fn parse_game_power_backups(bytes: &[u8]) -> Result<Vec<GamePowerBackupEntry>, String> {
    let slice = strip_utf8_bom_bytes(bytes);
    if slice.iter().all(|b| b.is_ascii_whitespace()) {
        return Err("游戏节能恢复记录为空。".to_string());
    }
    let val: Value = serde_json::from_slice(slice)
        .map_err(|e| format!("游戏节能恢复记录 JSON 解析失败：{e}"))?;
    let Some(arr) = val.as_array() else {
        return Err("游戏节能恢复记录格式无效（根节点不是数组）。".to_string());
    };
    let mut out = Vec::with_capacity(arr.len());
    for item in arr {
        let Some(obj) = item.as_object() else {
            return Err("游戏节能恢复记录条目格式无效。".to_string());
        };
        if let (Some(id_val), Some(orig_val)) = (
            obj.get("Identity").or_else(|| obj.get("identity")),
            obj.get("Original").or_else(|| obj.get("original")),
        ) {
            let Some(id_obj) = id_val.as_object() else {
                return Err("游戏节能恢复记录 Identity 格式无效。".to_string());
            };
            let Some(orig_obj) = orig_val.as_object() else {
                return Err("游戏节能恢复记录 Original 格式无效。".to_string());
            };
            let pid = id_obj
                .get("Pid")
                .or_else(|| id_obj.get("pid"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录缺少有效 Pid。".to_string())?;
            let ticks_opt = id_obj
                .get("StartTimeUtcTicks")
                .or_else(|| id_obj.get("startTimeUtcTicks"))
                .and_then(Value::as_i64)
                .filter(|&t| t > 0);
            let start_time_utc_ticks = match ticks_opt {
                Some(t) => t,
                None => id_obj
                    .get("StartTimeUtc")
                    .or_else(|| id_obj.get("startTimeUtc"))
                    .and_then(Value::as_str)
                    .and_then(iso8601_utc_to_dotnet_ticks)
                    .ok_or_else(|| "游戏节能恢复记录缺少有效 StartTimeUtc。".to_string())?,
            };
            let executable_path = id_obj
                .get("ExecutablePath")
                .or_else(|| id_obj.get("executablePath"))
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            let control = orig_obj
                .get("Control")
                .or_else(|| orig_obj.get("control"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录缺少有效 Original.Control。".to_string())?;
            let state = orig_obj
                .get("State")
                .or_else(|| orig_obj.get("state"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录缺少有效 Original.State。".to_string())?;
            out.push(GamePowerBackupEntry {
                pid,
                start_time_utc_ticks,
                executable_path,
                original: GamePowerState { control, state },
            });
        } else {
            // Backward compatibility with legacy flat Rust entries
            let pid = obj
                .get("Pid")
                .or_else(|| obj.get("pid"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录格式无效（缺少 Pid）。".to_string())?;
            let start_time_utc_ticks = obj
                .get("StartTimeUtcTicks")
                .or_else(|| obj.get("startTimeUtcTicks"))
                .and_then(Value::as_i64)
                .filter(|&t| t > 0)
                .ok_or_else(|| "游戏节能恢复记录格式无效（缺少 StartTimeUtcTicks）。".to_string())?;
            let executable_path = obj
                .get("ExecutablePath")
                .or_else(|| obj.get("executablePath"))
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            let control = obj
                .get("Control")
                .or_else(|| obj.get("control"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录格式无效（缺少 Control）。".to_string())?;
            let state = obj
                .get("State")
                .or_else(|| obj.get("state"))
                .and_then(Value::as_u64)
                .and_then(|v| u32::try_from(v).ok())
                .ok_or_else(|| "游戏节能恢复记录格式无效（缺少 State）。".to_string())?;
            out.push(GamePowerBackupEntry {
                pid,
                start_time_utc_ticks,
                executable_path,
                original: GamePowerState { control, state },
            });
        }
    }
    Ok(out)
}

pub(crate) fn serialize_game_power_backups(entries: &[GamePowerBackupEntry]) -> Result<Vec<u8>, String> {
    let wire: Vec<GamePowerBackupJson> = entries
        .iter()
        .map(|e| GamePowerBackupJson {
            identity: GamePowerIdentityJson {
                pid: e.pid,
                start_time_utc: dotnet_ticks_to_iso8601_utc(e.start_time_utc_ticks),
                executable_path: e.executable_path.clone(),
                start_time_utc_ticks: e.start_time_utc_ticks,
            },
            original: e.original,
        })
        .collect();
    serde_json::to_vec_pretty(&wire).map_err(|e| format!("序列化游戏节能恢复记录失败：{e}"))
}

pub(crate) fn load_game_power_backups_at(path: &Path) -> Result<Vec<GamePowerBackupEntry>, String> {
    match std::fs::read(path) {
        Ok(bytes) => parse_game_power_backups(&bytes),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(Vec::new()),
        Err(e) => Err(format!("读取游戏节能恢复记录失败：{e}")),
    }
}

pub(crate) fn save_game_power_backups_at(
    path: &Path,
    entries: &[GamePowerBackupEntry],
) -> Result<(), String> {
    let bytes = serialize_game_power_backups(entries)?;
    atomic_write_file(path, &bytes).map_err(|e| format!("保存游戏节能恢复记录失败：{e}"))
}

fn game_power_pending_state() -> (i32, bool) {
    match load_game_power_backups_at(&game_power_backup_path()) {
        Ok(entries) => (entries.len() as i32, false),
        Err(_) => (1, true),
    }
}

pub(crate) trait GamePowerHandleApi {
    fn read(&self) -> Result<GamePowerState, String>;
    fn write(&self, state: GamePowerState) -> Result<(), String>;
}

pub(crate) trait GamePowerApi {
    type Handle: GamePowerHandleApi;
    fn query_identity_checked(&self, pid: u32) -> Result<Option<ProcIdentity>, String>;
    fn open_verified(&self, id: &ProcIdentity) -> Result<Self::Handle, String>;
}

impl GamePowerHandleApi for GamePowerHandle {
    fn read(&self) -> Result<GamePowerState, String> {
        GamePowerHandle::read(self)
    }

    fn write(&self, state: GamePowerState) -> Result<(), String> {
        GamePowerHandle::write(self, state)
    }
}

struct NativeGamePowerApi;

impl GamePowerApi for NativeGamePowerApi {
    type Handle = GamePowerHandle;

    fn query_identity_checked(&self, pid: u32) -> Result<Option<ProcIdentity>, String> {
        query_process_identity_checked(pid)
    }

    fn open_verified(&self, id: &ProcIdentity) -> Result<Self::Handle, String> {
        GamePowerHandle::open_verified(id)
    }
}

pub(crate) fn sync_game_power_core<A: GamePowerApi>(
    backup_path: &Path,
    api: &A,
    wanted: &[ProcIdentity],
) -> (bool, i32, String) {
    let mut backups = match load_game_power_backups_at(backup_path) {
        Ok(v) => v,
        Err(e) => return (false, 0, format!("恢复记录不可读，未修改：{e}")),
    };

    let mut applied_count = 0i32;
    let mut failures = Vec::new();

    // 1) Restore entries no longer in `wanted`
    let to_restore: Vec<GamePowerBackupEntry> = backups
        .iter()
        .filter(|b| {
            !wanted
                .iter()
                .any(|w| w.pid == b.pid && w.start_time_utc_ticks == b.start_time_utc_ticks)
        })
        .cloned()
        .collect();

    for b in to_restore {
        let remove_entry = |list: &mut Vec<GamePowerBackupEntry>, target: &GamePowerBackupEntry| {
            list.retain(|x| !(x.pid == target.pid && x.start_time_utc_ticks == target.start_time_utc_ticks));
        };
        match api.query_identity_checked(b.pid) {
            Ok(None) => {
                // Confirmed exited -> drop backup
                let mut next = backups.clone();
                remove_entry(&mut next, &b);
                match save_game_power_backups_at(backup_path, &next) {
                    Ok(()) => backups = next,
                    Err(e) => failures.push(format!("PID {}：{e}", b.pid)),
                }
            }
            Ok(Some(cur)) if cur.start_time_utc_ticks != b.start_time_utc_ticks => {
                // Confirmed PID reused -> drop backup
                let mut next = backups.clone();
                remove_entry(&mut next, &b);
                match save_game_power_backups_at(backup_path, &next) {
                    Ok(()) => backups = next,
                    Err(e) => failures.push(format!("PID {}：{e}", b.pid)),
                }
            }
            Ok(Some(cur))
                if !b.executable_path.trim().is_empty()
                    && (cur.executable_path.trim().is_empty()
                        || !same_path(&cur.executable_path, &b.executable_path)) =>
            {
                failures.push(format!(
                    "PID {}：原进程身份无法确认，保留恢复记录",
                    b.pid
                ));
            }
            Ok(Some(cur)) => {
                let restore_res = (|| -> Result<(), String> {
                    let handle = api.open_verified(&cur)?;
                    let current = handle.read()?;
                    // Respect third-party changes: only restore bit 0 if it still matches our disabled state.
                    if current.same_execution(b.original.disable()) {
                        let restored = current.restore(b.original);
                        handle.write(restored)?;
                        let after = handle.read()?;
                        if !after.same_execution(restored) {
                            return Err("恢复回读不符".to_string());
                        }
                    }
                    Ok(())
                })();
                match restore_res {
                    Ok(()) => {
                        let mut next = backups.clone();
                        remove_entry(&mut next, &b);
                        match save_game_power_backups_at(backup_path, &next) {
                            Ok(()) => backups = next,
                            Err(e) => failures.push(format!("PID {}：{e}", b.pid)),
                        }
                    }
                    Err(e) => failures.push(format!("PID {}：{e}", b.pid)),
                }
            }
            Err(e) => {
                // Permission/handle failure (e.g. ERROR_ACCESS_DENIED): NEVER drop live backup!
                failures.push(format!("PID {}：{e}", b.pid));
            }
        }
    }

    // 2) Apply to wanted processes (persist backup BEFORE mutating SetProcessInformation, verify readback)
    let mut seen_wanted = HashSet::new();
    for id in wanted {
        if !seen_wanted.insert((id.pid, id.start_time_utc_ticks)) {
            continue;
        }
        let apply_res = (|| -> Result<(), String> {
            let handle = api.open_verified(id)?;
            let current = handle.read()?;
            let already_backed = backups
                .iter()
                .any(|b| b.pid == id.pid && b.start_time_utc_ticks == id.start_time_utc_ticks);
            if !already_backed {
                let mut next = backups.clone();
                next.push(GamePowerBackupEntry {
                    pid: id.pid,
                    start_time_utc_ticks: id.start_time_utc_ticks,
                    executable_path: id.executable_path.clone(),
                    original: current,
                });
                save_game_power_backups_at(backup_path, &next)?;
                backups = next;
            }
            let desired = current.disable();
            if !current.same_execution(desired) {
                handle.write(desired)?;
            }
            let after = handle.read()?;
            if !after.same_execution(desired) {
                return Err("生效回读不符".to_string());
            }
            Ok(())
        })();
        match apply_res {
            Ok(()) => applied_count += 1,
            Err(e) => failures.push(format!("PID {}：{e}", id.pid)),
        }
    }

    let status = if !failures.is_empty() {
        format!("未全部完成：{}", failures.join("；"))
    } else if !wanted.is_empty() {
        format!("已生效 · {applied_count} 个游戏进程")
    } else {
        "已交还游戏节能控制".to_string()
    };
    (failures.is_empty(), applied_count, status)
}

pub(crate) fn resolve_power_lock_previous_scheme(
    power_restore_pending: bool,
    cfg_prev_guid: &str,
    existing_snapshot: Option<&(String, String)>,
    active_guid: &str,
) -> Result<String, String> {
    if let Some((_, snap_prev)) = existing_snapshot {
        let snap_valid = is_real_scheme_guid(snap_prev);
        let cfg_valid = is_real_scheme_guid(cfg_prev_guid);
        if snap_valid && cfg_valid {
            if !snap_prev.eq_ignore_ascii_case(cfg_prev_guid) {
                return Err("既有电源快照与配置中的原活动电源计划冲突，已拒绝覆盖原记录。".to_string());
            }
            return Ok(snap_prev.clone());
        }
        if snap_valid {
            return Ok(snap_prev.clone());
        }
        if cfg_valid {
            return Ok(cfg_prev_guid.to_string());
        }
        return Err("既有电源快照缺少有效的原活动电源计划身份，已拒绝以当前计划覆盖。".to_string());
    }

    if power_restore_pending {
        if is_real_scheme_guid(cfg_prev_guid) {
            return Ok(cfg_prev_guid.to_string());
        }
        return Err(
            "已有待恢复电源标记，但原活动电源计划记录缺失或无效，已拒绝以当前计划覆盖原记录。"
                .to_string(),
        );
    }

    Ok(active_guid.to_string())
}

pub(crate) fn resolve_unlock_expected_scheme(
    in_mem_locked: &str,
    cfg_locked: &str,
    snap_scheme: Option<&str>,
    prev: &str,
) -> String {
    if !in_mem_locked.trim().is_empty() {
        in_mem_locked.trim().to_string()
    } else if !cfg_locked.trim().is_empty() {
        cfg_locked.trim().to_string()
    } else if let Some(sch) = snap_scheme.filter(|s| !s.trim().is_empty()) {
        sch.trim().to_string()
    } else {
        prev.to_string()
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn rollback_failed_power_lock<D, U>(
    created_snapshot: bool,
    preserve_prev: bool,
    orig_target_guid: &str,
    orig_locked_guid: &str,
    orig_prev_guid: &str,
    orig_restore_pending: bool,
    discard_snapshot: D,
    update_settings: U,
) -> Vec<String>
where
    D: FnOnce() -> (bool, String),
    U: FnOnce(Box<dyn FnOnce(&mut Map<String, Value>)>) -> Result<(), String>,
{
    let mut rollback_notes = Vec::new();
    if created_snapshot {
        let (dok, dmsg) = discard_snapshot();
        if !dok {
            rollback_notes.push(dmsg);
        }
    }
    let t = orig_target_guid.to_string();
    let l = orig_locked_guid.to_string();
    let p = orig_prev_guid.to_string();
    if let Err(se) = update_settings(Box::new(move |m| {
        m.insert("FramePowerLockTargetGuid".to_string(), Value::String(t));
        m.insert("FramePowerLockedSchemeGuid".to_string(), Value::String(l));
        if !preserve_prev {
            m.insert("FramePowerPreviousSchemeGuid".to_string(), Value::String(p));
        }
        m.insert(
            "FramePowerRestorePending".to_string(),
            Value::Bool(orig_restore_pending),
        );
    })) {
        rollback_notes.push(format!("回滚设置失败：{se}"));
    }
    rollback_notes
}

struct EngineState {
    monitor_running: bool,
    session_modified: bool,
    target_generation: i64,
    target_display: String,
    target_custom: bool,
    target_exe: String,
    game_running: bool,
    game_pid: Option<i32>,
    game_start_ticks: i64,
    game_exe: String,
    game_instances: i32,
    game_started_at: Option<Instant>,
    delta_running: Option<bool>,
    delta_observed_utc: Option<String>,
    delta_error: String,
    last_delta_instant: Option<Instant>,
    priority_enabled: bool,
    priority_applied_count: i32,
    priority_originals: HashMap<u32, (ProcIdentity, u32)>,
    affinity_mask: u64,
    affinity_rule_status: String,
    affinity_originals: HashMap<u32, (i64, Vec<u32>)>,
    boost_game_power: bool,
    game_power_applied_count: i32,
    game_power_has_error: bool,
    game_power_status: String,
    dwm: DwmMonitorSnapshot,
    dwm_last_attempt: Option<Instant>,
    dwm_auto_attempted: bool,
    dwm_in_progress: bool,
    dwm_cancel: Option<CancelToken>,
    temp_optimization_applied: bool,
    tweaks_desired: bool,
    tweaks_args: CpuFrameTempArgs,
    tweaks_fail_streak: u32,
    tweaks_retry_after: Option<Instant>,
    tweaks_corrupt_sig: Option<(u64, u128)>,
    power_lock_active: bool,
    power_lock_ready: bool,
    power_locked_guid: String,
    power_guard_ticks: u32,
    last_action: String,
    last_error: String,
}

impl Default for EngineState {
    fn default() -> Self {
        Self {
            monitor_running: false,
            session_modified: false,
            target_generation: 1,
            target_display: DEFAULT_GAME_DISPLAY.to_string(),
            target_custom: false,
            target_exe: String::new(),
            game_running: false,
            game_pid: None,
            game_start_ticks: 0,
            game_exe: String::new(),
            game_instances: 0,
            game_started_at: None,
            delta_running: None,
            delta_observed_utc: None,
            delta_error: String::new(),
            last_delta_instant: None,
            priority_enabled: false,
            priority_applied_count: 0,
            priority_originals: HashMap::new(),
            affinity_mask: 0,
            affinity_rule_status: String::new(),
            affinity_originals: HashMap::new(),
            boost_game_power: false,
            game_power_applied_count: 0,
            game_power_has_error: false,
            game_power_status: "未启用".to_string(),
            dwm: DwmMonitorSnapshot::default(),
            dwm_last_attempt: None,
            dwm_auto_attempted: false,
            dwm_in_progress: false,
            dwm_cancel: None,
            // Defer filesystem inspection until after `hello` sets HOST_DATA_DIR (zero writes on `--describe`).
            temp_optimization_applied: false,
            tweaks_desired: false,
            tweaks_args: CpuFrameTempArgs::default(),
            tweaks_fail_streak: 0,
            tweaks_retry_after: None,
            tweaks_corrupt_sig: None,
            power_lock_active: false,
            power_lock_ready: false,
            power_locked_guid: String::new(),
            power_guard_ticks: 0,
            last_action: String::new(),
            last_error: String::new(),
        }
    }
}

pub struct CpuFrameEngine {
    state: Mutex<EngineState>,
    automation_gate: Mutex<()>,
    monitor_signal: Arc<(Mutex<bool>, Condvar)>,
    monitor_thread: Mutex<Option<JoinHandle<()>>>,
}

impl CpuFrameEngine {
    pub fn new() -> Arc<Self> {
        Arc::new(Self {
            state: Mutex::new(EngineState::default()),
            automation_gate: Mutex::new(()),
            monitor_signal: Arc::new((Mutex::new(false), Condvar::new())),
            monitor_thread: Mutex::new(None),
        })
    }

    pub fn mark_session_modified(&self) {
        if let Ok(mut s) = self.state.lock() {
            s.session_modified = true;
        }
    }

    pub fn clear_session_modified(&self) {
        if let Ok(mut s) = self.state.lock() {
            s.session_modified = false;
        }
    }

    pub fn is_session_modified(&self) -> bool {
        self.state.lock().map(|s| s.session_modified).unwrap_or(false)
    }

    fn refresh_delta_observation_locked(s: &mut EngineState) {
        let stale = s
            .last_delta_instant
            .map(|t| t.elapsed() >= Duration::from_secs(2))
            .unwrap_or(true);
        if !stale {
            return;
        }
        s.last_delta_instant = Some(Instant::now());
        s.delta_observed_utc = Some(utc_now_iso8601());
        match find_processes_matching(DEFAULT_GAME_PROCESS, None) {
            Ok(list) => {
                s.delta_running = Some(!list.is_empty());
                s.delta_error.clear();
            }
            Err(e) => {
                s.delta_running = None;
                s.delta_error = format!("三角洲进程查询失败：{e}");
            }
        }
    }

    fn sync_target_locked(s: &mut EngineState, cfg: &SettingsView) {
        let want_custom = cfg.custom_mode && !cfg.custom_exe.trim().is_empty();
        let want_exe = if want_custom {
            cfg.custom_exe.trim().to_string()
        } else {
            String::new()
        };
        if s.target_custom != want_custom || !same_path(&s.target_exe, &want_exe) {
            s.target_generation += 1;
            s.target_custom = want_custom;
            s.target_exe = want_exe.clone();
            s.target_display = if want_custom {
                Path::new(&want_exe)
                    .file_stem()
                    .and_then(|n| n.to_str())
                    .unwrap_or("自定义目标")
                    .to_string()
            } else {
                DEFAULT_GAME_DISPLAY.to_string()
            };
        }
    }

    fn target_processes_locked(s: &EngineState) -> Vec<ProcIdentity> {
        if s.target_custom && !s.target_exe.is_empty() {
            let stem = Path::new(&s.target_exe)
                .file_stem()
                .and_then(|n| n.to_str())
                .unwrap_or("");
            find_processes_matching(stem, Some(&s.target_exe)).unwrap_or_default()
        } else {
            find_processes_matching(DEFAULT_GAME_PROCESS, None).unwrap_or_default()
        }
    }

    pub fn snapshot(&self) -> CpuFrameStatusSnapshot {
        let mut s = self.state.lock().unwrap();
        Self::refresh_delta_observation_locked(&mut s);
        let (pending_gp, gp_read_err) = game_power_pending_state();
        let temp_applied =
            is_foreground_boost_applied() || is_power_save_latency_applied() || has_corrupt_reg_backup();
        s.temp_optimization_applied = temp_applied;
        let mut dwm = s.dwm.clone();
        if !s.monitor_running {
            dwm.monitoring = false;
        }
        let gp_status = if gp_read_err {
            if s.game_power_has_error && !s.game_power_status.is_empty() {
                s.game_power_status.clone()
            } else {
                "游戏节能恢复记录不可读，已保留原文件。".to_string()
            }
        } else if s.monitor_running && s.boost_game_power && pending_gp == 0 && !s.game_running {
            "已配置 · 等待游戏启动".to_string()
        } else {
            s.game_power_status.clone()
        };
        CpuFrameStatusSnapshot {
            module: "cpuframe".to_string(),
            module_version: APP_VERSION_NUMERIC.to_string(),
            monitor_running: s.monitor_running,
            target_generation: s.target_generation,
            target_display_name: s.target_display.clone(),
            is_custom_target: s.target_custom,
            target_executable_path: s.target_exe.clone(),
            game_running: s.game_running,
            delta_force_running: s.delta_running,
            delta_force_observed_utc: s.delta_observed_utc.clone(),
            delta_force_observation_error: s.delta_error.clone(),
            game_pid: s.game_pid,
            game_start_time_utc_ticks: s.game_start_ticks,
            game_executable_path: s.game_exe.clone(),
            game_instance_count: s.game_instances,
            priority_enabled: s.priority_enabled,
            priority_applied: if s.priority_applied_count > 0 {
                "High".to_string()
            } else {
                String::new()
            },
            priority_applied_count: s.priority_applied_count,
            affinity_rule_enabled: s.affinity_mask != 0,
            affinity_rule_mask: s.affinity_mask,
            game_power_applied_count: s.game_power_applied_count,
            game_power_restore_pending: pending_gp,
            game_power_has_error: s.game_power_has_error || gp_read_err,
            game_power_status: gp_status,
            memory_clean_status: "旧帧格内存清理已下线。".to_string(),
            dwm_restarted_this_session: dwm.restarted_this_game,
            dwm,
            temp_optimization_applied: s.temp_optimization_applied,
            power_lock_active: s.power_lock_active,
            power_locked_scheme_guid: s.power_locked_guid.clone(),
            last_action: s.last_action.clone(),
            last_error: s.last_error.clone(),
            updated_utc: utc_now_iso8601(),
        }
    }

    pub fn start_monitor(self: &Arc<Self>) -> (bool, String) {
        {
            let mut s = self.state.lock().unwrap();
            if s.monitor_running {
                return (true, "游戏监控已在运行。".to_string());
            }
            s.monitor_running = true;
            s.last_action = "游戏监控已启动。".to_string();
        }
        {
            let (lock, _) = &*self.monitor_signal;
            *lock.lock().unwrap() = false;
        }
        let engine = Arc::clone(self);
        let signal = Arc::clone(&self.monitor_signal);
        let handle = std::thread::spawn(move || {
            let (lock, cvar) = &*signal;
            loop {
                if *lock.lock().unwrap() {
                    break;
                }
                engine.tick();
                let guard = lock.lock().unwrap();
                let (guard, _) = cvar
                    .wait_timeout_while(guard, Duration::from_secs(2), |stopped| !*stopped)
                    .unwrap();
                if *guard {
                    break;
                }
            }
        });
        *self.monitor_thread.lock().unwrap() = Some(handle);
        (true, "游戏监控已启动。".to_string())
    }

    pub fn stop_monitor(&self) -> (bool, String) {
        {
            let (lock, cvar) = &*self.monitor_signal;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
        if let Some(h) = self.monitor_thread.lock().unwrap().take() {
            let _ = h.join();
        }
        let mut s = self.state.lock().unwrap();
        if let Some(tok) = s.dwm_cancel.take() {
            tok.cancel();
        }
        s.monitor_running = false;
        s.game_started_at = None;
        s.dwm_auto_attempted = false;
        s.dwm.monitoring = false;
        s.dwm.message = "游戏监控已停止，DWM 自动重启已停用".to_string();
        let gp_ok = Self::sync_game_power_locked(&mut s, &[]);
        s.last_action = "游戏监控已停止。".to_string();
        if gp_ok {
            (true, "游戏监控已停止，游戏节能请求已收尾。".to_string())
        } else {
            (
                false,
                format!("监控已停止，但收尾未完成：{}", s.game_power_status),
            )
        }
    }

    fn tick(self: &Arc<Self>) {
        if offline_mode_blocks_normal_automation() {
            return;
        }
        let mut spawn_auto_dwm: Option<CancelToken> = None;
        {
            let _guard = self.automation_gate.lock().unwrap();
            if offline_mode_blocks_normal_automation() {
                return;
            }
            let cfg = load_settings_view();
            let mut s = self.state.lock().unwrap();
            Self::sync_target_locked(&mut s, &cfg);
            Self::refresh_delta_observation_locked(&mut s);

            let was_running = s.game_running;
            let procs = Self::target_processes_locked(&s);
            s.game_instances = procs.len() as i32;
            if let Some(first) = procs.first() {
                s.game_running = true;
                s.game_pid = Some(first.pid as i32);
                s.game_start_ticks = first.start_time_utc_ticks;
                s.game_exe = first.executable_path.clone();
                if !was_running || s.game_started_at.is_none() {
                    s.game_started_at = Some(Instant::now());
                }
            } else {
                s.game_running = false;
                s.game_pid = None;
                s.game_start_ticks = 0;
                s.game_exe.clear();
                s.game_started_at = None;
                s.dwm_auto_attempted = false;
                s.dwm.restarted_this_game = false;
            }

            // 1) Auto priority
            s.priority_enabled = cfg.game_priority_enabled;
            if s.priority_enabled && !procs.is_empty() {
                let _ = Self::apply_priority_core_locked(&mut s, &procs);
            } else {
                let _ = Self::restore_priorities_locked(&mut s);
            }

            // 2) Soft affinity rule (yields to CCD scheduling if active)
            let want_mask = if cfg.game_affinity_enabled {
                cfg.game_affinity_mask
            } else {
                0
            };
            s.affinity_mask = want_mask;
            if !ccd_owns_affinity(&cfg) {
                let (_, msg) = Self::apply_affinity_locked(&mut s, want_mask, &procs);
                s.affinity_rule_status = msg;
            } else if want_mask != 0 {
                s.affinity_rule_status = "独立亲和性规则已让位，当前由专属调度控制。".to_string();
            }

            // 3) Game power throttling (EXECUTION_SPEED)
            let want_gp =
                s.boost_game_power && cfg.frame_active && cfg.game_power_throttling_disabled;
            let gp_targets = if want_gp { procs.as_slice() } else { &[] };
            Self::sync_game_power_locked(&mut s, gp_targets);

            // 4) DWM auto-restart watchdog on game start
            let want_dwm = cfg.frame_active && cfg.dwm_restart_on_game_start && s.monitor_running;
            s.dwm.monitoring = want_dwm;
            if !want_dwm {
                if !s.dwm.checking_after_restart && !s.dwm.has_error {
                    s.dwm.message = "未启用".to_string();
                }
            } else if s.game_running && !s.dwm_auto_attempted && !s.dwm_in_progress {
                if let Some(reason) = emergency_block_reason("cpuframe.dwm.restart") {
                    s.dwm_auto_attempted = true;
                    s.dwm.has_error = true;
                    s.dwm.message = reason;
                    s.dwm.updated_utc = utc_now_iso8601();
                } else {
                    let delay_secs = current_emergency_decision().dwm_delay_seconds().max(5) as u64;
                    let elapsed = s.game_started_at.map(|t| t.elapsed()).unwrap_or_default();
                    if elapsed >= Duration::from_secs(delay_secs) {
                        let tok = CancelToken::new();
                        s.dwm_auto_attempted = true;
                        s.dwm_cancel = Some(tok.clone());
                        spawn_auto_dwm = Some(tok);
                    } else {
                        let remain = delay_secs.saturating_sub(elapsed.as_secs());
                        s.dwm.message = format!("已检测到游戏，将在 {remain} 秒后自动重启 DWM…");
                        s.dwm.updated_utc = utc_now_iso8601();
                    }
                }
            } else if !s.game_running && !s.dwm.checking_after_restart {
                s.dwm.has_error = false;
                s.dwm.message = "已启用，等待目标游戏启动后自动重启 DWM".to_string();
                s.dwm.updated_utc = utc_now_iso8601();
            }

            // 5) Power plan guard every 15 ticks (~30s), avoiding re-entrant automation_gate lock!
            let mut power_guard_expected: Option<String> = None;
            let mut disable_power_lock = false;
            if cfg.frame_active && cfg.power_lock_enabled {
                if s.power_lock_ready && s.power_lock_active {
                    s.power_guard_ticks += 1;
                    if s.power_guard_ticks >= 15 {
                        s.power_guard_ticks = 0;
                        power_guard_expected = Some(s.power_locked_guid.clone());
                    }
                }
            } else if s.power_lock_active {
                disable_power_lock = true;
            }

            // 6) Temp tweaks desired reconciliation snapshot (with backoff when corrupt/failing)
            let want_tweaks_reconcile = (s.tweaks_desired && !s.temp_optimization_applied)
                || (!s.tweaks_desired && s.temp_optimization_applied);
            let tweaks_due = if !want_tweaks_reconcile {
                false
            } else if let Some(retry_at) = s.tweaks_retry_after {
                let cur_sig = reg_backup_file_signature();
                let sig_changed = s.tweaks_corrupt_sig.is_some() && cur_sig != s.tweaks_corrupt_sig;
                if sig_changed {
                    s.tweaks_retry_after = None;
                    s.tweaks_corrupt_sig = None;
                    s.tweaks_fail_streak = 0;
                    true
                } else {
                    Instant::now() >= retry_at
                }
            } else {
                true
            };
            let tweaks_action: Option<Option<CpuFrameTempArgs>> = if !tweaks_due {
                None
            } else if s.tweaks_desired && !s.temp_optimization_applied {
                Some(Some(s.tweaks_args.clone()))
            } else if !s.tweaks_desired && s.temp_optimization_applied {
                Some(None)
            } else {
                None
            };

            drop(s);

            if let Some(expected) = power_guard_expected {
                let schemes = list_power_schemes();
                if let Some(active) = schemes.iter().find(|p| p.is_active) {
                    if !active.guid.eq_ignore_ascii_case(&expected)
                        && schemes
                            .iter()
                            .any(|p| p.guid.eq_ignore_ascii_case(&expected))
                    {
                        let _ = set_active_power_scheme_native(&expected);
                    }
                }
                let _ = verify_and_restore_power_scheme_content(&expected);
            } else if disable_power_lock {
                let _ = self.set_power_lock_locked(false, "");
            }

            if let Some(action) = tweaks_action {
                match action {
                    Some(args) => {
                        let _ = self.apply_tweaks_locked(&args);
                    }
                    None => {
                        let _ = self.revert_tweaks_locked();
                    }
                }
            }
        }

        if let Some(tok) = spawn_auto_dwm {
            let engine = Arc::clone(self);
            std::thread::spawn(move || {
                if tok.is_cancelled() || offline_mode_blocks_normal_automation() {
                    return;
                }
                let _ = engine.restart_dwm(&tok);
            });
        }
    }

    fn apply_priority_core_locked(s: &mut EngineState, procs: &[ProcIdentity]) -> Vec<String> {
        let mut applied = 0i32;
        let mut failures = Vec::new();
        for id in procs {
            if let Some((saved_id, _)) = s.priority_originals.get(&id.pid) {
                if saved_id.start_time_utc_ticks != id.start_time_utc_ticks {
                    s.priority_originals.remove(&id.pid);
                }
            }
            match set_priority_class_verified(id, HIGH_PRIORITY_CLASS) {
                Ok(orig) => {
                    if !is_high_priority(orig) {
                        s.priority_originals
                            .entry(id.pid)
                            .or_insert_with(|| (id.clone(), orig));
                    }
                    applied += 1;
                }
                Err(e) => {
                    let msg = format!("PID {}：{e}", id.pid);
                    s.last_error = format!("优先级提升失败：{msg}");
                    failures.push(msg);
                }
            }
        }
        s.priority_applied_count = applied;
        failures
    }

    fn restore_priorities_locked(s: &mut EngineState) -> Vec<String> {
        let mut failures = Vec::new();
        let keys: Vec<u32> = s.priority_originals.keys().copied().collect();
        for pid in keys {
            let Some((saved_id, orig_class)) = s.priority_originals.get(&pid).cloned() else {
                continue;
            };
            match query_process_identity_checked(pid) {
                Ok(None) => {
                    s.priority_originals.remove(&pid);
                }
                Ok(Some(cur)) if cur.start_time_utc_ticks != saved_id.start_time_utc_ticks => {
                    s.priority_originals.remove(&pid);
                }
                Ok(Some(_)) => match set_priority_class_verified(&saved_id, orig_class) {
                    Ok(_) => {
                        s.priority_originals.remove(&pid);
                    }
                    Err(e) => {
                        failures.push(format!("PID {pid} 还原失败：{e}"));
                    }
                },
                Err(e) => {
                    failures.push(format!("PID {pid} 身份复核失败：{e}"));
                }
            }
        }
        s.priority_applied_count = 0;
        failures
    }

    pub fn apply_priority(&self, enabled: bool) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let mut s = self.state.lock().unwrap();
        let procs = Self::target_processes_locked(&s);
        if !enabled {
            for id in &procs {
                if let Some(cur) = get_priority_class(id.pid) {
                    if is_high_priority(cur) {
                        let has_backup = s
                            .priority_originals
                            .get(&id.pid)
                            .is_some_and(|(sid, _)| sid.start_time_utc_ticks == id.start_time_utc_ticks);
                        if !has_backup {
                            return (
                                false,
                                format!("目标 PID {} 已是 High，但没有本工具原优先级备份；未关闭自动优先级。", id.pid),
                            );
                        }
                    }
                }
            }
            let failures = Self::restore_priorities_locked(&mut s);
            if !failures.is_empty() || !s.priority_originals.is_empty() {
                let msg = format!("自动优先级还原未完成：{}", failures.join("；"));
                s.last_error = msg.clone();
                return (false, msg);
            }
            s.priority_enabled = false;
            return (true, "自动优先级已关闭，已还原原优先级。".to_string());
        }
        s.priority_enabled = true;
        if procs.is_empty() {
            return (
                true,
                "自动优先级已就绪：目标游戏启动后由监控自动提升。".to_string(),
            );
        }
        let failures = Self::apply_priority_core_locked(&mut s, &procs);
        if !failures.is_empty() {
            let msg = format!(
                "优先级提升未全部成功（成功 {}/{}）：{}",
                s.priority_applied_count,
                procs.len(),
                failures.join("；")
            );
            s.last_error = msg.clone();
            return (false, msg);
        }
        let msg = format!("已提升 {} 个目标实例的优先级为 High。", s.priority_applied_count);
        s.last_action = msg.clone();
        (true, msg)
    }

    fn apply_affinity_locked(
        s: &mut EngineState,
        mask: u64,
        procs: &[ProcIdentity],
    ) -> (bool, String) {
        if mask == 0 {
            let mut failures = Vec::new();
            let keys: Vec<u32> = s.affinity_originals.keys().copied().collect();
            for pid in keys {
                let Some((saved_start, orig_ids)) = s.affinity_originals.get(&pid).cloned() else {
                    continue;
                };
                match query_process_identity_checked(pid) {
                    Ok(None) => {
                        s.affinity_originals.remove(&pid);
                    }
                    Ok(Some(cur)) if cur.start_time_utc_ticks != saved_start => {
                        s.affinity_originals.remove(&pid);
                    }
                    Ok(Some(cur)) => match restore_process_cpu_sets_verified(&cur, &orig_ids) {
                        Ok(()) => {
                            s.affinity_originals.remove(&pid);
                        }
                        Err(e) => {
                            failures.push(format!("PID {pid} 还原失败：{e}"));
                        }
                    },
                    Err(e) => {
                        failures.push(format!("PID {pid} 身份复核失败：{e}"));
                    }
                }
            }
            if !failures.is_empty() || !s.affinity_originals.is_empty() {
                let msg = format!(
                    "CPU 软锁核规则（CPU Sets）还原未完成：{}",
                    failures.join("；")
                );
                s.last_error = msg.clone();
                return (false, msg);
            }
            return (true, "CPU 软锁核规则（CPU Sets）已解除并还原。".to_string());
        }
        if procs.is_empty() {
            return (true, "CPU 软锁核规则（CPU Sets）已就绪，等待目标游戏启动。".to_string());
        }
        let mut applied = 0usize;
        let mut failures = Vec::new();
        for id in procs {
            if let Some((saved_start, _)) = s.affinity_originals.get(&id.pid) {
                if *saved_start != id.start_time_utc_ticks {
                    s.affinity_originals.remove(&id.pid);
                }
            }
            match set_process_cpu_sets_verified(id, mask) {
                Ok((orig, changed)) => {
                    if changed {
                        s.affinity_originals
                            .entry(id.pid)
                            .or_insert((id.start_time_utc_ticks, orig));
                    }
                    applied += 1;
                }
                Err(e) => {
                    let msg = format!("PID {}：{e}", id.pid);
                    s.last_error = format!("CPU 软锁核应用失败：{msg}");
                    failures.push(msg);
                }
            }
        }
        if !failures.is_empty() {
            return (
                false,
                format!(
                    "CPU 软锁核规则（CPU Sets）应用失败（成功 {applied}/{}）：{}",
                    procs.len(),
                    failures.join("；")
                ),
            );
        }
        (
            true,
            format!("CPU 软锁核规则（CPU Sets）已应用于 {applied} 个目标实例（掩码 0x{mask:X}）。"),
        )
    }

    pub fn apply_affinity(&self, mask: u64) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        if mask != 0 {
            if offline_mode_blocks_normal_automation() {
                let msg = "脱机模式或恢复流程中，独立亲和性规则已暂停。".to_string();
                let mut s = self.state.lock().unwrap();
                s.affinity_rule_status = msg.clone();
                s.last_error = msg.clone();
                return (false, msg);
            }
            let cfg = load_settings_view();
            if ccd_owns_affinity(&cfg) {
                let msg = "独立亲和性规则已让位，当前由专属调度控制。".to_string();
                let mut s = self.state.lock().unwrap();
                s.affinity_mask = mask;
                s.affinity_rule_status = msg.clone();
                s.last_action = msg.clone();
                return (true, msg);
            }
        }
        let mut s = self.state.lock().unwrap();
        s.affinity_mask = mask;
        let procs = Self::target_processes_locked(&s);
        let (ok, msg) = Self::apply_affinity_locked(&mut s, mask, &procs);
        s.affinity_rule_status = msg.clone();
        s.last_action = msg.clone();
        (ok, msg)
    }

    pub fn can_restore_affinity_rule(&self, expected_mask: u64) -> (bool, String) {
        let s = self.state.lock().unwrap();
        let expected_ids = mask_to_group0_cpu_set_ids(expected_mask);
        for id in Self::target_processes_locked(&s) {
            match get_process_cpu_set_ids(id.pid) {
                Err(e) => {
                    return (
                        false,
                        format!("无法检查目标 PID {} 的 CPU 集合软锁核：{e}", id.pid),
                    );
                }
                Ok(cur_ids) => {
                    let has_backup = s
                        .affinity_originals
                        .get(&id.pid)
                        .is_some_and(|(st, _)| *st == id.start_time_utc_ticks);
                    if !cur_ids.is_empty() && !has_backup {
                        return if !expected_ids.is_empty() && cur_ids == expected_ids {
                            (
                                false,
                                format!("PID {} 正在使用软锁核掩码，但没有本工具原值备份。", id.pid),
                            )
                        } else {
                            (
                                false,
                                format!("PID {} 已有自定义 CPU 集合，无法确认归属。", id.pid),
                            )
                        };
                    }
                }
            }
        }
        (true, String::new())
    }

    pub fn has_affinity_pending(&self) -> bool {
        !self.state.lock().unwrap().affinity_originals.is_empty()
    }

    fn sync_game_power_locked(s: &mut EngineState, wanted: &[ProcIdentity]) -> bool {
        s.game_power_applied_count = 0;
        let path = game_power_backup_path();
        let _mutex = match acquire_game_power_mutex(&path) {
            Ok(g) => g,
            Err(e) => {
                s.game_power_has_error = true;
                s.game_power_status = format!("游戏节能交接失败：{e}");
                return false;
            }
        };
        let (ok, applied_count, status) = sync_game_power_core(&path, &NativeGamePowerApi, wanted);
        s.game_power_applied_count = applied_count;
        s.game_power_has_error = !ok;
        s.game_power_status = status;
        ok
    }

    pub fn apply_game_power(&self, eco_qos: bool) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let cfg = load_settings_view();
        let mut s = self.state.lock().unwrap();
        s.boost_game_power = eco_qos;
        let procs = if eco_qos
            && cfg.frame_active
            && cfg.game_power_throttling_disabled
            && !offline_mode_blocks_normal_automation()
        {
            Self::target_processes_locked(&s)
        } else {
            Vec::new()
        };
        let ok = Self::sync_game_power_locked(&mut s, &procs);
        let msg = s.game_power_status.clone();
        if ok {
            s.last_action = format!("游戏进程电源限制：{msg}");
        } else {
            s.last_error = format!("游戏进程电源限制未完成：{msg}");
        }
        (ok, msg)
    }

    pub fn restart_dwm(&self, cancel: &CancelToken) -> (bool, String) {
        if cancel.is_cancelled() {
            let mut s = self.state.lock().unwrap();
            s.dwm.checking_after_restart = false;
            s.dwm.message = "DWM 重启已取消，未终止 DWM。".to_string();
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, s.dwm.message.clone());
        }
        if offline_mode_blocks_normal_automation() {
            let mut s = self.state.lock().unwrap();
            s.dwm.checking_after_restart = false;
            s.dwm.message = "脱机模式或恢复流程中，已阻止 DWM 重启。".to_string();
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, s.dwm.message.clone());
        }
        if let Some(reason) = emergency_block_reason("cpuframe.dwm.restart") {
            let mut s = self.state.lock().unwrap();
            s.dwm.has_error = true;
            s.dwm.message = reason.clone();
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, reason);
        }
        {
            let mut s = self.state.lock().unwrap();
            if s.dwm_in_progress {
                return (false, "DWM 重启正在进行中，未重复执行。".to_string());
            }
            if let Some(last) = s.dwm_last_attempt {
                if last.elapsed() < Duration::from_secs(60) {
                    return (
                        false,
                        "DWM 重启冷却中（两次至少间隔 60 秒），未重复执行。".to_string(),
                    );
                }
            }
            s.dwm_in_progress = true;
        }
        struct DwmGuard<'a>(&'a CpuFrameEngine);
        impl Drop for DwmGuard<'_> {
            fn drop(&mut self) {
                let mut s = self.0.state.lock().unwrap();
                s.dwm_in_progress = false;
                s.dwm_cancel = None;
            }
        }
        let _dwm_guard = DwmGuard(self);
        let session = current_session_id();
        let sysdir = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
        let expected_image = format!(r"{sysdir}\System32\dwm.exe");

        let read_current_dwm = || -> Result<(ProcIdentity, f64, Option<f64>), String> {
            let list = find_processes_matching("dwm", Some(&expected_image))?;
            let matching: Vec<_> = list.into_iter().filter(|p| p.session_id == session).collect();
            if matching.len() != 1 {
                return Err("当前桌面会话未找到唯一的 DWM 进程。".to_string());
            }
            query_process_cpu_and_ws(matching[0].pid)
                .ok_or_else(|| "无法读取 DWM CPU/内存状态。".to_string())
        };

        let (old_id, _, _) = match read_current_dwm() {
            Ok(v) => v,
            Err(e) => {
                let mut s = self.state.lock().unwrap();
                s.dwm.has_error = true;
                s.dwm.message = format!("DWM 检测/重启失败：{e}");
                s.dwm.updated_utc = utc_now_iso8601();
                return (false, s.dwm.message.clone());
            }
        };

        // Re-check cancellation and offline mode immediately before killing DWM.
        if cancel.is_cancelled() {
            let mut s = self.state.lock().unwrap();
            s.dwm.checking_after_restart = false;
            s.dwm.message = "DWM 重启已取消，未终止 DWM。".to_string();
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, s.dwm.message.clone());
        }
        if offline_mode_blocks_normal_automation() {
            let mut s = self.state.lock().unwrap();
            s.dwm.checking_after_restart = false;
            s.dwm.message = "脱机模式或恢复流程中，已阻止 DWM 重启。".to_string();
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, s.dwm.message.clone());
        }

        {
            let mut s = self.state.lock().unwrap();
            s.dwm_last_attempt = Some(Instant::now());
        }
        if let Err(e) = terminate_verified_dwm(&old_id, &expected_image, session) {
            let mut s = self.state.lock().unwrap();
            s.dwm.has_error = true;
            s.dwm.message = format!("DWM 重启未完成：{e}");
            s.dwm.updated_utc = utc_now_iso8601();
            return (false, s.dwm.message.clone());
        }

        {
            let mut s = self.state.lock().unwrap();
            s.dwm.checking_after_restart = true;
            s.dwm.restart_count += 1;
            s.dwm.restarted_this_game = true;
            s.dwm.has_error = false;
            s.dwm.message = "已请求重启 DWM，等待新进程及 CPU 复查…".to_string();
            s.dwm.updated_utc = utc_now_iso8601();
        }

        let start = Instant::now();
        let mut replacement: Option<(ProcIdentity, Instant)> = None;
        let mut sample_start: Option<(f64, Instant)> = None;

        while start.elapsed() < Duration::from_secs(45) {
            if cancel.is_cancelled() {
                let mut s = self.state.lock().unwrap();
                s.dwm.checking_after_restart = false;
                s.dwm.has_error = true;
                s.dwm.message = "DWM 复查已取消".to_string();
                s.dwm.updated_utc = utc_now_iso8601();
                return (false, s.dwm.message.clone());
            }
            std::thread::sleep(Duration::from_millis(300));
            let Ok((cur_id, cpu_s, ws)) = read_current_dwm() else {
                continue;
            };
            {
                let mut s = self.state.lock().unwrap();
                s.dwm.pid = Some(cur_id.pid as i32);
                s.dwm.working_set_mi_b = ws;
                s.dwm.updated_utc = utc_now_iso8601();
            }
            if cur_id == old_id {
                if start.elapsed() >= Duration::from_secs(30) {
                    let mut s = self.state.lock().unwrap();
                    s.dwm.checking_after_restart = false;
                    s.dwm.has_error = true;
                    s.dwm.message = "30 秒内未确认 DWM 更换为新进程，请手动核对。".to_string();
                    return (false, s.dwm.message.clone());
                }
                continue;
            }
            let rep_since = match &replacement {
                Some((r, t)) if r == &cur_id => *t,
                _ => {
                    let now = Instant::now();
                    replacement = Some((cur_id.clone(), now));
                    sample_start = None;
                    now
                }
            };
            if rep_since.elapsed() < Duration::from_secs(8) {
                continue;
            }
            match sample_start {
                None => sample_start = Some((cpu_s, Instant::now())),
                Some((s0, t0)) if t0.elapsed() >= Duration::from_secs(3) => {
                    let pct = ((cpu_s - s0) / t0.elapsed().as_secs_f64() * 100.0).max(0.0);
                    let mut s = self.state.lock().unwrap();
                    s.dwm.checking_after_restart = false;
                    s.dwm.cpu_core_percent = Some(pct);
                    s.dwm.updated_utc = utc_now_iso8601();
                    if pct >= 50.0 {
                        s.dwm.has_error = true;
                        s.dwm.message =
                            format!("DWM 已更换为新进程，但复查 CPU 仍高（单核口径 {pct:.1}%）；未确认恢复。");
                        return (false, s.dwm.message.clone());
                    } else {
                        s.dwm.has_error = false;
                        s.dwm.message = format!("DWM 已重启并复查（CPU 单核口径 {pct:.1}%）");
                        return (true, s.dwm.message.clone());
                    }
                }
                _ => {}
            }
        }

        let mut s = self.state.lock().unwrap();
        s.dwm.checking_after_restart = false;
        s.dwm.has_error = true;
        s.dwm.message = "DWM 重启后复查超时，未确认恢复；请手动核对，必要时注销或重启电脑。".to_string();
        (false, s.dwm.message.clone())
    }

    pub fn apply_tweaks(&self, args: &CpuFrameTempArgs) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        self.apply_tweaks_locked(args)
    }

    fn apply_tweaks_locked(&self, args: &CpuFrameTempArgs) -> (bool, String) {
        {
            let mut s = self.state.lock().unwrap();
            s.tweaks_desired = true;
            s.tweaks_args = args.clone();
            s.tweaks_retry_after = None;
            s.tweaks_corrupt_sig = None;
        }
        let (ok, msg) = apply_tweaks(args);
        let corrupt = has_corrupt_reg_backup();
        let sig = if corrupt { reg_backup_file_signature() } else { None };
        let mut s = self.state.lock().unwrap();
        s.temp_optimization_applied =
            is_foreground_boost_applied() || is_power_save_latency_applied() || corrupt;
        if ok {
            s.tweaks_fail_streak = 0;
            s.tweaks_retry_after = None;
            s.tweaks_corrupt_sig = None;
            s.last_action = format!("帧格临时优化：{msg}");
        } else {
            s.tweaks_fail_streak = s.tweaks_fail_streak.saturating_add(1);
            s.tweaks_retry_after =
                Some(Instant::now() + tweaks_backoff_duration(s.tweaks_fail_streak, corrupt));
            s.tweaks_corrupt_sig = sig;
            s.last_error = format!("帧格临时优化失败:{msg}");
        }
        (ok, msg)
    }

    pub fn revert_tweaks(&self) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        self.revert_tweaks_locked()
    }

    fn revert_tweaks_locked(&self) -> (bool, String) {
        {
            let mut s = self.state.lock().unwrap();
            s.tweaks_desired = false;
            s.tweaks_retry_after = None;
            s.tweaks_corrupt_sig = None;
        }
        let (ok, msg) = revert_tweaks();
        let corrupt = has_corrupt_reg_backup();
        let sig = if corrupt { reg_backup_file_signature() } else { None };
        let mut s = self.state.lock().unwrap();
        s.temp_optimization_applied =
            is_foreground_boost_applied() || is_power_save_latency_applied() || corrupt;
        if ok {
            s.tweaks_fail_streak = 0;
            s.tweaks_retry_after = None;
            s.tweaks_corrupt_sig = None;
            s.last_action = format!("帧格临时优化还原：{msg}");
        } else {
            s.tweaks_fail_streak = s.tweaks_fail_streak.saturating_add(1);
            s.tweaks_retry_after =
                Some(Instant::now() + tweaks_backoff_duration(s.tweaks_fail_streak, corrupt));
            s.tweaks_corrupt_sig = sig;
            s.last_error = format!("帧格临时优化还原失败:{msg}");
        }
        (ok, msg)
    }

    pub fn set_power_lock(&self, enabled: bool, target_guid: &str) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        self.set_power_lock_locked(enabled, target_guid)
    }

    fn set_power_lock_locked(&self, enabled: bool, target_guid: &str) -> (bool, String) {
        if !enabled {
            let cfg = load_settings_view();
            {
                let mut s = self.state.lock().unwrap();
                s.power_lock_active = false;
                s.power_lock_ready = false;
            }
            if !has_power_scheme_snapshot() && !cfg.power_restore_pending {
                return (true, String::new());
            }
            let Some(prev) = read_snapshot_previous_scheme(&cfg.power_prev_guid) else {
                return (
                    false,
                    "电源计划还原未完成：原计划记录缺失或冲突，已保留记录。请人工核对。".to_string(),
                );
            };
            let schemes = list_power_schemes();
            if !schemes.iter().any(|p| p.guid.eq_ignore_ascii_case(&prev)) {
                return (
                    false,
                    "无法核实原活动电源计划，已保留记录。请人工核对。".to_string(),
                );
            }
            let snap_scheme = match read_existing_snapshot_scheme() {
                Ok(Some((sch, _))) if !sch.trim().is_empty() => Some(sch),
                Ok(_) => None,
                Err(e) => {
                    return (
                        false,
                        format!("电源计划还原未完成，已保留恢复记录：{e}"),
                    );
                }
            };
            let expected = {
                let s = self.state.lock().unwrap();
                resolve_unlock_expected_scheme(
                    &s.power_locked_guid,
                    &cfg.power_locked_guid,
                    snap_scheme.as_deref(),
                    &prev,
                )
            };
            let (cok, cmsg) = verify_and_restore_power_scheme_content(&expected);
            let rok = if !cok || schemes.iter().any(|p| p.is_active && p.guid.eq_ignore_ascii_case(&prev)) {
                Ok(())
            } else {
                set_active_power_scheme_native(&prev)
            };
            let (dok, dmsg) = if cok && rok.is_ok() {
                discard_power_scheme_snapshot()
            } else {
                (true, String::new())
            };
            if cok && rok.is_ok() && dok {
                let _ = update_settings_json(|m| {
                    m.insert("FramePowerPreviousSchemeGuid".to_string(), Value::String(String::new()));
                    m.insert("FramePowerLockedSchemeGuid".to_string(), Value::String(String::new()));
                    m.insert("FramePowerRestorePending".to_string(), Value::Bool(false));
                });
                let mut s = self.state.lock().unwrap();
                s.power_locked_guid.clear();
                s.last_action = "电源计划已还原，锁定解除。".to_string();
                return (true, format!("电源计划已还原为原计划，锁定解除。{cmsg}"));
            }
            let rerr = rok.err().unwrap_or_default();
            return (
                false,
                format!("电源计划还原未完成，已保留恢复记录：{rerr} {cmsg} {dmsg}"),
            );
        }

        // Enable power lock
        let cfg = load_settings_view();
        let schemes = list_power_schemes();
        let Some(active) = schemes.iter().find(|p| p.is_active) else {
            return (false, "无法读取当前电源计划。".to_string());
        };
        let requested_target = target_guid.trim();
        let mut lock_guid = if requested_target.is_empty() {
            active.guid.clone()
        } else {
            requested_target.to_string()
        };
        let is_ultimate_template = lock_guid.eq_ignore_ascii_case(ULTIMATE_TEMPLATE_GUID);
        if is_ultimate_template {
            let cached = cfg.ultimate_power_scheme_guid.trim();
            if !cached.is_empty()
                && Uuid::try_parse(cached).is_ok()
                && schemes.iter().any(|p| p.guid.eq_ignore_ascii_case(cached))
            {
                lock_guid = cached.to_string();
            } else {
                let (code, stdout, stderr) = run_hidden_command(
                    "powercfg.exe",
                    &["/duplicatescheme", ULTIMATE_TEMPLATE_GUID],
                    Duration::from_secs(20),
                );
                if code != 0 {
                    return (false, format!("卓越性能计划导入失败：{stderr}"));
                }
                if let Some(found) = stdout
                    .split_whitespace()
                    .find_map(|tok| {
                        Uuid::try_parse(
                            tok.trim_matches(|c: char| !c.is_ascii_hexdigit() && c != '-'),
                        )
                        .ok()
                    })
                {
                    lock_guid = found.hyphenated().to_string();
                } else {
                    return (false, "卓越性能计划导入后没有取得真实计划 GUID。".to_string());
                }
            }
        } else if !schemes.iter().any(|p| p.guid.eq_ignore_ascii_case(&lock_guid)) {
            return (
                false,
                "选择的电源计划已不存在，请刷新电源计划列表后重新选择。".to_string(),
            );
        }

        // Preserve existing original scheme and snapshot on re-lock; fail closed if existing snapshot is corrupt or mismatched.
        let existing_snapshot = match read_existing_snapshot_scheme() {
            Ok(v) => v,
            Err(e) => {
                return (
                    false,
                    format!("既有电源计划快照不可用，已拒绝覆盖：{e}"),
                );
            }
        };
        let already_pending = cfg.power_restore_pending || existing_snapshot.is_some();
        let effective_prev = match resolve_power_lock_previous_scheme(
            cfg.power_restore_pending,
            &cfg.power_prev_guid,
            existing_snapshot.as_ref(),
            &active.guid,
        ) {
            Ok(prev) => prev,
            Err(e) => return (false, e),
        };

        let mut created_snapshot = false;
        if let Some((ref snap_scheme, _)) = existing_snapshot {
            if !snap_scheme.eq_ignore_ascii_case(&lock_guid) {
                return (
                    false,
                    format!(
                        "已有未还原的电源计划快照（{snap_scheme}），请先解锁并还原后再锁定新计划。"
                    ),
                );
            }
        } else {
            let (sok, smsg) = snapshot_power_scheme_content(
                &lock_guid,
                cfg.power_save_latency_enabled && cfg.usb_suspend_off_enabled,
                cfg.power_save_latency_enabled && cfg.pcie_aspm_off_enabled,
                &effective_prev,
            );
            if !sok {
                return (false, format!("电源计划内容快照失败，守护未启动：{smsg}"));
            }
            created_snapshot = true;
        }

        // Persist settings ONLY AFTER snapshot succeeds, preserving FramePowerPreviousSchemeGuid on re-lock.
        let preserve_prev = already_pending && is_real_scheme_guid(&cfg.power_prev_guid);
        if let Err(e) = update_settings_json(|m| {
            if is_ultimate_template {
                m.insert(
                    "UltimatePowerSchemeGuid".to_string(),
                    Value::String(lock_guid.clone()),
                );
            }
            m.insert(
                "FramePowerLockTargetGuid".to_string(),
                Value::String(lock_guid.clone()),
            );
            m.insert(
                "FramePowerLockedSchemeGuid".to_string(),
                Value::String(lock_guid.clone()),
            );
            if !preserve_prev {
                m.insert(
                    "FramePowerPreviousSchemeGuid".to_string(),
                    Value::String(effective_prev.clone()),
                );
            }
            m.insert("FramePowerRestorePending".to_string(), Value::Bool(true));
        }) {
            if created_snapshot {
                let _ = discard_power_scheme_snapshot();
            }
            return (false, format!("原计划恢复记录保存失败：{e}"));
        }

        if let Err(e) = set_active_power_scheme_native(&lock_guid) {
            let notes = rollback_failed_power_lock(
                created_snapshot,
                preserve_prev,
                &cfg.power_lock_target_guid,
                &cfg.power_locked_guid,
                &cfg.power_prev_guid,
                cfg.power_restore_pending,
                discard_power_scheme_snapshot,
                update_settings_json,
            );
            let suffix = if notes.is_empty() {
                String::new()
            } else {
                format!("（回滚提示：{}）", notes.join("；"))
            };
            return (false, format!("电源计划锁定失败：{e}{suffix}"));
        }
        let mut s = self.state.lock().unwrap();
        s.power_locked_guid = lock_guid.clone();
        s.power_lock_ready = true;
        s.power_lock_active = true;
        s.power_guard_ticks = 0;
        s.last_action = format!("电源计划已锁定为 {lock_guid}，内容已快照。");
        (true, format!("电源计划已锁定为 {lock_guid}。"))
    }

    pub fn incomplete_power_backups(&self) -> Vec<FrameIncompletePowerBackup> {
        let cfg = load_settings_view();
        let schemes: Vec<String> = list_power_schemes().into_iter().map(|s| s.guid).collect();
        get_incomplete_power_backups(
            cfg.power_restore_pending,
            &cfg.power_prev_guid,
            &cfg.power_locked_guid,
            &schemes,
        )
    }

    pub fn preserve_power_values(&self, confirmed: &[FrameIncompletePowerBackup]) -> (bool, String) {
        let cfg = load_settings_view();
        if cfg.frame_active || self.state.lock().unwrap().power_lock_active {
            return (false, "请先停用帧格及电源守护，再核对保留当前值。".to_string());
        }
        let schemes: Vec<String> = list_power_schemes().into_iter().map(|s| s.guid).collect();
        let (ok, msg) = preserve_current_power_values(
            confirmed,
            cfg.power_restore_pending,
            &cfg.power_prev_guid,
            &cfg.power_locked_guid,
            &schemes,
        );
        if ok {
            let snap_archived = confirmed
                .iter()
                .any(|c| c.file_name == SCHEME_SNAPSHOT_FILE || c.file_name == MISSING_PLAN_RECORD);
            let _ = update_settings_json(|m| {
                m.insert("FramePowerSaveLatencyEnabled".to_string(), Value::Bool(false));
                if snap_archived {
                    m.insert("FramePowerRestorePending".to_string(), Value::Bool(false));
                    m.insert("FramePowerPreviousSchemeGuid".to_string(), Value::String(String::new()));
                    m.insert("FramePowerLockedSchemeGuid".to_string(), Value::String(String::new()));
                    m.insert("FramePowerLockEnabled".to_string(), Value::Bool(false));
                }
            });
            let mut s = self.state.lock().unwrap();
            s.tweaks_desired = false;
            if snap_archived {
                s.power_locked_guid.clear();
                s.power_lock_ready = false;
            }
            return (true, format!("{msg} 降低省电延迟已关闭；未恢复或重建丢失的原值。"));
        }
        (false, msg)
    }

    pub fn restore_all(&self, mut report: impl FnMut(&str)) -> (bool, bool, String) {
        report("正在停止帧格监控…");
        let _ = self.stop_monitor();
        let mut messages = Vec::new();
        let mut failures = Vec::new();

        report("正在还原进程优先级与亲和性…");
        {
            let mut s = self.state.lock().unwrap();
            Self::restore_priorities_locked(&mut s);
            if !s.priority_originals.is_empty() {
                failures.push("自动优先级仍有待还原实例".to_string());
            } else {
                messages.push("自动优先级已还原".to_string());
            }
            s.affinity_mask = 0;
            let _ = Self::apply_affinity_locked(&mut s, 0, &[]);
            if !s.affinity_originals.is_empty() {
                failures.push("CPU 亲和性规则仍待还原".to_string());
            } else {
                messages.push("CPU 亲和性规则已还原".to_string());
            }
            report("正在还原游戏节能状态…");
            s.boost_game_power = false;
            if !Self::sync_game_power_locked(&mut s, &[]) {
                failures.push(s.game_power_status.clone());
            } else {
                messages.push("游戏节能已还原".to_string());
            }
            s.tweaks_desired = false;
        }

        report("正在还原帧格临时优化…");
        let (tok, tmsg) = self.revert_tweaks();
        messages.push(format!("临时优化：{tmsg}"));
        if !tok {
            failures.push(format!("临时优化：{tmsg}"));
        }

        report("正在还原电源计划…");
        let (pok, pmsg) = self.set_power_lock(false, "");
        messages.push(format!("电源锁定：{pmsg}"));
        if !pok {
            failures.push(format!("电源锁定：{pmsg}"));
        }

        if !failures.is_empty() {
            report("帧格还原未完成，保留恢复记录。");
            (false, true, format!("帧格还原未完成：{}", failures.join("；")))
        } else {
            report("帧格执行状态已还原。");
            self.clear_session_modified();
            (true, false, format!("帧格执行状态已还原：{}", messages.join("；")))
        }
    }

    pub fn reconcile(&self) -> Value {
        let cfg = load_settings_view();
        let s = self.state.lock().unwrap();
        let (gp_pending_i32, _) = game_power_pending_state();
        let gp_pending = gp_pending_i32.max(0) as usize;
        let prio_pending = s.priority_originals.len();
        let aff_pending = !s.affinity_originals.is_empty();
        let tweaks_applied =
            is_foreground_boost_applied() || is_power_save_latency_applied() || has_corrupt_reg_backup();
        let power_pending = has_power_scheme_snapshot() || cfg.power_restore_pending;

        let aff_avail = s.affinity_mask != 0 || aff_pending;
        let scopes_raw = vec![
            (
                "priority",
                "还原自动优先级",
                prio_pending > 0,
                if prio_pending > 0 { "" } else { "没有待还原的优先级记录。" },
                prio_pending,
            ),
            (
                "affinity",
                "解除并还原 CPU 软锁核规则（CPU Sets）",
                aff_avail,
                if aff_avail { "" } else { "没有待还原的软锁核规则。" },
                if aff_avail { s.affinity_originals.len().max(1) } else { 0 },
            ),
            (
                "game-power",
                "还原游戏执行速度节能",
                gp_pending > 0,
                if gp_pending > 0 { "" } else { "没有待还原的游戏节能记录。" },
                gp_pending,
            ),
            (
                "tweaks",
                "还原帧格临时优化",
                tweaks_applied,
                if tweaks_applied { "" } else { "没有可还原的临时优化备份。" },
                if tweaks_applied { 1 } else { 0 },
            ),
            (
                "power",
                "按备份还原帧格电源锁定",
                power_pending,
                if power_pending { "" } else { "没有待还原的电源锁定记录。" },
                if power_pending { 1 } else { 0 },
            ),
        ];

        let any_avail = scopes_raw.iter().any(|x| x.2);
        let total_affected: usize = scopes_raw.iter().filter(|x| x.2).map(|x| x.4).sum();
        let mut recovery_scopes = vec![json!({
            "id": "all",
            "description": "完整恢复 CPU/帧格状态",
            "available": any_avail,
            "reason": if any_avail { "" } else { "没有可按备份恢复的 CPU/帧格状态。" },
            "affectedCount": total_affected,
            "fingerprint": null
        })];
        for (id, desc, avail, reason, count) in scopes_raw {
            recovery_scopes.push(json!({
                "id": id,
                "description": desc,
                "available": avail,
                "reason": reason,
                "affectedCount": count,
                "fingerprint": null
            }));
        }

        let summary = format!(
            "监控{}；目标代次 {}；游戏{}；优先级{}；亲和性{}。",
            if s.monitor_running { "运行中" } else { "已停止" },
            s.target_generation,
            if s.game_running { "运行中" } else { "未运行" },
            if s.priority_enabled { "开" } else { "关" },
            if s.affinity_mask != 0 { "开" } else { "关" }
        );

        json!({
            "module": "cpuframe",
            "summary": summary,
            "complete": true,
            "items": [
                { "id": "monitor", "kind": "cpuframe", "state": if s.monitor_running { "运行中" } else { "已停止" }, "hasBackup": false, "detail": s.last_action },
                { "id": "priority", "kind": "cpuframe", "state": if s.priority_enabled { format!("已生效（High，{} 个实例）", s.priority_applied_count) } else { "未生效".to_string() }, "hasBackup": prio_pending > 0, "detail": "" },
                { "id": "affinity", "kind": "cpuframe", "state": if s.affinity_mask != 0 { s.affinity_rule_status.clone() } else { "未启用".to_string() }, "hasBackup": aff_pending, "detail": "" },
                { "id": "game-power", "kind": "cpuframe", "state": s.game_power_status, "hasBackup": gp_pending > 0, "detail": "" },
                { "id": "tweaks", "kind": "cpuframe", "state": if tweaks_applied { "临时优化已应用" } else { "未应用" }, "hasBackup": tweaks_applied, "detail": "" },
                { "id": "power", "kind": "cpuframe", "state": if s.power_lock_active { format!("电源锁定中（{}）", s.power_locked_guid) } else { "未锁定".to_string() }, "hasBackup": power_pending, "detail": "" },
            ],
            "recoveryScopes": recovery_scopes
        })
    }

    pub fn recover(&self, scope: &str) -> (bool, Value) {
        let norm = scope.trim().to_ascii_lowercase();
        let (ok, message) = match norm.as_str() {
            "all" => {
                let (o, _, m) = self.restore_all(|_| {});
                (o, m)
            }
            "priority" => self.recover_priority_with_settings(update_settings_json),
            "affinity" => self.recover_affinity_with_settings(update_settings_json),
            "game-power" => {
                let _guard = self.automation_gate.lock().unwrap();
                let mut s = self.state.lock().unwrap();
                s.boost_game_power = false;
                let o = Self::sync_game_power_locked(&mut s, &[]);
                (o, s.game_power_status.clone())
            }
            "tweaks" => {
                let (o, m) = self.revert_tweaks();
                (o, format!("临时优化：{m}"))
            }
            "power" => {
                let (o, m) = self.set_power_lock(false, "");
                (o, format!("电源锁定：{m}"))
            }
            _ => {
                let msg = format!("未知恢复范围“{scope}”，已拒绝执行。");
                return (
                    false,
                    json!({
                        "scope": norm,
                        "success": false,
                        "verified": false,
                        "message": msg,
                        "verifiedSnapshot": null
                    }),
                );
            }
        };

        let snapshot = self.reconcile();
        let scopes = snapshot
            .get("recoveryScopes")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let verified = if ok {
            if norm == "all" {
                !scopes
                    .iter()
                    .any(|x| x.get("available").and_then(Value::as_bool) == Some(true))
            } else {
                scopes.iter().any(|x| {
                    x.get("id").and_then(Value::as_str) == Some(norm.as_str())
                        && x.get("available").and_then(Value::as_bool) == Some(false)
                })
            }
        } else {
            false
        };
        let text = format!(
            "{message}{}",
            if verified {
                " 复核通过：该范围已无可恢复项。"
            } else {
                " 复核未通过，保留原始证据与阻塞。"
            }
        );
        (
            ok,
            json!({
                "scope": norm,
                "success": ok,
                "verified": verified,
                "message": text,
                "verifiedSnapshot": snapshot
            }),
        )
    }

    pub fn offline_restore(&self) -> (bool, String) {
        if !is_elevated() {
            return (false, NOT_ELEVATED_MESSAGE.to_string());
        }
        let data_root = app_data_root();
        let state_path = data_root.join("offline-mode.json");
        if let Err(e) = std::fs::create_dir_all(&data_root) {
            return (false, format!("无法访问脱机状态目录：{e}"));
        }
        // Match C# OfflineCpuSetRecovery: acquire helper instance lease first, then wait up to 5s for operation lock.
        let helper_lock_path = data_root.join("offline-helper.instance.lock");
        let _helper_lease = match std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .share_mode(0)
            .open(&helper_lock_path)
        {
            Ok(f) => f,
            Err(e) => {
                return (
                    false,
                    format!("脱机助手未排空：脱机助手已有实例正在运行（{e}）。"),
                );
            }
        };
        let op_lock_path = data_root.join("offline-operation.lock");
        let op_wait_start = Instant::now();
        let _op_lease = loop {
            match std::fs::OpenOptions::new()
                .read(true)
                .write(true)
                .create(true)
                .share_mode(0)
                .open(&op_lock_path)
            {
                Ok(f) => break f,
                Err(_) if op_wait_start.elapsed() < Duration::from_secs(5) => {
                    std::thread::sleep(Duration::from_millis(100));
                }
                Err(_) => {
                    return (false, "脱机操作锁仍被占用，未执行恢复。".to_string());
                }
            }
        };

        let norm_path = full_windows_path(&state_path).to_uppercase();
        let digest = sha256_upper_hex(norm_path.as_bytes());
        let mutex_name = format!("Global\\DeltaNFD_OfflineMode_{}", &digest[..20]);
        let _file_lock = match NamedMutexGuard::acquire(&mutex_name, 10_000) {
            Ok(g) => g,
            Err(e) => return (false, format!("等待脱机状态锁失败：{e}")),
        };

        let Ok(bytes) = std::fs::read(&state_path) else {
            return (
                false,
                "未进入取消并待恢复状态，拒绝脱机 CPU Sets 恢复。".to_string(),
            );
        };
        let slice = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
        let Ok(mut val) = serde_json::from_slice::<Value>(slice) else {
            return (false, "脱机模式状态文件损坏，未执行恢复。".to_string());
        };
        let cancel_req = val
            .get("CancelRequested")
            .or_else(|| val.get("cancelRequested"))
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let status_str = val
            .get("Status")
            .or_else(|| val.get("status"))
            .and_then(Value::as_str)
            .unwrap_or("");
        if !cancel_req || !status_str.eq_ignore_ascii_case("RestorePending") {
            return (
                false,
                "未进入取消并待恢复状态，拒绝脱机 CPU Sets 恢复。".to_string(),
            );
        }
        if let (Some(pid), Some(started)) = (
            val.get("HelperProcessId")
                .or_else(|| val.get("helperProcessId"))
                .and_then(Value::as_u64),
            val.get("HelperStartTimeUtcTicks")
                .or_else(|| val.get("helperStartTimeUtcTicks"))
                .and_then(Value::as_i64),
        ) {
            let Ok(pid) = u32::try_from(pid) else { return (false, "助手 PID 超出范围。".into()); };
            match query_process_identity_checked(pid) {
                Ok(None) => {} // confirmed exited
                Ok(Some(id)) if id.start_time_utc_ticks == started => {
                    return (false, "登记的脱机助手仍在运行，未执行恢复。".to_string());
                }
                Ok(Some(_)) => {} // PID reused
                Err(e) => {
                    return (false, format!("无法确认登记助手已退出：{e}"));
                }
            }
        }
        let cfg = load_settings_view();
        if cfg.frame_active
            || cfg.game_priority_enabled
            || cfg.game_affinity_enabled
            || cfg.single_ccd_exclude_cpu0
            || cfg.dual_ccd_immediate
        {
            return (
                false,
                "普通帧格或 CPU 自动调度未停用，拒绝并发恢复。".to_string(),
            );
        }

        let changes = match val
            .get("CpuSetChanges")
            .or_else(|| val.get("cpuSetChanges"))
            .and_then(Value::as_array)
        {
            Some(arr) => arr.clone(),
            None => {
                return (false, "脱机状态文件缺少 CpuSetChanges 恢复清单。".to_string());
            }
        };

        // Decode every record before restoring any process. A malformed assignment is not an empty one.
        let mut parsed = Vec::new();
        let mut seen = std::collections::HashSet::new();
        for item in &changes {
            let Ok(record) = serde_json::from_value::<OfflineAssignment>(item.clone()) else {
                return (false, "脱机恢复记录字段缺失或超出范围，未写入。".into());
            };
            if !record.valid() || !seen.insert((record.pid, record.started)) {
                return (false, "脱机恢复记录重复或字段不一致，未写入。".into());
            }
            parsed.push(record);
        }

        let mut remaining: Vec<Value> = Vec::new();
        let mut restored = 0usize;
        let mut skipped_exited = 0usize;
        let mut failures: Vec<String> = Vec::new();

        for (mut item, record) in changes.into_iter().zip(parsed) {
            let pid = record.pid;
            let started = record.started;
            let exe = record.exe;
            let is_win11 = record.api == "Windows11Masks";
            let orig_ids = record.orig_ids;
            let app_ids = record.app_ids;
            let orig_masks = record.orig_masks.into_iter().map(|m| (m.group,m.mask)).collect::<Vec<_>>();
            let app_masks = record.app_masks.into_iter().map(|m| (m.group,m.mask)).collect::<Vec<_>>();
            match restore_offline_cpu_set_record(
                pid,
                started,
                &exe,
                is_win11,
                &orig_ids,
                &app_ids,
                &orig_masks,
                &app_masks,
            ) {
                Ok(OfflineRestoreOutcome::Restored) => restored += 1,
                Ok(OfflineRestoreOutcome::AlreadyOriginal) => restored += 1,
                Ok(OfflineRestoreOutcome::ProcessExitedOrReused) => skipped_exited += 1,
                Err(e) => {
                    failures.push(e.clone());
                    if let Some(obj) = item.as_object_mut() {
                        obj.insert(
                            "Status".to_string(),
                            Value::String("RestoreFailed".to_string()),
                        );
                        obj.insert("Error".to_string(), Value::String(e));
                    }
                    remaining.push(item);
                }
            }
        }

        // Persist updated CpuSetChanges back to offline-mode.json atomically while keeping
        // CancelRequested=true and Status=RestorePending as expected by OfflineRestoreHandover.
        if let Some(obj) = val.as_object_mut() {
            obj.remove("cpuSetChanges");
            obj.insert("CpuSetChanges".to_string(), Value::Array(remaining.clone()));
            obj.insert("UpdatedUtc".to_string(), Value::String(utc_now_iso8601()));
        }
        let Ok(out_bytes) = serde_json::to_vec_pretty(&val) else {
            return (false, "序列化脱机恢复状态失败，未确认完成。".to_string());
        };
        if let Err(e) = atomic_write_file(&state_path, &out_bytes) {
            return (false, format!("提交脱机恢复状态失败：{e}"));
        }

        if remaining.is_empty() {
            (
                true,
                format!(
                    "脱机 CPU Sets 恢复完成（已恢复 {restored} 个在运进程，跳过 {skipped_exited} 个已退出/复用的进程）。"
                ),
            )
        } else {
            (
                false,
                format!(
                    "脱机 CPU Sets 恢复未完成（剩 {} 项待处理）：{}",
                    remaining.len(),
                    failures.join("；")
                ),
            )
        }
    }

    fn recover_priority_with_settings(
        &self,
        update_settings: impl FnOnce(Box<dyn FnOnce(&mut Map<String, Value>)>) -> Result<(), String>,
    ) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let originals_empty = {
            let mut s = self.state.lock().unwrap();
            s.priority_enabled = false;
            Self::restore_priorities_locked(&mut s);
            s.priority_originals.is_empty()
        };
        if originals_empty {
            match update_settings(Box::new(|m| {
                m.insert("GamePriorityEnabled".to_string(), Value::Bool(false));
            })) {
                Ok(()) => (true, "自动优先级已还原。".to_string()),
                Err(e) => (
                    false,
                    format!("自动优先级已还原，但关闭持久化开关失败：{e}"),
                ),
            }
        } else {
            (false, "自动优先级仍有未还原的进程，已保留原值记录。".to_string())
        }
    }

    fn recover_affinity_with_settings(
        &self,
        update_settings: impl FnOnce(Box<dyn FnOnce(&mut Map<String, Value>)>) -> Result<(), String>,
    ) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let (originals_empty, msg) = {
            let mut s = self.state.lock().unwrap();
            s.affinity_mask = 0;
            let (_, msg) = Self::apply_affinity_locked(&mut s, 0, &[]);
            (s.affinity_originals.is_empty(), msg)
        };
        if originals_empty {
            match update_settings(Box::new(|m| {
                m.insert("GameAffinityRuleEnabled".to_string(), Value::Bool(false));
            })) {
                Ok(()) => (true, msg),
                Err(e) => (
                    false,
                    format!("CPU 软锁核规则已还原，但关闭持久化开关失败：{e}"),
                ),
            }
        } else {
            (false, "CPU 软锁核规则仍有未还原的进程，已保留原值记录。".to_string())
        }
    }

    pub fn topology(&self) -> CpuTopology {
        read_cpu_topology()
    }

    pub fn detect_mem_limit(&self) -> (bool, i32, String) {
        detect_memory_limit()
    }

    pub fn remove_mem_limit(&self) -> (bool, bool, String) {
        remove_memory_limit()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use delta_v1_backend_sdk::update_settings_json_file;
    use std::cell::RefCell;
    use std::path::PathBuf;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "deltanfd-cpuframe-engine-{tag}-{}",
            Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn h18_game_power_csharp_schema_bom_and_ticks_roundtrip() {
        let ticks = 639_015_716_961_234_567i64;
        let iso = dotnet_ticks_to_iso8601_utc(ticks);
        assert!(iso.ends_with('Z'));
        assert_eq!(iso8601_utc_to_dotnet_ticks(&iso), Some(ticks));
        // Also handles +00:00 and no fractional seconds
        assert_eq!(
            iso8601_utc_to_dotnet_ticks("1970-01-01T00:00:00Z"),
            Some(621_355_968_000_000_000)
        );
        assert_eq!(
            iso8601_utc_to_dotnet_ticks("1601-01-01T00:00:00+00:00"),
            Some(504_911_232_000_000_000)
        );

        // Parse C# Backup(Identity, Original) JSON with UTF-8 BOM and without StartTimeUtcTicks
        let mut csharp_bom = vec![0xEF, 0xBB, 0xBF];
        csharp_bom.extend_from_slice(
            format!(
                r#"[{{"Identity":{{"Pid":4242,"StartTimeUtc":"{iso}","ExecutablePath":"C:\\Games\\DeltaForce.exe"}},"Original":{{"Control":0,"State":1}}}}]"#
            )
            .as_bytes(),
        );
        let parsed = parse_game_power_backups(&csharp_bom).expect("parse C# BOM schema");
        assert_eq!(parsed.len(), 1);
        assert_eq!(parsed[0].pid, 4242);
        assert_eq!(parsed[0].start_time_utc_ticks, ticks);
        assert_eq!(parsed[0].executable_path, r"C:\Games\DeltaForce.exe");
        assert_eq!(parsed[0].original, GamePowerState { control: 0, state: 1 });

        // Serialize back -> must emit C# Backup(Identity, Original) nested schema
        let out_bytes = serialize_game_power_backups(&parsed).expect("serialize C# schema");
        let val: Value = serde_json::from_slice(&out_bytes).expect("valid json");
        let first = &val.as_array().unwrap()[0];
        assert_eq!(first["Identity"]["Pid"].as_u64(), Some(4242));
        assert_eq!(first["Identity"]["StartTimeUtc"].as_str(), Some(iso.as_str()));
        assert_eq!(first["Identity"]["StartTimeUtcTicks"].as_i64(), Some(ticks));
        assert_eq!(first["Identity"]["ExecutablePath"].as_str(), Some(r"C:\Games\DeltaForce.exe"));
        assert_eq!(first["Original"]["Control"].as_u64(), Some(0));
        assert_eq!(first["Original"]["State"].as_u64(), Some(1));
    }

    #[test]
    fn h18_game_power_mutex_name_matches_csharp_formula() {
        let p = Path::new(r"C:\Users\Test\AppData\Roaming\Delta NFD\frame-game-power.json");
        let (global_name, local_name) = game_power_mutex_names(p);
        let expected_digest =
            sha256_upper_hex(r"C:\USERS\TEST\APPDATA\ROAMING\DELTA NFD\FRAME-GAME-POWER.JSON".as_bytes());
        assert_eq!(global_name, format!("Global\\DeltaNFD.FrameGamePower.{expected_digest}"));
        assert_eq!(local_name, format!("Local\\DeltaNFD.FrameGamePower.{expected_digest}"));
    }

    #[test]
    fn h18_game_power_corrupt_file_fails_closed_without_wiping() {
        let dir = temp_dir("h18-corrupt");
        let path = dir.join("frame-game-power.json");
        std::fs::write(&path, b"{not valid json").unwrap();

        struct NeverApi;
        struct NeverHandle;
        impl GamePowerHandleApi for NeverHandle {
            fn read(&self) -> Result<GamePowerState, String> { panic!("must not read") }
            fn write(&self, _: GamePowerState) -> Result<(), String> { panic!("must not write") }
        }
        impl GamePowerApi for NeverApi {
            type Handle = NeverHandle;
            fn query_identity_checked(&self, _: u32) -> Result<Option<ProcIdentity>, String> {
                panic!("must not query")
            }
            fn open_verified(&self, _: &ProcIdentity) -> Result<Self::Handle, String> {
                panic!("must not open")
            }
        }

        let (ok, applied, status) = sync_game_power_core(&path, &NeverApi, &[]);
        assert!(!ok);
        assert_eq!(applied, 0);
        assert!(status.contains("恢复记录不可读"));
        assert_eq!(
            std::fs::read(&path).unwrap(),
            b"{not valid json",
            "corrupt frame-game-power.json must NOT be wiped"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn h18_game_power_persists_before_write_verifies_readback_handles_access_denied_and_third_party() {
        let dir = temp_dir("h18-flow");
        let path = dir.join("frame-game-power.json");
        let proc_id = ProcIdentity {
            pid: 7777,
            start_time_utc_ticks: 639_015_716_961_234_567,
            executable_path: r"C:\Games\DeltaForce.exe".to_string(),
            session_id: 1,
        };

        struct MockState {
            power: GamePowerState,
            identity_result: Result<Option<ProcIdentity>, String>,
            writes: Vec<GamePowerState>,
            backup_existed_before_write: bool,
            corrupt_readback: bool,
        }
        #[derive(Clone)]
        struct MockApi {
            backup_path: PathBuf,
            st: std::rc::Rc<RefCell<MockState>>,
        }
        struct MockHandle {
            api: MockApi,
        }
        impl GamePowerHandleApi for MockHandle {
            fn read(&self) -> Result<GamePowerState, String> {
                let st = self.api.st.borrow();
                if st.corrupt_readback {
                    Ok(GamePowerState { control: 1, state: 1 })
                } else {
                    Ok(st.power)
                }
            }
            fn write(&self, state: GamePowerState) -> Result<(), String> {
                let mut st = self.api.st.borrow_mut();
                // Verify backup is ALREADY persisted on disk before SetProcessInformation runs!
                st.backup_existed_before_write = self.api.backup_path.is_file()
                    && !load_game_power_backups_at(&self.api.backup_path)
                        .unwrap_or_default()
                        .is_empty();
                st.power = state.for_write();
                st.writes.push(state.for_write());
                Ok(())
            }
        }
        impl GamePowerApi for MockApi {
            type Handle = MockHandle;
            fn query_identity_checked(&self, _pid: u32) -> Result<Option<ProcIdentity>, String> {
                self.st.borrow().identity_result.clone()
            }
            fn open_verified(&self, _id: &ProcIdentity) -> Result<Self::Handle, String> {
                Ok(MockHandle { api: self.clone() })
            }
        }

        let api = MockApi {
            backup_path: path.clone(),
            st: RefCell::new(MockState {
                power: GamePowerState { control: 0, state: 1 }, // auto-EcoQoS
                identity_result: Ok(Some(proc_id.clone())),
                writes: Vec::new(),
                backup_existed_before_write: false,
                corrupt_readback: false,
            }).into(),
        };

        // 1) Apply: backup persisted BEFORE write, write sets disabled state, readback passes
        let (ok, applied, _) = sync_game_power_core(&path, &api, &[proc_id.clone()]);
        assert!(ok);
        assert_eq!(applied, 1);
        assert!(
            api.st.borrow().backup_existed_before_write,
            "backup MUST be persisted before mutating SetProcessInformation"
        );
        assert_eq!(api.st.borrow().power, GamePowerState { control: 1, state: 0 });
        assert_eq!(load_game_power_backups_at(&path).unwrap().len(), 1);

        // 2) Restore while ERROR_ACCESS_DENIED -> MUST preserve live backup and NOT drop it!
        api.st.borrow_mut().identity_result = Err("打开进程 PID 7777 失败（Win32 5）".to_string());
        let (ok_denied, _, status_denied) = sync_game_power_core(&path, &api, &[]);
        assert!(!ok_denied);
        assert!(status_denied.contains("Win32 5"));
        assert_eq!(
            load_game_power_backups_at(&path).unwrap().len(),
            1,
            "ERROR_ACCESS_DENIED must never drop a live backup"
        );

        // 3) Restore when third party modified bit 0 -> must NOT overwrite third-party state!
        api.st.borrow_mut().identity_result = Ok(Some(proc_id.clone()));
        api.st.borrow_mut().power = GamePowerState { control: 1, state: 1 };
        let writes_before = api.st.borrow().writes.len();
        let (ok_tp, _, _) = sync_game_power_core(&path, &api, &[]);
        assert!(ok_tp);
        assert_eq!(
            api.st.borrow().writes.len(),
            writes_before,
            "third-party modified bit 0 must not be overwritten on restore"
        );
        assert_eq!(api.st.borrow().power, GamePowerState { control: 1, state: 1 });
        assert!(load_game_power_backups_at(&path).unwrap().is_empty());

        // 4) Re-apply and normal restore (still in our disabled state) -> restores original bit 0
        api.st.borrow_mut().power = GamePowerState { control: 0, state: 0 };
        let (ok2, _, _) = sync_game_power_core(&path, &api, &[proc_id.clone()]);
        assert!(ok2);
        assert_eq!(api.st.borrow().power, GamePowerState { control: 1, state: 0 });
        let (ok3, _, _) = sync_game_power_core(&path, &api, &[]);
        assert!(ok3);
        assert_eq!(api.st.borrow().power, GamePowerState { control: 0, state: 0 });
        assert!(load_game_power_backups_at(&path).unwrap().is_empty());

        // 5) Readback mismatch fails apply
        api.st.borrow_mut().corrupt_readback = true;
        let (ok_rb, applied_rb, status_rb) = sync_game_power_core(&path, &api, &[proc_id]);
        assert!(!ok_rb);
        assert_eq!(applied_rb, 0);
        assert!(status_rb.contains("生效回读不符"));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn h20_power_lock_evidence_protection_unlock_expected_and_rollback() {
        let active = "381b4222-f694-41f0-9685-ff5bb260df2e";
        let locked = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        let other = "a1841308-3541-4fab-bc81-f71556f20b4a";

        // 1) FramePowerRestorePending == true with no snapshot and empty prev -> MUST refuse!
        assert!(
            resolve_power_lock_previous_scheme(true, "", None, active).is_err(),
            "must refuse overwriting missing original-plan evidence with active.guid"
        );
        // Existing snapshot with empty prev and empty cfg_prev -> MUST refuse!
        assert!(
            resolve_power_lock_previous_scheme(
                true,
                "",
                Some(&(locked.to_string(), String::new())),
                active
            )
            .is_err()
        );
        // Conflicting snapshot prev vs cfg prev -> MUST refuse!
        assert!(
            resolve_power_lock_previous_scheme(
                true,
                other,
                Some(&(locked.to_string(), active.to_string())),
                locked
            )
            .is_err()
        );
        // Fresh lock -> uses active.guid
        assert_eq!(
            resolve_power_lock_previous_scheme(false, "", None, active).unwrap(),
            active
        );

        // 2) Unlock expected scheme falls back to snap.scheme when in-mem & cfg locked GUID are empty
        assert_eq!(
            resolve_unlock_expected_scheme("", "", Some(locked), active),
            locked
        );
        assert_eq!(
            resolve_unlock_expected_scheme("", other, Some(locked), active),
            other
        );
        assert_eq!(
            resolve_unlock_expected_scheme("", "", None, active),
            active
        );

        // 3) Rollback on set_active_power_scheme_native failure cleans fresh snapshot & settings
        let dir = temp_dir("h20-rollback");
        let settings_path = dir.join("settings.json");
        let snap_path = dir.join(SCHEME_SNAPSHOT_FILE);
        std::fs::write(&snap_path, b"{}").unwrap();
        update_settings_json_file(&settings_path, |m| {
            m.insert("FramePowerRestorePending".to_string(), Value::Bool(true));
            m.insert("FramePowerLockedSchemeGuid".to_string(), Value::String(locked.to_string()));
            m.insert("FramePowerPreviousSchemeGuid".to_string(), Value::String(active.to_string()));
        })
        .unwrap();

        let notes = rollback_failed_power_lock(
            true,
            false,
            "",
            "",
            "",
            false,
            || {
                let _ = std::fs::remove_file(&snap_path);
                (true, String::new())
            },
            |f| update_settings_json_file(&settings_path, f),
        );
        assert!(notes.is_empty());
        assert!(!snap_path.exists(), "fresh snapshot must be rolled back on switch failure");
        let obj = read_settings_json_object(&settings_path).unwrap().unwrap();
        assert_eq!(obj.get("FramePowerRestorePending").and_then(Value::as_bool), Some(false));
        assert_eq!(obj.get("FramePowerLockedSchemeGuid").and_then(Value::as_str), Some(""));
        assert_eq!(obj.get("FramePowerPreviousSchemeGuid").and_then(Value::as_str), Some(""));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn m30_backoff_auto_dwm_cancel_ccd_affinity_and_recover_clears_settings() {
        // 1) Corrupt backup backoff grows >= 30s..=300s (avoids 2s tight retry loop)
        assert_eq!(tweaks_backoff_duration(1, true), Duration::from_secs(30));
        assert_eq!(tweaks_backoff_duration(2, true), Duration::from_secs(60));
        assert_eq!(tweaks_backoff_duration(5, true), Duration::from_secs(300));
        assert_eq!(tweaks_backoff_duration(1, false), Duration::from_secs(10));

        // 2) Auto-DWM checks cancel BEFORE touching DWM
        let engine = CpuFrameEngine::new();
        let cancel = CancelToken::new();
        cancel.cancel();
        let (ok_dwm, msg_dwm) = engine.restart_dwm(&cancel);
        assert!(!ok_dwm);
        assert!(msg_dwm.contains("已取消"));

        // 3) ccd_owns_affinity truth table
        let mut cfg = SettingsView::default();
        assert!(!ccd_owns_affinity(&cfg));
        cfg.single_ccd_exclude_cpu0 = true;
        assert!(ccd_owns_affinity(&cfg));
        cfg.single_ccd_exclude_cpu0 = false;
        cfg.dual_ccd_armed = true;
        cfg.dual_ccd_frame_enabled = true;
        cfg.frame_active = false;
        assert!(!ccd_owns_affinity(&cfg));
        cfg.frame_active = true;
        assert!(ccd_owns_affinity(&cfg));

        // 4) recover("priority") and recover("affinity") disable in-memory state AND clear settings.json
        let dir = temp_dir("m30-recover");
        let settings_path = dir.join("settings.json");
        update_settings_json_file(&settings_path, |m| {
            m.insert("GamePriorityEnabled".to_string(), Value::Bool(true));
            m.insert("GameAffinityRuleEnabled".to_string(), Value::Bool(true));
        })
        .unwrap();

        {
            let mut s = engine.state.lock().unwrap();
            s.priority_enabled = true;
            s.affinity_mask = 0xFF;
        }
        let (ok_p, _) =
            engine.recover_priority_with_settings(|f| update_settings_json_file(&settings_path, f));
        assert!(ok_p);
        assert!(!engine.state.lock().unwrap().priority_enabled);
        let (ok_a, _) =
            engine.recover_affinity_with_settings(|f| update_settings_json_file(&settings_path, f));
        assert!(ok_a);
        assert_eq!(engine.state.lock().unwrap().affinity_mask, 0);

        let obj = read_settings_json_object(&settings_path).unwrap().unwrap();
        assert_eq!(obj.get("GamePriorityEnabled").and_then(Value::as_bool), Some(false));
        assert_eq!(obj.get("GameAffinityRuleEnabled").and_then(Value::as_bool), Some(false));

        let _ = std::fs::remove_dir_all(&dir);
    }
}

#[derive(serde::Deserialize)]
struct OfflineMask {
    #[serde(rename = "Group", alias = "group")]
    group: u16,
    #[serde(rename = "Mask", alias = "mask")]
    mask: u64,
}
#[derive(serde::Deserialize)]
struct OfflineAssignment {
    #[serde(rename = "ProcessId", alias = "processId")]
    pid: u32,
    #[serde(rename = "StartTimeUtcTicks", alias = "startTimeUtcTicks")]
    started: i64,
    #[serde(rename = "ExecutablePath", alias = "executablePath")]
    exe: String,
    #[serde(rename = "Api", alias = "api")]
    api: String,
    #[serde(rename = "OriginalCpuSetIds", alias = "originalCpuSetIds")]
    orig_ids: Vec<u32>,
    #[serde(rename = "OriginalMasks", alias = "originalMasks")]
    orig_masks: Vec<OfflineMask>,
    #[serde(rename = "OriginalAssignmentWasSet", alias = "originalAssignmentWasSet")]
    orig_set: bool,
    #[serde(rename = "AppliedCpuSetIds", alias = "appliedCpuSetIds")]
    app_ids: Vec<u32>,
    #[serde(rename = "AppliedMasks", alias = "appliedMasks")]
    app_masks: Vec<OfflineMask>,
    #[serde(rename = "AppliedAssignmentWasSet", alias = "appliedAssignmentWasSet")]
    app_set: bool,
}

impl OfflineAssignment {
    fn valid(&self) -> bool {
        use std::collections::HashSet;
        let valid_sets = |ids: &[u32], masks: &[OfflineMask], set: bool| {
            match self.api.as_str() {
                "Windows10Ids" => masks.is_empty() && set == !ids.is_empty()
                    && ids.iter().collect::<HashSet<_>>().len() == ids.len(),
                "Windows11Masks" => ids.is_empty() && set == !masks.is_empty()
                    && masks.iter().all(|m| m.mask != 0)
                    && masks.iter().map(|m| m.group).collect::<HashSet<_>>().len() == masks.len(),
                _ => false,
            }
        };
        self.pid > 0 && self.started > 0 && Path::new(&self.exe).is_absolute()
            && valid_sets(&self.orig_ids, &self.orig_masks, self.orig_set)
            && valid_sets(&self.app_ids, &self.app_masks, self.app_set)
    }
}

#[test]
fn offline_assignment_rejects_truncation_and_missing_sets() {
    let mut v = serde_json::json!({
        "ProcessId": 10, "StartTimeUtcTicks": 42, "ExecutablePath": "C:/test.exe",
        "Api": "Windows10Ids", "OriginalCpuSetIds": [1], "OriginalMasks": [],
        "OriginalAssignmentWasSet": true, "AppliedCpuSetIds": [], "AppliedMasks": [],
        "AppliedAssignmentWasSet": false
    });
    assert!(serde_json::from_value::<OfflineAssignment>(v.clone()).unwrap().valid());
    v["OriginalCpuSetIds"] = serde_json::json!([4294967297_u64]);
    assert!(serde_json::from_value::<OfflineAssignment>(v.clone()).is_err());
    v["OriginalCpuSetIds"] = serde_json::json!([]);
    assert!(!serde_json::from_value::<OfflineAssignment>(v.clone()).unwrap().valid());
    v.as_object_mut().unwrap().remove("OriginalCpuSetIds");
    assert!(serde_json::from_value::<OfflineAssignment>(v).is_err());
}
