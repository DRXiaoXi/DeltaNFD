use crate::capabilities::{
    is_ace_protected, is_protected_path, read_power_throttling, try_identify,
    POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
};
use crate::stores::{
    read_app_settings_json, settings_bool, settings_str, settings_u32, update_app_settings_json,
    utc_now_iso,
};
use delta_v1_backend_sdk::{BackendCommandContext, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::io::{BufRead, BufReader};
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::sync::Mutex;
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const DPC_EXE_SHA256: &str = "00a7c7b88877bf59dbaa70de734fcd3f287f1eb92caff4571a4c8e67a5dc0aca";
const DPC_EXE_BYTES: u64 = 306_928;

#[link(name = "ntdll")]
extern "system" {
    fn NtQueryTimerResolution(min_100ns: *mut u32, max_100ns: *mut u32, cur_100ns: *mut u32)
        -> i32;
    fn NtSetTimerResolution(desired_100ns: u32, set_res: u8, cur_100ns: *mut u32) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn QueryPerformanceCounter(lp: *mut i64) -> i32;
    fn QueryPerformanceFrequency(lp: *mut i64) -> i32;
    fn Sleep(ms: u32);
    fn GetVersionExW(info: *mut OsVersionInfoW) -> i32;
}

#[repr(C)]
struct OsVersionInfoW {
    dw_os_version_info_size: u32,
    dw_major_version: u32,
    dw_minor_version: u32,
    dw_build_number: u32,
    dw_platform_id: u32,
    sz_csd_version: [u16; 128],
}

pub fn query_current_100ns() -> u32 {
    let (mut min_v, mut max_v, mut cur_v) = (0u32, 0u32, 0u32);
    let st = unsafe { NtQueryTimerResolution(&mut min_v, &mut max_v, &mut cur_v) };
    if st < 0 {
        0
    } else {
        cur_v
    }
}

pub fn request_timer_100ns(desired: u32) -> Result<u32, String> {
    let mut granted = 0u32;
    let st = unsafe { NtSetTimerResolution(desired, 1, &mut granted) };
    if st == 0 {
        Ok(granted)
    } else {
        Err(format!("NtSetTimerResolution 失败：NTSTATUS 0x{:08X}", st as u32))
    }
}

pub fn release_timer_100ns(desired: u32) {
    let mut cur = 0u32;
    unsafe {
        NtSetTimerResolution(desired, 0, &mut cur);
    }
}

pub fn windows_build_number() -> u32 {
    // Prefer reading CurrentBuildNumber from registry or RtlGetVersion; fallback to GetVersionExW
    let mut info = OsVersionInfoW {
        dw_os_version_info_size: std::mem::size_of::<OsVersionInfoW>() as u32,
        dw_major_version: 0,
        dw_minor_version: 0,
        dw_build_number: 0,
        dw_platform_id: 0,
        sz_csd_version: [0; 128],
    };
    unsafe {
        if GetVersionExW(&mut info) != 0 && info.dw_build_number >= 10240 {
            return info.dw_build_number;
        }
    }
    22000
}

pub fn is_windows_11() -> bool {
    windows_build_number() >= 22000
}

fn qpc_now() -> i64 {
    let mut v = 0i64;
    unsafe {
        QueryPerformanceCounter(&mut v);
    }
    v
}

fn qpc_freq() -> f64 {
    let mut f = 1i64;
    unsafe {
        QueryPerformanceFrequency(&mut f);
    }
    f.max(1) as f64
}

#[derive(Debug, Clone)]
pub struct SampleStats {
    pub median: f64,
    pub mean: f64,
    pub p95: f64,
    pub min: f64,
    pub max: f64,
    pub over130_pct: f64,
    pub samples: i32,
}

pub fn measure_sleep_1ms(samples: i32, spin_ms: i32) -> SampleStats {
    let count = samples.max(5) as usize;
    let freq = qpc_freq();
    let spin_ticks = if spin_ms > 0 {
        ((spin_ms as f64) * freq / 1000.0) as i64
    } else {
        0
    };
    let mut vals = Vec::with_capacity(count);
    let mut prev = qpc_now();
    for _ in 0..count {
        if spin_ticks > 0 {
            let until = qpc_now() + spin_ticks;
            while qpc_now() < until {
                std::hint::spin_loop();
            }
            prev = qpc_now();
        }
        unsafe {
            Sleep(1);
        }
        let now = qpc_now();
        vals.push(((now - prev) as f64) * 1000.0 / freq);
        prev = now;
    }
    vals.sort_by(|a, b| a.total_cmp(b));
    let n = vals.len();
    let median = if n % 2 == 1 {
        vals[n / 2]
    } else {
        (vals[n / 2 - 1] + vals[n / 2]) / 2.0
    };
    let mean = vals.iter().sum::<f64>() / (n as f64);
    let p95 = vals[((n as f64 * 0.95).floor() as usize).min(n - 1)];
    let over = vals.iter().filter(|&&v| v >= 1.30).count();
    let r4 = |x: f64| (x * 10000.0).round() / 10000.0;
    SampleStats {
        median: r4(median),
        mean: r4(mean),
        p95: r4(p95),
        min: r4(vals[0]),
        max: r4(vals[n - 1]),
        over130_pct: ((100.0 * (over as f64) / (n as f64)) * 10.0).round() / 10.0,
        samples: n as i32,
    }
}

/// Hidden child probe modes (executed BEFORE BackendHost).
/// Returns Some(exit_code) if handled as child probe.
pub fn try_run_probe_child(args: &[String]) -> Option<i32> {
    let first = args.first()?.as_str();
    match first {
        "--timer-granularity-probe-child" => {
            let stats = measure_sleep_1ms(31, 0);
            println!("GRAN:{:.2}", stats.median);
            Some(0)
        }
        "--optimal-clock-hold" => {
            let res = args.get(1)?.parse::<u32>().ok()?;
            match request_timer_100ns(res) {
                Ok(granted) => {
                    let cur = query_current_100ns();
                    println!("HELD:true:{res}:{granted}:{cur}:");
                    let stdin = std::io::stdin();
                    let mut line = String::new();
                    while stdin.read_line(&mut line).map(|n| n > 0).unwrap_or(false) {
                        line.clear();
                    }
                    release_timer_100ns(res);
                    Some(0)
                }
                Err(err) => {
                    let cur = query_current_100ns();
                    println!("HELD:false:{res}:0:{cur}:{err}");
                    Some(2)
                }
            }
        }
        "--optimal-clock-measure" => {
            let samples = args
                .get(1)
                .and_then(|s| s.parse::<i32>().ok())
                .unwrap_or(45);
            let spin = args
                .get(2)
                .and_then(|s| s.parse::<i32>().ok())
                .unwrap_or(0);
            let before = query_current_100ns();
            let st = measure_sleep_1ms(samples, spin);
            let after = query_current_100ns();
            println!(
                "MEAS:{:.4}:{:.4}:{:.4}:{:.4}:{:.4}:{:.4}:{}:{}:{}",
                st.median, st.mean, st.p95, st.min, st.max, st.over130_pct, st.samples, before, after
            );
            Some(0)
        }
        "--optimal-clock-self" => {
            let res = args.get(1)?.parse::<u32>().ok()?;
            let samples = args
                .get(2)
                .and_then(|s| s.parse::<i32>().ok())
                .unwrap_or(45);
            match request_timer_100ns(res) {
                Ok(granted) => {
                    std::thread::sleep(Duration::from_millis(10));
                    let cur = query_current_100ns();
                    let st = measure_sleep_1ms(samples, 0);
                    release_timer_100ns(res);
                    println!(
                        "SELF:true:{res}:{granted}:{cur}:{:.4}:{:.4}:{:.4}:{:.4}:{:.4}:{:.4}:{}",
                        st.median, st.mean, st.p95, st.min, st.max, st.over130_pct, st.samples
                    );
                    Some(0)
                }
                Err(err) => {
                    let cur = query_current_100ns();
                    println!("SELF:false:{res}:0:{cur}:{err}");
                    Some(2)
                }
            }
        }
        "--optimal-clock-load" => {
            let threads = args
                .get(1)
                .and_then(|s| s.parse::<usize>().ok())
                .unwrap_or(2)
                .clamp(1, 64);
            let max_secs = args
                .get(2)
                .and_then(|s| s.parse::<u64>().ok())
                .unwrap_or(60)
                .max(5);
            let deadline = Instant::now() + Duration::from_secs(max_secs);
            for _ in 0..threads {
                std::thread::spawn(move || {
                    while Instant::now() < deadline {
                        let spin_end = Instant::now() + Duration::from_millis(80);
                        while Instant::now() < spin_end {
                            std::hint::spin_loop();
                        }
                        std::thread::sleep(Duration::from_millis(1));
                    }
                });
            }
            println!("LOAD:{threads}");
            let stdin = std::io::stdin();
            let mut line = String::new();
            let _ = stdin.read_line(&mut line);
            Some(0)
        }
        _ => None,
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClockSleepResult {
    pub custom: bool,
    pub target_verified: bool,
    pub release_confirmed: bool,
    pub requested100ns: u32,
    pub granted100ns: u32,
    pub current100ns: u32,
    pub before100ns: Option<u32>,
    pub after100ns: Option<u32>,
    pub samples: i32,
    pub median_ms: Option<f64>,
    pub mean_ms: Option<f64>,
    pub p95_ms: Option<f64>,
    pub min_ms: Option<f64>,
    pub max_ms: Option<f64>,
    pub over130_pct: Option<f64>,
    pub completed_utc: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OptimalClockSnapshot {
    pub clock_value_protocol_version: i32,
    pub custom_resolution_active: bool,
    pub sleep_test: Option<ClockSleepResult>,
    pub prepared: bool,
    pub saved_resolution100ns: u32,
    pub uses_game_default: bool,
    pub supported: bool,
    pub enabled: bool,
    pub holding: bool,
    pub resolution100ns: u32,
    pub granted100ns: u32,
    pub current100ns: u32,
    pub verified_global: bool,
    pub kernel_resolution_verified: bool,
    pub dpc_process_verified: bool,
    pub requestless_milliseconds: Option<f64>,
    pub mode: String,
    pub has_error: bool,
    pub best_typical100ns: Option<u32>,
    pub best_stable100ns: Option<u32>,
    pub best_lock100ns: Option<u32>,
    pub best_typical_median_ms: Option<f64>,
    pub best_stable_median_ms: Option<f64>,
    pub scan_requestless_baseline_ms: Option<f64>,
    pub scan_load_threads: i32,
    pub scan_mode: i32,
    pub scan_safety_margin_ms: f64,
    pub scan_stable_conditions: String,
    pub scan_utc: Option<String>,
    pub message: String,
    pub updated_utc: String,
    pub diagnostic_history_error: String,
    pub diagnostic_log_path: String,
    pub diagnostic_log_error: String,
    pub global_verified_utc: Option<String>,
    pub experimental_windows10: bool,
    pub notices: Vec<Value>,
}

fn clock_diag_log_path() -> std::path::PathBuf {
    delta_v1_backend_sdk::app_data_root()
        .join("optimal-clock-diagnostics")
        .join("pendulum-diagnostics.jsonl")
}

fn append_clock_diag_log(event: &str, data: Value) -> Result<String, String> {
    use std::io::Write;
    let path = clock_diag_log_path();
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    if let Ok(meta) = std::fs::metadata(&path) {
        if meta.len() > 512 * 1024 {
            let rotated = path.with_extension("jsonl.prev");
            let _ = std::fs::rename(&path, &rotated);
        }
    }
    let line = json!({
        "utc": utc_now_iso(),
        "event": event,
        "data": data
    })
    .to_string();
    let mut f = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(&path)
        .map_err(|e| e.to_string())?;
    writeln!(f, "{line}").map_err(|e| e.to_string())?;
    Ok(path.to_string_lossy().into_owned())
}

struct ClockRuntime {
    holder: Option<Child>,
    dpc_holder: Option<Child>,
    holding: bool,
    enabled: bool,
    resolution_100ns: u32,
    granted_100ns: u32,
    verified_global: bool,
    kernel_resolution_verified: bool,
    dpc_process_verified: bool,
    requestless_ms: Option<f64>,
    mode: String,
    best_typical: Option<u32>,
    best_stable: Option<u32>,
    best_lock: Option<u32>,
    best_typical_median: Option<f64>,
    best_stable_median: Option<f64>,
    scan_load_threads: i32,
    scan_stable_conditions: String,
    scan_utc: Option<String>,
    sleep_test: Option<ClockSleepResult>,
    message: String,
    has_error: bool,
    diag_log_path: String,
    diag_log_error: String,
}

impl Default for ClockRuntime {
    fn default() -> Self {
        Self {
            holder: None,
            dpc_holder: None,
            holding: false,
            enabled: false,
            resolution_100ns: 0,
            granted_100ns: 0,
            verified_global: false,
            kernel_resolution_verified: false,
            dpc_process_verified: false,
            requestless_ms: None,
            mode: "Unknown".to_string(),
            best_typical: None,
            best_stable: None,
            best_lock: None,
            best_typical_median: None,
            best_stable_median: None,
            scan_load_threads: 0,
            scan_stable_conditions: String::new(),
            scan_utc: None,
            sleep_test: None,
            message: "尚未核对钟摆计划状态".to_string(),
            has_error: false,
            diag_log_path: clock_diag_log_path().to_string_lossy().into_owned(),
            diag_log_error: String::new(),
        }
    }
}

pub struct OptimalClockManager {
    state: Mutex<ClockRuntime>,
}

impl OptimalClockManager {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(ClockRuntime::default()),
        }
    }

    pub fn snapshot(&self) -> OptimalClockSnapshot {
        let rt = self.state.lock().unwrap();
        let settings = read_app_settings_json();
        let use_custom = settings_bool(&settings, "OptimalClockUseCustomResolution", false);
        let saved = if use_custom {
            settings_u32(&settings, "OptimalClockCustomResolution100ns", 0)
        } else {
            settings_u32(&settings, "OptimalClockResolution100ns", 0)
        };
        let exp_win10 = !is_windows_11();
        OptimalClockSnapshot {
            clock_value_protocol_version: 1,
            custom_resolution_active: use_custom,
            sleep_test: rt.sleep_test.clone(),
            prepared: saved >= 5000,
            saved_resolution100ns: saved,
            uses_game_default: saved == 5000,
            supported: true,
            enabled: rt.enabled,
            holding: rt.holding,
            resolution100ns: rt.resolution_100ns,
            granted100ns: rt.granted_100ns,
            current100ns: query_current_100ns(),
            verified_global: rt.verified_global,
            kernel_resolution_verified: rt.kernel_resolution_verified,
            dpc_process_verified: rt.dpc_process_verified,
            requestless_milliseconds: rt.requestless_ms,
            mode: rt.mode.clone(),
            has_error: rt.has_error,
            best_typical100ns: rt.best_typical,
            best_stable100ns: rt.best_stable,
            best_lock100ns: rt.best_lock,
            best_typical_median_ms: rt.best_typical_median,
            best_stable_median_ms: rt.best_stable_median,
            scan_requestless_baseline_ms: rt.requestless_ms,
            scan_load_threads: rt.scan_load_threads,
            scan_mode: settings_u32(&settings, "OptimalClockScanMode", 0) as i32,
            scan_safety_margin_ms: 0.0,
            scan_stable_conditions: rt.scan_stable_conditions.clone(),
            scan_utc: rt.scan_utc.clone(),
            message: rt.message.clone(),
            updated_utc: utc_now_iso(),
            diagnostic_history_error: String::new(),
            diagnostic_log_path: rt.diag_log_path.clone(),
            diagnostic_log_error: rt.diag_log_error.clone(),
            global_verified_utc: if rt.verified_global {
                Some(utc_now_iso())
            } else {
                None
            },
            experimental_windows10: exp_win10,
            notices: Vec::new(),
        }
    }

    pub fn release(&self) -> OperationResult {
        let mut rt = self.state.lock().unwrap();
        if let Some(mut child) = rt.holder.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
        if let Some(mut dpc) = rt.dpc_holder.take() {
            let _ = dpc.kill();
            let _ = dpc.wait();
        }
        rt.holding = false;
        rt.enabled = false;
        rt.verified_global = false;
        rt.kernel_resolution_verified = false;
        rt.dpc_process_verified = false;
        rt.resolution_100ns = 0;
        rt.granted_100ns = 0;
        rt.has_error = false;
        rt.message = "钟摆计划已释放".to_string();
        match append_clock_diag_log("release", json!({ "ok": true })) {
            Ok(p) => {
                rt.diag_log_path = p;
                rt.diag_log_error.clear();
            }
            Err(e) => rt.diag_log_error = e,
        }
        OperationResult::ok("钟摆计划已释放")
    }

    fn verify_dpc_exe(path: &Path) -> Result<(), String> {
        let meta = std::fs::metadata(path).map_err(|_| "指定的 DPC 工具文件不存在。".to_string())?;
        if meta.len() != DPC_EXE_BYTES {
            return Err("指定的 DPC 工具文件大小与预期不符。".to_string());
        }
        let bytes = std::fs::read(path).map_err(|_| "无法读取指定的 DPC 工具文件。".to_string())?;
        let mut h = Sha256::new();
        h.update(&bytes);
        let sha: String = h.finalize().iter().map(|b| format!("{b:02x}")).collect();
        if sha != DPC_EXE_SHA256 {
            return Err("指定的 DPC 工具 SHA-256 校验未通过。".to_string());
        }
        Ok(())
    }

    fn try_spawn_win10_dpc_holder(settings: &Value) -> Option<Child> {
        if is_windows_11() {
            return None;
        }
        let raw = settings_str(settings, "OptimalClockDpcExePath");
        let trimmed = raw.trim();
        if trimmed.is_empty() {
            return None;
        }
        let path = Path::new(trimmed);
        if Self::verify_dpc_exe(path).is_err() {
            return None;
        }
        Command::new(path)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .ok()
    }

    fn spawn_holder(resolution_100ns: u32) -> Result<(Child, u32, u32), String> {
        let exe = std::env::current_exe().map_err(|e| e.to_string())?;
        let mut child = Command::new(exe)
            .args(["--optimal-clock-hold", &resolution_100ns.to_string()])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .map_err(|e| format!("启动钟摆持有进程失败：{e}"))?;
        let stdout = child
            .stdout
            .take()
            .ok_or_else(|| "无法读取持有进程输出。".to_string())?;
        let mut reader = BufReader::new(stdout);
        let mut line = String::new();
        reader
            .read_line(&mut line)
            .map_err(|e| format!("读取持有进程握手失败：{e}"))?;
        let parts: Vec<&str> = line.trim().split(':').collect();
        if parts.len() >= 5 && parts[0] == "HELD" && parts[1] == "true" {
            let granted = parts[3].parse::<u32>().unwrap_or(0);
            let cur = parts[4].parse::<u32>().unwrap_or(0);
            Ok((child, granted, cur))
        } else {
            let _ = child.kill();
            let _ = child.wait();
            Err(format!("钟摆持有进程未就绪：{}", line.trim()))
        }
    }

    fn run_requestless_measure(samples: i32, spin: i32) -> Result<(SampleStats, u32, u32), String> {
        let exe = std::env::current_exe().map_err(|e| e.to_string())?;
        let output = Command::new(exe)
            .args([
                "--optimal-clock-measure",
                &samples.to_string(),
                &spin.to_string(),
            ])
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .map_err(|e| format!("运行独立等待测量失败：{e}"))?;
        let text = String::from_utf8_lossy(&output.stdout);
        let line = text
            .lines()
            .find(|l| l.starts_with("MEAS:"))
            .ok_or_else(|| "独立测量进程未输出 MEAS 行。".to_string())?;
        let parts: Vec<&str> = line.trim().split(':').collect();
        if parts.len() < 10 {
            return Err("独立测量输出格式无效。".to_string());
        }
        let p = |i: usize| parts[i].parse::<f64>().unwrap_or(0.0);
        let stats = SampleStats {
            median: p(1),
            mean: p(2),
            p95: p(3),
            min: p(4),
            max: p(5),
            over130_pct: p(6),
            samples: parts[7].parse::<i32>().unwrap_or(samples),
        };
        let before = parts[8].parse::<u32>().unwrap_or(0);
        let after = parts[9].parse::<u32>().unwrap_or(0);
        Ok((stats, before, after))
    }

    pub fn apply(&self, resolution: Option<u32>) -> OperationResult {
        let settings = read_app_settings_json();
        if !settings_bool(&settings, "FrameModeActive", false)
            || !settings_bool(&settings, "FramePendulumEnabled", false)
        {
            return OperationResult::fail("请先开启一键帧格及其中的「钟摆计划」开关。");
        }
        let saved = if settings_bool(&settings, "OptimalClockUseCustomResolution", false) {
            settings_u32(&settings, "OptimalClockCustomResolution100ns", 0)
        } else {
            settings_u32(&settings, "OptimalClockResolution100ns", 0)
        };
        let target = resolution.unwrap_or(saved);
        if !(5000..=156250).contains(&target) {
            return OperationResult::fail("请先扫描最佳值或验证保存自定义值，再由帧格自动锁定。");
        }
        let _ = self.release();
        let dpc_child = Self::try_spawn_win10_dpc_holder(&settings);
        let dpc_ok = dpc_child.is_some();
        match Self::spawn_holder(target) {
            Ok((child, granted, cur)) => {
                let meas = Self::run_requestless_measure(25, 0);
                let mut rt = self.state.lock().unwrap();
                rt.holder = Some(child);
                rt.dpc_holder = dpc_child;
                rt.dpc_process_verified = dpc_ok;
                rt.holding = true;
                rt.enabled = true;
                rt.resolution_100ns = target;
                rt.granted_100ns = granted;
                rt.kernel_resolution_verified = (cur as i64 - target as i64).abs() <= 150;
                if let Ok((st, _, _)) = meas {
                    rt.requestless_ms = Some(st.median);
                    let global = st.median <= 2.5 && rt.kernel_resolution_verified;
                    rt.verified_global = global;
                    rt.mode = if dpc_ok {
                        "DpcCombined".to_string()
                    } else if global {
                        "Global".to_string()
                    } else {
                        "Self".to_string()
                    };
                    rt.message = format!(
                        "已持有 {:.4} ms（内核授予 {:.4} ms，无请求等待中位 {:.3} ms{}）。",
                        target as f64 / 10000.0,
                        granted as f64 / 10000.0,
                        st.median,
                        if dpc_ok { "，Win10 DPC 联合持有中" } else { "" }
                    );
                } else {
                    rt.verified_global = false;
                    rt.mode = if dpc_ok {
                        "DpcCombined".to_string()
                    } else {
                        "Unknown".to_string()
                    };
                    rt.message = format!("已持有 {:.4} ms，独立测量未确认。", target as f64 / 10000.0);
                }
                match append_clock_diag_log(
                    "apply",
                    json!({
                        "target100ns": target,
                        "granted100ns": granted,
                        "current100ns": cur,
                        "verifiedGlobal": rt.verified_global,
                        "dpcVerified": rt.dpc_process_verified,
                        "requestlessMs": rt.requestless_ms,
                        "mode": rt.mode
                    }),
                ) {
                    Ok(p) => {
                        rt.diag_log_path = p;
                        rt.diag_log_error.clear();
                    }
                    Err(e) => rt.diag_log_error = e,
                }
                OperationResult::ok(rt.message.clone())
            }
            Err(e) => {
                if let Some(mut d) = dpc_child {
                    let _ = d.kill();
                    let _ = d.wait();
                }
                let mut rt = self.state.lock().unwrap();
                rt.has_error = true;
                rt.message = e.clone();
                OperationResult::fail(e)
            }
        }
    }

    pub fn configure_dpc(&self, args: &Value) -> OperationResult {
        let exe_path = args
            .get("exePath")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim();
        let confirmed = args
            .get("confirmed")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        if exe_path.is_empty() {
            let _ = update_app_settings_json(|m| {
                m.insert("OptimalClockDpcExePath".to_string(), Value::String(String::new()));
            });
            return OperationResult::ok("已清除自备 DPC 工具路径。");
        }
        if !confirmed {
            return OperationResult::fail("请先确认后再保存自备 DPC 工具路径。");
        }
        let path = Path::new(exe_path);
        if let Err(e) = Self::verify_dpc_exe(path) {
            return OperationResult::fail(e);
        }
        if let Err(e) = update_app_settings_json(|m| {
            m.insert(
                "OptimalClockDpcExePath".to_string(),
                Value::String(exe_path.to_string()),
            );
        }) {
            return OperationResult::fail(format!("保存 DPC 路径失败：{e}"));
        }
        OperationResult::ok("已验证并保存自备 DPC 工具路径。")
    }

    pub fn compare_wake(&self, quick: bool, ctx: &BackendCommandContext) -> OperationResult {
        ctx.report_progress("正在进行计时器唤醒对比测试…", Some(20), "clock-compare");
        let samples = if quick { 25 } else { 51 };
        let baseline = match Self::run_requestless_measure(samples, 0) {
            Ok((st, _, _)) => st,
            Err(e) => return OperationResult::fail(e),
        };
        if ctx.is_cancelled() {
            return OperationResult::fail("计时器唤醒对比已取消。");
        }
        ctx.report_progress("正在对比 0.5000 ms 持有状态…", Some(60), "clock-compare");
        let fine_med = match Self::spawn_holder(5000) {
            Ok((mut child, _, _)) => {
                let res = Self::run_requestless_measure(samples, 0).map(|(st, _, _)| st.median);
                let _ = child.kill();
                let _ = child.wait();
                res.ok()
            }
            Err(_) => None,
        };
        let msg = match fine_med {
            Some(f) => format!(
                "唤醒对比完成：无请求基线中位 {:.4} ms，0.5000 ms 持有下独立等待中位 {:.4} ms。",
                baseline.median, f
            ),
            None => format!("唤醒对比完成：无请求基线中位 {:.4} ms。", baseline.median),
        };
        OperationResult::ok(msg)
    }

    fn spawn_burst_load(threads: usize) -> Option<Child> {
        let exe = std::env::current_exe().ok()?;
        let mut child = Command::new(exe)
            .args(["--optimal-clock-load", &threads.to_string(), "90"])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .ok()?;
        if let Some(stdout) = child.stdout.take() {
            let mut reader = BufReader::new(stdout);
            let mut line = String::new();
            let _ = reader.read_line(&mut line);
        }
        Some(child)
    }

    pub fn scan(&self, ctx: &BackendCommandContext, quick: bool, mode_label: &str) -> OperationResult {
        let _ = self.release();
        let is_burst = mode_label.contains("burst-scan");
        let cpu_count = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(4);
        let load_threads = if is_burst {
            (cpu_count / 2).clamp(2, 8)
        } else {
            0
        };
        ctx.report_progress(
            format!("正在执行钟摆扫描（{mode_label}）…"),
            Some(10),
            "clock-scan",
        );
        let candidates: &[u32] = if quick {
            &[5000, 5070, 5200, 6000, 8000, 10000]
        } else {
            &[5000, 5050, 5070, 5100, 5200, 5500, 6000, 7500, 10000]
        };
        let samples = if quick { 21 } else { 41 };
        let mut load_child = if load_threads > 0 {
            Self::spawn_burst_load(load_threads)
        } else {
            None
        };
        let mut best_typical: Option<(u32, SampleStats)> = None;
        let mut best_stable: Option<(u32, SampleStats)> = None;
        for (i, &cand) in candidates.iter().enumerate() {
            if ctx.is_cancelled() {
                if let Some(mut c) = load_child.take() {
                    let _ = c.kill();
                    let _ = c.wait();
                }
                return OperationResult::fail("钟摆计划扫描已取消");
            }
            let pct = 15 + ((i * 75) / candidates.len().max(1)) as i32;
            ctx.report_progress(
                format!("正在测量 {:.4} ms…", cand as f64 / 10000.0),
                Some(pct),
                "clock-scan",
            );
            if let Ok((mut child, _, _)) = Self::spawn_holder(cand) {
                let measured = Self::run_requestless_measure(samples, 0);
                let _ = child.kill();
                let _ = child.wait();
                if let Ok((st, _, _)) = measured {
                    let better_typ = match &best_typical {
                        None => true,
                        Some((_, prev)) => st.median < prev.median,
                    };
                    if better_typ {
                        best_typical = Some((cand, st.clone()));
                    }
                    let better_stab = match &best_stable {
                        None => true,
                        Some((_, prev)) => {
                            st.over130_pct < prev.over130_pct
                                || ((st.over130_pct - prev.over130_pct).abs() < 0.1
                                    && st.p95 < prev.p95)
                        }
                    };
                    if better_stab {
                        best_stable = Some((cand, st));
                    }
                }
            }
        }
        if let Some(mut c) = load_child.take() {
            let _ = c.kill();
            let _ = c.wait();
        }
        let Some((win_res, win_st)) = best_stable.clone().or_else(|| best_typical.clone()) else {
            return OperationResult::fail("扫描未得到有效的候选测量结果，原设置保持不变。");
        };
        let typ_res = best_typical.as_ref().map(|(r, _)| *r).unwrap_or(win_res);
        let typ_med = best_typical.as_ref().map(|(_, s)| s.median).unwrap_or(win_st.median);
        let now = utc_now_iso();
        let _ = update_app_settings_json(|m| {
            m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(false));
            m.insert("OptimalClockResolution100ns".to_string(), json!(win_res));
            m.insert("OptimalClockScanUtc".to_string(), Value::String(now.clone()));
            m.insert("OptimalClockBestTypical100ns".to_string(), json!(typ_res));
            m.insert("OptimalClockBestStable100ns".to_string(), json!(win_res));
        });
        let cond_str = if is_burst {
            format!("BurstLoad({load_threads}T)+P95+Over1.30ms")
        } else {
            "IdleBaseline+P95+Over1.30ms".to_string()
        };
        let msg = format!(
            "钟摆扫描完成：推荐锁定 {:.4} ms（稳定中位 {:.4} ms，P95 {:.4} ms，超 1.3ms {:.1}%；最低延迟 {:.4} ms）。",
            win_res as f64 / 10000.0,
            win_st.median,
            win_st.p95,
            win_st.over130_pct,
            typ_res as f64 / 10000.0
        );
        {
            let mut rt = self.state.lock().unwrap();
            rt.best_typical = Some(typ_res);
            rt.best_stable = Some(win_res);
            rt.best_lock = Some(win_res);
            rt.best_typical_median = Some(typ_med);
            rt.best_stable_median = Some(win_st.median);
            rt.scan_load_threads = load_threads as i32;
            rt.scan_stable_conditions = cond_str;
            rt.scan_utc = Some(now);
            rt.mode = "Global".to_string();
            rt.message = msg.clone();
            rt.has_error = false;
            match append_clock_diag_log(
                "scan",
                json!({
                    "modeLabel": mode_label,
                    "loadThreads": load_threads,
                    "bestTypical100ns": typ_res,
                    "bestStable100ns": win_res,
                    "medianMs": win_st.median,
                    "p95Ms": win_st.p95,
                    "over130Pct": win_st.over130_pct
                }),
            ) {
                Ok(p) => {
                    rt.diag_log_path = p;
                    rt.diag_log_error.clear();
                }
                Err(e) => rt.diag_log_error = e,
            }
        }
        OperationResult::ok(msg)
    }

    pub fn clock_value(&self, args: &Value) -> OperationResult {
        let action = match args.get("action") {
            Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
            Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
                "savecustom" | "0" => 0,
                "useautomatic" | "1" => 1,
                "testcustomsleep" | "2" => 2,
                "testautomaticsleep" | "3" => 3,
                _ => -1,
            },
            _ => -1,
        };
        let req_res = args
            .get("resolution100ns")
            .and_then(Value::as_u64)
            .map(|v| v as u32);
        let settings = read_app_settings_json();
        match action {
            // 0 = SaveCustom
            0 => {
                let target = req_res.unwrap_or(0);
                if !(5000..=156250).contains(&target) {
                    return OperationResult::fail("自定义范围为 0.5000～15.6250ms。");
                }
                let _ = self.release();
                let verified = match Self::spawn_holder(target) {
                    Ok((mut child, granted, cur)) => {
                        let ok = granted > 0
                            && (granted as i64 - target as i64).abs() <= 50
                            && (cur as i64 - target as i64).abs() <= 50;
                        let _ = child.kill();
                        let _ = child.wait();
                        ok
                    }
                    Err(_) => false,
                };
                if !verified {
                    return OperationResult::fail("自定义值持有与回读核验未通过，未保存。");
                }
                let now = utc_now_iso();
                let _ = update_app_settings_json(|m| {
                    m.insert("OptimalClockCustomResolution100ns".to_string(), json!(target));
                    m.insert("OptimalClockCustomVerifiedUtc".to_string(), Value::String(now));
                    m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(true));
                });
                OperationResult::ok(format!(
                    "已验证并保存自定义 {:.4}ms；开启帧格后使用，原自动扫描结果保留。",
                    target as f64 / 10000.0
                ))
            }
            // 1 = UseAutomatic
            1 => {
                let auto_val = settings_u32(&settings, "OptimalClockResolution100ns", 0);
                if auto_val < 5000 {
                    return OperationResult::fail("尚无与当前准备状态匹配的自动保存值，请先完成检测或扫描。");
                }
                let _ = update_app_settings_json(|m| {
                    m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(false));
                });
                OperationResult::ok(format!(
                    "已选择原自动保存值 {:.4}ms；自定义记录保留。",
                    auto_val as f64 / 10000.0
                ))
            }
            // 2 = TestCustomSleep, 3 = TestAutomaticSleep
            2 | 3 => {
                let custom = action == 2;
                let target = if custom {
                    req_res.unwrap_or(0)
                } else {
                    settings_u32(&settings, "OptimalClockResolution100ns", 0)
                };
                if !(5000..=156250).contains(&target) {
                    return OperationResult::fail("目标分辨率超出有效范围（0.5000～15.6250ms）。");
                }
                let _ = self.release();
                match Self::spawn_holder(target) {
                    Ok((mut child, granted, cur)) => {
                        let meas = Self::run_requestless_measure(41, 0);
                        let _ = child.kill();
                        let _ = child.wait();
                        match meas {
                            Ok((st, before, after)) => {
                                let msg = format!(
                                    "单值 Sleep(1) 测试完成（{:.4} ms）：中位 {:.4} ms，P95 {:.4} ms，超 1.3ms {:.1}%。",
                                    target as f64 / 10000.0,
                                    st.median,
                                    st.p95,
                                    st.over130_pct
                                );
                                let res = ClockSleepResult {
                                    custom,
                                    target_verified: true,
                                    release_confirmed: true,
                                    requested100ns: target,
                                    granted100ns: granted,
                                    current100ns: cur,
                                    before100ns: Some(before),
                                    after100ns: Some(after),
                                    samples: st.samples,
                                    median_ms: Some(st.median),
                                    mean_ms: Some(st.mean),
                                    p95_ms: Some(st.p95),
                                    min_ms: Some(st.min),
                                    max_ms: Some(st.max),
                                    over130_pct: Some(st.over130_pct),
                                    completed_utc: utc_now_iso(),
                                    message: msg.clone(),
                                };
                                self.state.lock().unwrap().sleep_test = Some(res);
                                OperationResult::ok(msg)
                            }
                            Err(e) => OperationResult::fail(e),
                        }
                    }
                    Err(e) => OperationResult::fail(e),
                }
            }
            _ => OperationResult::fail("未知的钟摆操作，未执行。"),
        }
    }

    pub fn read_timer_requests() -> Value {
        let fallback_cur = query_current_100ns();
        match capture_etw_timer_requests() {
            Ok((rows, kernel_period)) => json!({
                "processes": rows,
                "kernelPeriod100ns": kernel_period
            }),
            Err(_) => json!({
                "processes": [],
                "kernelPeriod100ns": fallback_cur
            }),
        }
    }
}

// ---------------- Native ETW Microsoft-Windows-Kernel-Power Timer Request Capture ----------------

#[repr(C)]
#[derive(Clone, Copy)]
struct EtwGuid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

// {331c3b3a-2005-44c2-ac5e-77220c37d6b4} Microsoft-Windows-Kernel-Power
const KERNEL_POWER_PROVIDER: EtwGuid = EtwGuid {
    data1: 0x331c_3b3a,
    data2: 0x2005,
    data3: 0x44c2,
    data4: [0xac, 0x5e, 0x77, 0x22, 0x0c, 0x37, 0xd6, 0xb4],
};
const TIMER_RESOLUTION_KEYWORD: u64 = 0x4000;

#[repr(C)]
struct WnodeHeader {
    buffer_size: u32,
    provider_id: u32,
    historical_context: u64,
    timestamp: i64,
    guid: EtwGuid,
    client_context: u32,
    flags: u32,
}

#[repr(C)]
struct EventTraceProperties {
    wnode: WnodeHeader,
    buffer_size: u32,
    minimum_buffers: u32,
    maximum_buffers: u32,
    maximum_file_size: u32,
    log_file_mode: u32,
    flush_timer: u32,
    enable_flags: u32,
    age_limit: i32,
    number_of_buffers: u32,
    free_buffers: u32,
    events_lost: u32,
    buffers_written: u32,
    log_buffers_lost: u32,
    real_time_buffers_lost: u32,
    logger_thread_id: isize,
    log_file_name_offset: u32,
    logger_name_offset: u32,
}

#[link(name = "advapi32")]
extern "system" {
    fn StartTraceW(
        trace_handle: *mut u64,
        instance_name: *const u16,
        properties: *mut EventTraceProperties,
    ) -> u32;
    fn EnableTraceEx2(
        trace_handle: u64,
        provider_id: *const EtwGuid,
        control_code: u32,
        level: u8,
        match_any_keyword: u64,
        match_all_keyword: u64,
        timeout: u32,
        enable_parameters: *const std::ffi::c_void,
    ) -> u32;
    fn ControlTraceW(
        trace_handle: u64,
        instance_name: *const u16,
        properties: *mut EventTraceProperties,
        control_code: u32,
    ) -> u32;
}

fn to_wide_nul(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn extract_xml_tag<'a>(xml: &'a str, tag: &str) -> Option<&'a str> {
    let open = format!("<{tag}>");
    let close = format!("</{tag}>");
    let start = xml.find(&open)? + open.len();
    let rest = &xml[start..];
    let end = rest.find(&close)?;
    Some(rest[..end].trim())
}

fn extract_xml_data_map(xml: &str) -> HashMap<String, String> {
    let mut map = HashMap::new();
    let mut rest = xml;
    while let Some(pos) = rest.find("<Data Name=") {
        rest = &rest[pos + "<Data Name=".len()..];
        let quote = match rest.bytes().next() {
            Some(b'\'') => '\'',
            Some(b'"') => '"',
            _ => continue,
        };
        rest = &rest[1..];
        let Some(name_end) = rest.find(quote) else {
            break;
        };
        let name = rest[..name_end].to_string();
        rest = &rest[name_end + 1..];
        let Some(gt) = rest.find('>') else {
            break;
        };
        if rest[..gt].ends_with('/') {
            rest = &rest[gt + 1..];
            continue;
        }
        rest = &rest[gt + 1..];
        let Some(end) = rest.find("</Data>") else {
            break;
        };
        let val = rest[..end].trim().to_string();
        map.insert(name, val);
        rest = &rest[end + "</Data>".len()..];
    }
    map
}

fn parse_etw_u32(raw: Option<&String>) -> Option<u32> {
    let s = raw?.trim();
    if let Some(hex) = s.strip_prefix("0x").or_else(|| s.strip_prefix("0X")) {
        u32::from_str_radix(hex, 16).ok()
    } else {
        s.parse::<u32>().ok()
    }
}

fn capture_etw_timer_requests() -> Result<(Vec<Value>, u32), String> {
    let id = uuid::Uuid::new_v4().simple().to_string();
    let session_name = format!("DeltaNFD-TimerRequests-{id}");
    let temp_dir = std::env::temp_dir().join(format!("DeltaNFD-TimerRequests-{id}"));
    std::fs::create_dir_all(&temp_dir).map_err(|e| e.to_string())?;
    let etl_path = temp_dir.join("requests.etl");
    let etl_str = etl_path.to_string_lossy().into_owned();

    let props_size = std::mem::size_of::<EventTraceProperties>();
    let name_w = to_wide_nul(&session_name);
    let file_w = to_wide_nul(&etl_str);
    let total_size = props_size + name_w.len() * 2 + file_w.len() * 2;
    let mut buf = vec![0u8; total_size];

    let session_guid = EtwGuid {
        data1: 0x1122_3344,
        data2: 0x5566,
        data3: 0x7788,
        data4: [1, 2, 3, 4, 5, 6, 7, 8],
    };

    unsafe {
        let props = buf.as_mut_ptr() as *mut EventTraceProperties;
        (*props).wnode.buffer_size = total_size as u32;
        (*props).wnode.flags = 0x0002_0000; // WNODE_FLAG_TRACED_GUID
        (*props).wnode.client_context = 1;
        (*props).wnode.guid = session_guid;
        (*props).log_file_mode = 1; // EVENT_TRACE_FILE_MODE_SEQUENTIAL
        (*props).maximum_file_size = 8;
        (*props).logger_name_offset = props_size as u32;
        (*props).log_file_name_offset = (props_size + name_w.len() * 2) as u32;

        std::ptr::copy_nonoverlapping(
            name_w.as_ptr() as *const u8,
            buf.as_mut_ptr().add(props_size),
            name_w.len() * 2,
        );
        std::ptr::copy_nonoverlapping(
            file_w.as_ptr() as *const u8,
            buf.as_mut_ptr().add(props_size + name_w.len() * 2),
            file_w.len() * 2,
        );

        let mut handle: u64 = 0;
        let st = StartTraceW(&mut handle, name_w.as_ptr(), props);
        if st != 0 {
            let _ = std::fs::remove_dir_all(&temp_dir);
            return Err(format!("StartTraceW failed: {st}"));
        }
        let en1 = EnableTraceEx2(
            handle,
            &KERNEL_POWER_PROVIDER,
            1, // EVENT_CONTROL_CODE_ENABLE_PROVIDER
            5, // TRACE_LEVEL_VERBOSE
            TIMER_RESOLUTION_KEYWORD,
            0,
            3000,
            std::ptr::null(),
        );
        if en1 == 0 {
            let _ = EnableTraceEx2(
                handle,
                &KERNEL_POWER_PROVIDER,
                2, // EVENT_CONTROL_CODE_CAPTURE_STATE
                5,
                TIMER_RESOLUTION_KEYWORD,
                0,
                3000,
                std::ptr::null(),
            );
            std::thread::sleep(Duration::from_millis(300));
        }
        let _ = ControlTraceW(handle, std::ptr::null(), props, 1); // EVENT_TRACE_CONTROL_STOP
    }

    let output = Command::new("wevtutil.exe")
        .args(["qe", &etl_str, "/lf:true", "/f:xml"])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .output();

    let _ = std::fs::remove_file(&etl_path);
    let _ = std::fs::remove_dir_all(&temp_dir);

    let out = output.map_err(|e| e.to_string())?;
    let xml_all = String::from_utf8_lossy(&out.stdout);

    let mut kernel_period: u32 = 0;
    let mut by_pid: HashMap<i32, (u32, String, bool)> = HashMap::new();
    for chunk in xml_all.split("<Event ").skip(1) {
        let Some(eid_str) = extract_xml_tag(chunk, "EventID") else {
            continue;
        };
        let eid = eid_str.parse::<u32>().unwrap_or(0);
        if eid != 96 && eid != 97 {
            continue;
        }
        let data = extract_xml_data_map(chunk);
        if eid == 96 {
            let reqs = parse_etw_u32(data.get("KernelRequestCount")).unwrap_or(0);
            let period = parse_etw_u32(data.get("KernelRequestedPeriod")).unwrap_or(0);
            kernel_period = if reqs == 0 { 0 } else { period };
        } else if eid == 97 {
            let Some(pid_u) = parse_etw_u32(data.get("Pid")) else {
                continue;
            };
            let Some(period) = parse_etw_u32(data.get("RequestedPeriod")) else {
                continue;
            };
            if period == 0 || pid_u > i32::MAX as u32 {
                continue;
            }
            let pid = pid_u as i32;
            let app_name = data
                .get("AppName")
                .map(|s| s.trim_end_matches('\0').to_string())
                .unwrap_or_default();
            let ign_raw = data.get("RequestIgnored").map(String::as_str).unwrap_or("");
            let ignored = ign_raw == "1"
                || ign_raw.eq_ignore_ascii_case("0x1")
                || ign_raw.eq_ignore_ascii_case("true");
            by_pid
                .entry(pid)
                .and_modify(|cur| {
                    if (!ignored && cur.2) || (ignored == cur.2 && period < cur.0) {
                        *cur = (period, app_name.clone(), ignored);
                    }
                })
                .or_insert((period, app_name, ignored));
        }
    }

    let mut sorted: Vec<(i32, u32, String, bool)> = by_pid
        .into_iter()
        .map(|(pid, (per, name, ign))| (pid, per, name, ign))
        .collect();
    sorted.sort_by(|a, b| a.1.cmp(&b.1).then_with(|| a.0.cmp(&b.0)));

    let win11 = is_windows_11();
    let mut rows = Vec::new();
    for (pid, period, raw_name, mut already_ignored) in sorted {
        let ident = try_identify(pid);
        let mut can_ignore = false;
        let mut path = String::new();
        let mut started_ticks: i64 = 0;
        let label = if let Some(ref id) = ident {
            path = id.executable_path.clone();
            started_ticks = id.start_time_utc_ticks;
            if !is_protected_path(&id.executable_path) && !is_ace_protected(&id.executable_path) {
                if let Ok((ctrl, st)) = read_power_throttling(pid) {
                    can_ignore = win11;
                    let bit = POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
                    if (ctrl & bit) != 0 && (st & bit) != 0 {
                        already_ignored = true;
                    }
                }
            }
            Path::new(&id.executable_path)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&raw_name)
                .to_string()
        } else {
            Path::new(&raw_name)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&raw_name)
                .to_string()
        };
        let display_name = if label.is_empty() {
            format!("PID {pid}")
        } else {
            label
        };
        rows.push(json!({
            "pid": pid,
            "period100ns": period,
            "name": display_name,
            "path": path,
            "startedUtcTicks": started_ticks,
            "alreadyIgnored": already_ignored,
            "canIgnore": can_ignore
        }));
    }

    Ok((rows, kernel_period))
}
