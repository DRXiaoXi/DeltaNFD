use std::collections::{BTreeSet, HashMap};
use std::time::Duration;

pub const MODULE_ACE: &str = "ace";
pub const MODULE_GPU: &str = "gpu";
pub const MODULE_RUNTIME: &str = "runtime";
pub const MODULE_SYSTEM: &str = "system";
pub const MODULE_CPUFRAME: &str = "cpuframe";
pub const MODULE_PROCMAN: &str = "procman";

pub const OFFICIAL_MODULES: &[&str] = &[
    MODULE_ACE,
    MODULE_GPU,
    MODULE_RUNTIME,
    MODULE_SYSTEM,
    MODULE_CPUFRAME,
    MODULE_PROCMAN,
];

pub fn is_known_module(id: &str) -> bool {
    OFFICIAL_MODULES.contains(&id)
}

#[derive(Debug, Clone)]
pub struct BackendModuleSpec {
    pub id: String,
    pub display_name: String,
    pub executable_name: String,
    pub commands: BTreeSet<String>,
    pub command_timeouts: HashMap<String, Duration>,
    pub default_timeout: Duration,
    pub exit_after_commands: BTreeSet<String>,
}

impl BackendModuleSpec {
    pub fn timeout_for(&self, command: &str) -> Duration {
        self.command_timeouts
            .get(command)
            .copied()
            .unwrap_or(self.default_timeout)
    }

    pub fn describe_lines(&self) -> (String, String) {
        let header = format!(
            "DeltaNFD official backend: {} ({}) exe={}",
            self.id, self.display_name, self.executable_name
        );
        let joined = self
            .commands
            .iter()
            .map(String::as_str)
            .collect::<Vec<_>>()
            .join(",");
        (header, format!("commands={joined}"))
    }
}

fn build_spec(
    id: &str,
    display_name: &str,
    executable_name: &str,
    entries: &[(&str, u64)],
    default_timeout_secs: u64,
    exit_after: &[&str],
) -> BackendModuleSpec {
    let mut commands = BTreeSet::new();
    let mut command_timeouts = HashMap::new();
    for &(cmd, secs) in entries {
        commands.insert(cmd.to_string());
        command_timeouts.insert(cmd.to_string(), Duration::from_secs(secs));
    }
    let exit_after_commands = exit_after.iter().map(|s| (*s).to_string()).collect();
    BackendModuleSpec {
        id: id.to_string(),
        display_name: display_name.to_string(),
        executable_name: executable_name.to_string(),
        commands,
        command_timeouts,
        default_timeout: Duration::from_secs(default_timeout_secs),
        exit_after_commands,
    }
}

const MIN2: u64 = 120;
const MIN3: u64 = 180;
const MIN5: u64 = 300;
const MIN15: u64 = 900;
const MIN30: u64 = 1800;

pub fn ace_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_ACE,
        "ACE 清理后端",
        "DeltaNFD.Backend.Ace.exe",
        &[
            ("ace.scan", MIN3),
            ("ace.core", MIN2),
            ("ace.clean", MIN15),
            ("ace.core.clean", MIN2),
            ("ace.reconcile", MIN3),
            ("ace.vircheck", MIN3),
        ],
        MIN3,
        &["ace.clean", "ace.core.clean"],
    )
}

pub fn cpuframe_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_CPUFRAME,
        "CPU/帧格后端",
        "DeltaNFD.Backend.CpuFrame.exe",
        &[
            ("cpuframe.status", MIN2),
            ("cpuframe.monitor.start", MIN2),
            ("cpuframe.monitor.stop", MIN2),
            ("cpuframe.priority.apply", MIN2),
            ("cpuframe.affinity.apply", MIN2),
            ("cpuframe.restore", MIN2),
            ("cpuframe.dwm.restart", MIN2),
            ("cpuframe.power.lock", MIN2),
            ("cpuframe.power.unlock", MIN2),
            ("cpuframe.tweaks.apply", MIN5),
            ("cpuframe.tweaks.revert", MIN5),
            ("cpuframe.gamepower.apply", MIN2),
            ("cpuframe.memory.clean", MIN2),
            ("cpuframe.topology", MIN2),
            ("cpuframe.affinity.check", MIN2),
            ("cpuframe.affinity.pending", MIN2),
            ("cpuframe.memorylimit.detect", MIN2),
            ("cpuframe.memorylimit.remove", MIN2),
            ("cpuframe.power.incomplete", MIN2),
            ("cpuframe.power.preserve", MIN2),
            ("cpuframe.reconcile", MIN2),
            ("cpuframe.recover", MIN15),
            ("cpuframe.offline.restore", MIN5),
        ],
        MIN2,
        &[],
    )
}

pub fn gpu_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_GPU,
        "显卡后端",
        "DeltaNFD.Backend.Gpu.exe",
        &[
            ("gpu.spoof.status", MIN2),
            ("gpu.spoof.apply", MIN5),
            ("gpu.spoof.restore", MIN5),
            ("gpu.spoof.driver-name.preview", MIN2),
            ("gpu.spoof.driver-name.restore", MIN5),
            ("gpu.spoof.reload", MIN5),
            ("gpu.watch.evaluate", MIN2),
            ("gpu.driver.status", MIN2),
            ("gpu.driver.read", MIN2),
            ("gpu.driver.apply", MIN5),
            ("gpu.driver.restore", MIN5),
            ("gpu.driver.profile-reset", MIN5),
            ("gpu.driver.lock", MIN2),
            ("gpu.dlss-indicator.set", MIN2),
            ("gpu.nv-display-container.status", MIN2),
            ("gpu.nv-display-container.change", MIN2),
            ("gpu.shader-cache.apply", MIN2),
            ("gpu.reconcile", MIN5),
            ("gpu.recover", MIN15),
        ],
        MIN5,
        &[],
    )
}

pub fn procman_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_PROCMAN,
        "进程管理后端",
        "DeltaNFD.Backend.Procman.exe",
        &[
            ("procman.activate", MIN5),
            ("procman.status", MIN2),
            ("procman.process.list", MIN2),
            ("procman.process.detail", MIN2),
            ("procman.process.capability", MIN2),
            ("procman.cpu.topology", MIN2),
            ("procman.reconcile", MIN2),
            ("procman.process.set", MIN2),
            ("procman.process.reset", MIN2),
            ("procman.process.release", MIN2),
            ("procman.restore-all", MIN5),
            ("procman.recover", MIN15),
            ("procman.rules.list", MIN2),
            ("procman.rules.save", MIN2),
            ("procman.rules.delete", MIN2),
            ("procman.memory.preview", MIN2),
            ("procman.memory.trim", MIN2),
            ("procman.background.get", MIN2),
            ("procman.background.save", MIN2),
            ("procman.background.frame.sync", MIN2),
            ("procman.rtss.frame-limiter.status", MIN2),
            ("procman.rtss.location.inspect", MIN2),
            ("procman.rtss.frame-limiter.change", MIN2),
            ("procman.rtss.frame-limiter.maintain", MIN2),
            ("procman.rtss.installer.download", MIN15),
            ("procman.rtss.installer.install", MIN15),
            ("procman.native.probe", MIN2),
            ("procman.ccd.apply", MIN2),
            ("procman.ccd.frame.sync", MIN2),
            ("procman.ccd.revert", MIN2),
            ("procman.single-ccd.apply", MIN2),
            ("procman.single-ccd.revert", MIN2),
            ("procman.clock.apply", MIN2),
            ("procman.clock.release", MIN2),
            ("procman.clock.dpc.configure", MIN2),
            ("procman.clock.compare.v1", MIN15),
            ("procman.clock.scan", MIN15),
            ("procman.clock.burst-scan.v1", 35 * 60),
            ("procman.clock.burst-scan.v2", 45 * 60),
            ("procman.clock.burst-scan.v3", 20 * 60),
            ("procman.clock.burst-scan.v4", 20 * 60),
            ("procman.clock.burst-scan.v5", 20 * 60),
            ("procman.clock.burst-scan.v6", MIN15),
            ("procman.clock.burst-scan.v7", MIN15),
            ("procman.clock.requests.v1", 30),
            ("procman.clock.value", MIN2),
        ],
        MIN2,
        &[],
    )
}

pub fn runtime_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_RUNTIME,
        "运行库后端",
        "DeltaNFD.Backend.Runtime.exe",
        &[
            ("runtime.status", MIN2),
            ("runtime.file-use.scan", MIN2),
            ("runtime.file-use.close", MIN2),
            ("runtime.high-fps.preview", MIN5),
            ("runtime.high-fps.repair", 150 * 60),
            ("runtime.non-cpp.preview", MIN5),
            ("runtime.non-cpp.repair", MIN30),
            ("runtime.vc14.scan", MIN2),
            ("runtime.vc14.preview", MIN2),
            ("runtime.vc14.repair", 42 * 60),
            ("runtime.vc14.force-replace.preview", MIN5),
            ("runtime.vc14.force-replace", MIN15),
            ("runtime.vc14.legacy-clean", MIN5),
            ("runtime.guard.enable", MIN5),
            ("runtime.guard.disable", MIN5),
            ("runtime.guard.select-mode", MIN2),
            ("runtime.guard.cleanup-legacy", MIN5),
            ("runtime.ue4.repair-acl", MIN5),
            ("runtime.safe-uninstall.preview", MIN5),
            ("runtime.safe-uninstall", 120 * 60),
            ("runtime.reconcile", MIN5),
            ("runtime.recover", MIN15),
        ],
        MIN5,
        &[],
    )
}

pub fn system_module_spec() -> BackendModuleSpec {
    build_spec(
        MODULE_SYSTEM,
        "系统维护后端",
        "DeltaNFD.Backend.SystemMaintenance.exe",
        &[
            ("system.cleanup.scan", MIN2),
            ("system.cleanup.run", 10 * 60),
            ("system.tweaks.status", MIN5),
            ("system.tweaks.apply", MIN15),
            ("system.tweaks.restore", MIN15),
            ("system.tweaks.backups", MIN2),
            ("system.tweaks.hyperv", MIN5),
            ("system.tweaks.vbs", MIN5),
            ("system.advanced.status", MIN5),
            ("system.advanced.apply", MIN15),
            ("system.advanced.restore", MIN15),
            ("system.cleanup.shader-cache", MIN5),
            ("system.power.schemes", MIN2),
            ("system.power.set-scheme", MIN2),
            ("system.power.import-nopowersave", MIN2),
            ("system.power.ensure-name", MIN2),
            ("system.power.hibernate.get", MIN2),
            ("system.power.hibernate.set", MIN2),
            ("system.power.hetero.list", MIN2),
            ("system.power.hetero.set", MIN2),
            ("system.power.intel-pcores.apply", MIN15),
            ("system.shader.status", MIN2),
            ("system.shader.diagnose", MIN2),
            ("system.shader.clear-cache", MIN5),
            ("system.shader.manual-asd.start", MIN5),
            ("system.shader.recovery-clean", MIN5),
            ("system.game-recording.status", MIN2),
            ("system.game-recording.change", MIN5),
            ("system.clock-environment.read", MIN2),
            ("system.clock-environment.change", MIN2),
            ("system.display-interrupt.list", MIN2),
            ("system.display-interrupt.change", MIN2),
            ("system.timer.recover", MIN5),
            ("system.low-memory.apply", MIN5),
            ("system.startup.list", MIN2),
            ("system.startup.change", MIN2),
            ("system.startup.restore-all", MIN5),
            ("system.pendulum.global.configure", MIN2),
            ("system.pendulum.driver.prepare", MIN2),
            ("system.pagefile.status", MIN2),
            ("system.pagefile.set", MIN5),
            ("system.pagefile.restore-auto", MIN5),
            ("system.pagefile.restore-original", MIN5),
            ("system.reconcile", MIN5),
            ("system.nv-display-container.reconcile", 30),
            ("system.nv-display-container.status", 30),
            ("system.nv-display-container.change", MIN2),
            ("system.nv-display-container.recover", MIN2),
            ("system.nv-telemetry-container.status", 30),
            ("system.nv-telemetry-container.change", MIN2),
            ("system.nv-telemetry-container.reconcile", 30),
            ("system.nv-telemetry-container.recover", MIN2),
            ("system.nv-local-system-container.status", 30),
            ("system.nv-local-system-container.change", MIN2),
            ("system.nv-local-system-container.reconcile", 30),
            ("system.nv-local-system-container.recover", MIN2),
            ("system.recover", MIN15),
            ("system.bx.status", MIN5),
            ("system.bx.gear.info", MIN2),
            ("system.bx.apply", MIN15),
            ("system.bx.gear.apply", MIN5),
            ("system.bx.service-group.resolve", MIN2),
            ("system.bx.service-group.status", MIN2),
            ("system.bx.service-group.apply", 10 * 60),
            ("system.bx.backups", MIN2),
            ("system.bx.restore-all", MIN15),
            ("system.bx.cache.invalidate", MIN2),
            ("system.defender.preflight", MIN3),
            ("system.defender.protection-state", MIN3),
            ("system.defender.exclusions.add", MIN3),
            ("system.defender.post-apply", MIN5),
            ("system.memory.status", MIN2),
            ("system.memory.purge", MIN2),
            ("system.optimize.run", MIN15),
            ("system.processes.scan", MIN2),
            ("system.processes.kill", MIN5),
            ("system.processes.trim", MIN5),
        ],
        MIN5,
        &[],
    )
}
