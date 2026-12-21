#![windows_subsystem = "windows"]

mod capabilities;
mod ccd;
mod clock;
mod rtss;
mod stores;
mod topology;
mod worker;

use capabilities::{
    can_open_write, clear_affinity_pinned, enumerate_pids, is_ace_protected, is_protected_path,
    parse_gpu_preference_name, parse_group_masks_str, parse_io_priority, parse_priority_class,
    parse_priority_class_for_restore,
    priority_class_name, read_affinity, read_cpu_set, read_eco_qos, read_gpu_preference,
    read_gpu_priority, read_io_priority, read_memory_priority, read_priority, read_priority_boost,
    read_working_set_bytes, set_affinity_pinned, set_cpu_set_pinned, set_gpu_preference, set_gpu_priority_pinned,
    set_io_priority_pinned, set_memory_priority_pinned, set_priority_pinned, set_priority_boost_pinned,
    set_priority_for_restore_pinned, try_identify, verify_identity, write_eco_qos_raw_pinned, CapResult,
    ProcessIdentityArgs, ACE_REASON, CAP_AFFINITY, CAP_CPU_SET, CAP_ECO_QOS, CAP_GPU_PREFERENCE,
    CAP_GPU_PRIORITY, CAP_IO_PRIORITY, CAP_MEMORY_PRIORITY, CAP_PRIORITY, CAP_PRIORITY_BOOST,
};
use ccd::{CcdScheduler, STANDALONE_CCD_REJECT_MSG};
use clock::OptimalClockManager;
use delta_v1_backend_sdk::{
    app_data_root, current_emergency_decision, procman_module_spec, run_backend_host,
    BackendCommandContext, BackendHostOptions, BackendResult, BackendResultItem, BackendStatus,
    CapabilityVersions, OperationResult,
};
use rtss::{
    apply_rtss_change, download_rtss_installer, install_rtss_silent, maintain_rtss,
    probe_manual_location, read_rtss_status, RtssBackgroundManager, RtssFrameLimiterChange,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use stores::{
    build_memory_preview, read_app_settings_json, read_memory_telemetry, settings_bool,
    trim_global_memory, trim_single_process, unix_now_secs, utc_now_iso,
    validate_background_config, BackgroundStore, ChangeLog, ChangeRecord, ProcmanBackgroundConfig,
    ProcmanMemoryPreview, ProcmanMemoryTrimArgs, ProcmanMemoryTrimItem, ProcmanMemoryTrimReport,
    ProcmanRuleEntry, RuleStore, MODE_AGGRESSIVE, MODE_DELTA_STABLE,
};
use topology::{read_topology, system_group_masks, ProcmanGroupMask};
use worker::BackgroundWorker;
use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetPriorityClass};

const BELOW_NORMAL_PRIORITY_CLASS: u32 = 0x0000_4000;

struct EngineState {
    rule_store: RuleStore,
    bg_store: BackgroundStore,
    bg_config: ProcmanBackgroundConfig,
    bg_load_error: String,
    rules_engine_running: bool,
    automatic_memory_active: bool,
    last_preview: Option<(ProcmanMemoryPreview, u64)>,
    last_trims: HashMap<String, u64>,
    last_action: String,
    last_error: String,
}

struct ProcmanService {
    state: Mutex<EngineState>,
    change_log: Arc<Mutex<ChangeLog>>,
    ccd: CcdScheduler,
    clock: OptimalClockManager,
    worker: BackgroundWorker,
    rtss_bg: RtssBackgroundManager,
    session_modified: AtomicBool,
}

impl ProcmanService {
    fn create() -> Self {
        let root = app_data_root();
        let bg_store = BackgroundStore::new(&root);
        let (bg_config, bg_load_error) = match bg_store.load() {
            Ok(c) => (c, String::new()),
            Err(e) => (ProcmanBackgroundConfig::default(), e),
        };
        Self {
            state: Mutex::new(EngineState {
                rule_store: RuleStore::new(&root),
                bg_store,
                bg_config,
                bg_load_error,
                rules_engine_running: false,
                automatic_memory_active: false,
                last_preview: None,
                last_trims: HashMap::new(),
                last_action: String::new(),
                last_error: String::new(),
            }),
            change_log: Arc::new(Mutex::new(ChangeLog::open(&root))),
            ccd: CcdScheduler::new(),
            clock: OptimalClockManager::new(),
            worker: BackgroundWorker::new(),
            rtss_bg: RtssBackgroundManager::new(),
            session_modified: AtomicBool::new(false),
        }
    }

    fn ensure_worker_started(&self) {
        let cl = Arc::clone(&self.change_log);
        let cl_ccd = Arc::clone(&self.change_log);
        self.worker.ensure_started(
            cl,
            || {
                let st = service().state.lock().unwrap();
                let rules = st.rule_store.load().unwrap_or_default();
                (
                    st.rules_engine_running,
                    st.automatic_memory_active,
                    st.bg_config.clone(),
                    rules,
                )
            },
            move || {
                service().ccd.maintain_tick(&cl_ccd);
            },
        );
    }

    fn snapshot_json(&self) -> Value {
        let st = self.state.lock().unwrap();
        let own_prio = unsafe {
            let p = GetPriorityClass(GetCurrentProcess());
            if p == 0 {
                "未知".to_string()
            } else {
                priority_class_name(p).to_string()
            }
        };
        let now = utc_now_iso();
        let held_count = self.change_log.lock().unwrap().records().len() as i32;
        let clock_snap = self.clock.snapshot();
        json!({
            "rtssBackground": self.rtss_bg.snapshot_json(),
            "framePriority": self.worker.frame_priority_json(),
            "frameTimerIgnore": self.worker.frame_timer_ignore_json(),
            "timerIgnoreList": self.worker.timer_ignore_list_json(),
            "optimalClock": clock_snap,
            "module": "procman",
            "backendPid": std::process::id() as i32,
            "backendPriorityClass": own_prio,
            "rulesEngineRunning": st.rules_engine_running,
            "affinityRuleReadbacks": self.worker.affinity_rule_readbacks_json(),
            "responsivenessEnabled": false,
            "responsivenessConfig": Value::Null,
            "heldChangeCount": held_count,
            "unreconciledCount": held_count,
            "dualCcdSchedulingActive": self.ccd.dual_active(),
            "singleCcdExcludeActive": self.ccd.single_active(),
            "lastAction": st.last_action,
            "lastError": st.last_error,
            "updatedUtc": now
        })
    }

    fn background_status_json(&self) -> Value {
        let st = self.state.lock().unwrap();
        let settings = read_app_settings_json();
        let frame_active = settings_bool(&settings, "FrameModeActive", false);
        let frame_mem = settings_bool(&settings, "FrameAutomaticMemoryEnabled", false);
        let emergency = current_emergency_decision();
        let note = if !st.bg_load_error.is_empty() {
            st.bg_load_error.clone()
        } else if emergency.manual_memory_clean_only() {
            "紧急策略已临时限制为仅手动内存回收。".to_string()
        } else if !frame_mem {
            "未选择帧格中的“自动内存回收”功能。".to_string()
        } else if !frame_active {
            "等待开启一键帧格模式。".to_string()
        } else {
            String::new()
        };
        let eff_cooldown = emergency.memory_cooldown(st.bg_config.memory_cooldown_seconds);
        let live = self.worker.status.lock().unwrap();
        json!({
            "config": st.bg_config,
            "automaticMemoryActive": st.automatic_memory_active && note.is_empty(),
            "lastCheckUtc": live.last_auto_mem_check_utc,
            "lastReport": live.last_auto_mem_report,
            "note": note,
            "feedback": "",
            "effectiveCandidateCpuFloorPercent": 0,
            "effectiveMemoryCooldownSeconds": eff_cooldown
        })
    }
}

fn service() -> &'static Arc<ProcmanService> {
    static SVC: OnceLock<Arc<ProcmanService>> = OnceLock::new();
    SVC.get_or_init(|| Arc::new(ProcmanService::create()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanListArgs {
    #[serde(default = "default_scope")]
    scope: String,
    #[serde(default = "default_sort")]
    sort_order: String,
    #[serde(default)]
    offset: i32,
    #[serde(default = "default_limit")]
    limit: i32,
    #[serde(default)]
    name_filter: Option<String>,
}
fn default_scope() -> String {
    "all".to_string()
}
fn default_sort() -> String {
    "memory".to_string()
}
fn default_limit() -> i32 {
    200
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanProcessEntry {
    pid: i32,
    start_time_utc_ticks: i64,
    name: String,
    executable_path: String,
    cpu_percent: Option<f64>,
    working_set_mb: Option<f64>,
    owned_property_count: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanDetailArgs {
    #[serde(default)]
    identity: ProcessIdentityArgs,
}

impl Default for ProcessIdentityArgs {
    fn default() -> Self {
        Self {
            pid: 0,
            start_time_utc_ticks: 0,
            executable_path: String::new(),
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanSetArgs {
    #[serde(default)]
    identity: ProcessIdentityArgs,
    cpu_priority: Option<String>,
    affinity_masks: Option<Vec<ProcmanGroupMask>>,
    cpu_set_masks: Option<Vec<ProcmanGroupMask>>,
    memory_priority: Option<i32>,
    gpu_priority: Option<i32>,
    eco_qos_enabled: Option<bool>,
    priority_boost: Option<bool>,
    io_priority: Option<String>,
    gpu_preference: Option<String>,
    confirmed_takeover: Option<bool>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanCapOutcome {
    capability: String,
    status: String,
    message: String,
    actual_value: String,
    requires_review: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProcmanResetOrReleaseArgs {
    #[serde(default)]
    identity: ProcessIdentityArgs,
    capabilities: Option<Vec<String>>,
}

fn handle_list(ctx: &BackendCommandContext) -> BackendResult {
    let args: ProcmanListArgs = match serde_json::from_value(ctx.args.clone()) {
        Ok(a) => a,
        Err(e) => return BackendResult::failed(&ctx.command, format!("参数解析失败：{e}")),
    };
    if !matches!(args.scope.as_str(), "all" | "general" | "delta")
        || !matches!(args.sort_order.as_str(), "name" | "memory")
    {
        return BackendResult::failed(&ctx.command, "未知的进程范围或排序方式。");
    }
    let offset = args.offset.max(0) as usize;
    let limit = (if args.limit <= 0 { 200 } else { args.limit }).clamp(1, 500) as usize;
    let filter = args.name_filter.as_deref().unwrap_or("").trim().to_ascii_lowercase();

    let cl = service().change_log.lock().unwrap();
    let mut entries = Vec::new();
    let mut skipped = 0i32;
    let mut total = 0i32;
    for pid in enumerate_pids() {
        let Some(id) = try_identify(pid) else {
            skipped += 1;
            continue;
        };
        let stem = Path::new(&id.executable_path)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("")
            .to_string();
        let is_delta = stem.eq_ignore_ascii_case("DeltaForceClient-Win64-Shipping");
        if (args.scope == "delta" && !is_delta) || (args.scope == "general" && is_delta) {
            continue;
        }
        if !filter.is_empty() && !stem.to_ascii_lowercase().contains(&filter) {
            continue;
        }
        total += 1;
        let ws_mb = read_working_set_bytes(pid).map(|b| (b as f64) / (1024.0 * 1024.0));
        let owned = cl
            .for_process(id.pid, id.start_time_utc_ticks, &id.executable_path)
            .len() as i32;
        entries.push(ProcmanProcessEntry {
            pid: id.pid,
            start_time_utc_ticks: id.start_time_utc_ticks,
            name: stem,
            executable_path: id.executable_path,
            cpu_percent: service().worker.cpu_percent_for(id.pid, id.start_time_utc_ticks),
            working_set_mb: ws_mb,
            owned_property_count: owned,
        });
    }
    drop(cl);

    if args.sort_order == "name" {
        entries.sort_by(|a, b| {
            a.name
                .to_ascii_lowercase()
                .cmp(&b.name.to_ascii_lowercase())
                .then_with(|| a.pid.cmp(&b.pid))
        });
    } else {
        entries.sort_by(|a, b| {
            b.working_set_mb
                .unwrap_or(0.0)
                .total_cmp(&a.working_set_mb.unwrap_or(0.0))
                .then_with(|| a.pid.cmp(&b.pid))
        });
    }
    let page: Vec<ProcmanProcessEntry> = entries.into_iter().skip(offset).take(limit).collect();
    let note = if skipped > 0 {
        format!("{skipped} 个进程信息不可读已跳过。CPU 占用列请在详情中查看。")
    } else {
        String::new()
    };
    let msg = format!("枚举到 {total} 个进程（本页 {} 个）。{note}", page.len());
    BackendResult::ok(
        &ctx.command,
        msg,
        Some(json!({
            "processes": page,
            "totalCount": total,
            "skippedInaccessible": skipped,
            "note": note
        })),
        false,
    )
}

fn describe_cap(cap: &str, protected: bool, can_write: bool, res: CapResult) -> Value {
    if protected {
        return json!({
            "capability": cap,
            "support": "readOnly",
            "currentValue": "",
            "owner": "system",
            "error": "受保护/关键系统进程：只读，不提供修改。"
        });
    }
    let support = if res.ok {
        if can_write {
            "supported"
        } else {
            "readOnly"
        }
    } else {
        "readOnly"
    };
    json!({
        "capability": cap,
        "support": support,
        "currentValue": res.value.unwrap_or_default(),
        "owner": "system",
        "error": res.error
    })
}

fn handle_detail(ctx: &BackendCommandContext) -> BackendResult {
    let args: ProcmanDetailArgs = match serde_json::from_value(ctx.args.clone()) {
        Ok(a) => a,
        Err(e) => return BackendResult::failed(&ctx.command, format!("参数解析失败：{e}")),
    };
    let Some(cur) = try_identify(args.identity.pid) else {
        return BackendResult::failed(&ctx.command, "进程已退出或无法读取（可能 PID 已复用）。");
    };
    if args.identity.start_time_utc_ticks != 0
        && cur.start_time_utc_ticks != args.identity.start_time_utc_ticks
    {
        return BackendResult::failed(&ctx.command, "启动时间不符：PID 已被新进程复用。");
    }
    if !args.identity.executable_path.is_empty()
        && !cur
            .executable_path
            .eq_ignore_ascii_case(&args.identity.executable_path)
    {
        return BackendResult::failed(&ctx.command, "映像路径不符：进程身份已变化。");
    }
    let protected = is_protected_path(&cur.executable_path);
    let writable = can_open_write(cur.pid);
    let mut caps = vec![
        describe_cap(CAP_PRIORITY, protected, writable, read_priority(cur.pid)),
        describe_cap(CAP_AFFINITY, protected, false, read_affinity(cur.pid)),
        describe_cap(CAP_CPU_SET, protected, capabilities::can_open_cpu_set_write(cur.pid), read_cpu_set(cur.pid)),
        describe_cap(
            CAP_MEMORY_PRIORITY,
            protected,
            writable,
            read_memory_priority(cur.pid),
        ),
        describe_cap(
            CAP_GPU_PRIORITY,
            protected,
            writable,
            read_gpu_priority(cur.pid),
        ),
        describe_cap(
            CAP_IO_PRIORITY,
            protected,
            writable,
            read_io_priority(cur.pid),
        ),
        describe_cap(
            CAP_GPU_PREFERENCE,
            protected,
            !cur.executable_path.is_empty(),
            read_gpu_preference(&cur.executable_path),
        ),
        describe_cap(CAP_ECO_QOS, protected, writable, read_eco_qos(cur.pid)),
        describe_cap(
            CAP_PRIORITY_BOOST,
            protected,
            writable,
            read_priority_boost(cur.pid),
        ),
    ];
    let cl = service().change_log.lock().unwrap();
    let held: Vec<Value> = cl
        .for_process(cur.pid, cur.start_time_utc_ticks, &cur.executable_path)
        .into_iter()
        .map(|r| {
            json!({
                "capability": r.capability,
                "originalValue": r.original_value,
                "appliedValue": r.applied_value,
                "owner": r.owner,
                "appliedUtc": r.applied_utc
            })
        })
        .collect();
    for cap in &mut caps {
        if let Some(entry) = held.iter().find(|r| r["capability"] == cap["capability"]) {
            cap["owner"] = entry["owner"].clone();
        }
    }
    let name = Path::new(&cur.executable_path)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_string();
    let ws_mb = read_working_set_bytes(cur.pid).map(|b| (b as f64) / (1024.0 * 1024.0));
    BackendResult::ok(
        &ctx.command,
        format!("PID {} 详情读取完成。", cur.pid),
        Some(json!({
            "identityOk": true,
            "identityError": "",
            "process": {
                "pid": cur.pid,
                "startTimeUtcTicks": cur.start_time_utc_ticks,
                "name": name,
                "executablePath": cur.executable_path,
                "cpuPercent": Value::Null,
                "workingSetMb": ws_mb,
                "ownedPropertyCount": held.len()
            },
            "capabilities": caps,
            "heldChanges": held
        })),
        false,
    )
}

fn apply_recorded_cap(
    cl: &mut ChangeLog,
    id: &ProcessIdentityArgs,
    cap: &str,
    desired_val: &str,
    confirmed_takeover: bool,
    orig: CapResult,
    apply_fn: impl FnOnce() -> CapResult,
) -> ProcmanCapOutcome {
    let existing = cl.find(id.pid, id.start_time_utc_ticks, &id.executable_path, cap);
    let active_owner: Option<&str> = match existing.as_ref() {
        Some(ex) if !matches!(ex.owner.as_str(), "system" | "manual" | "responsiveness") => {
            Some(ex.owner.as_str())
        }
        _ if service().worker.owns_frame_property(id, cap) => Some("game-mode"),
        _ => None,
    };
    if let Some(owner) = active_owner {
        if !confirmed_takeover {
            return ProcmanCapOutcome {
                capability: cap.to_string(),
                status: "rejected".to_string(),
                message: format!("该属性由 {owner} 控制，需要明确确认接管。"),
                actual_value: String::new(),
                requires_review: false,
            };
        }
    }
    if !orig.ok {
        return ProcmanCapOutcome {
            capability: cap.to_string(),
            status: "failed".to_string(),
            message: format!("无法读取原值，未写入：{}", orig.error),
            actual_value: String::new(),
            requires_review: false,
        };
    }
    let original_val = orig.value.unwrap_or_default();
    let (earliest_original, parent) = match existing.as_ref() {
        Some(ex) if ex.owner == "manual" => (ex.original_value.clone(), ex.parent.clone()),
        Some(ex) => (original_val.clone(), Some(Box::new(ex.clone()))),
        None => (original_val.clone(), None),
    };

    // Write-ahead ChangeLog BEFORE mutating so crash/interruption never loses original backup.
    let pre_rec = ChangeRecord {
        pid: id.pid,
        start_time_utc_ticks: id.start_time_utc_ticks,
        executable_path: id.executable_path.clone(),
        capability: cap.to_string(),
        original_value: earliest_original,
        applied_value: desired_val.to_string(),
        owner: "manual".to_string(),
        applied_utc: utc_now_iso(),
        parent,
    };
    if let Err(e) = cl.replace(pre_rec.clone()) {
        return ProcmanCapOutcome {
            capability: cap.to_string(),
            status: "failed".to_string(),
            message: format!("修改记录落盘失败，已放弃写入：{e}"),
            actual_value: String::new(),
            requires_review: false,
        };
    }

    let applied = apply_fn();
    if applied.ok {
        let actual = applied.value.unwrap_or_else(|| desired_val.to_string());
        let mut final_rec = pre_rec;
        final_rec.applied_value = actual.clone();
        final_rec.applied_utc = utc_now_iso();
        if let Err(e) = cl.replace(final_rec) {
            return ProcmanCapOutcome {
                capability: cap.to_string(),
                status: "failed".to_string(),
                message: format!("属性已写入但更新恢复记录失败：{e}，已保留写前记录供核对。"),
                actual_value: actual,
                requires_review: true,
            };
        }
        ProcmanCapOutcome {
            capability: cap.to_string(),
            status: "applied".to_string(),
            message: String::new(),
            actual_value: actual,
            requires_review: false,
        }
    } else {
        // Attempt rollback to the immediate pre-write value; only clear ChangeLog if rollback is confirmed.
        let rollback_rec = ChangeRecord {
            pid: id.pid,
            start_time_utc_ticks: id.start_time_utc_ticks,
            executable_path: id.executable_path.clone(),
            capability: cap.to_string(),
            original_value: original_val,
            applied_value: String::new(),
            owner: "manual".to_string(),
            applied_utc: utc_now_iso(),
            parent: None,
        };
        let rolled_back = restore_record(&rollback_rec);
        if rolled_back.ok {
            let saved = match existing {
                Some(prev) => cl.replace(prev),
                None => cl.remove_key(&pre_rec.key()).map(|_| ()),
            };
            if let Err(e) = saved {
                return ProcmanCapOutcome {
                    capability: cap.to_string(), status: "failed".into(),
                    message: format!("原值已恢复，但无法提交日志：{e}"),
                    actual_value: String::new(), requires_review: true,
                };
            }
            ProcmanCapOutcome {
                capability: cap.to_string(),
                status: "failed".to_string(),
                message: format!("{} 原值已恢复。", applied.error),
                actual_value: String::new(),
                requires_review: false,
            }
        } else {
            ProcmanCapOutcome {
                capability: cap.to_string(),
                status: "failed".to_string(),
                message: format!(
                    "{} 已保留修改记录供核对（如需还原请用「还原」）。",
                    applied.error
                ),
                actual_value: String::new(),
                requires_review: true,
            }
        }
    }
}

fn handle_set(ctx: &BackendCommandContext) -> BackendResult {
    let args: ProcmanSetArgs = match serde_json::from_value(ctx.args.clone()) {
        Ok(a) => a,
        Err(e) => return BackendResult::failed(&ctx.command, format!("参数解析失败：{e}")),
    };
    if !verify_identity(&args.identity) {
        return BackendResult::failed(
            &ctx.command,
            "进程身份复核失败（已退出/PID 复用/路径不符），已拒绝全部修改。",
        );
    }
    if is_protected_path(&args.identity.executable_path) {
        let reason = if is_ace_protected(&args.identity.executable_path) {
            ACE_REASON
        } else {
            "受保护/关键系统进程，禁止修改。"
        };
        return BackendResult::failed(&ctx.command, reason);
    }
    service().session_modified.store(true, Ordering::Release);
    let mut cl = service().change_log.lock().unwrap();
    let mut outcomes = Vec::new();
    let id = &args.identity;
    let takeover = args.confirmed_takeover == Some(true);

    if let Some(ref p) = args.cpu_priority {
        if let Some(raw) = parse_priority_class(p) {
            let desired = priority_class_name(raw);
            outcomes.push(apply_recorded_cap(
                &mut cl,
                id,
                CAP_PRIORITY,
                desired,
                takeover,
                read_priority(id.pid),
                || set_priority_pinned(id, raw),
            ));
        } else {
            let msg = if p.trim().eq_ignore_ascii_case("RealTime") {
                "不允许设置实时（RealTime）优先级。"
            } else {
                "无效的 CPU 优先级档位。"
            };
            outcomes.push(ProcmanCapOutcome {
                capability: CAP_PRIORITY.to_string(),
                status: "rejected".to_string(),
                message: msg.to_string(),
                actual_value: String::new(),
                requires_review: false,
            });
        }
    }
    if let Some(ref aff) = args.affinity_masks {
        // Hard core-pinning is retired: redirect transparently to soft CPU Sets.
        if args.cpu_set_masks.is_none() {
            let desired = format_masks_desc(aff);
            outcomes.push(apply_recorded_cap(
                &mut cl,
                id,
                CAP_CPU_SET,
                &desired,
                takeover,
                read_cpu_set(id.pid),
                || set_cpu_set_pinned(id, aff),
            ));
        }
    }
    if let Some(ref cs) = args.cpu_set_masks {
        let desired = format_masks_desc(cs);
        outcomes.push(apply_recorded_cap(
            &mut cl,
            id,
            CAP_CPU_SET,
            &desired,
            takeover,
            read_cpu_set(id.pid),
            || set_cpu_set_pinned(id, cs),
        ));
    }
    if let Some(eco) = args.eco_qos_enabled {
        let target = if eco { "eco:1:1" } else { "eco:1:0" };
        outcomes.push(apply_recorded_cap(
            &mut cl,
            id,
            CAP_ECO_QOS,
            target,
            takeover,
            read_eco_qos(id.pid),
            || write_eco_qos_raw_pinned(id, target),
        ));
    }
    if let Some(boost) = args.priority_boost {
        let desired = if boost { "True" } else { "False" };
        outcomes.push(apply_recorded_cap(
            &mut cl,
            id,
            CAP_PRIORITY_BOOST,
            desired,
            takeover,
            read_priority_boost(id.pid),
            || set_priority_boost_pinned(id, boost),
        ));
    }
    if let Some(ref io) = args.io_priority {
        if let Some(val) = parse_io_priority(io) {
            outcomes.push(apply_recorded_cap(
                &mut cl,
                id,
                CAP_IO_PRIORITY,
                io,
                takeover,
                read_io_priority(id.pid),
                || set_io_priority_pinned(id, val),
            ));
        } else {
            outcomes.push(ProcmanCapOutcome {
                capability: CAP_IO_PRIORITY.to_string(),
                status: "rejected".to_string(),
                message: "无效的 I/O 优先级档位。".to_string(),
                actual_value: String::new(),
                requires_review: false,
            });
        }
    }
    if let Some(ref gp) = args.gpu_preference {
        if let Some(val) = parse_gpu_preference_name(gp) {
            outcomes.push(apply_recorded_cap(
                &mut cl,
                id,
                CAP_GPU_PREFERENCE,
                gp,
                takeover,
                capabilities::read_gpu_preference_backup(&id.executable_path),
                || set_gpu_preference(&id.executable_path, val),
            ));
        } else {
            outcomes.push(ProcmanCapOutcome {
                capability: CAP_GPU_PREFERENCE.to_string(),
                status: "rejected".to_string(),
                message: "无效的 GPU 首选项。".to_string(),
                actual_value: String::new(),
                requires_review: false,
            });
        }
    }
    if let Some(mp) = args.memory_priority {
        let desired = mp.to_string();
        outcomes.push(apply_recorded_cap(
            &mut cl,
            id,
            CAP_MEMORY_PRIORITY,
            &desired,
            takeover,
            read_memory_priority(id.pid),
            || set_memory_priority_pinned(id, mp),
        ));
    }
    if let Some(gp) = args.gpu_priority {
        let desired = gp.to_string();
        outcomes.push(apply_recorded_cap(
            &mut cl,
            id,
            CAP_GPU_PRIORITY,
            &desired,
            takeover,
            read_gpu_priority(id.pid),
            || set_gpu_priority_pinned(id, gp),
        ));
    }
    drop(cl);
    if outcomes.is_empty() {
        return BackendResult::failed(&ctx.command, "没有可执行的属性修改。");
    }
    let applied = outcomes.iter().filter(|o| o.status == "applied").count();
    let rejected = outcomes.iter().filter(|o| o.status == "rejected").count();
    let failed = outcomes.iter().filter(|o| o.status == "failed").count();
    let req_review = outcomes.iter().any(|o| o.requires_review);
    let msg = format!("修改完成：生效 {applied}，拒绝 {rejected}，失败 {failed}。");
    service().state.lock().unwrap().last_action =
        format!("已处理 PID {} 的 {} 项属性修改请求。", id.pid, outcomes.len());
    let data = json!({
        "identityOk": true,
        "identityError": "",
        "outcomes": outcomes,
        "requiresReview": req_review
    });
    if applied == outcomes.len() {
        BackendResult::ok(&ctx.command, msg, Some(data), false)
    } else {
        let items = outcomes
            .iter()
            .map(|o| BackendResultItem {
                id: o.capability.clone(),
                status: o.status.clone(),
                message: o.message.clone(),
            })
            .collect();
        BackendResult::partial(&ctx.command, msg, items, Some(data), false, req_review)
    }
}

fn format_masks_desc(masks: &[ProcmanGroupMask]) -> String {
    if masks.is_empty() {
        return "(系统默认)".to_string();
    }
    masks
        .iter()
        .map(|m| format!("g{}:0x{:X}", m.group, m.mask))
        .collect::<Vec<_>>()
        .join(";")
}

fn restore_original(rec: &ChangeRecord) -> CapResult {
    let mut root = rec;
    while let Some(parent) = &root.parent {
        if !parent.key().eq_ignore_ascii_case(&rec.key()) {
            return CapResult::err("父记录身份不一致，保留记录待核对。");
        }
        root = parent;
    }
    restore_record(root)
}

fn restore_record(rec: &ChangeRecord) -> CapResult {
    let id = ProcessIdentityArgs { pid: rec.pid, start_time_utc_ticks: rec.start_time_utc_ticks, executable_path: rec.executable_path.clone() };
    match rec.capability.as_str() {
        CAP_PRIORITY => match parse_priority_class_for_restore(&rec.original_value) {
            Some(c) => set_priority_for_restore_pinned(&id, c),
            None => CapResult::err("原 CPU 优先级格式无效。"),
        },
        CAP_AFFINITY => match parse_group_masks_str(&rec.original_value) {
            Some(m) if !m.is_empty() => set_affinity_pinned(&id, &m),
            _ => clear_affinity_pinned(&id),
        },
        CAP_CPU_SET => match parse_group_masks_str(&rec.original_value) {
            Some(m) => set_cpu_set_pinned(&id, &m),
            None => CapResult::err("原 CPU 集合格式无效。"),
        },
        CAP_ECO_QOS => write_eco_qos_raw_pinned(&id, &rec.original_value),
        CAP_PRIORITY_BOOST => {
            let b = rec.original_value.eq_ignore_ascii_case("true");
            set_priority_boost_pinned(&id, b)
        }
        CAP_IO_PRIORITY => match parse_io_priority(&rec.original_value) {
            Some(v) => set_io_priority_pinned(&id, v),
            None => CapResult::err("原 I/O 优先级格式无效。"),
        },
        CAP_MEMORY_PRIORITY => match rec.original_value.parse::<i32>() {
            Ok(v) => set_memory_priority_pinned(&id, v),
            Err(_) => CapResult::err("原内存优先级格式无效。"),
        },
        CAP_GPU_PRIORITY => match rec.original_value.parse::<i32>() {
            Ok(v) => set_gpu_priority_pinned(&id, v),
            Err(_) => CapResult::err("原 GPU 优先级格式无效。"),
        },
        CAP_GPU_PREFERENCE => capabilities::restore_gpu_preference(&rec.executable_path, &rec.original_value),
        _ => CapResult::err("未知能力类型。"),
    }
}

fn handle_reset_or_release(ctx: &BackendCommandContext, what: &str) -> BackendResult {
    let args: ProcmanResetOrReleaseArgs = match serde_json::from_value(ctx.args.clone()) {
        Ok(a) => a,
        Err(e) => return BackendResult::failed(&ctx.command, format!("参数解析失败：{e}")),
    };
    let identity_alive = verify_identity(&args.identity);
    let mut cl = service().change_log.lock().unwrap();
    let all_targets: Vec<ChangeRecord> = cl
        .for_process(
            args.identity.pid,
            args.identity.start_time_utc_ticks,
            &args.identity.executable_path,
        )
        .into_iter()
        .filter(|r| match &args.capabilities {
            Some(caps) if !caps.is_empty() => caps.iter().any(|c| c == &r.capability),
            _ => true,
        })
        .collect();
    if !identity_alive {
        // Persistent HKCU registry GPU preference entries MUST still be restored even after the process exits.
        let has_gpu_pref = all_targets.iter().any(|r| r.capability == CAP_GPU_PREFERENCE);
        if !has_gpu_pref {
            return BackendResult::failed(&ctx.command, "进程身份复核失败，无法还原。");
        }
    }
    let targets: Vec<ChangeRecord> = if identity_alive {
        all_targets
    } else {
        all_targets
            .into_iter()
            .filter(|r| r.capability == CAP_GPU_PREFERENCE)
            .collect()
    };
    if targets.is_empty() {
        return BackendResult::ok(
            &ctx.command,
            format!("{what}：没有需要处理的修改记录。"),
            Some(json!({ "identityOk": true, "identityError": "", "outcomes": [], "requiresReview": false })),
            false,
        );
    }
    let mut outcomes = Vec::new();
    for rec in targets {
        let release = what == "释放接管";
        let mut r = if release { restore_record(&rec) } else { restore_original(&rec) };
        if r.ok {
            let saved = match (release, rec.parent.as_deref()) {
                (true, Some(parent)) => cl.replace(parent.clone()),
                _ => cl.remove_key(&rec.key()).map(|_| ()),
            };
            if let Err(e) = saved {
                r = CapResult::err(format!("已恢复但日志提交失败：{e}"));
            }
        }
        if r.ok {
            outcomes.push(ProcmanCapOutcome {
                capability: rec.capability,
                status: "restored".to_string(),
                message: String::new(),
                actual_value: r.value.unwrap_or_default(),
                requires_review: false,
            });
        } else {
            outcomes.push(ProcmanCapOutcome {
                capability: rec.capability,
                status: "failed".to_string(),
                message: r.error,
                actual_value: String::new(),
                requires_review: true,
            });
        }
    }
    let restored = outcomes.iter().filter(|o| o.status == "restored").count();
    let failed = outcomes.iter().filter(|o| o.status == "failed").count();
    let req_review = outcomes.iter().any(|o| o.requires_review);
    let msg = format!("{what}完成：成功 {restored}，冲突 0，失败 {failed}。");
    let data = json!({
        "identityOk": true,
        "identityError": "",
        "outcomes": outcomes,
        "requiresReview": req_review
    });
    if restored == outcomes.len() {
        BackendResult::ok(&ctx.command, msg, Some(data), false)
    } else {
        let items = outcomes
            .iter()
            .map(|o| BackendResultItem {
                id: o.capability.clone(),
                status: o.status.clone(),
                message: o.message.clone(),
            })
            .collect();
        BackendResult::partial(&ctx.command, msg, items, Some(data), false, req_review)
    }
}

fn restore_rule_changes(executable_path: &str, capability: &str) -> Result<usize, String> {
    let mut cl = service().change_log.lock().unwrap();
    let matches_cap = |rec_cap: &str| -> bool {
        rec_cap == capability
            || (capability == CAP_AFFINITY && rec_cap == CAP_CPU_SET)
            || (capability == CAP_CPU_SET && rec_cap == CAP_AFFINITY)
    };
    let records: Vec<ChangeRecord> = cl
        .records()
        .iter()
        .filter(|r| r.executable_path.eq_ignore_ascii_case(executable_path) && matches_cap(&r.capability))
        .cloned()
        .collect();
    let mut restored = 0usize;
    let mut failures = Vec::new();
    for rec in records {
        if rec.owner != "rule" && !rec.owner.starts_with("rule:") {
            // If a manual takeover wraps a rule record, unlink the rule layer while keeping the earliest original value.
            if let Some(ref parent) = rec.parent {
                if parent.owner == "rule" || parent.owner.starts_with("rule:") {
                    let mut promoted = rec.clone();
                    promoted.original_value = parent.original_value.clone();
                    promoted.parent = parent.parent.clone();
                    cl.replace(promoted)?;
                }
            }
            continue;
        }
        let id = ProcessIdentityArgs {
            pid: rec.pid,
            start_time_utc_ticks: rec.start_time_utc_ticks,
            executable_path: rec.executable_path.clone(),
        };
        if rec.capability != CAP_GPU_PREFERENCE && matches!(capabilities::check_identity(&id), capabilities::ProcessIdentityCheck::ExitedOrReused) {
            cl.remove_key(&rec.key())?;
            continue;
        }
        let r = restore_record(&rec);
        if r.ok {
            cl.remove_key(&rec.key())?;
            restored += 1;
        } else {
            failures.push(format!("PID {} {}：{}", rec.pid, rec.capability, r.error));
        }
    }
    if failures.is_empty() {
        Ok(restored)
    } else {
        Err(failures.join("；"))
    }
}

fn restore_all_generic() -> OperationResult {
    {
        let mut st = service().state.lock().unwrap();
        st.rules_engine_running = false;
        st.automatic_memory_active = false;
    }
    let mut cl = service().change_log.lock().unwrap();
    if let Some(e) = cl.load_error() { return OperationResult::fail(e.to_string()); }
    let records = cl.records().to_vec();
    let mut failed = 0usize;
    for rec in records {
        let id = ProcessIdentityArgs {
            pid: rec.pid,
            start_time_utc_ticks: rec.start_time_utc_ticks,
            executable_path: rec.executable_path.clone(),
        };
        // Persistent HKCU registry GPU preference entries MUST be restored even if the process already exited!
        if rec.capability != CAP_GPU_PREFERENCE && matches!(capabilities::check_identity(&id), capabilities::ProcessIdentityCheck::ExitedOrReused) {
            if cl.remove_key(&rec.key()).is_err() { failed += 1; }
            continue;
        }
        let r = restore_original(&rec);
        if r.ok {
            if cl.remove_key(&rec.key()).is_err() { failed += 1; }
        } else {
            failed += 1;
        }
    }
    if failed == 0 {
        OperationResult::ok("通用进程控制已全部还原。")
    } else {
        OperationResult::fail(format!("仍有 {failed} 项进程属性未能恢复，已保留修改记录。"))
    }
}

fn build_reconcile_payload() -> (Value, String) {
    let (records, load_error) = {
        let log = service().change_log.lock().unwrap();
        (log.records().to_vec(), log.load_error().map(str::to_owned))
    };
    let mut entries = Vec::new();
    let mut items = Vec::new();
    for rec in &records {
        let id = ProcessIdentityArgs {
            pid: rec.pid,
            start_time_utc_ticks: rec.start_time_utc_ticks,
            executable_path: rec.executable_path.clone(),
        };
        let (status, msg) = if rec.capability == CAP_GPU_PREFERENCE || verify_identity(&id) {
            ("held", "进程仍在运行或注册表项仍由本工具持有，待还原或保持。")
        } else {
            ("missing", "进程已退出或 PID 已复用。")
        };
        entries.push(json!({
            "pid": rec.pid,
            "executablePath": rec.executable_path,
            "capability": rec.capability,
            "status": status,
            "message": msg
        }));
        items.push(json!({
            "id": format!("{}:{}", rec.pid, rec.capability),
            "kind": "procman",
            "state": status,
            "hasBackup": true,
            "detail": msg
        }));
    }
    let fp = service().worker.frame_priority_json();
    let fp_msg = fp
        .get("message")
        .and_then(Value::as_str)
        .unwrap_or("尚未核对三角洲进程优先级");
    let fp_baks = fp.get("backupCount").and_then(Value::as_u64).unwrap_or(0) as usize;
    items.push(json!({
        "id": "frame-priority",
        "kind": "procman",
        "state": fp_msg,
        "hasBackup": fp_baks > 0,
        "detail": ""
    }));
    let live_worker_baks = service().worker.total_live_backups();
    let has_ccd = service().ccd.any_active() || service().ccd.has_restore_pending();
    let affected = records.len() + live_worker_baks + usize::from(has_ccd);
    let summary = if let Some(e) = &load_error { e.clone() } else if affected == 0 {
        "进程管理状态已核对：无待恢复记录。".to_string()
    } else {
        format!("进程管理状态核对完成：当前有 {affected} 项记录待还原。")
    };
    let payload = json!({
        "entries": entries,
        "summary": summary,
        "module": "procman",
        "complete": load_error.is_none(),
        "items": items,
        "recoveryScopes": [{
            "id": "all",
            "description": "停止规则、撤销 CCD 调度并按日志恢复设置。已被改动的 CPU 优先级会保留并归档。",
            "available": affected > 0,
            "reason": "",
            "affectedCount": affected,
            "fingerprint": Value::Null
        }]
    });
    (payload, summary)
}

fn wrap_op(cmd: &str, op: OperationResult) -> BackendResult {
    op.into_backend_result(cmd)
}

fn dispatch(ctx: &BackendCommandContext) -> BackendResult {
    let cmd = ctx.command.as_str();
    match cmd {
        "procman.status" => {
            service().rtss_bg.tick_if_due(true);
            BackendResult::ok(
                cmd,
                "进程管理后端就绪。",
                Some(service().snapshot_json()),
                false,
            )
        }
        "procman.activate" => {
            service().session_modified.store(true, Ordering::Release);
            {
                let mut st = service().state.lock().unwrap();
                st.rules_engine_running = true;
            }
            service().ensure_worker_started();
            BackendResult::ok(cmd, "进程管理后台规则引擎已就绪。", None, false)
        }
        "procman.process.list" => handle_list(ctx),
        "procman.process.detail" | "procman.process.capability" => handle_detail(ctx),
        "procman.cpu.topology" => {
            let topo = read_topology();
            let msg = format!(
                "本机 {} 个处理器组，{} 个逻辑 CPU。",
                topo.groups.len(),
                topo.processors.len()
            );
            BackendResult::ok(cmd, msg, Some(serde_json::to_value(topo).unwrap_or_default()), false)
        }
        "procman.native.probe" => {
            let masks = system_group_masks();
            let self_pid = std::process::id() as i32;
            let io = read_io_priority(self_pid);
            let gpu = read_gpu_priority(self_pid);
            let notes = format!(
                "{} GPU 调度通过公开 D3DKMT 接口探测；目标驱动或权限不支持时拒绝写入，实时档位不开放。",
                if io.ok {
                    "I/O 优先级（ntdll 兼容层）读取正常。".to_string()
                } else {
                    format!("I/O 优先级读取失败：{}。", io.error)
                }
            );
            BackendResult::ok(
                cmd,
                "Native 能力探针（只读）完成。",
                Some(json!({
                    "processorGroups": masks.len(),
                    "groupMasks": masks,
                    "ioPrioritySupported": io.ok,
                    "gpuPrioritySupported": gpu.ok,
                    "notes": notes
                })),
                false,
            )
        }
        "procman.reconcile" => {
            let (payload, summary) = build_reconcile_payload();
            BackendResult::ok(cmd, summary, Some(payload), false)
        }
        "procman.process.set" => handle_set(ctx),
        "procman.process.reset" => handle_reset_or_release(ctx, "还原"),
        "procman.process.release" => handle_reset_or_release(ctx, "释放接管"),
        "procman.restore-all" => {
            ctx.report_progress("正在还原通用进程控制…", Some(10), "procman.restore-all");
            let worker_ok = service().worker.stop_and_restore();
            let _ = service().clock.release();
            let ccd_res = service().ccd.revert_all(&service().change_log);
            let gen_res = restore_all_generic();
            if worker_ok && ccd_res.success && gen_res.success {
                service().session_modified.store(false, Ordering::Release);
                wrap_op(
                    cmd,
                    OperationResult::ok(format!("{} {}", gen_res.message, ccd_res.message)),
                )
            } else {
                let mut errs = Vec::new();
                if !worker_ok {
                    errs.push("帧格游戏优先级或定时器忽略仍有未恢复的进程备份".to_string());
                }
                if !ccd_res.success {
                    errs.push(ccd_res.message);
                }
                if !gen_res.success {
                    errs.push(gen_res.message);
                }
                BackendResult::failed(cmd, errs.join("；"))
            }
        }
        "procman.recover" => {
            let scope = ctx.arg_str("scope");
            let scope_label = if scope.is_empty() { "all" } else { scope };
            ctx.report_progress("正在按记录还原通用进程控制…", Some(10), "procman.recover");
            let worker_ok = service().worker.stop_and_restore();
            let _ = service().clock.release();
            let ccd_res = service().ccd.revert_all(&service().change_log);
            let gen_res = restore_all_generic();
            let ok = worker_ok && ccd_res.success && gen_res.success;
            let msg = if ok {
                gen_res.message
            } else {
                format!("{}；{}", ccd_res.message, gen_res.message)
            };
            let (snap, _) = build_reconcile_payload();
            let remaining = service().change_log.lock().unwrap().records().len()
                + service().worker.total_live_backups();
            let verified = ok && remaining == 0 && !service().ccd.any_active();
            let data = json!({
                "scope": scope_label,
                "success": ok,
                "verified": verified,
                "message": msg,
                "verifiedSnapshot": snap
            });
            if ok {
                BackendResult::ok(cmd, msg, Some(data), false)
            } else {
                BackendResult::partial(cmd, msg, Vec::new(), Some(data), false, false)
            }
        }
        "procman.rules.list" => {
            let st = service().state.lock().unwrap();
            match st.rule_store.load() {
                Ok(rules) => BackendResult::ok(
                    cmd,
                    format!("读取到 {} 条进程规则。", rules.len()),
                    Some(json!({ "rules": rules })),
                    false,
                ),
                Err(e) => BackendResult::failed(cmd, e),
            }
        }
        "procman.rules.save" => {
            let rule_val = ctx.args.get("rule").cloned().unwrap_or(Value::Null);
            let rule: ProcmanRuleEntry = match serde_json::from_value(rule_val) {
                Ok(r) => r,
                Err(e) => return BackendResult::failed(cmd, format!("规则参数无效：{e}")),
            };
            let exe = rule.executable_path.trim().to_string();
            let cap = rule.capability.trim().to_string();
            let enabled = rule.enabled;
            {
                let mut st = service().state.lock().unwrap();
                if let Err(e) = st.rule_store.save(rule) {
                    return BackendResult::failed(cmd, e);
                }
                if enabled {
                    st.rules_engine_running = true;
                }
            }
            if enabled {
                service().session_modified.store(true, Ordering::Release);
                service().ensure_worker_started();
                wrap_op(cmd, OperationResult::ok("进程规则已保存，规则引擎已启动。"))
            } else {
                match restore_rule_changes(&exe, &cap) {
                    Ok(n) => wrap_op(
                        cmd,
                        OperationResult::ok(if n > 0 {
                            format!("进程规则已停用，已还原 {n} 项已应用的进程修改。")
                        } else {
                            "进程规则已停用。".to_string()
                        }),
                    ),
                    Err(e) => BackendResult::failed(
                        cmd,
                        format!("进程规则已停用，但还原已应用的修改未完成：{e}"),
                    ),
                }
            }
        }
        "procman.rules.delete" => {
            let exe = ctx.arg_str("executablePath");
            let cap = ctx.arg_str("capability");
            if let Err(e) = restore_rule_changes(exe, cap) {
                return BackendResult::failed(
                    cmd,
                    format!("规则恢复未完成，定义与证据保留：{e}"),
                );
            }
            let st = service().state.lock().unwrap();
            match st.rule_store.delete(exe, cap) {
                Ok(true) => wrap_op(cmd, OperationResult::ok("进程规则已删除，其应用的修改已还原。")),
                Ok(false) => wrap_op(cmd, OperationResult::ok("未找到匹配的进程规则。")),
                Err(e) => BackendResult::failed(cmd, e),
            }
        }
        "procman.background.get" => BackendResult::ok(
            cmd,
            "后台管理设置。",
            Some(service().background_status_json()),
            false,
        ),
        "procman.background.save" => {
            let cfg: ProcmanBackgroundConfig = match serde_json::from_value(ctx.args.clone()) {
                Ok(c) => c,
                Err(e) => return BackendResult::failed(cmd, format!("后台设置格式无效：{e}")),
            };
            let valid = match validate_background_config(cfg) {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            let settings = read_app_settings_json();
            let auto_active = settings_bool(&settings, "FrameModeActive", false)
                && settings_bool(&settings, "FrameAutomaticMemoryEnabled", false);
            let mut final_cfg = valid;
            final_cfg.automatic_memory_enabled = auto_active;
            {
                let mut st = service().state.lock().unwrap();
                if let Err(e) = st.bg_store.save(&final_cfg) {
                    return BackendResult::failed(cmd, e);
                }
                if st.bg_config.memory_batch_limit != final_cfg.memory_batch_limit
                    || st.bg_config.memory_mode != final_cfg.memory_mode
                {
                    st.last_preview = None;
                }
                st.bg_config = final_cfg;
                st.bg_load_error.clear();
                st.automatic_memory_active = auto_active;
            }
            BackendResult::ok(
                cmd,
                "内存回收设置已保存，自动回收由帧格总开关与自动内存回收开关共同控制。",
                Some(service().background_status_json()),
                false,
            )
        }
        "procman.background.frame.sync" => {
            let settings = read_app_settings_json();
            let active = settings_bool(&settings, "FrameModeActive", false);
            let mem = active && settings_bool(&settings, "FrameAutomaticMemoryEnabled", false);
            let pendulum_on = active && settings_bool(&settings, "FramePendulumEnabled", true);
            let has_timer_list = ["TimerIgnoreExtraProcesses", "TimerIgnoreDetectedPaths"]
                .iter()
                .any(|k| {
                    settings
                        .get(*k)
                        .and_then(Value::as_array)
                        .is_some_and(|arr| {
                            arr.iter()
                                .filter_map(Value::as_str)
                                .any(|s| !s.trim().is_empty())
                        })
                });
            let (keep_worker, frame_ok, clock_note);
            {
                let mut st = service().state.lock().unwrap();
                st.automatic_memory_active = mem;
                st.bg_config.automatic_memory_enabled = mem;
                let has_enabled_rules = st
                    .rule_store
                    .load()
                    .map(|r| r.iter().any(|x| x.enabled))
                    .unwrap_or(false);
                keep_worker = active || mem || st.rules_engine_running
                    || has_enabled_rules
                    || has_timer_list
                    || service().ccd.any_active();
            }
            if active {
                service().session_modified.store(true, Ordering::Release);
                service().ensure_worker_started();
                frame_ok = true;
                if pendulum_on {
                    let clk = service().clock.sync_for_frame(&settings);
                    clock_note = clk.message;
                } else {
                    let _ = service().clock.release();
                    clock_note = String::new();
                }
            } else {
                // Only stop/revert Frame-owned state: preserve BackgroundWorker if rules_engine_running
                // or independent TimerIgnoreExtraProcesses / CCD is active, and NEVER revert independent timer ignore list!
                frame_ok = service().worker.stop_frame_only(keep_worker);
                let _ = service().clock.release();
                clock_note = String::new();
            }
            if !frame_ok {
                return BackendResult::failed(
                    cmd,
                    "帧格进程优先级或定时器忽略未能全部还原，已保留原值备份。",
                );
            }
            let base = if active {
                format!("帧格自动内存回收{}。", if mem { "已启用" } else { "未选择" })
            } else {
                "自动内存回收已随帧格停用，功能选项和详细参数保留。".to_string()
            };
            let msg = if clock_note.is_empty() {
                base
            } else {
                format!("{base}；{clock_note}")
            };
            wrap_op(cmd, OperationResult::ok(msg))
        }
        "procman.memory.preview" => {
            let mut st = service().state.lock().unwrap();
            let rules = st.rule_store.load().unwrap_or_default();
            let cl = service().change_log.lock().unwrap();
            let (preview, exp) =
                build_memory_preview(&st.bg_config, &rules, &cl, &st.last_trims);
            drop(cl);
            let msg = preview.message.clone();
            let val = serde_json::to_value(&preview).unwrap_or_default();
            st.last_preview = Some((preview, exp));
            BackendResult::ok(cmd, msg, Some(val), false)
        }
        "procman.memory.trim" => {
            let args: ProcmanMemoryTrimArgs = match serde_json::from_value(ctx.args.clone()) {
                Ok(a) => a,
                Err(e) => return BackendResult::failed(cmd, format!("参数解析失败：{e}")),
            };
            let (mode, valid_targets) = {
                let mut st = service().state.lock().unwrap();
                let now = unix_now_secs();
                let Some((preview, exp)) = st.last_preview.take() else {
                    return BackendResult::ok(
                        cmd,
                        "预览失效、模式或游戏目标已变化，请重新预览。",
                        Some(serde_json::to_value(ProcmanMemoryTrimReport {
                            items: Vec::new(),
                            message: "预览失效、模式或游戏目标已变化，请重新预览。".to_string(),
                            before: None,
                            after: None,
                        }).unwrap_or_default()),
                        false,
                    );
                };
                if args.preview_id != preview.id || preview.mode != st.bg_config.memory_mode || exp <= now {
                    return BackendResult::ok(
                        cmd,
                        "预览失效、模式或游戏目标已变化，请重新预览。",
                        Some(serde_json::to_value(ProcmanMemoryTrimReport {
                            items: Vec::new(),
                            message: "预览失效、模式或游戏目标已变化，请重新预览。".to_string(),
                            before: None,
                            after: None,
                        }).unwrap_or_default()),
                        false,
                    );
                }
                if preview.mode == MODE_AGGRESSIVE {
                    if !args.processes.is_empty() {
                        return BackendResult::ok(
                            cmd,
                            "全局回收不接受进程清单。",
                            Some(serde_json::to_value(ProcmanMemoryTrimReport {
                                items: Vec::new(),
                                message: "全局回收不接受进程清单。".to_string(),
                                before: None,
                                after: None,
                            }).unwrap_or_default()),
                            false,
                        );
                    }
                    (MODE_AGGRESSIVE.to_string(), Vec::new())
                } else {
                    let limit = if preview.mode == MODE_DELTA_STABLE {
                        preview.candidates.len()
                    } else {
                        st.bg_config.memory_batch_limit.max(1) as usize
                    };
                    let mut seen_pids = HashSet::new();
                    let valid = !args.processes.is_empty()
                        && args.processes.len() <= limit
                        && args.processes.iter().all(|p| {
                            seen_pids.insert(p.pid)
                                && preview.candidates.iter().any(|c| {
                                    c.identity.pid == p.pid
                                        && c.identity.start_time_utc_ticks == p.start_time_utc_ticks
                                        && c.identity
                                            .executable_path
                                            .eq_ignore_ascii_case(&p.executable_path)
                                })
                        });
                    if !valid {
                        return BackendResult::ok(
                            cmd,
                            "清单变化或请求超出确认范围，请重新预览。",
                            Some(serde_json::to_value(ProcmanMemoryTrimReport {
                                items: Vec::new(),
                                message: "清单变化或请求超出确认范围，请重新预览。".to_string(),
                                before: None,
                                after: None,
                            }).unwrap_or_default()),
                            false,
                        );
                    }
                    (preview.mode, args.processes)
                }
            };
            let report = if mode == MODE_AGGRESSIVE {
                trim_global_memory()
            } else {
                let before = read_memory_telemetry();
                let mut items: Vec<ProcmanMemoryTrimItem> = Vec::new();
                let now = unix_now_secs();
                for p in &valid_targets {
                    let item = trim_single_process(p);
                    if item.status == "completed" || item.status == "requested" {
                        let key = format!(
                            "{}:{}:{}",
                            p.pid,
                            p.start_time_utc_ticks,
                            p.executable_path.to_ascii_lowercase()
                        );
                        service().state.lock().unwrap().last_trims.insert(key, now);
                    }
                    items.push(item);
                }
                let label = if mode == MODE_DELTA_STABLE {
                    "稳洲回收"
                } else {
                    "普通回收"
                };
                ProcmanMemoryTrimReport {
                    message: format!(
                        "{label}（手动）已处理 {}/{} 个进程。工作集可能回涨，不因回涨或无明显效果追加退避；不能按工作集减少量推算实际物理内存释放量。",
                        items.len(),
                        valid_targets.len()
                    ),
                    items,
                    before,
                    after: read_memory_telemetry(),
                }
            };
            let msg = report.message.clone();
            BackendResult::ok(cmd, msg, Some(serde_json::to_value(report).unwrap_or_default()), false)
        }
        "procman.rtss.frame-limiter.status" => {
            let st = read_rtss_status(&service().rtss_bg);
            BackendResult::ok(
                cmd,
                "RTSS 三角洲专用锁帧配置只读状态。",
                Some(serde_json::to_value(st).unwrap_or_default()),
                false,
            )
        }
        "procman.rtss.location.inspect" => {
            let path = ctx.arg_str("path");
            let is_exe = ctx.args.get("isExecutable").and_then(Value::as_bool);
            if path.is_empty() || path.len() > 4096 || is_exe.is_none() {
                return BackendResult::failed(cmd, "请选择本机的 RTSS 目录或 RTSS.exe。");
            }
            let probe = probe_manual_location(path, is_exe.unwrap());
            let msg = probe.message.clone();
            BackendResult::ok(cmd, msg, Some(serde_json::to_value(probe).unwrap_or_default()), false)
        }
        "procman.rtss.frame-limiter.change" => {
            let change: RtssFrameLimiterChange = match serde_json::from_value(ctx.args.clone()) {
                Ok(c) => c,
                Err(e) => return BackendResult::failed(cmd, format!("参数解析失败：{e}")),
            };
            apply_rtss_change(&change, cmd, &service().rtss_bg)
        }
        "procman.rtss.frame-limiter.maintain" => maintain_rtss(cmd, &service().rtss_bg),
        "procman.rtss.installer.download" => download_rtss_installer(ctx),
        "procman.rtss.installer.install" => install_rtss_silent(ctx),
        "procman.ccd.apply" | "procman.single-ccd.apply" => {
            BackendResult::failed(cmd, STANDALONE_CCD_REJECT_MSG)
        }
        "procman.ccd.frame.sync" => {
            let active = ctx
                .args
                .get("active")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if active {
                service().ensure_worker_started();
            }
            let res = service().ccd.sync_frame(active, &service().change_log);
            if service().ccd.has_restore_pending() {
                BackendResult::partial(
                    cmd,
                    res.message.clone(),
                    Vec::new(),
                    Some(serde_json::to_value(&res).unwrap_or_default()),
                    false,
                    true,
                )
            } else {
                wrap_op(cmd, res)
            }
        }
        "procman.ccd.revert" => wrap_op(cmd, service().ccd.revert_dual(&service().change_log)),
        "procman.single-ccd.revert" => wrap_op(cmd, service().ccd.revert_single(&service().change_log)),
        "procman.clock.apply" => {
            let res = match clock::parse_resolution_100ns(&ctx.args) {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            wrap_op(cmd, service().clock.apply(res))
        }
        "procman.clock.release" => wrap_op(cmd, service().clock.release()),
        "procman.clock.dpc.configure" => wrap_op(cmd, service().clock.configure_dpc(&ctx.args)),
        "procman.clock.compare.v1" => {
            let quick = ctx.args.get("quick").and_then(Value::as_bool).unwrap_or(false);
            wrap_op(cmd, service().clock.compare_wake(quick, ctx))
        }
        "procman.clock.scan" => {
            let quick = ctx.args.get("quick").and_then(Value::as_bool).unwrap_or(false);
            wrap_op(cmd, service().clock.scan(ctx, quick, "standard"))
        }
        "procman.clock.burst-scan.v1"
        | "procman.clock.burst-scan.v2"
        | "procman.clock.burst-scan.v3"
        | "procman.clock.burst-scan.v4"
        | "procman.clock.burst-scan.v5"
        | "procman.clock.burst-scan.v6"
        | "procman.clock.burst-scan.v7" => {
            let quick = cmd == "procman.clock.burst-scan.v3";
            wrap_op(cmd, service().clock.scan(ctx, quick, cmd))
        }
        "procman.clock.requests.v1" => {
            let survey = match OptimalClockManager::read_timer_requests() {
                Ok(v) => v,
                Err(e) => return BackendResult::failed(cmd, e),
            };
            BackendResult::ok(cmd, "定时器请求检测完成。", Some(survey), false)
        }
        "procman.clock.value" => wrap_op(cmd, service().clock.clock_value(&ctx.args)),
        _ => BackendResult::failed(cmd, format!("未知进程管理命令：{cmd}")),
    }
}

fn on_stopping() -> OperationResult {
    service().rtss_bg.stop();
    let worker_ok = service().worker.stop_and_restore();
    let _ = service().clock.release();
    let ccd = service().ccd.revert_all(&service().change_log);
    let generic = if service().session_modified.load(Ordering::Acquire)
        || service().state.lock().unwrap().rules_engine_running
    {
        restore_all_generic()
    } else {
        OperationResult::ok("只读会话已停止；遗留日志保持不变。")
    };
    if worker_ok && ccd.success && generic.success {
        generic
    } else {
        let mut errs = Vec::new();
        if !worker_ok {
            errs.push("帧格游戏优先级或定时器忽略仍有未恢复的进程备份".to_string());
        }
        if !ccd.success {
            errs.push(ccd.message);
        }
        if !generic.success {
            errs.push(generic.message);
        }
        OperationResult::fail(errs.join("；"))
    }
}

fn build_status() -> Option<BackendStatus> {
    service().rtss_bg.tick_if_due(false);
    Some(BackendStatus {
        state: "idle".to_string(),
        current_request_id: None,
        data: Some(service().snapshot_json()),
    })
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if let Some(code) = clock::try_run_probe_child(&args) {
        std::process::exit(code);
    }

    let mut options = BackendHostOptions::new(procman_module_spec());
    options.capabilities = CapabilityVersions {
        clock_value_version: 1,
        rtss_installer_version: 2,
        rtss_location_version: rtss::RTSS_LOCATION_PROTOCOL_VERSION,
        ..Default::default()
    };
    options.initial_priority_class = Some(BELOW_NORMAL_PRIORITY_CLASS);
    options.status_source = Some(Box::new(build_status));
    options.on_stopping = Some(Box::new(on_stopping));

    let spec = procman_module_spec();
    for cmd in spec.commands {
        options.register(cmd, dispatch);
    }

    let code = run_backend_host(options, &args);
    std::process::exit(code);
}
