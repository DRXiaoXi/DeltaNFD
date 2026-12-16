use crate::capabilities::{enumerate_pids, set_cpu_set, try_identify};
use crate::stores::{read_app_settings_json, settings_bool};
use crate::topology::{read_topology, ProcmanGroupMask};
use delta_v1_backend_sdk::OperationResult;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;

pub const STANDALONE_CCD_REJECT_MSG: &str =
    "CCD 调度仅随帧格启动。请在调度改善中登记后开启帧格。";

pub struct CcdScheduler {
    dual_active: AtomicBool,
    single_active: AtomicBool,
    restore_pending: AtomicBool,
    applied_pids: Mutex<Vec<(i32, i64)>>,
}

impl CcdScheduler {
    pub fn new() -> Self {
        Self {
            dual_active: AtomicBool::new(false),
            single_active: AtomicBool::new(false),
            restore_pending: AtomicBool::new(false),
            applied_pids: Mutex::new(Vec::new()),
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

    fn find_target_game_pids() -> Vec<(i32, i64)> {
        let settings = read_app_settings_json();
        let custom_on = settings_bool(&settings, "CustomGameModeEnabled", false);
        let custom_path = settings
            .get("CustomGameExecutablePath")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let mut out = Vec::new();
        for pid in enumerate_pids() {
            let Some(id) = try_identify(pid) else {
                continue;
            };
            let matches = if custom_on && !custom_path.is_empty() {
                id.executable_path.eq_ignore_ascii_case(custom_path)
            } else {
                Path::new(&id.executable_path)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .map(|s| s.eq_ignore_ascii_case("DeltaForceClient-Win64-Shipping"))
                    .unwrap_or(false)
            };
            if matches {
                out.push((pid, id.start_time_utc_ticks));
            }
        }
        out
    }

    pub fn sync_frame(&self, active: bool) -> OperationResult {
        if !active {
            return self.revert_all();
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
            return self.revert_all();
        }

        let topo = read_topology();
        let mut target_mask: u64 = 0;
        if want_dual {
            let ccd_idx = settings
                .get("DualCcdGameCcdIndex")
                .and_then(|v| v.as_i64())
                .unwrap_or(0) as i32;
            for cpu in &topo.processors {
                if cpu.group == 0 && (cpu.ccd == Some(ccd_idx) || cpu.l3 == Some(ccd_idx)) {
                    target_mask |= 1u64 << (cpu.index as u32);
                }
            }
            if target_mask == 0 {
                return OperationResult::fail("当前 CPU 拓扑未识别出指定 CCD 的逻辑核心，未启用双 CCD 调度。");
            }
        } else {
            for cpu in &topo.processors {
                if cpu.group == 0 && cpu.index > 0 {
                    target_mask |= 1u64 << (cpu.index as u32);
                }
            }
            if target_mask == 0 {
                return OperationResult::fail("逻辑核心数不足，无法排除 CPU0。");
            }
        }

        let game_pids = Self::find_target_game_pids();
        let mut applied = self.applied_pids.lock().unwrap();
        for (pid, start_ticks) in game_pids {
            // Soft core-pinning via Windows CPU Sets (no hard SetProcessAffinityMask).
            let r = set_cpu_set(
                pid,
                &[ProcmanGroupMask {
                    group: 0,
                    mask: target_mask,
                }],
            );
            if r.ok && !applied.contains(&(pid, start_ticks)) {
                applied.push((pid, start_ticks));
            }
        }
        self.dual_active.store(want_dual, Ordering::Release);
        self.single_active.store(want_single, Ordering::Release);
        self.restore_pending.store(false, Ordering::Release);
        OperationResult::ok(if want_dual {
            "双 CCD 专属软锁核调度（CPU Sets）已同步生效。"
        } else {
            "单 CCD 排除 CPU0 软锁核调度（CPU Sets）已同步生效。"
        })
    }

    pub fn revert_dual(&self) -> OperationResult {
        if !self.dual_active() && !self.has_restore_pending() {
            return OperationResult::ok("双 CCD 调度未处于活动状态。");
        }
        self.revert_impl(true, false)
    }

    pub fn revert_single(&self) -> OperationResult {
        if !self.single_active() && !self.has_restore_pending() {
            return OperationResult::ok("单 CCD 调度未处于活动状态。");
        }
        self.revert_impl(false, true)
    }

    pub fn revert_all(&self) -> OperationResult {
        if !self.any_active() && !self.has_restore_pending() {
            return OperationResult::ok("CCD 调度未处于活动状态。");
        }
        self.revert_impl(true, true)
    }

    fn revert_impl(&self, dual: bool, single: bool) -> OperationResult {
        let mut pids = self.applied_pids.lock().unwrap();
        let mut remaining = Vec::new();
        for &(pid, start_ticks) in pids.iter() {
            if let Some(cur) = try_identify(pid) {
                if cur.start_time_utc_ticks == start_ticks {
                    let r = set_cpu_set(pid, &[]);
                    if !r.ok {
                        remaining.push((pid, start_ticks));
                    }
                }
            }
        }
        *pids = remaining;
        let ok = pids.is_empty();
        if dual {
            self.dual_active.store(false, Ordering::Release);
        }
        if single {
            self.single_active.store(false, Ordering::Release);
        }
        self.restore_pending.store(!ok, Ordering::Release);
        if ok {
            OperationResult::ok("CCD 软锁核调度已撤销并恢复目标进程默认 CPU 集合。")
        } else {
            OperationResult::fail("部分目标进程 CPU 集合未能恢复，已保留恢复待核对标记。")
        }
    }
}
