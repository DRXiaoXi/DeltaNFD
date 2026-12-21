use crate::capabilities::{
    enumerate_pids, is_ace_protected, is_protected_path, parse_gpu_preference_name,
    parse_group_masks_str, parse_io_priority, parse_priority_class,
    parse_priority_class_for_restore, read_cpu_set, read_eco_qos, read_gpu_preference_backup,
    read_gpu_priority, read_io_priority, read_memory_priority, read_power_throttling,
    read_priority, read_priority_boost, read_process_cpu_time_100ns, read_system_time_100ns,
    set_cpu_set_pinned, set_gpu_preference, set_gpu_priority_pinned, set_io_priority_pinned, set_memory_priority_pinned,
    set_priority_pinned, set_priority_boost_pinned, set_priority_for_restore_pinned, try_identify, check_identity, ProcessIdentityCheck,
    write_eco_qos_raw_pinned, write_timer_ignore_bit_pinned, ProcessIdentityArgs, CAP_AFFINITY, CAP_CPU_SET,
    CAP_ECO_QOS, CAP_GPU_PREFERENCE, CAP_GPU_PRIORITY, CAP_IO_PRIORITY, CAP_MEMORY_PRIORITY,
    CAP_PRIORITY, CAP_PRIORITY_BOOST, POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
};
use crate::clock::{is_windows_11, probe_global_timer_reachability, query_current_100ns};
use crate::stores::{
    build_memory_preview, read_app_settings_json, read_memory_telemetry, settings_bool,
    settings_str, trim_global_memory, trim_single_process, unix_now_secs, utc_now_iso, ChangeLog,
    ChangeRecord, ProcmanBackgroundConfig, ProcmanMemoryTrimReport, ProcmanRuleEntry,
    MODE_AGGRESSIVE, MODE_DELTA_STABLE,
};
use delta_v1_backend_sdk::current_emergency_decision;
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct FramePriorityBackup {
    pub pid: i32,
    pub start_ticks: i64,
    pub exe_path: String,
    pub orig_cpu: Option<String>,
    pub orig_io: Option<String>,
    pub orig_mem: Option<i32>,
    pub orig_gpu: Option<i32>,
    pub gpu_touched: bool,
}

#[derive(Debug, Clone)]
pub struct TimerIgnoreBackup {
    pub pid: i32,
    pub start_ticks: i64,
    pub exe_path: String,
    pub orig_ctrl: u32,
    pub orig_state: u32,
}

#[derive(Debug, Clone)]
pub struct LiveMaintenanceStatus {
    pub frame_priority_maintaining: bool,
    pub frame_priority_instances: usize,
    pub frame_priority_cpu_applied: usize,
    pub frame_priority_io_applied: usize,
    pub frame_priority_mem_applied: usize,
    pub frame_priority_gpu_applied: usize,
    pub frame_priority_backups: usize,
    pub frame_priority_gpu_backups: usize,
    pub frame_priority_has_error: bool,
    pub frame_priority_restore_pending: bool,
    pub frame_priority_message: String,
    pub frame_timer_maintaining: bool,
    pub frame_timer_instances: usize,
    pub frame_timer_applied: usize,
    pub frame_timer_backups: usize,
    pub frame_timer_has_error: bool,
    pub frame_timer_restore_pending: bool,
    pub frame_timer_before_100ns: Option<u32>,
    pub frame_timer_legacy_reachable: Option<bool>,
    pub frame_timer_requestless_ms: Option<f64>,
    pub frame_timer_post_confirmed: bool,
    pub frame_timer_message: String,
    pub list_timer_maintaining: bool,
    pub list_timer_instances: usize,
    pub list_timer_applied: usize,
    pub list_timer_backups: usize,
    pub list_timer_has_error: bool,
    pub list_timer_restore_pending: bool,
    pub list_timer_before_100ns: Option<u32>,
    pub list_timer_legacy_reachable: Option<bool>,
    pub list_timer_requestless_ms: Option<f64>,
    pub list_timer_post_confirmed: bool,
    pub list_timer_message: String,
    pub affinity_rule_readbacks: Vec<Value>,
    pub last_auto_mem_check_utc: Option<String>,
    pub last_auto_mem_report: Option<ProcmanMemoryTrimReport>,
    pub updated_utc: String,
}

impl Default for LiveMaintenanceStatus {
    fn default() -> Self {
        Self {
            frame_priority_maintaining: false,
            frame_priority_instances: 0,
            frame_priority_cpu_applied: 0,
            frame_priority_io_applied: 0,
            frame_priority_mem_applied: 0,
            frame_priority_gpu_applied: 0,
            frame_priority_backups: 0,
            frame_priority_gpu_backups: 0,
            frame_priority_has_error: false,
            frame_priority_restore_pending: false,
            frame_priority_message: "尚未核对三角洲进程优先级".to_string(),
            frame_timer_maintaining: false,
            frame_timer_instances: 0,
            frame_timer_applied: 0,
            frame_timer_backups: 0,
            frame_timer_has_error: false,
            frame_timer_restore_pending: false,
            frame_timer_before_100ns: None,
            frame_timer_legacy_reachable: None,
            frame_timer_requestless_ms: None,
            frame_timer_post_confirmed: false,
            frame_timer_message: "尚未核对三角洲定时器请求忽略状态".to_string(),
            list_timer_maintaining: false,
            list_timer_instances: 0,
            list_timer_applied: 0,
            list_timer_backups: 0,
            list_timer_has_error: false,
            list_timer_restore_pending: false,
            list_timer_before_100ns: None,
            list_timer_legacy_reachable: None,
            list_timer_requestless_ms: None,
            list_timer_post_confirmed: false,
            list_timer_message: "尚未核对忽略列表定时器请求状态".to_string(),
            affinity_rule_readbacks: Vec::new(),
            last_auto_mem_check_utc: None,
            last_auto_mem_report: None,
            updated_utc: utc_now_iso(),
        }
    }
}

pub struct CpuSampler {
    prev_sys: Option<u64>,
    prev_procs: HashMap<(i32, i64), u64>,
    pub cached_percent: HashMap<(i32, i64), f64>,
}

impl CpuSampler {
    pub fn new() -> Self {
        Self {
            prev_sys: read_system_time_100ns(),
            prev_procs: HashMap::new(),
            cached_percent: HashMap::new(),
        }
    }

    pub fn sample_all(&mut self, identities: &[ProcessIdentityArgs]) {
        let Some(cur_sys) = read_system_time_100ns() else {
            return;
        };
        let delta_sys = self
            .prev_sys
            .map(|p| cur_sys.saturating_sub(p))
            .unwrap_or(0);
        let mut next_procs = HashMap::with_capacity(identities.len());
        let mut next_pct = HashMap::with_capacity(identities.len());

        for id in identities {
            if let Some(pt) = read_process_cpu_time_100ns(id.pid) {
                let key = (id.pid, id.start_time_utc_ticks);
                if delta_sys > 0 {
                    if let Some(&prev_pt) = self.prev_procs.get(&key) {
                        let d_proc = pt.saturating_sub(prev_pt);
                        let pct = ((d_proc as f64) * 100.0 / (delta_sys as f64)).clamp(0.0, 100.0);
                        next_pct.insert(key, (pct * 10.0).round() / 10.0);
                    }
                }
                next_procs.insert(key, pt);
            }
        }
        self.prev_sys = Some(cur_sys);
        self.prev_procs = next_procs;
        self.cached_percent = next_pct;
    }
}

pub struct BackgroundWorker {
    running: Arc<AtomicBool>,
    stop_signal: Arc<(Mutex<bool>, Condvar)>,
    worker_handle: Mutex<Option<JoinHandle<()>>>,
    pub status: Arc<Mutex<LiveMaintenanceStatus>>,
    pub cpu_sampler: Arc<Mutex<CpuSampler>>,
    frame_prio_backups: Arc<Mutex<HashMap<(i32, i64), FramePriorityBackup>>>,
    frame_timer_backups: Arc<Mutex<HashMap<(i32, i64), TimerIgnoreBackup>>>,
    list_timer_backups: Arc<Mutex<HashMap<(i32, i64), TimerIgnoreBackup>>>,
}

impl BackgroundWorker {
    pub fn new() -> Self {
        Self {
            running: Arc::new(AtomicBool::new(false)),
            stop_signal: Arc::new((Mutex::new(false), Condvar::new())),
            worker_handle: Mutex::new(None),
            status: Arc::new(Mutex::new(LiveMaintenanceStatus::default())),
            cpu_sampler: Arc::new(Mutex::new(CpuSampler::new())),
            frame_prio_backups: Arc::new(Mutex::new(HashMap::new())),
            frame_timer_backups: Arc::new(Mutex::new(HashMap::new())),
            list_timer_backups: Arc::new(Mutex::new(HashMap::new())),
        }
    }

    pub fn cpu_percent_for(&self, pid: i32, start_ticks: i64) -> Option<f64> {
        self.cpu_sampler
            .lock()
            .unwrap()
            .cached_percent
            .get(&(pid, start_ticks))
            .copied()
    }

    pub fn affinity_rule_readbacks_json(&self) -> Vec<Value> {
        self.status.lock().unwrap().affinity_rule_readbacks.clone()
    }

    pub fn total_live_backups(&self) -> usize {
        self.frame_prio_backups.lock().unwrap().len()
            + self.frame_timer_backups.lock().unwrap().len()
            + self.list_timer_backups.lock().unwrap().len()
    }

    pub fn owns_frame_property(&self, id: &ProcessIdentityArgs, cap: &str) -> bool {
        if matches!(
            cap,
            CAP_PRIORITY | CAP_IO_PRIORITY | CAP_MEMORY_PRIORITY | CAP_GPU_PRIORITY
        ) {
            let baks = self.frame_prio_backups.lock().unwrap();
            if let Some(b) = baks.get(&(id.pid, id.start_time_utc_ticks)) {
                if cap == CAP_GPU_PRIORITY {
                    return b.gpu_touched;
                }
                return true;
            }
        }
        false
    }

    pub fn ensure_started<F, C>(
        &self,
        change_log: Arc<Mutex<ChangeLog>>,
        state_provider: F,
        ccd_tick: C,
    ) where
        F: Fn() -> (bool, bool, ProcmanBackgroundConfig, Vec<ProcmanRuleEntry>)
            + Send
            + Sync
            + 'static,
        C: Fn() + Send + Sync + 'static,
    {
        if self.running.swap(true, Ordering::AcqRel) {
            return;
        }
        {
            let (lock, _) = &*self.stop_signal;
            *lock.lock().unwrap() = false;
        }
        let running = Arc::clone(&self.running);
        let stop_signal = Arc::clone(&self.stop_signal);
        let status = Arc::clone(&self.status);
        let sampler = Arc::clone(&self.cpu_sampler);
        let fp_baks = Arc::clone(&self.frame_prio_backups);
        let ft_baks = Arc::clone(&self.frame_timer_backups);
        let lt_baks = Arc::clone(&self.list_timer_backups);

        let handle = std::thread::spawn(move || {
            // Dedup key includes executable path, capability, AND rule.value so editing or re-enabling a rule re-applies immediately.
            let mut applied_rules: HashSet<(i32, i64, String, String, String)> = HashSet::new();
            let mut rejected_rules: HashSet<(i32, i64, String, String)> = HashSet::new();
            let mut high_pressure_since: Option<Instant> = None;
            let mut last_global_trim_secs: u64 = 0;
            let mut auto_last_trims: HashMap<String, u64> = HashMap::new();
            let mut cached_reachability: Option<(u32, bool, f64)> = None;
            let mut list_reachability: Option<(u32, bool, f64)> = None;

            while running.load(Ordering::Acquire) {
                let (rules_on, auto_mem_on, bg_cfg, rules) = state_provider();
                let settings = read_app_settings_json();
                let frame_active = settings_bool(&settings, "FrameModeActive", false);
                let frame_proc_prio_on =
                    frame_active && settings_bool(&settings, "FrameGamePriorityEnabled", false);
                let frame_gpu_prio_on =
                    frame_active && settings_bool(&settings, "FrameGameGpuPriorityEnabled", false);
                let frame_prio_on = frame_proc_prio_on || frame_gpu_prio_on;
                let win11 = is_windows_11();
                let timer_requested = frame_active && win11 && settings_bool(&settings, "FramePendulumEnabled", true);
                let frame_timer_on = timer_requested && crate::service().clock.is_ready_for_timer_ignore();
                if !frame_timer_on { cached_reachability = None; }
                let custom_game_on = settings_bool(&settings, "CustomGameModeEnabled", false);
                let custom_game = settings_str(&settings, "CustomGameExecutablePath");
                let mut timer_ignore_names: Vec<String> = Vec::new();
                for key in ["TimerIgnoreExtraProcesses", "TimerIgnoreDetectedPaths"] {
                    if let Some(arr) = settings.get(key).and_then(Value::as_array) {
                        for item in arr.iter().filter_map(Value::as_str) {
                            let norm = item.trim().to_ascii_lowercase();
                            if !norm.is_empty() && !timer_ignore_names.contains(&norm) {
                                timer_ignore_names.push(norm);
                            }
                        }
                    }
                }
                let desired_cpu_prio = read_frame_cpu_priority(&settings);
                let desired_io_prio = read_frame_io_priority(&settings);
                let desired_mem_prio = read_frame_memory_priority(&settings);
                let desired_gpu_prio = read_frame_gpu_priority(&settings);

                let mut identities = Vec::new();
                for pid in enumerate_pids() {
                    if let Some(id) = try_identify(pid) {
                        identities.push(id);
                    }
                }
                let alive: HashSet<(i32, i64)> = identities
                    .iter()
                    .map(|i| (i.pid, i.start_time_utc_ticks))
                    .collect();
                let active_rule_sigs: HashSet<(String, String, String)> = if rules_on {
                    rules
                        .iter()
                        .filter(|r| r.enabled)
                        .map(|r| {
                            (
                                r.executable_path.to_ascii_lowercase(),
                                r.capability.to_ascii_lowercase(),
                                r.value.clone(),
                            )
                        })
                        .collect()
                } else {
                    HashSet::new()
                };
                applied_rules.retain(|(p, t, exe, cap, val)| {
                    alive.contains(&(*p, *t))
                        && active_rule_sigs.contains(&(exe.clone(), cap.clone(), val.clone()))
                });
                rejected_rules.retain(|(p, t, _, _)| alive.contains(&(*p, *t)));

                // 1. Live CPU% sampling
                sampler.lock().unwrap().sample_all(&identities);

                // 2. Persistent Rules Enforcement (using shared ChangeLog — no split-brain!)
                let mut rule_readbacks: Vec<Value> = Vec::new();
                if rules_on && !rules.is_empty() {
                    for id in &identities {
                        if is_protected_path(&id.executable_path)
                            || is_ace_protected(&id.executable_path)
                        {
                            continue;
                        }
                        for rule in &rules {
                            if !rule.enabled || crate::service().worker.owns_frame_property(id, &rule.capability) {
                                continue;
                            }
                            if !rule
                                .executable_path
                                .eq_ignore_ascii_case(&id.executable_path)
                            {
                                continue;
                            }
                            let cap_low = rule.capability.to_ascii_lowercase();
                            let exe_low = rule.executable_path.to_ascii_lowercase();
                            let key = (
                                id.pid,
                                id.start_time_utc_ticks,
                                exe_low,
                                cap_low.clone(),
                                rule.value.clone(),
                            );
                            let rej_key = (
                                id.pid,
                                id.start_time_utc_ticks,
                                cap_low,
                                rule.value.clone(),
                            );
                            if !applied_rules.contains(&key) && !rejected_rules.contains(&rej_key) {
                                let mut cl = change_log.lock().unwrap();
                                match apply_rule_once(id, rule, &mut cl) {
                                    RuleApplyOutcome::Applied => {
                                        applied_rules.insert(key);
                                    }
                                    RuleApplyOutcome::RejectedPermanent => {
                                        rejected_rules.insert(rej_key);
                                    }
                                    RuleApplyOutcome::RetryLater => {}
                                }
                            }
                            if rule.capability == CAP_CPU_SET || rule.capability == CAP_AFFINITY {
                                let cur = read_cpu_set(id.pid);
                                let actual_mask = cur.value.clone();
                                let masks_match = match (
                                    actual_mask.as_deref().and_then(parse_group_masks_str),
                                    parse_group_masks_str(rule.value.trim()),
                                ) {
                                    (Some(mut a), Some(mut b)) => {
                                        a.sort_by_key(|m| m.group);
                                        b.sort_by_key(|m| m.group);
                                        a.len() == b.len()
                                            && a.iter()
                                                .zip(b.iter())
                                                .all(|(x, y)| x.group == y.group && x.mask == y.mask)
                                    }
                                    _ => actual_mask
                                        .as_deref()
                                        .is_some_and(|a| a.eq_ignore_ascii_case(rule.value.trim())),
                                };
                                let confirmed = cur.ok && masks_match;
                                let error = if confirmed {
                                    String::new()
                                } else if !cur.ok {
                                    cur.error.clone()
                                } else {
                                    format!(
                                        "实际掩码（{}）与规则（{}）不一致",
                                        actual_mask.as_deref().unwrap_or("未读到"),
                                        rule.value.trim()
                                    )
                                };
                                rule_readbacks.push(json!({
                                    "pid": id.pid,
                                    "executablePath": id.executable_path,
                                    "ruleValue": rule.value,
                                    "actualMask": actual_mask,
                                    "confirmed": confirmed,
                                    "error": error,
                                    "observedUtc": utc_now_iso()
                                }));
                            }
                        }
                    }
                }
                status.lock().unwrap().affinity_rule_readbacks = rule_readbacks;

                // 2.5 Continuous CCD maintenance so games launched after FrameMode starts get pinned
                ccd_tick();

                // 3. Frame Game Priority Maintenance
                let target_game_matches = |id: &ProcessIdentityArgs| -> bool {
                    if custom_game_on && !custom_game.trim().is_empty() {
                        id.executable_path.eq_ignore_ascii_case(custom_game.trim())
                    } else {
                        Path::new(&id.executable_path)
                            .file_name()
                            .and_then(|n| n.to_str())
                            .map(|n| n.eq_ignore_ascii_case("DeltaForceClient-Win64-Shipping.exe"))
                            .unwrap_or(false)
                    }
                };
                {
                    let mut baks = fp_baks.lock().unwrap();
                    baks.retain(|k, b| alive.contains(k) || !matches!(check_identity(&ProcessIdentityArgs {
                        pid: b.pid, start_time_utc_ticks: b.start_ticks, executable_path: b.exe_path.clone(),
                    }), ProcessIdentityCheck::ExitedOrReused));
                    let mut inst = 0usize;
                    let mut cpu_ok = 0usize;
                    let mut io_ok = 0usize;
                    let mut mem_ok = 0usize;
                    let mut gpu_ok = 0usize;
                    let mut any_err = false;
                    if frame_prio_on {
                        for id in identities.iter().filter(|i| target_game_matches(i)) {
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            let entry = baks.entry(k).or_insert_with(|| FramePriorityBackup {
                                pid: id.pid,
                                start_ticks: id.start_time_utc_ticks,
                                exe_path: id.executable_path.clone(),
                                orig_cpu: None,
                                orig_io: None,
                                orig_mem: None,
                                orig_gpu: None,
                                gpu_touched: false,
                            });
                            if frame_proc_prio_on {
                                if let Some(cls) = desired_cpu_prio {
                                    if entry.orig_cpu.is_none() {
                                        let r = read_priority(id.pid);
                                        if r.ok {
                                            entry.orig_cpu = r.value;
                                        }
                                    }
                                    if entry.orig_cpu.is_some() {
                                        if set_priority_pinned(id, cls).ok {
                                            cpu_ok += 1;
                                        } else {
                                            any_err = true;
                                        }
                                    } else {
                                        any_err = true;
                                    }
                                }
                                if let Some(io_v) = desired_io_prio {
                                    if entry.orig_io.is_none() {
                                        let r = read_io_priority(id.pid);
                                        if r.ok {
                                            entry.orig_io = r.value;
                                        }
                                    }
                                    if entry.orig_io.is_some() {
                                        if set_io_priority_pinned(id, io_v).ok {
                                            io_ok += 1;
                                        } else {
                                            any_err = true;
                                        }
                                    } else {
                                        any_err = true;
                                    }
                                }
                                if let Some(mem_v) = desired_mem_prio {
                                    if entry.orig_mem.is_none() {
                                        let r = read_memory_priority(id.pid);
                                        if r.ok {
                                            entry.orig_mem = r.value.and_then(|v| v.parse::<i32>().ok());
                                        }
                                    }
                                    if entry.orig_mem.is_some() {
                                        if set_memory_priority_pinned(id, mem_v).ok {
                                            mem_ok += 1;
                                        } else {
                                            any_err = true;
                                        }
                                    } else {
                                        any_err = true;
                                    }
                                }
                            }
                            if frame_gpu_prio_on {
                                if let Some(gpu_v) = desired_gpu_prio {
                                    if entry.orig_gpu.is_none() {
                                        let r = read_gpu_priority(id.pid);
                                        if r.ok {
                                            entry.orig_gpu = r.value.and_then(|v| v.parse::<i32>().ok());
                                        }
                                    }
                                    if entry.orig_gpu.is_some() {
                                        if set_gpu_priority_pinned(id, gpu_v).ok {
                                            entry.gpu_touched = true;
                                            gpu_ok += 1;
                                        } else {
                                            any_err = true;
                                        }
                                    } else {
                                        any_err = true;
                                    }
                                }
                            }
                        }
                    } else if !baks.is_empty() {
                        if !restore_frame_priority_map(&mut baks) {
                            any_err = true;
                        }
                    }
                    let gpu_baks = baks
                        .values()
                        .filter(|b| b.gpu_touched && b.orig_gpu.is_some())
                        .count();
                    let restore_pending = !frame_prio_on && !baks.is_empty();
                    let mut st = status.lock().unwrap();
                    st.frame_priority_maintaining = frame_prio_on;
                    st.frame_priority_instances = inst;
                    st.frame_priority_cpu_applied = cpu_ok;
                    st.frame_priority_io_applied = io_ok;
                    st.frame_priority_mem_applied = mem_ok;
                    st.frame_priority_gpu_applied = gpu_ok;
                    st.frame_priority_backups = baks.len();
                    st.frame_priority_gpu_backups = gpu_baks;
                    st.frame_priority_has_error = any_err || restore_pending;
                    st.frame_priority_restore_pending = restore_pending;
                    st.frame_priority_message = if restore_pending {
                        format!("仍有 {} 个游戏实例优先级未能恢复，已保留原值备份。", baks.len())
                    } else if !frame_prio_on {
                        "帧格游戏优先级未启用。".to_string()
                    } else if inst == 0 {
                        "等待目标游戏启动。".to_string()
                    } else {
                        format!(
                            "已维护 {inst} 个游戏实例（CPU {cpu_ok} / IO {io_ok} / 内存 {mem_ok} / GPU {gpu_ok}）。"
                        )
                    };
                }

                // 4. Frame Timer Ignore (Win11+)
                {
                    let mut baks = ft_baks.lock().unwrap();
                    baks.retain(|k, b| alive.contains(k) || !matches!(check_identity(&ProcessIdentityArgs {
                        pid: b.pid, start_time_utc_ticks: b.start_ticks, executable_path: b.exe_path.clone(),
                    }), ProcessIdentityCheck::ExitedOrReused));
                    let mut inst = 0usize;
                    let mut applied = 0usize;
                    let mut any_err = false;
                    let mut post_confirmed = false;
                    if frame_timer_on && win11 {
                        let mut matching: Vec<&ProcessIdentityArgs> = identities
                            .iter()
                            .filter(|i| target_game_matches(i))
                            .collect();
                        if !matching.is_empty() && cached_reachability.is_none() {
                            cached_reachability = probe_global_timer_reachability();
                        }
                        if !cached_reachability.is_some_and(|r| r.1) {
                            any_err = !matching.is_empty();
                            restore_timer_ignore_map(&mut baks);
                            matching.clear();
                            cached_reachability = None;
                        }
                        for id in matching {
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            if !baks.contains_key(&k) {
                                match read_power_throttling(id.pid) {
                                    Ok((c, s)) => {
                                        baks.insert(
                                            k,
                                            TimerIgnoreBackup {
                                                pid: id.pid,
                                                start_ticks: id.start_time_utc_ticks,
                                                exe_path: id.executable_path.clone(),
                                                orig_ctrl: c,
                                                orig_state: s,
                                            },
                                        );
                                    }
                                    Err(_) => {
                                        any_err = true;
                                        continue;
                                    }
                                }
                            }
                            if write_timer_ignore_bit_pinned(id, true, true).is_ok() {
                                if let Ok((c, s)) = read_power_throttling(id.pid) {
                                    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
                                    if (c & bit) != 0 && (s & bit) != 0 {
                                        applied += 1;
                                        post_confirmed = true;
                                    } else {
                                        any_err = true;
                                    }
                                }
                            } else {
                                any_err = true;
                            }
                        }
                    } else if !baks.is_empty() {
                        if !restore_timer_ignore_map(&mut baks) {
                            any_err = true;
                        }
                    }
                    let restore_pending = (!frame_timer_on || cached_reachability.is_none()) && !baks.is_empty();
                    let mut st = status.lock().unwrap();
                    st.frame_timer_maintaining = frame_timer_on && win11;
                    st.frame_timer_instances = inst;
                    st.frame_timer_applied = applied;
                    st.frame_timer_backups = baks.len();
                    st.frame_timer_has_error = any_err || restore_pending;
                    st.frame_timer_restore_pending = restore_pending;
                    st.frame_timer_before_100ns = cached_reachability.map(|x| x.0);
                    st.frame_timer_legacy_reachable = cached_reachability.map(|x| x.1);
                    st.frame_timer_requestless_ms = cached_reachability.map(|x| x.2);
                    st.frame_timer_post_confirmed = post_confirmed && cached_reachability.is_some();
                    st.frame_timer_message = if restore_pending {
                        format!("仍有 {} 个游戏实例定时器忽略未能还原，已保留原值备份。", baks.len())
                    } else if !win11 {
                        "当前系统非 Windows 11，定时器请求忽略仅在 Win11 正式支持。".to_string()
                    } else if !frame_timer_on {
                        "帧格游戏定时器请求忽略未启用。".to_string()
                    } else if inst == 0 {
                        "等待目标游戏启动。".to_string()
                    } else {
                        format!("已对 {applied}/{inst} 个游戏实例应用定时器请求忽略。")
                    };
                }

                // 5. Timer Ignore List (Win11+)
                {
                    let mut baks = lt_baks.lock().unwrap();
                    baks.retain(|k, b| alive.contains(k) || !matches!(check_identity(&ProcessIdentityArgs {
                        pid: b.pid, start_time_utc_ticks: b.start_ticks, executable_path: b.exe_path.clone(),
                    }), ProcessIdentityCheck::ExitedOrReused));
                    let list_active = win11 && !timer_ignore_names.is_empty();
                    if !list_active { list_reachability = None; }
                    let mut removed: HashMap<_, _> = baks.iter().filter(|(_,b)| {
                        let path = Path::new(&b.exe_path);
                        !timer_ignore_names.iter().any(|t| b.exe_path.eq_ignore_ascii_case(t)
                            || path.file_name().and_then(|n| n.to_str()).is_some_and(|n| n.eq_ignore_ascii_case(t)))
                    }).map(|(key,b)| (*key,b.clone())).collect();
                    for key in removed.keys() { baks.remove(key); }
                    let stale_pending = !restore_timer_ignore_map(&mut removed);
                    baks.extend(removed);
                    let mut inst = 0usize;
                    let mut applied = 0usize;
                    let mut any_err = false;
                    let mut post_confirmed = false;
                    if list_active {
                        for id in &identities {
                            if is_protected_path(&id.executable_path)
                                || is_ace_protected(&id.executable_path)
                            {
                                continue;
                            }
                            let fname = Path::new(&id.executable_path)
                                .file_name()
                                .and_then(|n| n.to_str())
                                .unwrap_or("")
                                .to_ascii_lowercase();
                            let full_low = id.executable_path.to_ascii_lowercase();
                            if !timer_ignore_names
                                .iter()
                                .any(|t| *t == fname || *t == full_low)
                            {
                                continue;
                            }
                            if list_reachability.is_none() {
                                list_reachability = probe_global_timer_reachability();
                            }
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            if !baks.contains_key(&k) {
                                match read_power_throttling(id.pid) {
                                    Ok((c, s)) => {
                                        baks.insert(
                                            k,
                                            TimerIgnoreBackup {
                                                pid: id.pid,
                                                start_ticks: id.start_time_utc_ticks,
                                                exe_path: id.executable_path.clone(),
                                                orig_ctrl: c,
                                                orig_state: s,
                                            },
                                        );
                                    }
                                    Err(_) => {
                                        any_err = true;
                                        continue;
                                    }
                                }
                            }
                            if write_timer_ignore_bit_pinned(id, true, true).is_ok() {
                                if let Ok((c, s)) = read_power_throttling(id.pid) {
                                    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
                                    if (c & bit) != 0 && (s & bit) != 0 {
                                        applied += 1;
                                        post_confirmed = true;
                                    } else {
                                        any_err = true;
                                    }
                                }
                            } else {
                                any_err = true;
                            }
                        }
                    } else if !baks.is_empty() {
                        if !restore_timer_ignore_map(&mut baks) {
                            any_err = true;
                        }
                    }
                    let restore_pending = stale_pending || (!list_active && !baks.is_empty());
                    let mut st = status.lock().unwrap();
                    st.list_timer_maintaining = list_active;
                    st.list_timer_instances = inst;
                    st.list_timer_applied = applied;
                    st.list_timer_backups = baks.len();
                    st.list_timer_has_error = any_err || restore_pending;
                    st.list_timer_restore_pending = restore_pending;
                    st.list_timer_before_100ns = list_reachability.map(|x| x.0);
                    st.list_timer_legacy_reachable = list_reachability.map(|x| x.1);
                    st.list_timer_requestless_ms = list_reachability.map(|x| x.2);
                    st.list_timer_post_confirmed = post_confirmed && list_reachability.is_some();
                    st.list_timer_message = if restore_pending {
                        format!("仍有 {} 个忽略列表进程未能还原定时器策略，已保留原值备份。", baks.len())
                    } else if !list_active {
                        "未配置定时器忽略列表进程。".to_string()
                    } else {
                        format!("已对忽略列表 {applied}/{inst} 个运行实例应用定时器请求忽略。")
                    };
                }

                // 6. Automatic Memory Pressure Monitor (honoring Emergency Policy + aggressive global mode)
                if auto_mem_on {
                    let emergency = current_emergency_decision();
                    if emergency.manual_memory_clean_only() {
                        high_pressure_since = None;
                        status.lock().unwrap().last_auto_mem_check_utc = Some(utc_now_iso());
                    } else if let Some(mem) = read_memory_telemetry() {
                        let base_threshold = bg_cfg.memory_pressure_percent.clamp(30, 95);
                        let threshold = emergency.memory_threshold(base_threshold).clamp(30, 95) as u32;
                        let eff_cooldown = emergency
                            .memory_cooldown(bg_cfg.memory_cooldown_seconds)
                            .max(60) as u64;
                        if mem.load_percent >= threshold {
                            let since = *high_pressure_since.get_or_insert_with(Instant::now);
                            if since.elapsed() >= Duration::from_secs(30) {
                                let now_secs = unix_now_secs();
                                let rep = if bg_cfg.memory_mode == MODE_AGGRESSIVE {
                                    if now_secs.saturating_sub(last_global_trim_secs) >= eff_cooldown
                                    {
                                        last_global_trim_secs = now_secs;
                                        Some(trim_global_memory())
                                    } else {
                                        None
                                    }
                                } else {
                                    let mut eff_cfg = bg_cfg.clone();
                                    eff_cfg.memory_cooldown_seconds = eff_cooldown as i32;
                                    let preview = {
                                        let cl = change_log.lock().unwrap();
                                        build_memory_preview(&eff_cfg, &rules, &cl, &auto_last_trims)
                                            .0
                                    };
                                    let limit = if eff_cfg.memory_mode == MODE_DELTA_STABLE {
                                        preview.candidates.len()
                                    } else {
                                        eff_cfg.memory_batch_limit.max(1) as usize
                                    };
                                    let mut items = Vec::new();
                                    for cand in preview.candidates.iter().take(limit) {
                                        let it = trim_single_process(&cand.identity);
                                        if it.status == "completed" || it.status == "requested" {
                                            let k = format!(
                                                "{}:{}:{}",
                                                cand.identity.pid,
                                                cand.identity.start_time_utc_ticks,
                                                cand.identity.executable_path.to_ascii_lowercase()
                                            );
                                            auto_last_trims.insert(k, now_secs);
                                        }
                                        items.push(it);
                                    }
                                    let after = read_memory_telemetry();
                                    Some(ProcmanMemoryTrimReport {
                                        message: format!(
                                            "自动内存回收触发（压力 {}% ≥ {}%），已处理 {} 个进程。",
                                            mem.load_percent,
                                            threshold,
                                            items.len()
                                        ),
                                        items,
                                        before: Some(mem),
                                        after,
                                    })
                                };
                                let mut st = status.lock().unwrap();
                                st.last_auto_mem_check_utc = Some(utc_now_iso());
                                if let Some(r) = rep {
                                    st.last_auto_mem_report = Some(r);
                                }
                                high_pressure_since = None;
                            }
                        } else {
                            high_pressure_since = None;
                            status.lock().unwrap().last_auto_mem_check_utc = Some(utc_now_iso());
                        }
                    }
                } else {
                    high_pressure_since = None;
                }

                status.lock().unwrap().updated_utc = utc_now_iso();

                let (lock, cvar) = &*stop_signal;
                let guard = lock.lock().unwrap();
                let (guard, _) = cvar
                    .wait_timeout_while(guard, Duration::from_millis(1500), |stopped| {
                        !*stopped && running.load(Ordering::Acquire)
                    })
                    .unwrap();
                if *guard {
                    break;
                }
            }
        });
        *self.worker_handle.lock().unwrap() = Some(handle);
    }

    /// Stops/reverts ONLY Frame-owned state (frame priority & frame timer ignore).
    /// Preserves the worker thread if `keep_worker_running` is true and NEVER reverts
    /// independent `TimerIgnoreExtraProcesses` (`list_timer_backups`).
    pub fn stop_frame_only(&self, keep_worker_running: bool) -> bool {
        if !keep_worker_running {
            self.running.store(false, Ordering::Release);
            {
                let (lock, cvar) = &*self.stop_signal;
                *lock.lock().unwrap() = true;
                cvar.notify_all();
            }
            if let Some(handle) = self.worker_handle.lock().unwrap().take() {
                let _ = handle.join();
            }
        }
        let (ok_fp, count_fp) = {
            let mut baks = self.frame_prio_backups.lock().unwrap();
            (restore_frame_priority_map(&mut baks), baks.len())
        };
        let (ok_ft, count_ft) = {
            let mut baks = self.frame_timer_backups.lock().unwrap();
            (restore_timer_ignore_map(&mut baks), baks.len())
        };
        let mut st = self.status.lock().unwrap();
        st.frame_priority_maintaining = false;
        st.frame_priority_backups = count_fp;
        st.frame_priority_restore_pending = !ok_fp;
        st.frame_priority_has_error = !ok_fp;
        st.frame_timer_maintaining = false;
        st.frame_timer_backups = count_ft;
        st.frame_timer_restore_pending = !ok_ft;
        st.frame_timer_has_error = !ok_ft;
        ok_fp && ok_ft
    }

    pub fn stop_and_restore(&self) -> bool {
        self.running.store(false, Ordering::Release);
        {
            let (lock, cvar) = &*self.stop_signal;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
        if let Some(handle) = self.worker_handle.lock().unwrap().take() {
            let _ = handle.join();
        }
        let (ok_fp, count_fp) = {
            let mut baks = self.frame_prio_backups.lock().unwrap();
            (restore_frame_priority_map(&mut baks), baks.len())
        };
        let (ok_ft, count_ft) = {
            let mut baks = self.frame_timer_backups.lock().unwrap();
            (restore_timer_ignore_map(&mut baks), baks.len())
        };
        let (ok_lt, count_lt) = {
            let mut baks = self.list_timer_backups.lock().unwrap();
            (restore_timer_ignore_map(&mut baks), baks.len())
        };
        let mut st = self.status.lock().unwrap();
        st.frame_priority_maintaining = false;
        st.frame_priority_backups = count_fp;
        st.frame_priority_restore_pending = !ok_fp;
        st.frame_priority_has_error = !ok_fp;
        st.frame_timer_maintaining = false;
        st.frame_timer_backups = count_ft;
        st.frame_timer_restore_pending = !ok_ft;
        st.frame_timer_has_error = !ok_ft;
        st.list_timer_maintaining = false;
        st.list_timer_backups = count_lt;
        st.list_timer_restore_pending = !ok_lt;
        st.list_timer_has_error = !ok_lt;
        ok_fp && ok_ft && ok_lt
    }

    pub fn frame_priority_json(&self) -> Value {
        let st = self.status.lock().unwrap();
        json!({
            "gpuAppliedCount": st.frame_priority_gpu_applied,
            "gpuBackupCount": st.frame_priority_gpu_backups,
            "gpuProtocolVersion": 1,
            "maintaining": st.frame_priority_maintaining,
            "hasError": st.frame_priority_has_error,
            "restorePending": st.frame_priority_restore_pending,
            "backupCount": st.frame_priority_backups,
            "instanceCount": st.frame_priority_instances,
            "cpuAppliedCount": st.frame_priority_cpu_applied,
            "ioAppliedCount": st.frame_priority_io_applied,
            "memoryAppliedCount": st.frame_priority_mem_applied,
            "message": st.frame_priority_message,
            "updatedUtc": st.updated_utc
        })
    }

    pub fn frame_timer_ignore_json(&self) -> Value {
        let st = self.status.lock().unwrap();
        let cur = query_current_100ns();
        json!({
            "supported": is_windows_11(),
            "experimentalWindows10": !is_windows_11(),
            "policyAccepted": if st.frame_timer_applied > 0 { Value::Bool(true) } else { Value::Null },
            "maintaining": st.frame_timer_maintaining,
            "hasError": st.frame_timer_has_error,
            "restorePending": st.frame_timer_restore_pending,
            "backupCount": st.frame_timer_backups,
            "instanceCount": st.frame_timer_instances,
            "appliedCount": st.frame_timer_applied,
            "systemCurrentMilliseconds": (cur as f64) / 10000.0,
            "legacyGlobalReachable": st.frame_timer_legacy_reachable,
            "requestlessGranularityMilliseconds": st.frame_timer_requestless_ms,
            "ignoreApplied": st.frame_timer_applied > 0,
            "postApplyReachabilityConfirmed": st.frame_timer_post_confirmed,
            "beforePolicyClock100ns": st.frame_timer_before_100ns,
            "afterPolicyClock100ns": if st.frame_timer_applied > 0 { json!(cur) } else { Value::Null },
            "message": st.frame_timer_message,
            "updatedUtc": st.updated_utc
        })
    }

    pub fn timer_ignore_list_json(&self) -> Value {
        let st = self.status.lock().unwrap();
        let cur = query_current_100ns();
        json!({
            "supported": is_windows_11(),
            "experimentalWindows10": !is_windows_11(),
            "policyAccepted": if st.list_timer_applied > 0 { Value::Bool(true) } else { Value::Null },
            "maintaining": st.list_timer_maintaining,
            "hasError": st.list_timer_has_error,
            "restorePending": st.list_timer_restore_pending,
            "backupCount": st.list_timer_backups,
            "instanceCount": st.list_timer_instances,
            "appliedCount": st.list_timer_applied,
            "systemCurrentMilliseconds": (cur as f64) / 10000.0,
            "legacyGlobalReachable": st.list_timer_legacy_reachable,
            "requestlessGranularityMilliseconds": st.list_timer_requestless_ms,
            "ignoreApplied": st.list_timer_applied > 0,
            "postApplyReachabilityConfirmed": st.list_timer_post_confirmed,
            "beforePolicyClock100ns": st.list_timer_before_100ns,
            "afterPolicyClock100ns": if st.list_timer_applied > 0 { json!(cur) } else { Value::Null },
            "message": st.list_timer_message,
            "updatedUtc": st.updated_utc
        })
    }
}

fn read_frame_cpu_priority(settings: &Value) -> Option<u32> {
    match settings.get("FrameGameCpuPriority") {
        None | Some(Value::Null) => Some(0x8000), // AboveNormal default matching AppSettings
        Some(Value::Number(n)) => {
            let v = n.as_u64()? as u32;
            match v {
                0x40 | 0x4000 | 0x20 | 0x8000 | 0x80 => Some(v),
                0x100 => Some(0x80), // Clamp legacy persisted RealTime down to High
                _ => None,
            }
        }
        Some(Value::String(s)) => {
            if s.trim().eq_ignore_ascii_case("RealTime") {
                Some(0x80)
            } else {
                parse_priority_class(s)
            }
        }
        _ => None,
    }
}

fn read_frame_io_priority(settings: &Value) -> Option<i32> {
    match settings.get("FrameGameIoPriority") {
        None | Some(Value::Null) => Some(2), // Normal default matching AppSettings
        Some(Value::Number(n)) => {
            let v = n.as_i64()? as i32;
            (0..=3).contains(&v).then_some(v)
        }
        Some(Value::String(s)) => parse_io_priority(s),
        _ => None,
    }
}

fn read_frame_memory_priority(settings: &Value) -> Option<i32> {
    match settings.get("FrameGameMemoryPriority") {
        None | Some(Value::Null) => Some(5), // Normal default matching AppSettings
        Some(Value::Number(n)) => {
            let v = n.as_i64()? as i32;
            (1..=5).contains(&v).then_some(v)
        }
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "verylow" | "1" => Some(1),
            "low" | "2" => Some(2),
            "medium" | "3" => Some(3),
            "belownormal" | "4" => Some(4),
            "normal" | "5" => Some(5),
            _ => None,
        },
        _ => None,
    }
}

fn read_frame_gpu_priority(settings: &Value) -> Option<i32> {
    match settings.get("FrameGameGpuPriority") {
        None | Some(Value::Null) => Some(4), // High default matching AppSettings
        Some(Value::Number(n)) => {
            let v = n.as_i64()? as i32;
            (0..=4).contains(&v).then_some(v)
        }
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "idle" | "0" => Some(0),
            "belownormal" | "1" => Some(1),
            "normal" | "2" => Some(2),
            "abovenormal" | "3" => Some(3),
            "high" | "4" => Some(4),
            _ => None,
        },
        _ => None,
    }
}

fn restore_frame_priority_map(baks: &mut HashMap<(i32, i64), FramePriorityBackup>) -> bool {
    let mut remaining = HashMap::new();
    for (k, b) in baks.drain() {
        let id = ProcessIdentityArgs {
            pid: b.pid,
            start_time_utc_ticks: b.start_ticks,
            executable_path: b.exe_path.clone(),
        };
        match check_identity(&id) {
            ProcessIdentityCheck::ExitedOrReused => continue,
            ProcessIdentityCheck::Inaccessible(_) => { remaining.insert(k, b); continue; }
            ProcessIdentityCheck::Match(_) => {}
        }
        let mut all_ok = true;
        if let Some(ref cpu) = b.orig_cpu {
            if let Some(cls) = parse_priority_class_for_restore(cpu) {
                if !set_priority_for_restore_pinned(&id, cls).ok {
                    all_ok = false;
                }
            }
        }
        if let Some(ref io) = b.orig_io {
            if let Some(v) = parse_io_priority(io) {
                if !set_io_priority_pinned(&id, v).ok {
                    all_ok = false;
                }
            }
        }
        if let Some(mem) = b.orig_mem {
            if !set_memory_priority_pinned(&id, mem).ok {
                all_ok = false;
            }
        }
        if b.gpu_touched {
            if let Some(gpu) = b.orig_gpu {
                if !set_gpu_priority_pinned(&id, gpu).ok {
                    all_ok = false;
                }
            }
        }
        if !all_ok {
            remaining.insert(k, b);
        }
    }
    *baks = remaining;
    baks.is_empty()
}

fn restore_timer_ignore_map(baks: &mut HashMap<(i32, i64), TimerIgnoreBackup>) -> bool {
    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
    let mut remaining = HashMap::new();
    for (k, b) in baks.drain() {
        let id = ProcessIdentityArgs {
            pid: b.pid,
            start_time_utc_ticks: b.start_ticks,
            executable_path: b.exe_path.clone(),
        };
        match check_identity(&id) {
            ProcessIdentityCheck::ExitedOrReused => continue,
            ProcessIdentityCheck::Inaccessible(_) => { remaining.insert(k, b); continue; }
            ProcessIdentityCheck::Match(_) => {}
        }
        if write_timer_ignore_bit_pinned(&id, (b.orig_ctrl & bit) != 0, (b.orig_state & bit) != 0)
            .is_err()
        {
            remaining.insert(k, b);
        }
    }
    *baks = remaining;
    baks.is_empty()
}

enum RuleApplyOutcome {
    Applied,
    RejectedPermanent,
    RetryLater,
}

fn apply_rule_once(
    id: &ProcessIdentityArgs,
    rule: &ProcmanRuleEntry,
    cl: &mut ChangeLog,
) -> RuleApplyOutcome {
    let cap = rule.capability.as_str();
    let val = rule.value.as_str();
    let effective_cap = if cap == CAP_AFFINITY { CAP_CPU_SET } else { cap };

    // Respect manual/other ownership unless auto_takeover is explicitly enabled on this rule.
    let existing = cl.find(
        id.pid,
        id.start_time_utc_ticks,
        &id.executable_path,
        effective_cap,
    );
    if let Some(ref ex) = existing {
        if ex.owner != "rule" && !ex.owner.starts_with("rule:") && !rule.auto_takeover {
            return RuleApplyOutcome::RejectedPermanent;
        }
    }

    // 1. Pre-write backup read: abort mutation if reading original value fails!
    let orig = match cap {
        CAP_PRIORITY => read_priority(id.pid),
        CAP_IO_PRIORITY => read_io_priority(id.pid),
        CAP_MEMORY_PRIORITY => read_memory_priority(id.pid),
        CAP_GPU_PRIORITY => read_gpu_priority(id.pid),
        CAP_ECO_QOS => read_eco_qos(id.pid),
        CAP_PRIORITY_BOOST => read_priority_boost(id.pid),
        CAP_AFFINITY | CAP_CPU_SET => read_cpu_set(id.pid),
        CAP_GPU_PREFERENCE => read_gpu_preference_backup(&id.executable_path),
        _ => return RuleApplyOutcome::RejectedPermanent,
    };
    if !orig.ok {
        return RuleApplyOutcome::RetryLater;
    }
    let Some(orig_val) = orig.value else {
        return RuleApplyOutcome::RetryLater;
    };

    // 2. Validate rule value before writing ChangeLog or mutating process.
    let parsed_action = match cap {
        CAP_PRIORITY => match parse_priority_class(val) {
            Some(cls) => Ok(ParsedRuleAction::Priority(cls)),
            None => Err(()),
        },
        CAP_IO_PRIORITY => match parse_io_priority(val) {
            Some(v) => Ok(ParsedRuleAction::Io(v)),
            None => Err(()),
        },
        CAP_MEMORY_PRIORITY => match val.trim().parse::<i32>() {
            Ok(v) if (1..=5).contains(&v) => Ok(ParsedRuleAction::Memory(v)),
            _ => Err(()),
        },
        CAP_GPU_PRIORITY => match val.trim().parse::<i32>() {
            Ok(v) if (0..=4).contains(&v) => Ok(ParsedRuleAction::GpuPrio(v)),
            _ => Err(()),
        },
        CAP_ECO_QOS => {
            let trimmed = val.trim();
            let norm = match trimmed.to_ascii_lowercase().as_str() {
                "true" | "1" | "on" | "enabled" => Some("eco:1:1".to_string()),
                "false" | "0" | "off" | "disabled" => Some("eco:1:0".to_string()),
                _ if trimmed.to_ascii_lowercase().starts_with("eco:") => Some(trimmed.to_string()),
                _ => None,
            };
            match norm {
                Some(t) => Ok(ParsedRuleAction::EcoQos(t)),
                None => Err(()),
            }
        }
        CAP_PRIORITY_BOOST => {
            let trimmed = val.trim();
            if trimmed.eq_ignore_ascii_case("true") {
                Ok(ParsedRuleAction::PriorityBoost(true))
            } else if trimmed.eq_ignore_ascii_case("false") {
                Ok(ParsedRuleAction::PriorityBoost(false))
            } else {
                Err(())
            }
        }
        CAP_AFFINITY | CAP_CPU_SET => match parse_group_masks_str(val) {
            Some(masks) => Ok(ParsedRuleAction::CpuSet(masks)),
            None => Err(()),
        },
        CAP_GPU_PREFERENCE => match parse_gpu_preference_name(val) {
            Some(v) => Ok(ParsedRuleAction::GpuPref(v)),
            None => Err(()),
        },
        _ => Err(()),
    };
    let Ok(action) = parsed_action else {
        return RuleApplyOutcome::RejectedPermanent;
    };

    // 3. Write-ahead ChangeLog BEFORE mutating so crash/kill never loses the original backup.
    let earliest_original = existing
        .as_ref()
        .map(|r| r.original_value.clone())
        .unwrap_or_else(|| orig_val.clone());
    let pre_record = ChangeRecord {
        pid: id.pid,
        start_time_utc_ticks: id.start_time_utc_ticks,
        executable_path: id.executable_path.clone(),
        capability: effective_cap.to_string(),
        owner: "rule".to_string(),
        original_value: earliest_original,
        applied_value: val.to_string(),
        applied_utc: utc_now_iso(),
        parent: existing.as_ref().and_then(|ex| {
            if ex.owner == "rule" || ex.owner.starts_with("rule:") {
                ex.parent.clone()
            } else {
                Some(Box::new(ex.clone()))
            }
        }),
    };
    if cl.replace(pre_record.clone()).is_err() {
        return RuleApplyOutcome::RetryLater;
    }

    // 4. Execute mutation.
    let res = match action {
        ParsedRuleAction::Priority(cls) => set_priority_pinned(id, cls),
        ParsedRuleAction::Io(v) => set_io_priority_pinned(id, v),
        ParsedRuleAction::Memory(v) => set_memory_priority_pinned(id, v),
        ParsedRuleAction::GpuPrio(v) => set_gpu_priority_pinned(id, v),
        ParsedRuleAction::EcoQos(ref target) => write_eco_qos_raw_pinned(id, target),
        ParsedRuleAction::PriorityBoost(en) => set_priority_boost_pinned(id, en),
        ParsedRuleAction::CpuSet(ref masks) => set_cpu_set_pinned(id, masks),
        ParsedRuleAction::GpuPref(v) => set_gpu_preference(&id.executable_path, v),
    };

    if res.ok {
        let mut final_rec = pre_record;
        final_rec.applied_value = res.value.unwrap_or_else(|| val.to_string());
        final_rec.applied_utc = utc_now_iso();
        if cl.replace(final_rec).is_ok() { RuleApplyOutcome::Applied } else { RuleApplyOutcome::RetryLater }
    } else {
        // A setter may fail during readback after changing the process.
        // Retain the write-ahead record until the prior value is verified.
        let mut rollback = pre_record.clone();
        rollback.original_value = orig_val;
        if crate::restore_record(&rollback).ok {
            if let Some(prev) = existing {
                let _ = cl.replace(prev);
            } else {
                let _ = cl.remove_key(&pre_record.key());
            }
        }
        RuleApplyOutcome::RetryLater
    }
}

enum ParsedRuleAction {
    Priority(u32),
    Io(i32),
    Memory(i32),
    GpuPrio(i32),
    EcoQos(String),
    PriorityBoost(bool),
    CpuSet(Vec<crate::topology::ProcmanGroupMask>),
    GpuPref(i32),
}
