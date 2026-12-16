use crate::capabilities::{
    enumerate_pids, is_ace_protected, is_protected_path, parse_group_masks_str, parse_io_priority,
    parse_priority_class, parse_priority_class_for_restore, read_cpu_set, read_eco_qos, read_gpu_priority,
    read_io_priority, read_memory_priority, read_power_throttling, read_priority,
    read_priority_boost, read_process_cpu_time_100ns, read_system_time_100ns,
    set_cpu_set, set_gpu_priority, set_io_priority, set_memory_priority, set_priority,
    set_priority_boost, try_identify, verify_identity, write_eco_qos_raw, write_timer_ignore_bit,
    ProcessIdentityArgs, CAP_AFFINITY, CAP_CPU_SET, CAP_ECO_QOS, CAP_GPU_PRIORITY,
    CAP_IO_PRIORITY, CAP_MEMORY_PRIORITY, CAP_PRIORITY, CAP_PRIORITY_BOOST,
    POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
};
use crate::clock::{is_windows_11, query_current_100ns};
use crate::stores::{
    build_memory_preview, read_app_settings_json, read_memory_telemetry, settings_bool,
    settings_str, trim_single_process, unix_now_secs, utc_now_iso, ChangeLog, ChangeRecord,
    ProcmanBackgroundConfig, ProcmanMemoryTrimReport, ProcmanRuleEntry,
};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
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
    pub frame_priority_message: String,
    pub frame_timer_maintaining: bool,
    pub frame_timer_instances: usize,
    pub frame_timer_applied: usize,
    pub frame_timer_backups: usize,
    pub frame_timer_message: String,
    pub list_timer_maintaining: bool,
    pub list_timer_instances: usize,
    pub list_timer_applied: usize,
    pub list_timer_backups: usize,
    pub list_timer_message: String,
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
            frame_priority_message: "尚未核对三角洲进程优先级".to_string(),
            frame_timer_maintaining: false,
            frame_timer_instances: 0,
            frame_timer_applied: 0,
            frame_timer_backups: 0,
            frame_timer_message: "尚未核对三角洲定时器请求忽略状态".to_string(),
            list_timer_maintaining: false,
            list_timer_instances: 0,
            list_timer_applied: 0,
            list_timer_backups: 0,
            list_timer_message: "尚未核对忽略列表定时器请求状态".to_string(),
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

    pub fn ensure_started<F>(&self, state_provider: F)
    where
        F: Fn() -> (bool, bool, ProcmanBackgroundConfig, Vec<ProcmanRuleEntry>)
            + Send
            + Sync
            + 'static,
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
        let root = delta_v1_backend_sdk::app_data_root();

        std::thread::spawn(move || {
            let mut applied_rules: HashSet<(i32, i64, String)> = HashSet::new();
            let mut high_pressure_since: Option<Instant> = None;
            let mut auto_last_trims: HashMap<String, u64> = HashMap::new();

            while running.load(Ordering::Acquire) {
                let (rules_on, auto_mem_on, bg_cfg, rules) = state_provider();
                let settings = read_app_settings_json();
                let frame_active = settings_bool(&settings, "FrameModeActive", false);
                let frame_proc_prio_on =
                    frame_active && settings_bool(&settings, "FrameGamePriorityEnabled", false);
                let frame_gpu_prio_on =
                    frame_active && settings_bool(&settings, "FrameGameGpuPriorityEnabled", false);
                let frame_prio_on = frame_proc_prio_on || frame_gpu_prio_on;
                let frame_timer_on = frame_active
                    && (settings_bool(&settings, "FramePendulumEnabled", true)
                        || settings_bool(&settings, "FrameGameTimerIgnoreEnabled", false));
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

                // 1. Live CPU% sampling
                sampler.lock().unwrap().sample_all(&identities);

                // 2. Persistent Rules Enforcement
                if rules_on && !rules.is_empty() {
                    let mut cl = ChangeLog::open(&root);
                    let mut changed_log = false;
                    for id in &identities {
                        if is_protected_path(&id.executable_path)
                            || is_ace_protected(&id.executable_path)
                        {
                            continue;
                        }
                        for rule in &rules {
                            if !rule.enabled {
                                continue;
                            }
                            if !rule
                                .executable_path
                                .eq_ignore_ascii_case(&id.executable_path)
                            {
                                continue;
                            }
                            let key = (
                                id.pid,
                                id.start_time_utc_ticks,
                                rule.capability.to_ascii_lowercase(),
                            );
                            if applied_rules.contains(&key) {
                                continue;
                            }
                            if apply_rule_once(id, rule, &mut cl) {
                                applied_rules.insert(key);
                                changed_log = true;
                            }
                        }
                    }
                    let _ = changed_log;
                }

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
                    let alive: HashSet<(i32, i64)> = identities
                        .iter()
                        .map(|i| (i.pid, i.start_time_utc_ticks))
                        .collect();
                    baks.retain(|k, _| alive.contains(k));
                    let mut inst = 0usize;
                    let mut cpu_ok = 0usize;
                    let mut io_ok = 0usize;
                    let mut mem_ok = 0usize;
                    let mut gpu_ok = 0usize;
                    if frame_prio_on {
                        for id in identities.iter().filter(|i| target_game_matches(i)) {
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            let entry = baks.entry(k).or_insert_with(|| FramePriorityBackup {
                                pid: id.pid,
                                start_ticks: id.start_time_utc_ticks,
                                exe_path: id.executable_path.clone(),
                                orig_cpu: read_priority(id.pid).value,
                                orig_io: read_io_priority(id.pid).value,
                                orig_mem: read_memory_priority(id.pid)
                                    .value
                                    .and_then(|v| v.parse::<i32>().ok()),
                                orig_gpu: read_gpu_priority(id.pid)
                                    .value
                                    .and_then(|v| v.parse::<i32>().ok()),
                            });
                            let _ = entry;
                            if frame_proc_prio_on {
                                if let Some(cls) = desired_cpu_prio {
                                    if set_priority(id.pid, cls).ok {
                                        cpu_ok += 1;
                                    }
                                }
                                if let Some(io_v) = desired_io_prio {
                                    if set_io_priority(id.pid, io_v).ok {
                                        io_ok += 1;
                                    }
                                }
                                if let Some(mem_v) = desired_mem_prio {
                                    if set_memory_priority(id.pid, mem_v).ok {
                                        mem_ok += 1;
                                    }
                                }
                            }
                            if frame_gpu_prio_on {
                                if let Some(gpu_v) = desired_gpu_prio {
                                    if set_gpu_priority(id.pid, gpu_v).ok {
                                        gpu_ok += 1;
                                    }
                                }
                            }
                        }
                    } else if !baks.is_empty() {
                        restore_frame_priority_map(&mut baks);
                    }
                    let mut st = status.lock().unwrap();
                    st.frame_priority_maintaining = frame_prio_on;
                    st.frame_priority_instances = inst;
                    st.frame_priority_cpu_applied = cpu_ok;
                    st.frame_priority_io_applied = io_ok;
                    st.frame_priority_mem_applied = mem_ok;
                    st.frame_priority_gpu_applied = gpu_ok;
                    st.frame_priority_backups = baks.len();
                    st.frame_priority_message = if !frame_prio_on {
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
                let win11 = is_windows_11();
                {
                    let mut baks = ft_baks.lock().unwrap();
                    let alive: HashSet<(i32, i64)> = identities
                        .iter()
                        .map(|i| (i.pid, i.start_time_utc_ticks))
                        .collect();
                    baks.retain(|k, _| alive.contains(k));
                    let mut inst = 0usize;
                    let mut applied = 0usize;
                    if frame_timer_on && win11 {
                        for id in identities.iter().filter(|i| target_game_matches(i)) {
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            if !baks.contains_key(&k) {
                                if let Ok((c, s)) = read_power_throttling(id.pid) {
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
                            }
                            if write_timer_ignore_bit(id.pid, true, true).is_ok() {
                                applied += 1;
                            }
                        }
                    } else if !baks.is_empty() {
                        restore_timer_ignore_map(&mut baks);
                    }
                    let mut st = status.lock().unwrap();
                    st.frame_timer_maintaining = frame_timer_on && win11;
                    st.frame_timer_instances = inst;
                    st.frame_timer_applied = applied;
                    st.frame_timer_backups = baks.len();
                    st.frame_timer_message = if !win11 {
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
                    let alive: HashSet<(i32, i64)> = identities
                        .iter()
                        .map(|i| (i.pid, i.start_time_utc_ticks))
                        .collect();
                    baks.retain(|k, _| alive.contains(k));
                    let list_active = win11 && !timer_ignore_names.is_empty();
                    let mut inst = 0usize;
                    let mut applied = 0usize;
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
                            inst += 1;
                            let k = (id.pid, id.start_time_utc_ticks);
                            if !baks.contains_key(&k) {
                                if let Ok((c, s)) = read_power_throttling(id.pid) {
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
                            }
                            if write_timer_ignore_bit(id.pid, true, true).is_ok() {
                                applied += 1;
                            }
                        }
                    } else if !baks.is_empty() {
                        restore_timer_ignore_map(&mut baks);
                    }
                    let mut st = status.lock().unwrap();
                    st.list_timer_maintaining = list_active;
                    st.list_timer_instances = inst;
                    st.list_timer_applied = applied;
                    st.list_timer_backups = baks.len();
                    st.list_timer_message = if !list_active {
                        "未配置定时器忽略列表进程。".to_string()
                    } else {
                        format!("已对忽略列表 {applied}/{inst} 个运行实例应用定时器请求忽略。")
                    };
                }

                // 6. Automatic Memory Pressure Monitor
                if auto_mem_on {
                    if let Some(mem) = read_memory_telemetry() {
                        let threshold = bg_cfg.memory_pressure_percent.clamp(50, 95) as u32;
                        if mem.load_percent >= threshold {
                            let since = *high_pressure_since.get_or_insert_with(Instant::now);
                            if since.elapsed() >= Duration::from_secs(30) {
                                let cl = ChangeLog::open(&root);
                                let (preview, _) =
                                    build_memory_preview(&bg_cfg, &rules, &cl, &auto_last_trims);
                                let limit = bg_cfg.memory_batch_limit.max(1) as usize;
                                let now_secs = unix_now_secs();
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
                                let rep = ProcmanMemoryTrimReport {
                                    message: format!(
                                        "自动内存回收触发（压力 {}% ≥ {}%），已处理 {} 个进程。",
                                        mem.load_percent,
                                        threshold,
                                        items.len()
                                    ),
                                    items,
                                    before: Some(mem),
                                    after,
                                };
                                let mut st = status.lock().unwrap();
                                st.last_auto_mem_check_utc = Some(utc_now_iso());
                                st.last_auto_mem_report = Some(rep);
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
    }

    pub fn stop_and_restore(&self) {
        self.running.store(false, Ordering::Release);
        {
            let (lock, cvar) = &*self.stop_signal;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
        {
            let mut baks = self.frame_prio_backups.lock().unwrap();
            restore_frame_priority_map(&mut baks);
        }
        {
            let mut baks = self.frame_timer_backups.lock().unwrap();
            restore_timer_ignore_map(&mut baks);
        }
        {
            let mut baks = self.list_timer_backups.lock().unwrap();
            restore_timer_ignore_map(&mut baks);
        }
    }

    pub fn frame_priority_json(&self) -> Value {
        let st = self.status.lock().unwrap();
        json!({
            "gpuAppliedCount": st.frame_priority_gpu_applied,
            "gpuBackupCount": st.frame_priority_backups,
            "gpuProtocolVersion": 1,
            "maintaining": st.frame_priority_maintaining,
            "hasError": false,
            "restorePending": false,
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
            "hasError": false,
            "restorePending": false,
            "backupCount": st.frame_timer_backups,
            "instanceCount": st.frame_timer_instances,
            "appliedCount": st.frame_timer_applied,
            "systemCurrentMilliseconds": (cur as f64) / 10000.0,
            "legacyGlobalReachable": Value::Null,
            "requestlessGranularityMilliseconds": Value::Null,
            "ignoreApplied": st.frame_timer_applied > 0,
            "postApplyReachabilityConfirmed": st.frame_timer_applied > 0,
            "beforePolicyClock100ns": Value::Null,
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
            "hasError": false,
            "restorePending": false,
            "backupCount": st.list_timer_backups,
            "instanceCount": st.list_timer_instances,
            "appliedCount": st.list_timer_applied,
            "systemCurrentMilliseconds": (cur as f64) / 10000.0,
            "legacyGlobalReachable": Value::Null,
            "requestlessGranularityMilliseconds": Value::Null,
            "ignoreApplied": st.list_timer_applied > 0,
            "postApplyReachabilityConfirmed": st.list_timer_applied > 0,
            "beforePolicyClock100ns": Value::Null,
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
                0x40 | 0x4000 | 0x20 | 0x8000 | 0x80 | 0x100 => Some(v),
                _ => None,
            }
        }
        Some(Value::String(s)) => parse_priority_class(s),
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

fn restore_frame_priority_map(baks: &mut HashMap<(i32, i64), FramePriorityBackup>) {
    for (_, b) in baks.drain() {
        let id = ProcessIdentityArgs {
            pid: b.pid,
            start_time_utc_ticks: b.start_ticks,
            executable_path: b.exe_path.clone(),
        };
        if !verify_identity(&id) {
            continue;
        }
        if let Some(ref cpu) = b.orig_cpu {
            if let Some(cls) = parse_priority_class_for_restore(cpu) {
                let _ = set_priority(b.pid, cls);
            }
        }
        if let Some(ref io) = b.orig_io {
            if let Some(v) = parse_io_priority(io) {
                let _ = set_io_priority(b.pid, v);
            }
        }
        if let Some(mem) = b.orig_mem {
            let _ = set_memory_priority(b.pid, mem);
        }
        if let Some(gpu) = b.orig_gpu {
            let _ = set_gpu_priority(b.pid, gpu);
        }
    }
}

fn restore_timer_ignore_map(baks: &mut HashMap<(i32, i64), TimerIgnoreBackup>) {
    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
    for (_, b) in baks.drain() {
        let id = ProcessIdentityArgs {
            pid: b.pid,
            start_time_utc_ticks: b.start_ticks,
            executable_path: b.exe_path.clone(),
        };
        if !verify_identity(&id) {
            continue;
        }
        let _ = write_timer_ignore_bit(b.pid, (b.orig_ctrl & bit) != 0, (b.orig_state & bit) != 0);
    }
}

fn apply_rule_once(id: &ProcessIdentityArgs, rule: &ProcmanRuleEntry, cl: &mut ChangeLog) -> bool {
    let cap = rule.capability.as_str();
    let val = rule.value.as_str();
    let (orig, res) = match cap {
        CAP_PRIORITY => {
            let o = read_priority(id.pid);
            let Some(cls) = parse_priority_class(val) else {
                return false;
            };
            (o, set_priority(id.pid, cls))
        }
        CAP_IO_PRIORITY => {
            let o = read_io_priority(id.pid);
            let Some(v) = parse_io_priority(val) else {
                return false;
            };
            (o, set_io_priority(id.pid, v))
        }
        CAP_MEMORY_PRIORITY => {
            let o = read_memory_priority(id.pid);
            let Ok(v) = val.parse::<i32>() else {
                return false;
            };
            (o, set_memory_priority(id.pid, v))
        }
        CAP_GPU_PRIORITY => {
            let o = read_gpu_priority(id.pid);
            let Ok(v) = val.parse::<i32>() else {
                return false;
            };
            (o, set_gpu_priority(id.pid, v))
        }
        CAP_ECO_QOS => {
            let o = read_eco_qos(id.pid);
            (o, write_eco_qos_raw(id.pid, val))
        }
        CAP_PRIORITY_BOOST => {
            let o = read_priority_boost(id.pid);
            let en = val.eq_ignore_ascii_case("true");
            (o, set_priority_boost(id.pid, en))
        }
        CAP_AFFINITY | CAP_CPU_SET => {
            // Hard core-pinning is retired: legacy affinity rules execute via soft CPU Sets.
            let o = read_cpu_set(id.pid);
            let Some(masks) = parse_group_masks_str(val) else {
                return false;
            };
            (o, set_cpu_set(id.pid, &masks))
        }
        _ => return false,
    };
    let effective_cap = if cap == CAP_AFFINITY { CAP_CPU_SET } else { cap };
    if res.ok {
        if let Some(orig_val) = orig.value {
            if cl
                .find(id.pid, id.start_time_utc_ticks, &id.executable_path, effective_cap)
                .is_none()
            {
                let _ = cl.replace(ChangeRecord {
                    pid: id.pid,
                    start_time_utc_ticks: id.start_time_utc_ticks,
                    executable_path: id.executable_path.clone(),
                    capability: effective_cap.to_string(),
                    owner: "rule".to_string(),
                    original_value: orig_val,
                    applied_value: res.value.unwrap_or_else(|| val.to_string()),
                    applied_utc: utc_now_iso(),
                    parent: None,
                });
            }
        }
        true
    } else {
        false
    }
}
