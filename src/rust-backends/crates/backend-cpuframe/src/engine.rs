use crate::topology::{detect_memory_limit, read_cpu_topology, remove_memory_limit, CpuTopology};
use crate::tweaks::{
    apply_tweaks, discard_power_scheme_snapshot, get_incomplete_power_backups,
    has_power_scheme_snapshot, is_foreground_boost_applied, is_power_save_latency_applied,
    preserve_current_power_values, read_snapshot_previous_scheme, revert_tweaks,
    snapshot_power_scheme_content, verify_and_restore_power_scheme_content, CpuFrameTempArgs,
    FrameIncompletePowerBackup, MISSING_PLAN_RECORD, SCHEME_SNAPSHOT_FILE, ULTIMATE_TEMPLATE_GUID,
};
use crate::win_proc::{
    clear_process_default_cpu_sets, current_session_id, find_processes_matching,
    get_priority_class, get_process_cpu_set_ids, is_elevated, is_high_priority, list_power_schemes,
    mask_to_group0_cpu_set_ids, query_process_cpu_and_ws, query_process_identity,
    read_write_power_throttling, restore_process_cpu_sets_verified, run_hidden_command, same_path,
    set_active_power_scheme_native, set_priority_class_verified, set_process_cpu_sets_verified,
    terminate_verified_dwm, utc_now_iso8601, ProcIdentity, NOT_ELEVATED_MESSAGE,
};
use delta_v1_backend_sdk::{app_data_root, CancelToken, APP_VERSION_NUMERIC};
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use std::collections::HashMap;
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
    game_priority_enabled: bool,
    game_affinity_enabled: bool,
    game_affinity_mask: u64,
    game_power_throttling_disabled: bool,
    power_lock_enabled: bool,
    power_prev_guid: String,
    power_locked_guid: String,
    power_restore_pending: bool,
    power_save_latency_enabled: bool,
    usb_suspend_off_enabled: bool,
    pcie_aspm_off_enabled: bool,
    single_ccd_exclude_cpu0: bool,
    dual_ccd_immediate: bool,
}

fn read_settings_json() -> Map<String, Value> {
    let p = app_data_root().join("settings.json");
    let Ok(bytes) = std::fs::read(&p) else {
        return Map::new();
    };
    serde_json::from_slice::<Value>(&bytes)
        .ok()
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

fn update_settings_json(mutate: impl FnOnce(&mut Map<String, Value>)) -> Result<(), String> {
    let p = app_data_root().join("settings.json");
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let mut map = read_settings_json();
    mutate(&mut map);
    let bytes = serde_json::to_vec_pretty(&Value::Object(map)).map_err(|e| e.to_string())?;
    let tmp = p.with_extension(format!("{}.tmp", Uuid::new_v4().simple()));
    std::fs::write(&tmp, &bytes).map_err(|e| e.to_string())?;
    std::fs::rename(&tmp, &p).map_err(|e| e.to_string())?;
    Ok(())
}

fn load_settings_view() -> SettingsView {
    let map = read_settings_json();
    let b = |k1: &str, k2: &str| {
        map.get(k1)
            .or_else(|| map.get(k2))
            .and_then(Value::as_bool)
            .unwrap_or(false)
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
        game_priority_enabled: b("GamePriorityEnabled", "gamePriorityEnabled"),
        game_affinity_enabled: b("GameAffinityRuleEnabled", "gameAffinityRuleEnabled"),
        game_affinity_mask: u("GameAffinityRuleMask", "gameAffinityRuleMask"),
        game_power_throttling_disabled: b(
            "FrameGamePowerThrottlingDisabled",
            "frameGamePowerThrottlingDisabled",
        ),
        power_lock_enabled: b("FramePowerLockEnabled", "framePowerLockEnabled"),
        power_prev_guid: s("FramePowerPreviousSchemeGuid", "framePowerPreviousSchemeGuid"),
        power_locked_guid: s("FramePowerLockedSchemeGuid", "framePowerLockedSchemeGuid"),
        power_restore_pending: b("FramePowerRestorePending", "framePowerRestorePending"),
        power_save_latency_enabled: b("FramePowerSaveLatencyEnabled", "framePowerSaveLatencyEnabled"),
        usb_suspend_off_enabled: b("FrameUsbSuspendOffEnabled", "frameUsbSuspendOffEnabled"),
        pcie_aspm_off_enabled: b("FramePcieAspmOffEnabled", "framePcieAspmOffEnabled"),
        single_ccd_exclude_cpu0: b("SingleCcdExcludeCpu0Enabled", "singleCcdExcludeCpu0Enabled"),
        dual_ccd_immediate: b("DualCcdImmediateEnabled", "dualCcdImmediateEnabled"),
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct GamePowerBackupEntry {
    pid: u32,
    start_time_utc_ticks: i64,
    executable_path: String,
    control: u32,
    state: u32,
}

fn game_power_backup_path() -> std::path::PathBuf {
    app_data_root().join("frame-game-power.json")
}

fn load_game_power_backups() -> Vec<GamePowerBackupEntry> {
    let p = game_power_backup_path();
    let Ok(bytes) = std::fs::read(&p) else {
        return Vec::new();
    };
    serde_json::from_slice(&bytes).unwrap_or_default()
}

fn save_game_power_backups(entries: &[GamePowerBackupEntry]) {
    let p = game_power_backup_path();
    if let Some(parent) = p.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    if let Ok(bytes) = serde_json::to_vec_pretty(entries) {
        let tmp = p.with_extension(format!("{}.tmp", Uuid::new_v4().simple()));
        if std::fs::write(&tmp, &bytes).is_ok() {
            let _ = std::fs::rename(&tmp, &p);
        }
        let _ = std::fs::remove_file(&tmp);
    }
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
    temp_optimization_applied: bool,
    tweaks_desired: bool,
    tweaks_args: CpuFrameTempArgs,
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
            temp_optimization_applied: is_foreground_boost_applied()
                || is_power_save_latency_applied(),
            tweaks_desired: false,
            tweaks_args: CpuFrameTempArgs::default(),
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
        let pending_gp = load_game_power_backups().len() as i32;
        let mut dwm = s.dwm.clone();
        if !s.monitor_running {
            dwm.monitoring = false;
        }
        let gp_status = if s.monitor_running && s.boost_game_power && pending_gp == 0 && !s.game_running {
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
            game_power_has_error: s.game_power_has_error,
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
        s.monitor_running = false;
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

    fn tick(&self) {
        let _guard = self.automation_gate.lock().unwrap();
        let cfg = load_settings_view();
        let mut s = self.state.lock().unwrap();
        Self::sync_target_locked(&mut s, &cfg);
        Self::refresh_delta_observation_locked(&mut s);

        let procs = Self::target_processes_locked(&s);
        s.game_instances = procs.len() as i32;
        if let Some(first) = procs.first() {
            s.game_running = true;
            s.game_pid = Some(first.pid as i32);
            s.game_start_ticks = first.start_time_utc_ticks;
            s.game_exe = first.executable_path.clone();
        } else {
            s.game_running = false;
            s.game_pid = None;
            s.game_start_ticks = 0;
            s.game_exe.clear();
            s.dwm_auto_attempted = false;
            s.dwm.restarted_this_game = false;
        }

        // 1) Auto priority
        s.priority_enabled = cfg.game_priority_enabled;
        if s.priority_enabled && !procs.is_empty() {
            Self::apply_priority_core_locked(&mut s, &procs);
        } else {
            Self::restore_priorities_locked(&mut s);
        }

        // 2) Hard affinity rule (yields to CCD scheduling if active)
        let want_mask = if cfg.game_affinity_enabled {
            cfg.game_affinity_mask
        } else {
            0
        };
        s.affinity_mask = want_mask;
        if !(cfg.single_ccd_exclude_cpu0 || cfg.dual_ccd_immediate) {
            let (_, msg) = Self::apply_affinity_locked(&mut s, want_mask, &procs);
            s.affinity_rule_status = msg;
        }

        // 3) Game power throttling (EXECUTION_SPEED)
        let want_gp = s.boost_game_power && cfg.frame_active && cfg.game_power_throttling_disabled;
        let gp_targets = if want_gp { procs.as_slice() } else { &[] };
        Self::sync_game_power_locked(&mut s, gp_targets);

        // 4) Power plan guard every 15 ticks (~30s)
        if cfg.frame_active && cfg.power_lock_enabled {
            if s.power_lock_ready && s.power_lock_active {
                s.power_guard_ticks += 1;
                if s.power_guard_ticks >= 15 {
                    s.power_guard_ticks = 0;
                    let expected = s.power_locked_guid.clone();
                    drop(s);
                    let schemes = list_power_schemes();
                    if let Some(active) = schemes.iter().find(|p| p.is_active) {
                        if !active.guid.eq_ignore_ascii_case(&expected)
                            && schemes.iter().any(|p| p.guid.eq_ignore_ascii_case(&expected))
                        {
                            let _ = set_active_power_scheme_native(&expected);
                        }
                    }
                    let _ = verify_and_restore_power_scheme_content(&expected);
                    return;
                }
            }
        } else if s.power_lock_active {
            drop(s);
            let _ = self.set_power_lock(false, "");
            return;
        }

        // 5) Temp tweaks desired reconciliation
        if s.tweaks_desired && !s.temp_optimization_applied {
            let args = s.tweaks_args.clone();
            drop(s);
            let _ = self.apply_tweaks(&args);
        } else if !s.tweaks_desired && s.temp_optimization_applied {
            drop(s);
            let _ = self.revert_tweaks();
        }
    }

    fn apply_priority_core_locked(s: &mut EngineState, procs: &[ProcIdentity]) {
        let mut applied = 0i32;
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
                    s.last_error = format!("优先级提升失败：{e}");
                }
            }
        }
        s.priority_applied_count = applied;
    }

    fn restore_priorities_locked(s: &mut EngineState) {
        let keys: Vec<u32> = s.priority_originals.keys().copied().collect();
        for pid in keys {
            let Some((saved_id, orig_class)) = s.priority_originals.get(&pid).cloned() else {
                continue;
            };
            match query_process_identity(pid) {
                None => {
                    s.priority_originals.remove(&pid);
                }
                Some(cur) if cur.start_time_utc_ticks != saved_id.start_time_utc_ticks => {
                    s.priority_originals.remove(&pid);
                }
                Some(_) => {
                    if set_priority_class_verified(&saved_id, orig_class).is_ok() {
                        s.priority_originals.remove(&pid);
                    }
                }
            }
        }
        s.priority_applied_count = 0;
    }

    pub fn apply_priority(&self, enabled: bool) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let mut s = self.state.lock().unwrap();
        s.priority_enabled = enabled;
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
            Self::restore_priorities_locked(&mut s);
            return (true, "自动优先级已关闭，已还原原优先级。".to_string());
        }
        if procs.is_empty() {
            return (
                true,
                "自动优先级已就绪：目标游戏启动后由监控自动提升。".to_string(),
            );
        }
        Self::apply_priority_core_locked(&mut s, &procs);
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
            let keys: Vec<u32> = s.affinity_originals.keys().copied().collect();
            for pid in keys {
                let Some((saved_start, orig_ids)) = s.affinity_originals.get(&pid).cloned() else {
                    continue;
                };
                match query_process_identity(pid) {
                    None => {
                        s.affinity_originals.remove(&pid);
                    }
                    Some(cur) if cur.start_time_utc_ticks != saved_start => {
                        s.affinity_originals.remove(&pid);
                    }
                    Some(cur) => {
                        if restore_process_cpu_sets_verified(&cur, &orig_ids).is_ok() {
                            s.affinity_originals.remove(&pid);
                        }
                    }
                }
            }
            return (true, "CPU 软锁核规则（CPU Sets）已解除并还原。".to_string());
        }
        if procs.is_empty() {
            return (true, "CPU 软锁核规则（CPU Sets）已就绪，等待目标游戏启动。".to_string());
        }
        let mut applied = 0usize;
        for id in procs {
            if let Ok(orig) = set_process_cpu_sets_verified(id, mask) {
                s.affinity_originals
                    .entry(id.pid)
                    .or_insert((id.start_time_utc_ticks, orig));
                applied += 1;
            }
        }
        (
            true,
            format!("CPU 软锁核规则（CPU Sets）已应用于 {applied} 个目标实例（掩码 0x{mask:X}）。"),
        )
    }

    pub fn apply_affinity(&self, mask: u64) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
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
        let mut backups = load_game_power_backups();
        let mut failures = Vec::new();
        let mut remaining_backups = Vec::new();

        for b in backups.drain(..) {
            let still_wanted = wanted
                .iter()
                .any(|w| w.pid == b.pid && w.start_time_utc_ticks == b.start_time_utc_ticks);
            if still_wanted {
                remaining_backups.push(b);
                continue;
            }
            match query_process_identity(b.pid) {
                None => {} // exited, drop backup
                Some(cur) if cur.start_time_utc_ticks != b.start_time_utc_ticks => {} // reused pid
                Some(cur) => {
                    let res = read_write_power_throttling(&cur, |c, st| {
                        let nc = (c & !1u32) | (b.control & 1u32);
                        let ns = (st & !1u32) | (b.state & 1u32);
                        Some((nc, ns))
                    });
                    if let Err(e) = res {
                        failures.push(format!("PID {}：{e}", b.pid));
                        remaining_backups.push(b);
                    }
                }
            }
        }

        for id in wanted {
            let res = read_write_power_throttling(id, |c, st| Some((c | 1u32, st & !1u32)));
            match res {
                Ok((orig_c, orig_s, _, _)) => {
                    if !remaining_backups
                        .iter()
                        .any(|b| b.pid == id.pid && b.start_time_utc_ticks == id.start_time_utc_ticks)
                    {
                        remaining_backups.push(GamePowerBackupEntry {
                            pid: id.pid,
                            start_time_utc_ticks: id.start_time_utc_ticks,
                            executable_path: id.executable_path.clone(),
                            control: orig_c,
                            state: orig_s,
                        });
                    }
                    s.game_power_applied_count += 1;
                }
                Err(e) => failures.push(format!("PID {}：{e}", id.pid)),
            }
        }

        save_game_power_backups(&remaining_backups);
        s.game_power_has_error = !failures.is_empty();
        s.game_power_status = if !failures.is_empty() {
            format!("未全部完成：{}", failures.join("；"))
        } else if !wanted.is_empty() {
            format!("已生效 · {} 个游戏进程", s.game_power_applied_count)
        } else {
            "已交还游戏节能控制".to_string()
        };
        failures.is_empty()
    }

    pub fn apply_game_power(&self, eco_qos: bool) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        let cfg = load_settings_view();
        let mut s = self.state.lock().unwrap();
        s.boost_game_power = eco_qos;
        let procs = if eco_qos && cfg.frame_active && cfg.game_power_throttling_disabled {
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
        let _guard = self.automation_gate.lock().unwrap();
        {
            let s = self.state.lock().unwrap();
            if let Some(last) = s.dwm_last_attempt {
                if last.elapsed() < Duration::from_secs(60) {
                    return (
                        false,
                        "DWM 重启冷却中（两次至少间隔 60 秒），未重复执行。".to_string(),
                    );
                }
            }
        }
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
        {
            let mut s = self.state.lock().unwrap();
            s.tweaks_desired = true;
            s.tweaks_args = args.clone();
        }
        let (ok, msg) = apply_tweaks(args);
        let mut s = self.state.lock().unwrap();
        s.temp_optimization_applied = is_foreground_boost_applied() || is_power_save_latency_applied();
        if ok { s.last_action = format!("帧格临时优化：{msg}"); } else { s.last_error = format!("帧格临时优化失败:{msg}"); }
        (ok, msg)
    }

    pub fn revert_tweaks(&self) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
        {
            let mut s = self.state.lock().unwrap();
            s.tweaks_desired = false;
        }
        let (ok, msg) = revert_tweaks();
        let mut s = self.state.lock().unwrap();
        s.temp_optimization_applied = is_foreground_boost_applied() || is_power_save_latency_applied();
        if ok { s.last_action = format!("帧格临时优化还原：{msg}"); } else { s.last_error = format!("帧格临时优化还原失败:{msg}"); }
        (ok, msg)
    }

    pub fn set_power_lock(&self, enabled: bool, target_guid: &str) -> (bool, String) {
        let _guard = self.automation_gate.lock().unwrap();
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
            let expected = {
                let s = self.state.lock().unwrap();
                if !s.power_locked_guid.is_empty() {
                    s.power_locked_guid.clone()
                } else if !cfg.power_locked_guid.is_empty() {
                    cfg.power_locked_guid.clone()
                } else {
                    prev.clone()
                }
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
        let _ = update_settings_json(|m| {
            m.insert("FramePowerLockTargetGuid".to_string(), Value::String(target_guid.to_string()));
        });
        let cfg = load_settings_view();
        let schemes = list_power_schemes();
        let Some(active) = schemes.iter().find(|p| p.is_active) else {
            return (false, "无法读取当前电源计划。".to_string());
        };
        let mut lock_guid = if target_guid.trim().is_empty() {
            active.guid.clone()
        } else {
            target_guid.trim().to_string()
        };
        if lock_guid.eq_ignore_ascii_case(ULTIMATE_TEMPLATE_GUID) {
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
                .find_map(|tok| Uuid::try_parse(tok.trim_matches(|c: char| !c.is_ascii_hexdigit() && c != '-')).ok())
            {
                lock_guid = found.hyphenated().to_string();
            } else {
                return (false, "卓越性能计划导入后没有取得真实计划 GUID。".to_string());
            }
        } else if !schemes.iter().any(|p| p.guid.eq_ignore_ascii_case(&lock_guid)) {
            return (
                false,
                "选择的电源计划已不存在，请刷新电源计划列表后重新选择。".to_string(),
            );
        }

        if let Err(e) = update_settings_json(|m| {
            m.insert("FramePowerPreviousSchemeGuid".to_string(), Value::String(active.guid.clone()));
            m.insert("FramePowerLockedSchemeGuid".to_string(), Value::String(lock_guid.clone()));
            m.insert("FramePowerRestorePending".to_string(), Value::Bool(true));
        }) {
            return (false, format!("原计划恢复记录保存失败：{e}"));
        }

        let (sok, smsg) = snapshot_power_scheme_content(
            &lock_guid,
            cfg.power_save_latency_enabled && cfg.usb_suspend_off_enabled,
            cfg.power_save_latency_enabled && cfg.pcie_aspm_off_enabled,
            &active.guid,
        );
        if !sok {
            return (false, format!("电源计划内容快照失败，守护未启动：{smsg}"));
        }
        if let Err(e) = set_active_power_scheme_native(&lock_guid) {
            return (false, format!("电源计划锁定失败：{e}"));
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
        let gp_pending = load_game_power_backups().len();
        let prio_pending = s.priority_originals.len();
        let aff_pending = !s.affinity_originals.is_empty();
        let tweaks_applied = is_foreground_boost_applied() || is_power_save_latency_applied();
        let power_pending = has_power_scheme_snapshot() || cfg.power_restore_pending;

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
                s.affinity_mask != 0 || aff_pending,
                if s.affinity_mask != 0 { "" } else { "没有待还原的软锁核规则。" },
                if s.affinity_mask != 0 { 1 } else { 0 },
            ),
            (
                "game-power",
                "还原游戏执行速度节能",
                gp_pending > 0,
                "",
                gp_pending,
            ),
            (
                "tweaks",
                "还原帧格临时优化",
                tweaks_applied,
                if s.temp_optimization_applied { "" } else { "没有可还原的临时优化备份。" },
                if s.temp_optimization_applied { 1 } else { 0 },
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
                { "id": "tweaks", "kind": "cpuframe", "state": if s.temp_optimization_applied { "临时优化已应用" } else { "未应用" }, "hasBackup": tweaks_applied, "detail": "" },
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
            "priority" => {
                let mut s = self.state.lock().unwrap();
                Self::restore_priorities_locked(&mut s);
                (true, "自动优先级已还原。".to_string())
            }
            "affinity" => {
                let mut s = self.state.lock().unwrap();
                s.affinity_mask = 0;
                Self::apply_affinity_locked(&mut s, 0, &[])
            }
            "game-power" => {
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
        let state_path = app_data_root().join("offline-mode-state.json");
        let Ok(bytes) = std::fs::read(&state_path) else {
            return (
                false,
                "未进入取消并待恢复状态，拒绝脱机 CPU Sets 恢复。".to_string(),
            );
        };
        let Ok(val) = serde_json::from_slice::<Value>(&bytes) else {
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
            val.get("HelperProcessId").or_else(|| val.get("helperProcessId")).and_then(Value::as_u64),
            val.get("HelperStartTimeUtcTicks").or_else(|| val.get("helperStartTimeUtcTicks")).and_then(Value::as_i64),
        ) {
            if let Some(id) = query_process_identity(pid as u32) {
                if id.start_time_utc_ticks == started {
                    return (false, "登记的脱机助手仍在运行，未执行恢复。".to_string());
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

        // Restore recorded CPU set assignments if present
        let assign_path = app_data_root().join("offline-cpusets-assignments.json");
        let mut restored = 0usize;
        if let Ok(raw) = std::fs::read(&assign_path) {
            if let Ok(arr) = serde_json::from_slice::<Vec<Value>>(&raw) {
                for item in arr {
                    if let (Some(pid), Some(started)) = (
                        item.get("Pid").or_else(|| item.get("pid")).and_then(Value::as_u64),
                        item.get("StartTimeUtcTicks").or_else(|| item.get("startTimeUtcTicks")).and_then(Value::as_i64),
                    ) {
                        if let Some(cur) = query_process_identity(pid as u32) {
                            if cur.start_time_utc_ticks == started
                                && clear_process_default_cpu_sets(pid as u32).is_ok()
                            {
                                restored += 1;
                            }
                        }
                    }
                }
            }
            let _ = std::fs::remove_file(&assign_path);
        }
        (true, format!("脱机 CPU Sets 恢复完成（已恢复 {restored} 个在运进程）。"))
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
