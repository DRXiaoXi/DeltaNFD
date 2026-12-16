#![windows_subsystem = "windows"]

mod locator;
mod scan_clean;
mod vircheck;
mod win_helpers;

use delta_v1_backend_sdk::{
    ace_module_spec, run_backend_host, BackendHostOptions, BackendResult, CapabilityVersions,
};

fn main() {
    let mut opts = BackendHostOptions::new(ace_module_spec());
    opts.capabilities = CapabilityVersions {
        game_installation_scope_version: 1,
        ..Default::default()
    };

    opts.register("ace.scan", scan_clean::handle_scan);
    opts.register("ace.core", scan_clean::handle_core_check);
    opts.register("ace.clean", scan_clean::handle_clean);
    opts.register("ace.core.clean", scan_clean::handle_core_clean);
    opts.register("ace.reconcile", scan_clean::handle_reconcile);
    opts.register("ace.vircheck", |ctx| {
        ctx.report_progress("正在检测虚拟化环境…", None, "vircheck");
        let result = vircheck::run_virtualization_check();
        BackendResult::ok(
            "ace.vircheck",
            result.overall_summary.clone(),
            serde_json::to_value(&result).ok(),
            false,
        )
    });

    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = run_backend_host(opts, &args);
    std::process::exit(code);
}
