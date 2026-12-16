use delta_v1_backend_sdk::{
    ace_module_spec, run_backend_host, BackendHostOptions, BackendResult, CapabilityVersions,
    OperationResult,
};
use serde_json::json;
use std::time::Duration;

fn main() {
    let mut opts = BackendHostOptions::new(ace_module_spec());
    opts.capabilities = CapabilityVersions {
        game_installation_scope_version: 1,
        ..Default::default()
    };

    // ace.scan: echoes progress + returns ok with data
    opts.register("ace.scan", |ctx| {
        ctx.report_progress("阶段1：扫描中", Some(25), "scan");
        ctx.report_progress("阶段2：完成", Some(100), "scan");
        let delay_ms = ctx.arg_i64("sleepMs", 0).clamp(0, 5000) as u64;
        if delay_ms > 0 {
            let start = std::time::Instant::now();
            while start.elapsed() < Duration::from_millis(delay_ms) {
                if ctx.is_cancelled() {
                    return BackendResult::cancelled("command.cancelled", "命令已取消。", vec![]);
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        }
        BackendResult::ok(
            "ace.scan.ok",
            "probe scan ok",
            Some(json!({
                "echo": ctx.arg_str("echo"),
                "dataDirectory": ctx.data_directory
            })),
            false,
        )
    });

    // Register remaining ACE whitelist commands for strict 1-to-1 validation
    opts.register("ace.core", |_| {
        BackendResult::ok("ace.core.ok", "probe core ok", None, false)
    });
    opts.register("ace.clean", |_| {
        BackendResult::ok("ace.clean.ok", "probe clean ok", None, false)
    });
    opts.register("ace.core.clean", |_| {
        BackendResult::ok("ace.core.clean.ok", "probe core clean ok", None, false)
    });
    opts.register("ace.reconcile", |_| {
        BackendResult::ok("ace.reconcile.ok", "probe reconcile ok", None, false)
    });
    opts.register("ace.vircheck", |_| {
        BackendResult::ok("ace.vircheck.ok", "probe vircheck ok", None, false)
    });

    opts.on_stopping = Some(Box::new(|| OperationResult::ok("probe stopped cleanly")));

    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = run_backend_host(opts, &args);
    std::process::exit(code);
}
