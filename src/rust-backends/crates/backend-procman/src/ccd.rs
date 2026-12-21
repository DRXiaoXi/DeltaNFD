use crate::capabilities::{
    check_identity, enumerate_pids, is_ace_protected, is_protected_path, parse_group_masks_str,
    read_cpu_set, set_cpu_set_pinned, try_identify, ProcessIdentityArgs, ProcessIdentityCheck,
    CAP_CPU_SET,
};
use crate::stores::{read_app_settings_json, settings_bool, utc_now_iso, ChangeLog, ChangeRecord};
use crate::topology::{read_topology, ProcmanGroupMask, ProcmanLogicalCpu};
use delta_v1_backend_sdk::OperationResult;
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

pub const STANDALONE_CCD_REJECT_MSG: &str =
    "CCD 调度仅随帧格启动。请在调度改善中登记后开启帧格。";

#[derive(Debug, Clone)]
struct CcdAppliedEntry {
    pid: i32,
    start_ticks: i64,
    exe_path: String,
    orig_cpu_set: String,
}

#[derive(Debug, Clone)]
struct ActiveCcdPlan {
    is_dual: bool,
    game_masks: Vec<ProcmanGroupMask>,
    other_masks: Vec<ProcmanGroupMask>,
}

pub struct CcdScheduler {
    dual_active: AtomicBool,
    single_active: AtomicBool,
    restore_pending: AtomicBool,
    applied_entries: Mutex<HashMap<(i32, i64), CcdAppliedEntry>>,
    active_plan: Mutex<Option<ActiveCcdPlan>>,
}

impl CcdScheduler {
    pub fn new() -> Self {
        Self {
            dual_active: AtomicBool::new(false),
            single_active: AtomicBool::new(false),
            restore_pending: AtomicBool::new(false),
            applied_entries: Mutex::new(HashMap::new()),
            active_plan: Mutex::new(None),
        }
    }

    pub fn dual_active(&self) -> bool {
        self.dual_active.load(Ordering::Acquire)
    }

    pub fn single_active(&self) -> bool {
        self.single_active.load(Ordering::Acquire)
    }

    pub fn any_active(&self) -> bool {
        self.dual_active() || self.single_active()
    }

    pub fn has_restore_pending(&self) -> bool {
        self.restore_pending.load(Ordering::Acquire)
    }

    fn is_target_game_exe(exe_path: &str, custom_on: bool, custom_path: &str) -> bool {
        if custom_on && !custom_path.is_empty() {
            exe_path.eq_ignore_ascii_case(custom_path)
        } else {
            Path::new(exe_path)
                .file_stem()
                .and_then(|s| s.to_str())
                .map(|s| s.eq_ignore_ascii_case("DeltaForceClient-Win64-Shipping"))
                .unwrap_or(false)
        }
    }

    fn is_dual_ccd_exempt(pid: i32, exe_path: &str) -> bool {
        if pid <= 4 || pid == std::process::id() as i32 {
            return true;
        }
        if is_protected_path(exe_path) || is_ace_protected(exe_path) {
            return true;
        }
        let fname = Path::new(exe_path)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        matches!(
            fname.as_str(),
            "deltanfd.exe"
                | "deltanfd.backend.cpuframe.exe"
                | "deltanfd.backend.procman.exe"
                | "deltanfd.backend.gpu.exe"
                | "deltanfd.backend.systemmaintenance.exe"
                | "deltanfd.backend.runtime.exe"
                | "deltanfd.backend.ace.exe"
                | "explorer.exe"
                | "shellexperiencehost.exe"
                | "startmenuexperiencehost.exe"
                | "searchhost.exe"
                | "textinputhost.exe"
                | "taskmgr.exe"
        )
    }

    fn map_to_group_masks(by_group: BTreeMap<u16, u64>) -> Vec<ProcmanGroupMask> {
        by_group
            .into_iter()
            .filter(|&(_, mask)| mask != 0)
            .map(|(group, mask)| ProcmanGroupMask { group, mask })
            .collect()
    }

    fn compute_dual_ccd_masks(
        processors: &[ProcmanLogicalCpu],
        ccd_idx: i32,
    ) -> Result<(Vec<ProcmanGroupMask>, Vec<ProcmanGroupMask>), &'static str> {
        if !(0..=1).contains(&ccd_idx) {
            return Err("指定的目标 CCD 编号无效（仅支持 CCD0 / CCD1）。");
        }
        enum DomainSource {
            Ccd,
            Die,
            L3,
        }
        let distinct_ccd: BTreeSet<i32> = processors.iter().filter_map(|c| c.ccd).collect();
        let distinct_die: BTreeSet<i32> = processors.iter().filter_map(|c| c.die).collect();
        let distinct_l3: BTreeSet<i32> = processors.iter().filter_map(|c| c.l3).collect();

        let source = if distinct_ccd.len() == 2 && distinct_ccd.contains(&ccd_idx) {
            DomainSource::Ccd
        } else if distinct_die.len() == 2 && distinct_die.contains(&ccd_idx) {
            // Zen 2 (e.g. 3900X/3950X) exposes 2 Dies (1 per CCD) with 4 L3 CCX domains.
            DomainSource::Die
        } else if distinct_ccd.is_empty()
            && distinct_l3.len() == 2
            && distinct_l3.contains(&ccd_idx)
        {
            // Only fall back to L3 when there are exactly 2 L3 domains (never split Zen 2 4-L3 CCDs).
            DomainSource::L3
        } else {
            return Err(
                "当前 CPU 拓扑未识别出明确的双 CCD 分组（拒绝按多 L3 拆分单个 CCD），未启用双 CCD 调度。",
            );
        };

        let mut game_by_group: BTreeMap<u16, u64> = BTreeMap::new();
        let mut other_by_group: BTreeMap<u16, u64> = BTreeMap::new();
        for cpu in processors {
            if cpu.index < 0 || cpu.index >= 64 {
                continue;
            }
            let domain = match source {
                DomainSource::Ccd => cpu.ccd,
                DomainSource::Die => cpu.die,
                DomainSource::L3 => cpu.l3,
            };
            let Some(dom) = domain else {
                continue;
            };
            let bit = 1u64 << (cpu.index as u32);
            let is_cpu0 = cpu.group == 0 && cpu.index == 0;
            if dom == ccd_idx {
                if !(ccd_idx == 0 && is_cpu0) {
                    *game_by_group.entry(cpu.group).or_insert(0) |= bit;
                }
            } else {
                // Keep full non-game CCD (including CPU0 when game runs on CCD1) for background isolation.
                *other_by_group.entry(cpu.group).or_insert(0) |= bit;
            }
        }
        let game_masks = Self::map_to_group_masks(game_by_group);
        let other_masks = Self::map_to_group_masks(other_by_group);
        if game_masks.is_empty() {
            return Err("当前 CPU 拓扑未识别出指定 CCD 的可用逻辑核心，未启用双 CCD 调度。");
        }
        if other_masks.is_empty() {
            return Err("当前 CPU 拓扑未识别出其他 CCD 的可用逻辑核心，未启用双 CCD 调度。");
        }
        Ok((game_masks, other_masks))
    }

    fn apply_process_with_backup(
        entries: &mut HashMap<(i32, i64), CcdAppliedEntry>,
        change_log: &Arc<Mutex<ChangeLog>>,
        id: &ProcessIdentityArgs,
        masks: &[ProcmanGroupMask],
    ) -> bool {
        let key = (id.pid, id.start_time_utc_ticks);
        // Never overwrite manual or rule ownership (including post-apply manual takeover).
        let existing_owner = change_log
            .lock()
            .ok()
            .and_then(|cl| cl.find(id.pid, id.start_time_utc_ticks, &id.executable_path, CAP_CPU_SET))
            .map(|r| r.owner);
        if let Some(ref owner) = existing_owner {
            if owner != "ccd" {
                entries.remove(&key);
                return false;
            }
        }
        if entries.contains_key(&key) {
            // Re-assert quietly if still CCD-owned
            return set_cpu_set_pinned(id, masks).ok;
        }
        let orig = read_cpu_set(id.pid);
        if !orig.ok {
            return false;
        }
        let orig_val = orig.value.unwrap_or_else(|| "(系统默认)".to_string());
        let applied = set_cpu_set_pinned(id, masks);
        if !applied.ok {
            return false;
        }
        let actual_val = applied.value.unwrap_or_default();
        entries.insert(
            key,
            CcdAppliedEntry {
                pid: id.pid,
                start_ticks: id.start_time_utc_ticks,
                exe_path: id.executable_path.clone(),
                orig_cpu_set: orig_val.clone(),
            },
        );
        if let Ok(mut cl) = change_log.lock() {
            if cl
                .find(id.pid, id.start_time_utc_ticks, &id.executable_path, CAP_CPU_SET)
                .is_none()
            {
                let _ = cl.replace(ChangeRecord {
                    pid: id.pid,
                    start_time_utc_ticks: id.start_time_utc_ticks,
                    executable_path: id.executable_path.clone(),
                    capability: CAP_CPU_SET.to_string(),
                    original_value: orig_val,
                    applied_value: actual_val,
                    owner: "ccd".to_string(),
                    applied_utc: utc_now_iso(),
                    parent: None,
                });
            }
        }
        true
    }

    fn apply_plan_once(&self, plan: &ActiveCcdPlan, change_log: &Arc<Mutex<ChangeLog>>) -> (usize, usize) {
        let settings = read_app_settings_json();
        let custom_on = settings_bool(&settings, "CustomGameModeEnabled", false);
        let custom_path = settings
            .get("CustomGameExecutablePath")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim()
            .to_string();

        let mut identities = Vec::new();
        for pid in enumerate_pids() {
            if let Some(id) = try_identify(pid) {
                identities.push(id);
            }
        }
        let alive: HashSet<(i32, i64)> = identities
            .iter()
            .map(|id| (id.pid, id.start_time_utc_ticks))
            .collect();

        let mut entries = self.applied_entries.lock().unwrap();
        // Prune ONLY confirmed exited/reused processes; never drop ERROR_ACCESS_DENIED live backups!
        let mut exited: Vec<CcdAppliedEntry> = Vec::new();
        entries.retain(|k, v| {
            if alive.contains(k) {
                return true;
            }
            let id = ProcessIdentityArgs {
                pid: v.pid,
                start_time_utc_ticks: v.start_ticks,
                executable_path: v.exe_path.clone(),
            };
            match check_identity(&id) {
                ProcessIdentityCheck::ExitedOrReused => {
                    exited.push(v.clone());
                    false
                }
                ProcessIdentityCheck::Match(_) | ProcessIdentityCheck::Inaccessible(_) => true,
            }
        });
        if !exited.is_empty() {
            if let Ok(mut cl) = change_log.lock() {
                for e in exited {
                    if let Some(rec) = cl.find(e.pid, e.start_ticks, &e.exe_path, CAP_CPU_SET) {
                        if rec.owner == "ccd" {
                            let _ = cl.remove_key(&rec.key());
                        }
                    }
                }
            }
        }

        let mut game_applied = 0usize;
        let mut other_applied = 0usize;
        for id in &identities {
            if Self::is_target_game_exe(&id.executable_path, custom_on, &custom_path) {
                if Self::apply_process_with_backup(
                    &mut entries,
                    change_log,
                    id,
                    &plan.game_masks,
                ) {
                    game_applied += 1;
                }
            } else if plan.is_dual
                && !plan.other_masks.is_empty()
                && !Self::is_dual_ccd_exempt(id.pid, &id.executable_path)
            {
                if Self::apply_process_with_backup(
                    &mut entries,
                    change_log,
                    id,
                    &plan.other_masks,
                ) {
                    other_applied += 1;
                }
            }
        }
        (game_applied, other_applied)
    }

    /// Periodic maintenance called by BackgroundWorker (every ~1.5s) so games/background processes
    /// started AFTER FrameMode activation are continuously pinned via CPU Sets.
    pub fn maintain_tick(&self, change_log: &Arc<Mutex<ChangeLog>>) {
        if !self.any_active() {
            return;
        }
        if crate::rtss::is_offline_mode_blocking() {
            return;
        }
        let settings = read_app_settings_json();
        if !settings_bool(&settings, "FrameModeActive", false)
            || settings_bool(&settings, "FrameStartupRecoveryPending", false)
        {
            let _ = self.revert_all(change_log);
            return;
        }
        let plan = self.active_plan.lock().unwrap().clone();
        if let Some(plan) = plan {
            let _ = self.apply_plan_once(&plan, change_log);
        }
    }

    pub fn sync_frame(&self, active: bool, change_log: &Arc<Mutex<ChangeLog>>) -> OperationResult {
        if !active {
            return self.revert_all(change_log);
        }
        if crate::rtss::is_offline_mode_blocking() {
            return OperationResult::fail("脱机模式或恢复流程中，普通 CCD 调度已暂停。");
        }
        let settings = read_app_settings_json();
        if !settings_bool(&settings, "FrameModeActive", false)
            || settings_bool(&settings, "FrameStartupRecoveryPending", false)
        {
            return OperationResult::fail("仅在帧格启动并完成恢复核对后才能启用 CCD 调度。");
        }
        let dual_armed = settings_bool(&settings, "DualCcdArmed", false)
            || settings_bool(&settings, "DualCcdImmediateEnabled", false);
        let want_dual = dual_armed && settings_bool(&settings, "DualCcdFrameEnabled", true);
        let want_single =
            !want_dual && settings_bool(&settings, "SingleCcdExcludeCpu0Enabled", false);
        if !want_dual && !want_single {
            return self.revert_all(change_log);
        }

        let topo = read_topology();
        let (game_masks, other_masks) = if want_dual {
            let ccd_idx = settings
                .get("DualCcdGameCcdIndex")
                .and_then(|v| v.as_i64())
                .unwrap_or(0) as i32;
            match Self::compute_dual_ccd_masks(&topo.processors, ccd_idx) {
                Ok(pair) => pair,
                Err(msg) => return OperationResult::fail(msg),
            }
        } else {
            let mut game_by_group: BTreeMap<u16, u64> = BTreeMap::new();
            for cpu in &topo.processors {
                if cpu.index < 0 || cpu.index >= 64 {
                    continue;
                }
                if !(cpu.group == 0 && cpu.index == 0) {
                    *game_by_group.entry(cpu.group).or_insert(0) |= 1u64 << (cpu.index as u32);
                }
            }
            let gm = Self::map_to_group_masks(game_by_group);
            if gm.is_empty() {
                return OperationResult::fail("逻辑核心数不足，无法排除 CPU0。");
            }
            (gm, Vec::new())
        };

        let plan = ActiveCcdPlan {
            is_dual: want_dual,
            game_masks,
            other_masks,
        };
        let (game_count, other_count) = self.apply_plan_once(&plan, change_log);
        *self.active_plan.lock().unwrap() = Some(plan);
        self.dual_active.store(want_dual, Ordering::Release);
        self.single_active.store(want_single, Ordering::Release);
        self.restore_pending.store(false, Ordering::Release);
        OperationResult::ok(if want_dual {
            format!(
                "双 CCD 专属软锁核调度（CPU Sets）已同步生效（游戏 {game_count}，后台隔离 {other_count}，持续轮询维护中）。"
            )
        } else {
            format!(
                "单 CCD 排除 CPU0 软锁核调度（CPU Sets）已同步生效（游戏 {game_count}，持续轮询维护中）。"
            )
        })
    }

    pub fn revert_dual(&self, change_log: &Arc<Mutex<ChangeLog>>) -> OperationResult {
        if !self.dual_active() && !self.has_restore_pending() {
            return OperationResult::ok("双 CCD 调度未处于活动状态。");
        }
        self.revert_impl(true, false, change_log)
    }

    pub fn revert_single(&self, change_log: &Arc<Mutex<ChangeLog>>) -> OperationResult {
        if !self.single_active() && !self.has_restore_pending() {
            return OperationResult::ok("单 CCD 调度未处于活动状态。");
        }
        self.revert_impl(false, true, change_log)
    }

    pub fn revert_all(&self, change_log: &Arc<Mutex<ChangeLog>>) -> OperationResult {
        if !self.any_active() && !self.has_restore_pending() {
            return OperationResult::ok("CCD 调度未处于活动状态。");
        }
        self.revert_impl(true, true, change_log)
    }

    fn revert_impl(
        &self,
        dual: bool,
        single: bool,
        change_log: &Arc<Mutex<ChangeLog>>,
    ) -> OperationResult {
        if dual && single {
            *self.active_plan.lock().unwrap() = None;
        } else {
            let mut p = self.active_plan.lock().unwrap();
            if let Some(ref cur) = *p {
                if (dual && cur.is_dual) || (single && !cur.is_dual) {
                    *p = None;
                }
            }
        }
        let mut entries = self.applied_entries.lock().unwrap();
        let mut remaining = HashMap::new();
        for (key, entry) in entries.drain() {
            // If user/rule took over this CPU Set after CCD applied it, do NOT revert their override or delete their ChangeLog!
            let taken_over = change_log.lock().ok().and_then(|mut cl| {
                let rec = cl.find(entry.pid, entry.start_ticks, &entry.exe_path, CAP_CPU_SET)?;
                if rec.owner != "ccd" {
                    // Unlink any "ccd" parent layer while preserving root original_value.
                    if let Some(ref parent) = rec.parent {
                        if parent.owner == "ccd" {
                            let mut promoted = rec.clone();
                            promoted.original_value = parent.root_original_value().to_string();
                            promoted.parent = parent.parent.clone();
                            let _ = cl.replace(promoted);
                        }
                    }
                    Some(())
                } else {
                    None
                }
            });
            if taken_over.is_some() {
                continue;
            }
            let id = ProcessIdentityArgs {
                pid: entry.pid,
                start_time_utc_ticks: entry.start_ticks,
                executable_path: entry.exe_path.clone(),
            };
            let restored = match check_identity(&id) {
                ProcessIdentityCheck::ExitedOrReused => true,
                ProcessIdentityCheck::Inaccessible(_) => false,
                ProcessIdentityCheck::Match(_) => {
                    let target_opt = if entry.orig_cpu_set.trim().is_empty()
                        || entry.orig_cpu_set.trim() == "(系统默认)"
                    {
                        Some(Vec::new())
                    } else {
                        parse_group_masks_str(&entry.orig_cpu_set)
                    };
                    match target_opt {
                        Some(target) => set_cpu_set_pinned(&id, &target).ok,
                        None => false,
                    }
                }
            };
            if restored {
                if let Ok(mut cl) = change_log.lock() {
                    if let Some(rec) = cl.find(entry.pid, entry.start_ticks, &entry.exe_path, CAP_CPU_SET) {
                        if rec.owner == "ccd" {
                            let _ = cl.remove_key(&rec.key());
                        }
                    }
                }
            } else {
                remaining.insert(key, entry);
            }
        }
        *entries = remaining;
        let ok = entries.is_empty();
        if dual {
            self.dual_active.store(false, Ordering::Release);
        }
        if single {
            self.single_active.store(false, Ordering::Release);
        }
        self.restore_pending.store(!ok, Ordering::Release);
        if ok {
            OperationResult::ok("CCD 软锁核调度已撤销并按原值备份恢复目标进程 CPU 集合。")
        } else {
            OperationResult::fail("部分目标进程 CPU 集合未能恢复，已保留原值备份与恢复待核对标记。")
        }
    }
}

#[cfg(test)]
mod ccd_tests {
    use super::*;

    fn mk_cpu(index: i32, ccd: Option<i32>, die: Option<i32>, l3: Option<i32>) -> ProcmanLogicalCpu {
        ProcmanLogicalCpu {
            group: 0,
            index,
            core: Some(index / 2),
            thread: Some(index % 2),
            thread_count: 2,
            cpu_set_id: Some(index as u32 + 256),
            efficiency_class: Some(0),
            core_kind: String::new(),
            package: Some(0),
            die,
            numa_node: Some(0),
            l3,
            l3_bytes: Some(33554432),
            ccd,
        }
    }

    #[test]
    fn dual_ccd_includes_cpu0_in_other_when_game_is_on_ccd1() {
        // 16 logical CPUs: 0..8 on CCD0, 8..16 on CCD1
        let cpus: Vec<ProcmanLogicalCpu> = (0..16)
            .map(|i| mk_cpu(i, Some(if i < 8 { 0 } else { 1 }), Some(if i < 8 { 0 } else { 1 }), Some(if i < 8 { 0 } else { 1 })))
            .collect();

        // Game on CCD1: game gets 8..16 (0xFF00), background gets ALL of CCD0 including CPU0 (0x00FF)
        let (game1, other1) = CcdScheduler::compute_dual_ccd_masks(&cpus, 1).unwrap();
        assert_eq!(game1, vec![ProcmanGroupMask { group: 0, mask: 0xFF00 }]);
        assert_eq!(other1, vec![ProcmanGroupMask { group: 0, mask: 0x00FF }]);

        // Game on CCD0: game gets 1..8 excluding CPU0 (0x00FE), background gets CCD1 (0xFF00)
        let (game0, other0) = CcdScheduler::compute_dual_ccd_masks(&cpus, 0).unwrap();
        assert_eq!(game0, vec![ProcmanGroupMask { group: 0, mask: 0x00FE }]);
        assert_eq!(other0, vec![ProcmanGroupMask { group: 0, mask: 0xFF00 }]);
    }

    #[test]
    fn dual_ccd_does_not_split_zen2_ccd0_across_four_l3_domains() {
        // Zen 2 3900X: 24 logical CPUs, ccd=None, 4 L3 domains (0,1 on Die 0; 2,3 on Die 1)
        let cpus_with_die: Vec<ProcmanLogicalCpu> = (0..24)
            .map(|i| mk_cpu(i, None, Some(if i < 12 { 0 } else { 1 }), Some(i / 6)))
            .collect();
        let (game, other) = CcdScheduler::compute_dual_ccd_masks(&cpus_with_die, 0).unwrap();
        // Full CCD0 minus CPU0 = bits 1..12 = 0xFFE; full CCD1 = bits 12..24 = 0xFFF000
        assert_eq!(game, vec![ProcmanGroupMask { group: 0, mask: 0x000FFE }]);
        assert_eq!(other, vec![ProcmanGroupMask { group: 0, mask: 0xFFF000 }]);

        // Zen 2 without Die info (only 4 L3 domains): MUST refuse rather than split CCD0 in half!
        let cpus_no_die: Vec<ProcmanLogicalCpu> = (0..24)
            .map(|i| mk_cpu(i, None, None, Some(i / 6)))
            .collect();
        assert!(CcdScheduler::compute_dual_ccd_masks(&cpus_no_die, 0).is_err());
    }
}
