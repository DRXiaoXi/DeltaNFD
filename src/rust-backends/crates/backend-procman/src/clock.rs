use crate::capabilities::{
    is_ace_protected, is_protected_path, read_power_throttling, try_identify,
    POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
};
use crate::stores::{
    read_app_settings_json, settings_bool, settings_str, settings_u32, update_app_settings_json,
    utc_now_iso,
};
use delta_v1_backend_sdk::{
    app_data_root, full_windows_path, has_reparse_point_in_chain, BackendCommandContext,
    OperationResult,
};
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
    fn RtlGetVersion(info: *mut OsVersionInfoW) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn QueryPerformanceCounter(lp: *mut i64) -> i32;
    fn QueryPerformanceFrequency(lp: *mut i64) -> i32;
    fn Sleep(ms: u32);
    fn GetCurrentThread() -> isize;
    fn SetThreadGroupAffinity(
        thread: isize,
        group_affinity: *const ThreadGroupAffinity,
        previous_group_affinity: *mut ThreadGroupAffinity,
    ) -> i32;
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ThreadGroupAffinity {
    mask: usize,
    group: u16,
    reserved: [u16; 3],
}

fn pin_current_thread_group_affinity(group: u16, mask: u64) -> bool {
    if mask == 0 {
        return false;
    }
    let aff = ThreadGroupAffinity {
        mask: mask as usize,
        group,
        reserved: [0; 3],
    };
    let mut prev = ThreadGroupAffinity::default();
    unsafe { SetThreadGroupAffinity(GetCurrentThread(), &aff, &mut prev) != 0 }
}

fn sha256_upper_hex(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut out = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut out, "{b:02X}");
    }
    out
}

fn read_windows_version_parts() -> (u32, u32, u32, u32) {
    let mut info = OsVersionInfoW {
        dw_os_version_info_size: std::mem::size_of::<OsVersionInfoW>() as u32,
        dw_major_version: 0,
        dw_minor_version: 0,
        dw_build_number: 0,
        dw_platform_id: 0,
        sz_csd_version: [0; 128],
    };
    let (major, minor, build) =
        if unsafe { RtlGetVersion(&mut info) } == 0 && info.dw_build_number >= 10240 {
            (
                info.dw_major_version,
                info.dw_minor_version,
                info.dw_build_number,
            )
        } else {
            (10, 0, windows_build_number())
        };
    // Read UBR from HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
        KEY_WOW64_64KEY, REG_DWORD,
    };
    let mut ubr = 0u32;
    let sub: Vec<u16> = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion"
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let val: Vec<u16> = "UBR".encode_utf16().chain(std::iter::once(0)).collect();
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            sub.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } == ERROR_SUCCESS
    {
        let mut kind = 0u32;
        let mut data = 0u32;
        let mut size = 4u32;
        let rc = unsafe {
            RegQueryValueExW(
                hkey,
                val.as_ptr(),
                std::ptr::null_mut(),
                &mut kind,
                &mut data as *mut u32 as *mut u8,
                &mut size,
            )
        };
        unsafe { RegCloseKey(hkey) };
        if rc == ERROR_SUCCESS && kind == REG_DWORD {
            ubr = data;
        }
    }
    (major, minor, build, ubr)
}

fn win10_dpc_platform_id(settings: &Value) -> String {
    let dpc_path = settings_str(settings, "OptimalClockDpcExePath").trim();
    if dpc_path.is_empty() {
        return String::new();
    }
    let (major, minor, build, ubr) = read_windows_version_parts();
    let canonical = full_windows_path(Path::new(dpc_path));
    let source_id = sha256_upper_hex(canonical.to_uppercase().as_bytes());
    format!("win10-dpc-exe-v1/{major}.{minor}.{build}.{ubr}/{DPC_EXE_SHA256}/{source_id}")
}

fn compute_custom_platform(settings: &Value) -> String {
    if is_windows_11() {
        let (major, minor, build, _) = read_windows_version_parts();
        format!("win11-custom-v1/{major}.{minor}.{build}.0")
    } else {
        let base = win10_dpc_platform_id(settings);
        if base.is_empty() {
            String::new()
        } else {
            format!("{base}/custom-v1")
        }
    }
}

fn compute_scan_platform(settings: &Value, is_algorithm_scan: bool) -> String {
    if is_windows_11() {
        // PendulumFramePolicy.AutomaticPrepared requires OptimalClockScanPlatform == "" on Win11.
        String::new()
    } else {
        let base = win10_dpc_platform_id(settings);
        if base.is_empty() {
            String::new()
        } else if is_algorithm_scan {
            format!("{base}/algorithms-v1")
        } else {
            base
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct ClockEnvStepDisk {
    key: String,
    identity: String,
    original: String,
    applied: String,
    #[serde(default)]
    attempted: bool,
    #[serde(default)]
    verified: bool,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct ClockEnvBackupDisk {
    schema: i32,
    id: String,
    kind: String,
    machine: String,
    sid: String,
    entry_id: String,
    inheritance: String,
    boot_id: String,
    phase: String,
    updated_utc: String,
    steps: Vec<ClockEnvStepDisk>,
}

/// Escapes a JSON string identically to .NET `System.Text.Encodings.Web.JavaScriptEncoder.Default`.
fn write_dotnet_default_escaped_json_string(out: &mut String, s: &str) {
    use std::fmt::Write as _;
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str(r"\u0022"),
            '\\' => out.push_str(r"\\"),
            '\u{0008}' => out.push_str(r"\b"),
            '\u{000C}' => out.push_str(r"\f"),
            '\n' => out.push_str(r"\n"),
            '\r' => out.push_str(r"\r"),
            '\t' => out.push_str(r"\t"),
            '&' => out.push_str(r"\u0026"),
            '<' => out.push_str(r"\u003C"),
            '>' => out.push_str(r"\u003E"),
            '+' => out.push_str(r"\u002B"),
            '\'' => out.push_str(r"\u0027"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04X}", c as u32);
            }
            c if (c as u32) >= 0x7F => {
                let mut utf16 = [0u16; 2];
                for unit in c.encode_utf16(&mut utf16) {
                    let _ = write!(out, "\\u{unit:04X}");
                }
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

/// Normalizes an ISO-8601 timestamp to match .NET `System.Text.Json` `DateTimeOffset` serialization:
/// `Z`/`z` becomes `+00:00`, fractional seconds are trimmed of trailing zeros (up to 7 digits),
/// and `+` is NOT escaped to `\u002B` (matching `Utf8JsonWriter.WriteStringValue(DateTimeOffset)`).
fn normalize_dotnet_datetime_offset(raw: &str) -> String {
    let s = raw.trim();
    let Some(t_pos) = s.find('T').or_else(|| s.find('t')) else {
        return s.to_string();
    };
    let date_part = &s[..t_pos];
    let rest = &s[t_pos + 1..];
    let (time_body, tz_part) = if let Some(stripped) = rest.strip_suffix('Z').or_else(|| rest.strip_suffix('z')) {
        (stripped, "+00:00")
    } else if let Some(pos) = rest.rfind(|c| c == '+' || c == '-') {
        (&rest[..pos], &rest[pos..])
    } else {
        (rest, "+00:00")
    };
    let normalized_time = if let Some((hms, frac)) = time_body.split_once('.') {
        let clamped = if frac.len() > 7 { &frac[..7] } else { frac };
        let trimmed = clamped.trim_end_matches('0');
        if trimmed.is_empty() {
            hms.to_string()
        } else {
            format!("{hms}.{trimmed}")
        }
    } else {
        time_body.to_string()
    };
    format!("{date_part}T{normalized_time}{tz_part}")
}

fn serialize_clock_env_backup_csharp_compact(b: &ClockEnvBackupDisk) -> String {
    use std::fmt::Write as _;
    let restored = b.phase == "Restored";
    let settled = b.phase == "Applied" || b.phase == "Restored";
    let attempted = b.steps.iter().any(|s| s.attempted);
    let updated_utc = normalize_dotnet_datetime_offset(&b.updated_utc);

    let mut out = String::with_capacity(512);
    out.push_str(r#"{"Schema":"#);
    let _ = write!(&mut out, "{}", b.schema);
    out.push_str(r#","Id":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.id);
    out.push_str(r#","Kind":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.kind);
    out.push_str(r#","Machine":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.machine);
    out.push_str(r#","Sid":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.sid);
    out.push_str(r#","EntryId":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.entry_id);
    out.push_str(r#","Inheritance":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.inheritance);
    out.push_str(r#","BootId":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.boot_id);
    out.push_str(r#","Phase":"#);
    write_dotnet_default_escaped_json_string(&mut out, &b.phase);
    out.push_str(r#","UpdatedUtc":""#);
    // DateTimeOffset is written directly by Utf8JsonWriter without escaping `+`.
    for ch in updated_utc.chars() {
        match ch {
            '"' => out.push_str(r"\u0022"),
            '\\' => out.push_str(r"\\"),
            c => out.push(c),
        }
    }
    out.push_str(r#"","Steps":["#);
    for (idx, step) in b.steps.iter().enumerate() {
        if idx > 0 {
            out.push(',');
        }
        out.push_str(r#"{"Key":"#);
        write_dotnet_default_escaped_json_string(&mut out, &step.key);
        out.push_str(r#","Identity":"#);
        write_dotnet_default_escaped_json_string(&mut out, &step.identity);
        out.push_str(r#","Original":"#);
        write_dotnet_default_escaped_json_string(&mut out, &step.original);
        out.push_str(r#","Applied":"#);
        write_dotnet_default_escaped_json_string(&mut out, &step.applied);
        out.push_str(r#","Attempted":"#);
        out.push_str(if step.attempted { "true" } else { "false" });
        out.push_str(r#","Verified":"#);
        out.push_str(if step.verified { "true" } else { "false" });
        out.push('}');
    }
    out.push_str(r#"],"Restored":"#);
    out.push_str(if restored { "true" } else { "false" });
    out.push_str(r#","Settled":"#);
    out.push_str(if settled { "true" } else { "false" });
    out.push_str(r#","Attempted":"#);
    out.push_str(if attempted { "true" } else { "false" });
    out.push('}');
    out
}

fn compute_clock_env_backup_digest(b: &ClockEnvBackupDisk) -> String {
    let compact = serialize_clock_env_backup_csharp_compact(b);
    sha256_upper_hex(compact.as_bytes())
}

fn clock_environment_store_dir() -> std::path::PathBuf {
    if std::env::var("DELTANFD_BACKEND_ISOLATED_ROOT")
        .ok()
        .is_some_and(|s| !s.trim().is_empty())
    {
        return app_data_root().join("DeltaNFD Clock Environment");
    }
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    Path::new(&base).join("DeltaNFD Clock Environment")
}

fn read_clock_environment_revision_in(dir: &Path) -> String {
    if !dir.is_dir() {
        return String::new();
    }
    let mut digests: Vec<String> = Vec::new();
    for kind in ["source", "hpet"] {
        let p = dir.join(format!("{kind}.json"));
        if !p.is_file() {
            continue;
        }
        let Ok(raw) = std::fs::read(&p) else {
            continue;
        };
        let slice = raw.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&raw);
        let Ok(backup) = serde_json::from_slice::<ClockEnvBackupDisk>(slice) else {
            continue;
        };
        digests.push(compute_clock_env_backup_digest(&backup));
    }
    if digests.is_empty() {
        return String::new();
    }
    match serde_json::to_string(&digests) {
        Ok(arr_json) => sha256_upper_hex(arr_json.as_bytes()),
        Err(_) => String::new(),
    }
}

fn read_clock_environment_revision() -> String {
    read_clock_environment_revision_in(&clock_environment_store_dir())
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
    // RtlGetVersion ignores application manifests and returns the true Windows build on Win10 & Win11.
    let mut info = OsVersionInfoW {
        dw_os_version_info_size: std::mem::size_of::<OsVersionInfoW>() as u32,
        dw_major_version: 0,
        dw_minor_version: 0,
        dw_build_number: 0,
        dw_platform_id: 0,
        sz_csd_version: [0; 128],
    };
    if unsafe { RtlGetVersion(&mut info) } == 0 && info.dw_build_number >= 10240 {
        return info.dw_build_number;
    }
    // Fallback to HKLM CurrentBuildNumber if RtlGetVersion ever fails.
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
        KEY_WOW64_64KEY,
    };
    let sub: Vec<u16> = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion"
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let val: Vec<u16> = "CurrentBuildNumber"
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, sub.as_ptr(), 0, KEY_READ | KEY_WOW64_64KEY, &mut hkey) }
        == ERROR_SUCCESS
    {
        let mut kind = 0u32;
        let mut size = 64u32;
        let mut buf = vec![0u8; size as usize];
        let rc = unsafe {
            RegQueryValueExW(
                hkey,
                val.as_ptr(),
                std::ptr::null_mut(),
                &mut kind,
                buf.as_mut_ptr(),
                &mut size,
            )
        };
        unsafe {
            RegCloseKey(hkey);
        }
        if rc == ERROR_SUCCESS && size >= 2 {
            let u16s: Vec<u16> = buf[..size as usize]
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
            if let Ok(b) = String::from_utf16_lossy(&u16s[..end]).trim().parse::<u32>() {
                return b;
            }
        }
    }
    0
}

pub fn is_windows_11() -> bool {
    windows_build_number() >= 22000
}

/// Lightweight read-only probe checking whether a global 0.5ms timer request is observable
/// from an independent requestless child process. Returns (before_100ns, reachable, median_ms).
pub fn probe_global_timer_reachability() -> Option<(u32, bool, f64)> {
    let before = query_current_100ns();
    let (mut child, _granted, _cur) = OptimalClockManager::spawn_holder(5000).ok()?;
    let meas = OptimalClockManager::run_requestless_measure(11, 0);
    let _ = child.kill();
    let _ = child.wait();
    let (st, _, _) = meas.ok()?;
    let reachable = st.median <= 2.5;
    Some((before, reachable, st.median))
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
            if let Some(aff_arg) = args.get(3) {
                if let Some((g_str, m_str)) = aff_arg.split_once(':') {
                    if let (Ok(g), Ok(m)) = (
                        g_str.parse::<u16>(),
                        u64::from_str_radix(m_str.trim_start_matches("0x"), 16),
                    ) {
                        let _ = pin_current_thread_group_affinity(g, m);
                    }
                }
            }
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

pub(crate) fn parse_resolution_100ns(args: &Value) -> Result<Option<u32>, String> {
    let Some(raw) = args.get("resolution100ns") else {
        return Ok(None);
    };
    if raw.is_null() {
        return Ok(None);
    }
    let Some(v) = raw.as_u64() else {
        return Err("resolution100ns 参数格式无效或为负数。".to_string());
    };
    u32::try_from(v)
        .map(Some)
        .map_err(|_| "resolution100ns 超出 32 位无符号整数范围。".to_string())
}

impl OptimalClockManager {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(ClockRuntime::default()),
        }
    }

    pub fn snapshot(&self) -> OptimalClockSnapshot {
        let mut rt = self.state.lock().unwrap();
        // Detect unexpectedly exited holder children via try_wait()!
        if let Some(ref mut child) = rt.holder {
            if matches!(child.try_wait(), Ok(Some(_)) | Err(_)) {
                rt.holder = None;
                rt.holding = false;
                rt.verified_global = false;
                rt.kernel_resolution_verified = false;
                rt.has_error = true;
                rt.message = "钟摆持有进程已异常退出，请重新同步帧格。".to_string();
            }
        }
        if let Some(ref mut dpc) = rt.dpc_holder {
            if matches!(dpc.try_wait(), Ok(Some(_)) | Err(_)) {
                rt.dpc_holder = None;
                rt.dpc_process_verified = false;
            }
        }
        let settings = read_app_settings_json();
        let use_custom = settings_bool(&settings, "OptimalClockUseCustomResolution", false);
        let saved = if use_custom {
            settings_u32(&settings, "OptimalClockCustomResolution100ns", 0)
        } else {
            settings_u32(&settings, "OptimalClockResolution100ns", 0)
        };
        let exp_win10 = !is_windows_11();
        let has_verified_meta = if use_custom {
            !settings_str(&settings, "OptimalClockCustomVerifiedUtc")
                .trim()
                .is_empty()
        } else {
            !settings_str(&settings, "OptimalClockScanUtc")
                .trim()
                .is_empty()
                || settings_u32(&settings, "OptimalClockBestStable100ns", 0) >= 5000
                || saved == 5000
        };
        OptimalClockSnapshot {
            clock_value_protocol_version: 1,
            custom_resolution_active: use_custom,
            sleep_test: rt.sleep_test.clone(),
            prepared: (5000..=156250).contains(&saved) && has_verified_meta,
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
        Self::run_requestless_measure_with_affinity(samples, spin, None)
    }

    fn run_requestless_measure_with_affinity(
        samples: i32,
        spin: i32,
        affinity: Option<(u16, u64)>,
    ) -> Result<(SampleStats, u32, u32), String> {
        let exe = std::env::current_exe().map_err(|e| e.to_string())?;
        let mut args = vec![
            "--optimal-clock-measure".to_string(),
            samples.to_string(),
            spin.to_string(),
        ];
        if let Some((group, mask)) = affinity {
            if mask != 0 {
                args.push(format!("{group}:0x{mask:X}"));
            }
        }
        let output = Command::new(exe)
            .args(&args)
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

    pub fn is_ready_for_timer_ignore(&self) -> bool {
        let mut rt = self.state.lock().unwrap();
        if !rt.holding || rt.has_error || rt.resolution_100ns < 5000 {
            return false;
        }
        let holder_alive = match rt.holder.as_mut() {
            Some(child) => matches!(child.try_wait(), Ok(None)),
            None => false,
        };
        if !holder_alive {
            return false;
        }
        let cur = query_current_100ns();
        if cur == 0 {
            return false;
        }
        if rt.dpc_process_verified && !rt.verified_global {
            return cur <= 10000;
        }
        if !rt.verified_global {
            return false;
        }
        cur <= rt.resolution_100ns.saturating_add(150)
    }

    fn current_holding_resolution(&self) -> Option<u32> {
        let mut rt = self.state.lock().unwrap();
        if !rt.holding || rt.resolution_100ns < 5000 {
            return None;
        }
        let alive = rt
            .holder
            .as_mut()
            .is_some_and(|c| matches!(c.try_wait(), Ok(None)));
        alive.then_some(rt.resolution_100ns)
    }

    fn restore_previous_hold_if_frame_active(&self, prev_res: Option<u32>) {
        if let Some(res) = prev_res {
            let settings = read_app_settings_json();
            if settings_bool(&settings, "FrameModeActive", false)
                && settings_bool(&settings, "FramePendulumEnabled", true)
            {
                let _ = self.apply(Some(res));
            }
        }
    }

    /// Auto-apply or release Optimal Clock in sync with Frame Mode + FramePendulumEnabled.
    pub fn sync_for_frame(&self, settings: &Value) -> OperationResult {
        if !settings_bool(settings, "FrameModeActive", false)
            || !settings_bool(settings, "FramePendulumEnabled", true)
        {
            return self.release();
        }
        let use_custom = settings_bool(settings, "OptimalClockUseCustomResolution", false);
        let saved = if use_custom {
            settings_u32(settings, "OptimalClockCustomResolution100ns", 0)
        } else {
            settings_u32(settings, "OptimalClockResolution100ns", 0)
        };
        let has_verified_meta = if use_custom {
            !settings_str(settings, "OptimalClockCustomVerifiedUtc")
                .trim()
                .is_empty()
        } else {
            !settings_str(settings, "OptimalClockScanUtc")
                .trim()
                .is_empty()
                || settings_u32(settings, "OptimalClockBestStable100ns", 0) >= 5000
        };
        if !(5000..=156250).contains(&saved) || !has_verified_meta {
            let _ = self.release();
            let mut rt = self.state.lock().unwrap();
            rt.has_error = false;
            rt.message = "帧格已开启；请先扫描最佳值或验证保存自定义值。".to_string();
            return OperationResult::ok(rt.message.clone());
        }
        // If already holding this exact target and holder child is still alive, keep holding cleanly.
        {
            let mut rt = self.state.lock().unwrap();
            if rt.holding && rt.resolution_100ns == saved {
                if let Some(ref mut child) = rt.holder {
                    if matches!(child.try_wait(), Ok(None)) {
                        return OperationResult::ok(rt.message.clone());
                    }
                }
            }
        }
        self.apply(Some(saved))
    }

    pub fn apply(&self, resolution: Option<u32>) -> OperationResult {
        let settings = read_app_settings_json();
        if !settings_bool(&settings, "FrameModeActive", false)
            || !settings_bool(&settings, "FramePendulumEnabled", true)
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
                rt.kernel_resolution_verified =
                    cur > 0 && cur <= target.saturating_add(150);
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
            if let Err(e) = update_app_settings_json(|m| {
                m.insert("OptimalClockDpcExePath".to_string(), Value::String(String::new()));
                m.insert(
                    "OptimalClockDpcAcceptedSha".to_string(),
                    Value::String(String::new()),
                );
            }) {
                return OperationResult::fail(format!("清除 DPC 路径失败：{e}"));
            }
            return OperationResult::ok("已清除自备 DPC 工具路径。");
        }
        if !confirmed {
            return OperationResult::fail("请先确认后再保存自备 DPC 工具路径。");
        }
        let path = Path::new(exe_path);
        if has_reparse_point_in_chain(path) {
            return OperationResult::fail("DPC 文件与记录路径不能经过重解析点。");
        }
        if let Err(e) = Self::verify_dpc_exe(path) {
            return OperationResult::fail(e);
        }
        let canonical = full_windows_path(path);
        if let Err(e) = update_app_settings_json(|m| {
            m.insert(
                "OptimalClockDpcExePath".to_string(),
                Value::String(canonical.clone()),
            );
            m.insert(
                "OptimalClockDpcAcceptedSha".to_string(),
                Value::String(DPC_EXE_SHA256.to_string()),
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
        let compatibility_only = ctx
            .args
            .get("compatibilityOnly")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let prev_hold = if compatibility_only {
            self.current_holding_resolution()
        } else {
            None
        };
        let _ = self.release();
        let res = self.scan_inner(ctx, quick, mode_label, compatibility_only);
        if compatibility_only {
            self.restore_previous_hold_if_frame_active(prev_hold);
        }
        res
    }

    fn scan_inner(
        &self,
        ctx: &BackendCommandContext,
        quick: bool,
        mode_label: &str,
        compatibility_only: bool,
    ) -> OperationResult {
        let is_burst = mode_label.contains("burst-scan");
        let dpc_algorithm_scan = ctx
            .args
            .get("dpcAlgorithmScan")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let scan_mode: i32 = if mode_label == "procman.clock.burst-scan.v1" {
            2 // FirstPassing
        } else if is_burst {
            3 // FullRange
        } else {
            match ctx.args.get("scanMode") {
                Some(Value::Number(n)) => n.as_i64().unwrap_or(0).clamp(0, 3) as i32,
                Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
                    "stablelatency" | "stable" | "1" => 1,
                    "firstpassing" | "2" => 2,
                    "fullrange" | "3" => 3,
                    _ => 0,
                },
                _ => 0,
            }
        };

        // Parse optional sampling CPU / affinity mask args (burst-scan.v4/v5/v6/v7).
        let mut sampling_affinity: Option<(u16, u64)> = None;
        let mut sampling_cpu_json: Option<Value> = None;
        let mut sampling_mask_json: Option<Value> = None;
        if mode_label == "procman.clock.burst-scan.v4" {
            sampling_affinity = Some((0, 1u64 << 0));
        } else if mode_label == "procman.clock.burst-scan.v5" {
            sampling_affinity = Some((0, 1u64 << 2));
        } else if let Some(aff) = ctx.args.get("affinity").and_then(Value::as_object) {
            let group = aff
                .get("group")
                .or_else(|| aff.get("Group"))
                .and_then(Value::as_u64)
                .unwrap_or(0) as u16;
            let mask = aff
                .get("mask")
                .or_else(|| aff.get("Mask"))
                .and_then(Value::as_u64)
                .unwrap_or(0);
            if mask == 0 {
                return OperationResult::fail("采样处理器掩码无效（不能为空）。");
            }
            sampling_affinity = Some((group, mask));
            sampling_mask_json = Some(json!({ "Group": group, "Mask": mask }));
        } else if let Some(cpu) = ctx.args.get("cpu").and_then(Value::as_object) {
            let group = cpu
                .get("group")
                .or_else(|| cpu.get("Group"))
                .and_then(Value::as_u64)
                .unwrap_or(0) as u16;
            let index = cpu
                .get("index")
                .or_else(|| cpu.get("Index"))
                .and_then(Value::as_i64)
                .unwrap_or(-1);
            if !(0..64).contains(&index) {
                return OperationResult::fail("采样逻辑 CPU 编号无效（需在 0–63 范围内）。");
            }
            let mask = 1u64 << (index as u32);
            sampling_affinity = Some((group, mask));
            sampling_cpu_json = Some(json!({ "Group": group, "Index": index }));
            sampling_mask_json = Some(json!({ "Group": group, "Mask": mask }));
        }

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
        let candidates: &[u32] = if is_burst {
            if quick {
                &[5000, 5050, 5100, 5200, 5300, 5500, 5800, 6000]
            } else {
                &[5000, 5030, 5060, 5100, 5130, 5200, 5300, 5400, 5500, 5700, 6000]
            }
        } else if quick {
            &[5100, 5130, 5200, 5500, 6000, 8000, 10000]
        } else {
            &[5100, 5130, 5200, 5300, 5500, 6000, 7500, 10000]
        };
        let samples = if quick { 21 } else { 41 };
        let mut load_child = if load_threads > 0 {
            Self::spawn_burst_load(load_threads)
        } else {
            None
        };
        let mut best_typical: Option<(u32, SampleStats)> = None;
        let mut best_stable: Option<(u32, SampleStats)> = None;
        let mut first_passing: Option<(u32, SampleStats)> = None;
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
                let measured =
                    Self::run_requestless_measure_with_affinity(samples, 0, sampling_affinity);
                let holder_alive = matches!(child.try_wait(), Ok(None));
                let _ = child.kill();
                let _ = child.wait();
                if holder_alive {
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
                            best_stable = Some((cand, st.clone()));
                        }
                        if scan_mode == 2
                            && first_passing.is_none()
                            && st.over130_pct <= 5.0
                            && st.median <= 1.25
                        {
                            first_passing = Some((cand, st));
                            break;
                        }
                    }
                }
            }
        }
        if let Some(mut c) = load_child.take() {
            let _ = c.kill();
            let _ = c.wait();
        }
        let chosen = match scan_mode {
            2 => first_passing.or_else(|| best_stable.clone()).or_else(|| best_typical.clone()),
            0 => best_typical.clone().or_else(|| best_stable.clone()),
            _ => best_stable.clone().or_else(|| best_typical.clone()),
        };
        let Some((win_res, win_st)) = chosen else {
            return OperationResult::fail("扫描未得到有效的候选测量结果，原设置保持不变。");
        };
        let typ_res = best_typical.as_ref().map(|(r, _)| *r).unwrap_or(win_res);
        let typ_med = best_typical.as_ref().map(|(_, s)| s.median).unwrap_or(win_st.median);
        let now = utc_now_iso();
        let current_settings = read_app_settings_json();
        let scan_platform =
            compute_scan_platform(&current_settings, is_burst || dpc_algorithm_scan);
        let scan_env = read_clock_environment_revision();
        if !compatibility_only {
            if let Err(e) = update_app_settings_json(|m| {
                m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(false));
                m.insert("OptimalClockResolution100ns".to_string(), json!(win_res));
                m.insert("OptimalClockScanUtc".to_string(), Value::String(now.clone()));
                m.insert("OptimalClockBestTypical100ns".to_string(), json!(typ_res));
                m.insert("OptimalClockBestStable100ns".to_string(), json!(win_res));
                m.insert("OptimalClockScanMode".to_string(), json!(scan_mode));
                m.insert(
                    "OptimalClockScanPlatform".to_string(),
                    Value::String(scan_platform.clone()),
                );
                m.insert(
                    "OptimalClockScanEnvironment".to_string(),
                    Value::String(scan_env.clone()),
                );
                m.insert(
                    "OptimalClockScanLoadThreads".to_string(),
                    json!(load_threads as i32),
                );
                if let Some(ref c) = sampling_cpu_json {
                    m.insert("OptimalClockSamplingCpu".to_string(), c.clone());
                }
                if let Some(ref mk) = sampling_mask_json {
                    m.insert("OptimalClockSamplingMask".to_string(), mk.clone());
                }
            }) {
                return OperationResult::fail(format!("扫描结果保存失败：{e}"));
            }
        }
        let cond_str = if is_burst {
            format!("BurstLoad({load_threads}T)+Mode({scan_mode})+P95+Over1.30ms")
        } else if scan_mode == 1 {
            "StableLatency+P95+Over1.30ms".to_string()
        } else {
            "LowestLatency+P95+Over1.30ms".to_string()
        };
        let msg = if compatibility_only {
            format!(
                "钟摆兼容性检测完成（未改写原设置）：参考锁定 {:.4} ms（稳定中位 {:.4} ms，P95 {:.4} ms，超 1.3ms {:.1}%；最低延迟 {:.4} ms）。",
                win_res as f64 / 10000.0,
                win_st.median,
                win_st.p95,
                win_st.over130_pct,
                typ_res as f64 / 10000.0
            )
        } else {
            format!(
                "钟摆扫描完成：推荐锁定 {:.4} ms（稳定中位 {:.4} ms，P95 {:.4} ms，超 1.3ms {:.1}%；最低延迟 {:.4} ms）。",
                win_res as f64 / 10000.0,
                win_st.median,
                win_st.p95,
                win_st.over130_pct,
                typ_res as f64 / 10000.0
            )
        };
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
                    "scanMode": scan_mode,
                    "dpcAlgorithmScan": dpc_algorithm_scan,
                    "samplingAffinity": sampling_affinity,
                    "scanPlatform": scan_platform,
                    "scanEnvironment": scan_env,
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
        let req_res = match parse_resolution_100ns(args) {
            Ok(v) => v,
            Err(e) => return OperationResult::fail(e),
        };
        let settings = read_app_settings_json();
        match action {
            // 0 = SaveCustom
            0 => {
                let target = req_res.unwrap_or(0);
                if !(5000..=156250).contains(&target) {
                    return OperationResult::fail("自定义范围为 0.5000～15.6250ms。");
                }
                let prev_hold = self.current_holding_resolution();
                let _ = self.release();
                let verified = match Self::spawn_holder(target) {
                    Ok((mut child, granted, cur)) => {
                        let ok = granted > 0
                            && granted <= target.saturating_add(50)
                            && cur > 0
                            && cur <= target.saturating_add(50);
                        let _ = child.kill();
                        let _ = child.wait();
                        ok
                    }
                    Err(_) => false,
                };
                if !verified {
                    self.restore_previous_hold_if_frame_active(prev_hold);
                    return OperationResult::fail("自定义值持有与回读核验未通过，未保存。");
                }
                let now = utc_now_iso();
                let custom_platform = compute_custom_platform(&settings);
                let custom_env = read_clock_environment_revision();
                if let Err(e) = update_app_settings_json(|m| {
                    m.insert("OptimalClockCustomResolution100ns".to_string(), json!(target));
                    m.insert("OptimalClockCustomVerifiedUtc".to_string(), Value::String(now));
                    m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(true));
                    m.insert(
                        "OptimalClockCustomPlatform".to_string(),
                        Value::String(custom_platform),
                    );
                    m.insert(
                        "OptimalClockCustomEnvironment".to_string(),
                        Value::String(custom_env),
                    );
                }) {
                    self.restore_previous_hold_if_frame_active(prev_hold);
                    return OperationResult::fail(format!("保存自定义钟摆分辨率失败：{e}"));
                }
                self.restore_previous_hold_if_frame_active(prev_hold);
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
                if let Err(e) = update_app_settings_json(|m| {
                    m.insert("OptimalClockUseCustomResolution".to_string(), Value::Bool(false));
                }) {
                    return OperationResult::fail(format!("切换回自动扫描值失败：{e}"));
                }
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
                let prev_hold = self.current_holding_resolution();
                let _ = self.release();
                // Read system timer resolution BEFORE spawning holder so `before100ns` is the true pre-hold baseline!
                let before_hold = query_current_100ns();
                let op_result = match Self::spawn_holder(target) {
                    Ok((mut child, granted, cur)) => {
                        let meas = Self::run_requestless_measure(41, 0);
                        // Detect if holder exited prematurely before killing it!
                        let holder_stayed_alive = matches!(child.try_wait(), Ok(None));
                        let _ = child.kill();
                        let exited = child.wait().is_ok();
                        std::thread::sleep(Duration::from_millis(30));
                        let after_release = query_current_100ns();
                        match meas {
                            Ok((st, _during_before, _after)) => {
                                let target_verified = holder_stayed_alive
                                    && granted > 0
                                    && granted <= target.saturating_add(150)
                                    && cur > 0
                                    && cur <= target.saturating_add(150);
                                let release_confirmed = exited
                                    && after_release > 0
                                    && (after_release + 150 >= before_hold
                                        || target >= before_hold
                                        || after_release != cur);
                                let msg = format!(
                                    "单值 Sleep(1) 测试完成（{:.4} ms）：中位 {:.4} ms，P95 {:.4} ms，超 1.3ms {:.1}%{}{}。",
                                    target as f64 / 10000.0,
                                    st.median,
                                    st.p95,
                                    st.over130_pct,
                                    if holder_stayed_alive {
                                        ""
                                    } else {
                                        "（持有进程在测试期间提前退出）"
                                    },
                                    if release_confirmed {
                                        ""
                                    } else {
                                        "（释放后系统时钟未确认回退）"
                                    }
                                );
                                let res = ClockSleepResult {
                                    custom,
                                    target_verified,
                                    release_confirmed,
                                    requested100ns: target,
                                    granted100ns: granted,
                                    current100ns: cur,
                                    before100ns: Some(before_hold),
                                    after100ns: Some(after_release),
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
                };
                self.restore_previous_hold_if_frame_active(prev_hold);
                op_result
            }
            _ => OperationResult::fail("未知的钟摆操作，未执行。"),
        }
    }

    pub fn read_timer_requests() -> Result<Value, String> {
        capture_etw_timer_requests().map(|(rows, kernel_period)| {
            json!({
                "processes": rows,
                "kernelPeriod100ns": kernel_period
            })
        })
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

    let session_id = uuid::Uuid::new_v4();
    let (d1, d2, d3, d4) = session_id.as_fields();
    let session_guid = EtwGuid {
        data1: d1,
        data2: d2,
        data3: d3,
        data4: *d4,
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
            return Err(if st == 5 { "Windows 拒绝启动定时器跟踪，请检查管理员权限（StartTraceW failed: 5）。".into() }
                else { format!("StartTraceW failed: {st}") });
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
        let capture = if en1 == 0 {
            EnableTraceEx2(
                handle,
                &KERNEL_POWER_PROVIDER,
                2, // EVENT_CONTROL_CODE_CAPTURE_STATE
                5,
                TIMER_RESOLUTION_KEYWORD,
                0,
                3000,
                std::ptr::null(),
            )
        } else { 0 };
        if en1 == 0 && capture == 0 {
            std::thread::sleep(Duration::from_millis(300));
        }
        let stop = ControlTraceW(handle, std::ptr::null(), props, 1); // EVENT_TRACE_CONTROL_STOP
        if let Err(e) = check_timer_trace(en1, capture, stop, (*props).events_lost, (*props).log_buffers_lost) {
            if stop == 0 { let _ = std::fs::remove_dir_all(&temp_dir); }
            return Err(e);
        }
    }

    let tool = std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap_or_else(|| r"C:\Windows".into()))
        .join("System32").join("wevtutil.exe");
    let output = Command::new(tool)
        .args(["qe", &etl_str, "/lf:true", "/f:xml", "/uni:true"])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .output();

    let _ = std::fs::remove_file(&etl_path);
    let _ = std::fs::remove_dir_all(&temp_dir);

    let out = output.map_err(|e| e.to_string())?;
    if !out.status.success() { return Err(format!("wevtutil 读取跟踪失败（{}）。", out.status)); }
    let xml = decode_timer_xml(&out.stdout)?;
    parse_timer_survey(&xml)
}

fn check_timer_trace(enable:u32, capture:u32, stop:u32, lost:u32, buffers:u32) -> Result<(),String> {
    if stop != 0 { return Err(format!("关闭 ETW 跟踪失败（{stop}）。")); }
    if enable != 0 { return Err(format!("启用定时器事件失败（{enable}）。")); }
    if capture != 0 { return Err(format!("采集定时器状态失败（{capture}）。")); }
    if lost != 0 || buffers != 0 { return Err("ETW 事件丢失，无法确认完整请求列表。".into()); }
    Ok(())
}

fn decode_timer_xml(bytes:&[u8]) -> Result<String,String> {
    if bytes.starts_with(&[0xff,0xfe]) || bytes.get(1) == Some(&0) {
        if bytes.len() % 2 != 0 { return Err("定时器 XML 字节不完整。".into()); }
        let words:Vec<_> = bytes.chunks_exact(2).map(|b|u16::from_le_bytes([b[0],b[1]])).collect();
        return String::from_utf16(&words).map_err(|e|e.to_string());
    }
    String::from_utf8(bytes.to_vec()).map_err(|e|e.to_string())
}

fn parse_timer_survey(xml_all:&str) -> Result<(Vec<Value>,u32),String> {
    let mut kernel_period = None;
    let mut by_pid: HashMap<i32, (u32, String, bool)> = HashMap::new();
    for chunk in xml_all.split("<Event ").skip(1) {
        if !chunk.contains("</Event>") { return Err("定时器事件记录不完整。".into()); }
        let eid = extract_xml_tag(chunk, "EventID").and_then(|v|v.parse::<u32>().ok())
            .ok_or("无法解析跟踪事件编号。")?;
        if eid != 96 && eid != 97 {
            continue;
        }
        let data = extract_xml_data_map(chunk);
        if eid == 96 {
            let reqs = parse_etw_u32(data.get("KernelRequestCount")).ok_or("未读到内核定时器请求数。")?;
            kernel_period = Some(if reqs == 0 { 0 } else {
                parse_etw_u32(data.get("KernelRequestedPeriod")).filter(|p| *p > 0).ok_or("内核定时器周期无效。")?
            });
        } else if eid == 97 {
            let pid_u = parse_etw_u32(data.get("Pid")).filter(|p| *p > 0 && *p <= i32::MAX as u32)
                .ok_or("定时器事件进程编号无效。")?;
            let period = parse_etw_u32(data.get("RequestedPeriod")).filter(|p| *p > 0)
                .ok_or("进程定时器周期无效。")?;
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

    let kernel_period = kernel_period.ok_or("未采集到完整的内核定时器状态，无法确认请求数量。")?;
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

#[cfg(test)]
mod clock_tests {
    #[test]
    fn timer_failures_are_not_empty_surveys() {
        for (a,b,c,d,e) in [(5,0,0,0,0),(0,5,0,0,0),(0,0,5,0,0),(0,0,0,1,0),(0,0,0,0,1)] {
            assert!(super::check_timer_trace(a,b,c,d,e).is_err());
        }
        let valid = "<Event xmlns='test'><EventID>96</EventID><Data Name='KernelRequestCount'>0</Data></Event>";
        let bytes:Vec<u8> = valid.encode_utf16().flat_map(u16::to_le_bytes).collect();
        assert_eq!(super::parse_timer_survey(&super::decode_timer_xml(&bytes).unwrap()).unwrap(),(vec![],0));
        for bad in ["", "garbage", "<Event xmlns='test'><EventID>96</EventID></Event>",
                    "<Event xmlns='test'><EventID>97</EventID></Event>"] {
            assert!(super::parse_timer_survey(bad).is_err());
        }
        assert!(super::parse_timer_survey(&valid.replace(">0<", ">1<")).is_err());
        assert!(super::parse_timer_survey(&valid.replace("</Event>", "")).is_err());
    }

    use super::*;

    #[test]
    fn parse_resolution_100ns_rejects_u64_truncation_and_invalid_values() {
        assert_eq!(parse_resolution_100ns(&json!({})).unwrap(), None);
        assert_eq!(parse_resolution_100ns(&json!({ "resolution100ns": null })).unwrap(), None);
        assert_eq!(parse_resolution_100ns(&json!({ "resolution100ns": 5000 })).unwrap(), Some(5000));

        let wrapped = (1i64 << 32) | 5000;
        assert!(parse_resolution_100ns(&json!({ "resolution100ns": wrapped })).is_err());
        assert!(parse_resolution_100ns(&json!({ "resolution100ns": -1 })).is_err());
    }

    #[test]
    fn clock_environment_digest_and_revision_match_csharp_golden_vector() {
        assert_eq!(
            normalize_dotnet_datetime_offset("2026-12-17T12:34:56Z"),
            "2026-12-17T12:34:56+00:00"
        );
        assert_eq!(
            normalize_dotnet_datetime_offset("2026-12-17T12:34:56.1234567Z"),
            "2026-12-17T12:34:56.1234567+00:00"
        );
        assert_eq!(
            normalize_dotnet_datetime_offset("2026-12-17T12:34:56.1200000+00:00"),
            "2026-12-17T12:34:56.12+00:00"
        );
        assert_eq!(
            normalize_dotnet_datetime_offset("2026-12-17T12:34:56.0000000+00:00"),
            "2026-12-17T12:34:56+00:00"
        );
        assert_eq!(
            normalize_dotnet_datetime_offset("2026-12-17T20:34:56.5+08:00"),
            "2026-12-17T20:34:56.5+08:00"
        );

        let mut esc = String::new();
        write_dotnet_default_escaped_json_string(&mut esc, "a&b<c>d+e'f\"g\\h中");
        assert_eq!(esc, r#""a\u0026b\u003Cc\u003Ed\u002Be\u0027f\u0022g\\h\u4E2D""#);

        let backup = ClockEnvBackupDisk {
            schema: 4,
            id: "0123456789abcdef0123456789abcdef".to_string(),
            kind: "hpet".to_string(),
            machine: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA".to_string(),
            sid: "S-1-5-21-1-2-3-1001".to_string(),
            entry_id: String::new(),
            inheritance: String::new(),
            boot_id: "1234567890".to_string(),
            phase: "Applied".to_string(),
            updated_utc: "2026-12-17T12:34:56.1230000Z".to_string(),
            steps: vec![ClockEnvStepDisk {
                key: r"ACPI\PNP0103\2&daba3ff&0".to_string(),
                identity: "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB".to_string(),
                original: "enabled".to_string(),
                applied: "disabled".to_string(),
                attempted: true,
                verified: true,
            }],
        };
        let compact = serialize_clock_env_backup_csharp_compact(&backup);
        assert_eq!(
            compact,
            r#"{"Schema":4,"Id":"0123456789abcdef0123456789abcdef","Kind":"hpet","Machine":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","Sid":"S-1-5-21-1-2-3-1001","EntryId":"","Inheritance":"","BootId":"1234567890","Phase":"Applied","UpdatedUtc":"2026-12-17T12:34:56.123+00:00","Steps":[{"Key":"ACPI\\PNP0103\\2\u0026daba3ff\u00260","Identity":"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB","Original":"enabled","Applied":"disabled","Attempted":true,"Verified":true}],"Restored":false,"Settled":true,"Attempted":true}"#
        );
        // Exact SHA-256 Digest & Revision generated by .NET 10 System.Text.Json
        let digest = compute_clock_env_backup_digest(&backup);
        assert_eq!(
            digest,
            "1B11CB002741A77FC5FACDFCD1B4EC095EF0E6D169494DEA2092C9007DAB7CE1"
        );

        // Test BOM-prefixed disk file produces exact C# ClockEnvironmentRevision
        let dir = std::env::temp_dir().join(format!(
            "deltanfd-clock-rev-test-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let mut bytes = vec![0xEF, 0xBB, 0xBF];
        bytes.extend_from_slice(compact.as_bytes());
        std::fs::write(dir.join("hpet.json"), bytes).unwrap();
        let rev = read_clock_environment_revision_in(&dir);
        assert_eq!(
            rev,
            "FFBD88D0A1B1967A0C000E7AE43E12477F396DE21B6850954B0EA784172ED498"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }
}
