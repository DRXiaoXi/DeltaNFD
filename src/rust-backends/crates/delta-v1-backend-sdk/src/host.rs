use crate::emergency::emergency_block_reason;
use crate::modules::BackendModuleSpec;
use crate::paths::{configure_isolated_from_env, set_host_data_directory};
use crate::pipe::{connect_named_pipe, PipeConnectError, PipeWriter, ReadFrameError};
use crate::protocol::{
    encode_pong, encode_progress, encode_ready, encode_result, encode_status, parse_cancel,
    parse_hello, parse_invoke, BackendFrame, BackendFrameType, BackendProgress, BackendReady,
    BackendResult, BackendStatus, OperationResult, PROTOCOL_MINOR,
};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::File;
use std::io::Read;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc};
use std::time::{Duration, Instant};
use uuid::Uuid;
use windows_sys::Win32::Foundation::FILETIME;
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetProcessTimes, SetPriorityClass, SetProcessShutdownParameters,
};

pub const APP_VERSION_NUMERIC: &str = "0.9700.0";

pub const EXIT_OK: i32 = 0;
pub const EXIT_USAGE: i32 = 2;
pub const EXIT_HANDSHAKE: i32 = 3;
pub const EXIT_PIPE: i32 = 4;
pub const EXIT_PROTOCOL: i32 = 5;

/// Difference between Windows FILETIME epoch (1601-01-01) and .NET DateTime epoch (0001-01-01) in 100ns ticks.
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const MAX_PROCESSED_REQUESTS: usize = 4096;

struct BoundedRequestHistory {
    set: HashSet<Uuid>,
    order: VecDeque<Uuid>,
    cap: usize,
}

impl BoundedRequestHistory {
    fn new(cap: usize) -> Self {
        Self {
            set: HashSet::new(),
            order: VecDeque::new(),
            cap: cap.max(1),
        }
    }

    fn insert(&mut self, id: Uuid) -> bool {
        if !self.set.insert(id) {
            return false;
        }
        self.order.push_back(id);
        while self.order.len() > self.cap {
            if let Some(oldest) = self.order.pop_front() {
                self.set.remove(&oldest);
            }
        }
        true
    }
}

#[derive(Clone, Default)]
pub struct CancelToken {
    cancelled: Arc<AtomicBool>,
}

impl CancelToken {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
    }

    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }
}

#[derive(Debug, Clone, Default)]
pub struct CapabilityVersions {
    pub game_installation_scope_version: i32,
    pub clock_value_version: i32,
    pub manual_asd_version: i32,
    pub clock_environment_version: i32,
    pub nv_settings_save_version: i32,
    pub nv_display_container_version: i32,
    pub rtss_installer_version: i32,
    pub rtss_location_version: i32,
}

pub struct BackendCommandContext {
    pub command: String,
    pub args: Value,
    pub session_id: Uuid,
    pub request_id: Uuid,
    pub data_directory: String,
    cancel: CancelToken,
    module_id: String,
    writer: PipeWriter,
}

impl BackendCommandContext {
    pub fn is_cancelled(&self) -> bool {
        self.cancel.is_cancelled()
    }

    pub fn cancel_token(&self) -> CancelToken {
        self.cancel.clone()
    }

    pub fn report_progress(&self, message: impl Into<String>, percent: Option<i32>, stage: impl Into<String>) {
        let progress = BackendProgress {
            percent,
            message: message.into(),
            stage: stage.into(),
        };
        if let Ok(frame) = encode_progress(&self.module_id, self.session_id, self.request_id, &progress) {
            self.writer.safe_write_frame(&frame);
        }
    }

    pub fn arg_str(&self, name: &str) -> &str {
        self.args
            .get(name)
            .and_then(Value::as_str)
            .unwrap_or("")
    }

    pub fn arg_bool(&self, name: &str, fallback: bool) -> bool {
        self.args
            .get(name)
            .and_then(Value::as_bool)
            .unwrap_or(fallback)
    }

    pub fn arg_i64(&self, name: &str, fallback: i64) -> i64 {
        self.args
            .get(name)
            .and_then(Value::as_i64)
            .unwrap_or(fallback)
    }
}

pub type CommandHandler = Arc<dyn Fn(&BackendCommandContext) -> BackendResult + Send + Sync>;
pub type StatusSourceFn = Box<dyn Fn() -> Option<BackendStatus> + Send>;
pub type OnStoppingFn = Box<dyn FnOnce() -> OperationResult + Send>;
pub type SelfCheckFn = Box<dyn FnOnce() -> i32>;
pub type EmergencyBlockFn = Arc<dyn Fn(&str) -> Option<String> + Send + Sync>;

pub struct BackendHostOptions {
    pub module: BackendModuleSpec,
    pub module_version: String,
    pub capabilities: CapabilityVersions,
    pub handlers: HashMap<String, CommandHandler>,
    pub handshake_timeout: Duration,
    pub command_grace: Duration,
    pub initial_priority_class: Option<u32>,
    pub status_source: Option<StatusSourceFn>,
    pub status_interval: Duration,
    pub status_while_busy: bool,
    pub self_check: Option<SelfCheckFn>,
    pub on_stopping: Option<OnStoppingFn>,
    pub emergency_block: Option<EmergencyBlockFn>,
}

impl BackendHostOptions {
    pub fn new(module: BackendModuleSpec) -> Self {
        Self {
            module,
            module_version: APP_VERSION_NUMERIC.to_string(),
            capabilities: CapabilityVersions::default(),
            handlers: HashMap::new(),
            handshake_timeout: Duration::from_secs(10),
            command_grace: Duration::from_secs(30),
            initial_priority_class: None,
            status_source: None,
            status_interval: Duration::from_secs(1),
            status_while_busy: false,
            self_check: None,
            on_stopping: None,
            emergency_block: Some(Arc::new(emergency_block_reason)),
        }
    }

    pub fn register<F>(&mut self, command: impl Into<String>, handler: F)
    where
        F: Fn(&BackendCommandContext) -> BackendResult + Send + Sync + 'static,
    {
        self.handlers.insert(command.into(), Arc::new(handler));
    }
}

fn get_arg<'a>(args: &'a [String], flag: &str) -> Option<&'a str> {
    args.iter()
        .position(|a| a == flag)
        .and_then(|i| args.get(i + 1))
        .map(String::as_str)
}

pub fn current_process_start_utc_ticks() -> Result<i64, String> {
    let mut creation = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut exit = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut kernel = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let mut user = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let ok = unsafe {
        GetProcessTimes(
            GetCurrentProcess(),
            &mut creation,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    };
    if ok == 0 {
        return Err(format!(
            "GetProcessTimes 失败：{}",
            std::io::Error::last_os_error()
        ));
    }
    let ft = ((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64);
    Ok((ft as i64) + DOTNET_FILETIME_EPOCH_TICKS)
}

pub fn current_exe_path_and_sha256() -> Result<(String, String), String> {
    let exe = std::env::current_exe().map_err(|e| format!("无法确定后端自身路径：{e}"))?;
    let mut file = File::open(&exe).map_err(|e| format!("无法读取后端自身映像：{e}"))?;
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 64 * 1024];
    loop {
        let n = file
            .read(&mut buf)
            .map_err(|e| format!("计算后端自身哈希失败：{e}"))?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    let digest = hasher.finalize();
    let mut hex = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut hex, "{b:02x}");
    }
    Ok((exe.to_string_lossy().into_owned(), hex))
}

enum HostEvent {
    Frame(BackendFrame),
    ProtocolError,
    PipeClosed,
    CommandDone {
        request_id: Uuid,
        command: String,
        result: BackendResult,
    },
}

struct InFlight {
    request_id: Uuid,
    cancel: CancelToken,
    deadline: Instant,
    handle: Option<std::thread::JoinHandle<()>>,
}

pub fn run_backend_host(mut options: BackendHostOptions, args: &[String]) -> i32 {
    if let Err(msg) = configure_isolated_from_env() {
        eprintln!("隔离测试数据根拒绝：{msg}");
        return EXIT_USAGE;
    }

    // Strict 1-to-1 handler <-> whitelist validation (even before --describe, matching C#).
    for cmd in options.handlers.keys() {
        if !options.module.commands.contains(cmd) {
            eprintln!(
                "处理器命令“{cmd}”不在模块 {} 白名单内，拒绝启动。",
                options.module.id
            );
            return EXIT_PROTOCOL;
        }
    }
    for cmd in &options.module.commands {
        if !options.handlers.contains_key(cmd) {
            eprintln!(
                "模块 {} 的白名单命令“{cmd}”未注册处理器，拒绝启动。",
                options.module.id
            );
            return EXIT_PROTOCOL;
        }
    }

    if args.iter().any(|a| a == "--describe") {
        let (line1, line2) = options.module.describe_lines();
        println!("{line1}");
        println!("{line2}");
        return EXIT_OK;
    }

    if args.iter().any(|a| a == "--self-check") {
        if let Some(self_check) = options.self_check.take() {
            return self_check();
        }
    }

    let Some(module_arg) = get_arg(args, "--backend") else {
        return EXIT_USAGE;
    };
    let Some(pipe_name) = get_arg(args, "--pipe") else {
        return EXIT_USAGE;
    };
    let Some(host_pid) = get_arg(args, "--host-pid")
        .and_then(|s| s.parse::<u32>().ok())
        .filter(|p| *p > 0)
    else {
        return EXIT_USAGE;
    };

    if module_arg != options.module.id || pipe_name.trim().is_empty() {
        return EXIT_USAGE;
    }

    // Configure Windows process shutdown order (backend = 0x200, frontend = 0x300).
    unsafe {
        let _ = SetProcessShutdownParameters(0x200, 0);
    }

    if let Some(prio) = options.initial_priority_class {
        unsafe {
            let _ = SetPriorityClass(GetCurrentProcess(), prio);
        }
    }

    serve(options, pipe_name, host_pid)
}

fn serve(mut options: BackendHostOptions, pipe_name: &str, host_pid: u32) -> i32 {
    let (mut reader, writer) = match connect_named_pipe(pipe_name, host_pid, Duration::from_secs(15))
    {
        Ok(pair) => pair,
        Err(PipeConnectError::ServerPidMismatch { .. }) => return EXIT_HANDSHAKE,
        Err(PipeConnectError::Io(_)) => return EXIT_PIPE,
    };

    // ---- Handshake: await host hello ----
    let hello_frame = match reader.read_frame(Some(options.handshake_timeout)) {
        Ok(f) => f,
        Err(_) => return EXIT_HANDSHAKE,
    };
    if hello_frame.frame_type != BackendFrameType::Hello || hello_frame.module != options.module.id
    {
        return EXIT_HANDSHAKE;
    }
    let hello = match parse_hello(&hello_frame.payload) {
        Ok(h) => h,
        Err(_) => return EXIT_HANDSHAKE,
    };
    set_host_data_directory(&hello.data_directory);

    let session_id = hello_frame.session_id;
    let start_ticks = match current_process_start_utc_ticks() {
        Ok(t) => t,
        Err(_) => return EXIT_HANDSHAKE,
    };
    let (image_path, image_sha256) = match current_exe_path_and_sha256() {
        Ok(pair) => pair,
        Err(_) => return EXIT_HANDSHAKE,
    };

    let ready = BackendReady {
        nonce: hello.nonce,
        module: options.module.id.clone(),
        module_version: options.module_version.clone(),
        protocol_minor: PROTOCOL_MINOR,
        pid: std::process::id() as i32,
        start_time_utc_ticks: start_ticks,
        image_path,
        image_sha256,
        game_installation_scope_version: options.capabilities.game_installation_scope_version,
        clock_value_version: options.capabilities.clock_value_version,
        manual_asd_version: options.capabilities.manual_asd_version,
        clock_environment_version: options.capabilities.clock_environment_version,
        nv_settings_save_version: options.capabilities.nv_settings_save_version,
        nv_display_container_version: options.capabilities.nv_display_container_version,
        rtss_installer_version: options.capabilities.rtss_installer_version,
        rtss_location_version: options.capabilities.rtss_location_version,
    };

    let ready_bytes = match encode_ready(&options.module.id, session_id, hello_frame.request_id, &ready) {
        Ok(b) => b,
        Err(_) => return EXIT_PROTOCOL,
    };
    if writer.write_frame(&ready_bytes).is_err() {
        return EXIT_PIPE;
    }

    // ---- Spawn pipe reader thread ----
    let (tx, rx) = mpsc::channel::<HostEvent>();
    let reader_tx = tx.clone();
    std::thread::spawn(move || loop {
        match reader.read_frame(None) {
            Ok(frame) => {
                if reader_tx.send(HostEvent::Frame(frame)).is_err() {
                    break;
                }
            }
            Err(ReadFrameError::Contract(_)) => {
                let _ = reader_tx.send(HostEvent::ProtocolError);
                break;
            }
            Err(ReadFrameError::Eof | ReadFrameError::Io(_) | ReadFrameError::Timeout) => {
                let _ = reader_tx.send(HostEvent::PipeClosed);
                break;
            }
        }
    });

    // ---- Main event loop ----
    let mut processed_requests = BoundedRequestHistory::new(MAX_PROCESSED_REQUESTS);
    let mut in_flight: Option<InFlight> = None;
    let mut exit_code = EXIT_OK;
    let mut stop_requested = false;
    let mut next_status_at = Instant::now() + options.status_interval;

    loop {
        if stop_requested {
            break;
        }

        // Compute next wake-up timeout (command timeout or status heartbeat).
        let now = Instant::now();
        let mut wake_at: Option<Instant> = None;

        if let Some(ref flight) = in_flight {
            if now >= flight.deadline {
                flight.cancel.cancel();
            } else {
                wake_at = Some(flight.deadline);
            }
        }

        let want_status = options.status_source.is_some()
            && (in_flight.is_none() || options.status_while_busy);
        if want_status {
            wake_at = Some(match wake_at {
                Some(w) => w.min(next_status_at),
                None => next_status_at,
            });
        }

        let recv_result = match wake_at {
            Some(target) => {
                let dur = target.saturating_duration_since(Instant::now());
                rx.recv_timeout(dur)
            }
            None => rx.recv().map_err(|_| mpsc::RecvTimeoutError::Disconnected),
        };

        match recv_result {
            Err(mpsc::RecvTimeoutError::Timeout) => {
                let now2 = Instant::now();
                if let Some(ref flight) = in_flight {
                    if now2 >= flight.deadline {
                        flight.cancel.cancel();
                    }
                }
                if want_status && now2 >= next_status_at {
                    next_status_at = now2 + options.status_interval;
                    if let Some(ref source) = options.status_source {
                        if let Some(mut status) = source() {
                            if let Some(ref flight) = in_flight {
                                status = BackendStatus::busy(flight.request_id, status.data);
                            }
                            if let Ok(bytes) = encode_status(
                                &options.module.id,
                                session_id,
                                Uuid::new_v4(),
                                &status,
                            ) {
                                writer.safe_write_frame(&bytes);
                            }
                        }
                    }
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                break;
            }
            Ok(HostEvent::PipeClosed) => {
                if let Some(ref flight) = in_flight {
                    flight.cancel.cancel();
                }
                break;
            }
            Ok(HostEvent::ProtocolError) => {
                if let Some(ref flight) = in_flight {
                    flight.cancel.cancel();
                }
                exit_code = EXIT_PROTOCOL;
                break;
            }
            Ok(HostEvent::CommandDone {
                request_id,
                command,
                result,
            }) => {
                if let Ok(bytes) = encode_result(&options.module.id, session_id, request_id, &result) {
                    writer.safe_write_frame(&bytes);
                }
                if let Some(mut finished) = in_flight.take() {
                    if let Some(h) = finished.handle.take() {
                        let _ = h.join();
                    }
                }
                if options.module.exit_after_commands.contains(&command) {
                    break;
                }
            }
            Ok(HostEvent::Frame(frame)) => {
                if frame.session_id != session_id {
                    if let Some(ref flight) = in_flight {
                        flight.cancel.cancel();
                    }
                    exit_code = EXIT_PROTOCOL;
                    break;
                }

                match frame.frame_type {
                    BackendFrameType::Invoke => {
                        let invoke = match parse_invoke(&frame.payload) {
                            Ok(inv) => inv,
                            Err(e) => {
                                let res = BackendResult::failed("invoke.malformed", e.0);
                                if let Ok(bytes) = encode_result(
                                    &options.module.id,
                                    session_id,
                                    frame.request_id,
                                    &res,
                                ) {
                                    writer.safe_write_frame(&bytes);
                                }
                                continue;
                            }
                        };

                        if in_flight.is_some() {
                            let res = BackendResult::failed(
                                "backend.busy",
                                "后端正在执行上一请求，已拒绝并发调用。",
                            );
                            if let Ok(bytes) = encode_result(
                                &options.module.id,
                                session_id,
                                frame.request_id,
                                &res,
                            ) {
                                writer.safe_write_frame(&bytes);
                            }
                            continue;
                        }

                        if !options.module.commands.contains(&invoke.command) {
                            let res = BackendResult::failed(
                                "command.not-allowed",
                                format!(
                                    "命令“{}”不在模块 {} 白名单内。",
                                    invoke.command, options.module.id
                                ),
                            );
                            if let Ok(bytes) = encode_result(
                                &options.module.id,
                                session_id,
                                frame.request_id,
                                &res,
                            ) {
                                writer.safe_write_frame(&bytes);
                            }
                            continue;
                        }

                        if !processed_requests.insert(frame.request_id) {
                            let res = BackendResult::failed(
                                "request.duplicate",
                                "重复的 requestId，已拒绝。",
                            );
                            if let Ok(bytes) = encode_result(
                                &options.module.id,
                                session_id,
                                frame.request_id,
                                &res,
                            ) {
                                writer.safe_write_frame(&bytes);
                            }
                            continue;
                        }

                        let Some(handler) = options.handlers.get(&invoke.command).cloned() else {
                            let res = BackendResult::failed(
                                "command.not-implemented",
                                format!("命令“{}”尚未实现。", invoke.command),
                            );
                            if let Ok(bytes) = encode_result(
                                &options.module.id,
                                session_id,
                                frame.request_id,
                                &res,
                            ) {
                                writer.safe_write_frame(&bytes);
                            }
                            continue;
                        };

                        if let Some(ref block_fn) = options.emergency_block {
                            if let Some(reason) = block_fn(&invoke.command) {
                                let res = BackendResult::failed("emergency-policy.blocked", reason);
                                if let Ok(bytes) = encode_result(
                                    &options.module.id,
                                    session_id,
                                    frame.request_id,
                                    &res,
                                ) {
                                    writer.safe_write_frame(&bytes);
                                }
                                continue;
                            }
                        }

                        let cancel = CancelToken::new();
                        let timeout = options.module.timeout_for(&invoke.command)
                            + options.command_grace;
                        let deadline = Instant::now() + timeout;
                        let ctx = BackendCommandContext {
                            command: invoke.command.clone(),
                            args: invoke.args,
                            session_id,
                            request_id: frame.request_id,
                            data_directory: hello.data_directory.clone(),
                            cancel: cancel.clone(),
                            module_id: options.module.id.clone(),
                            writer: writer.clone(),
                        };
                        let done_tx = tx.clone();
                        let cmd_name = invoke.command.clone();
                        let req_id = frame.request_id;
                        let handle = std::thread::spawn(move || {
                            let result = match std::panic::catch_unwind(std::panic::AssertUnwindSafe(
                                || handler(&ctx),
                            )) {
                                Ok(r) => r,
                                Err(_) => BackendResult::failed(
                                    "command.failed",
                                    "执行异常：后端命令发生内部 panic。",
                                ),
                            };
                            let _ = done_tx.send(HostEvent::CommandDone {
                                request_id: req_id,
                                command: cmd_name,
                                result,
                            });
                        });

                        in_flight = Some(InFlight {
                            request_id: frame.request_id,
                            cancel,
                            deadline,
                            handle: Some(handle),
                        });
                    }

                    BackendFrameType::Cancel => {
                        let referenced = match parse_cancel(&frame.payload) {
                            Ok(id) => id,
                            Err(e) => {
                                let res = BackendResult::failed("cancel.malformed", e.0);
                                if let Ok(bytes) = encode_result(
                                    &options.module.id,
                                    session_id,
                                    frame.request_id,
                                    &res,
                                ) {
                                    writer.safe_write_frame(&bytes);
                                }
                                continue;
                            }
                        };
                        if let Some(ref flight) = in_flight {
                            if flight.request_id == referenced {
                                flight.cancel.cancel();
                            }
                        }
                    }

                    BackendFrameType::Stop => {
                        stop_requested = true;
                        if let Some(ref flight) = in_flight {
                            flight.cancel.cancel();
                        }
                    }

                    BackendFrameType::Ping => {
                        if let Ok(bytes) =
                            encode_pong(&options.module.id, session_id, frame.request_id)
                        {
                            writer.safe_write_frame(&bytes);
                        }
                    }

                    _ => {
                        // Ignore inapplicable host->backend frames (matching C#).
                    }
                }
            }
        }
    }

    // ---- Drain any in-flight command before reporting stopped (never exit mid-mutation) ----
    if let Some(mut flight) = in_flight.take() {
        flight.cancel.cancel();
        let drain_deadline = Instant::now() + Duration::from_secs(15);
        let mut received_result = false;
        while !received_result {
            let wait = drain_deadline.saturating_duration_since(Instant::now());
            match rx.recv_timeout(wait) {
                Ok(HostEvent::CommandDone {
                    request_id, result, ..
                }) if request_id == flight.request_id => {
                    if let Ok(bytes) =
                        encode_result(&options.module.id, session_id, request_id, &result)
                    {
                        writer.safe_write_frame(&bytes);
                    }
                    received_result = true;
                }
                Ok(_) => {}
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    // Non-cancellable system op still running: wait until it finishes (matching C# line 518).
                    while let Ok(ev) = rx.recv() {
                        if let HostEvent::CommandDone {
                            request_id, result, ..
                        } = ev
                        {
                            if request_id == flight.request_id {
                                if let Ok(bytes) = encode_result(
                                    &options.module.id,
                                    session_id,
                                    request_id,
                                    &result,
                                ) {
                                    writer.safe_write_frame(&bytes);
                                }
                                break;
                            }
                        }
                    }
                    received_result = true;
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
        }
        if let Some(h) = flight.handle.take() {
            let _ = h.join();
        }
    }

    // ---- Run OnStopping cleanup hook and emit final status(stopped) ----
    let cleanup_data: Option<Value> = options.on_stopping.take().map(|hook| {
        let outcome = match std::panic::catch_unwind(std::panic::AssertUnwindSafe(hook)) {
            Ok(op) => op,
            Err(_) => OperationResult::fail("后端收尾恢复未确认：内部异常。"),
        };
        serde_json::to_value(outcome).unwrap_or(Value::Null)
    });

    if exit_code != EXIT_PROTOCOL {
        let stopped = BackendStatus::stopped(cleanup_data);
        if let Ok(bytes) = encode_status(&options.module.id, session_id, Uuid::new_v4(), &stopped) {
            writer.safe_write_frame(&bytes);
        }
    }

    writer.cancel_pending_io();
    exit_code
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bounded_request_history_evicts_oldest_and_deduplicates_recent() {
        let mut hist = BoundedRequestHistory::new(3);
        let id1 = Uuid::new_v4();
        let id2 = Uuid::new_v4();
        let id3 = Uuid::new_v4();
        let id4 = Uuid::new_v4();

        assert!(hist.insert(id1));
        assert!(!hist.insert(id1));
        assert!(hist.insert(id2));
        assert!(hist.insert(id3));
        assert_eq!(hist.set.len(), 3);

        // Inserting id4 evicts id1 while preserving id2, id3, id4.
        assert!(hist.insert(id4));
        assert_eq!(hist.set.len(), 3);
        assert!(!hist.insert(id2));
        assert!(!hist.insert(id3));
        assert!(!hist.insert(id4));
        assert!(hist.insert(id1));
    }
}
