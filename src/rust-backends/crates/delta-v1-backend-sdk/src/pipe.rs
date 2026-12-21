use crate::json_strict::ContractError;
use crate::protocol::{parse_frame, BackendFrame, MAX_FRAME_BYTES};
use std::io;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, ERROR_BROKEN_PIPE, ERROR_FILE_NOT_FOUND, ERROR_IO_PENDING,
    ERROR_MORE_DATA, ERROR_PIPE_BUSY, GENERIC_READ, GENERIC_WRITE, HANDLE, INVALID_HANDLE_VALUE,
    WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, ReadFile, WriteFile, FILE_FLAG_OVERLAPPED, OPEN_EXISTING,
    SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT,
};
use windows_sys::Win32::System::Pipes::{GetNamedPipeServerProcessId, WaitNamedPipeW};
use windows_sys::Win32::System::Threading::{CreateEventW, ResetEvent, WaitForSingleObject};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};

struct PipeHandle(HANDLE);

unsafe impl Send for PipeHandle {}
unsafe impl Sync for PipeHandle {}

impl Drop for PipeHandle {
    fn drop(&mut self) {
        if self.0 != INVALID_HANDLE_VALUE && !self.0.is_null() {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

struct EventHandle(HANDLE);

unsafe impl Send for EventHandle {}
unsafe impl Sync for EventHandle {}

impl EventHandle {
    fn new_manual_reset() -> io::Result<Self> {
        let h = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        if h.is_null() {
            return Err(io::Error::last_os_error());
        }
        Ok(Self(h))
    }
}

impl Drop for EventHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

#[derive(Debug)]
pub enum PipeConnectError {
    Io(io::Error),
    ServerPidMismatch { expected: u32, actual: Option<u32> },
}

#[derive(Debug)]
pub enum ReadFrameError {
    Eof,
    Timeout,
    Io(io::Error),
    Contract(ContractError),
}

pub struct PipeReader {
    handle: Arc<PipeHandle>,
    event: EventHandle,
}

#[derive(Clone)]
pub struct PipeWriter {
    handle: Arc<PipeHandle>,
    write_gate: Arc<Mutex<EventHandle>>,
    broken: Arc<AtomicBool>,
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Connects to `\\.\pipe\<pipe_name>` with `FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION`
/// and verifies `GetNamedPipeServerProcessId(handle) == expected_host_pid`.
pub fn connect_named_pipe(
    pipe_name: &str,
    expected_host_pid: u32,
    timeout: Duration,
) -> Result<(PipeReader, PipeWriter), PipeConnectError> {
    let full_name = format!(r"\\.\pipe\{pipe_name}");
    let wide = to_wide_null(&full_name);
    let deadline = Instant::now() + timeout;

    let raw_handle = loop {
        let handle = unsafe {
            CreateFileW(
                wide.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                std::ptr::null_mut(),
            )
        };
        if handle != INVALID_HANDLE_VALUE {
            break handle;
        }

        let err = unsafe { GetLastError() };
        let now = Instant::now();
        if now >= deadline {
            return Err(PipeConnectError::Io(io::Error::from_raw_os_error(
                err as i32,
            )));
        }

        if err == ERROR_PIPE_BUSY {
            let rem_ms = (deadline - now).as_millis().min(250).max(1) as u32;
            unsafe {
                WaitNamedPipeW(wide.as_ptr(), rem_ms);
            }
        } else if err == ERROR_FILE_NOT_FOUND {
            std::thread::sleep(Duration::from_millis(15));
        } else {
            return Err(PipeConnectError::Io(io::Error::from_raw_os_error(
                err as i32,
            )));
        }
    };

    let shared = Arc::new(PipeHandle(raw_handle));

    let mut server_pid: u32 = 0;
    let ok = unsafe { GetNamedPipeServerProcessId(shared.0, &mut server_pid) };
    if ok == 0 {
        return Err(PipeConnectError::ServerPidMismatch {
            expected: expected_host_pid,
            actual: None,
        });
    }
    if server_pid != expected_host_pid {
        return Err(PipeConnectError::ServerPidMismatch {
            expected: expected_host_pid,
            actual: Some(server_pid),
        });
    }

    let read_event = EventHandle::new_manual_reset().map_err(PipeConnectError::Io)?;
    let write_event = EventHandle::new_manual_reset().map_err(PipeConnectError::Io)?;

    let reader = PipeReader {
        handle: Arc::clone(&shared),
        event: read_event,
    };
    let writer = PipeWriter {
        handle: shared,
        write_gate: Arc::new(Mutex::new(write_event)),
        broken: Arc::new(AtomicBool::new(false)),
    };
    Ok((reader, writer))
}

impl PipeReader {
    fn read_exact_until(&mut self, buf: &mut [u8], deadline: Option<Instant>) -> Result<(), ReadFrameError> {
        let mut offset = 0usize;
        while offset < buf.len() {
            unsafe {
                ResetEvent(self.event.0);
            }
            let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
            ov.hEvent = self.event.0;

            let remaining = (buf.len() - offset).min(u32::MAX as usize) as u32;
            let mut read_now: u32 = 0;
            let ok = unsafe {
                ReadFile(
                    self.handle.0,
                    buf.as_mut_ptr().add(offset),
                    remaining,
                    &mut read_now,
                    &mut ov,
                )
            };

            let transferred = if ok != 0 {
                read_now
            } else {
                let err = unsafe { GetLastError() };
                if err == ERROR_IO_PENDING {
                    let wait_ms = match deadline {
                        Some(dl) => {
                            let now = Instant::now();
                            if now >= dl {
                                0
                            } else {
                                (dl - now).as_millis().min(u32::MAX as u128 - 1) as u32
                            }
                        }
                        None => windows_sys::Win32::System::Threading::INFINITE,
                    };
                    let wait_rc = unsafe { WaitForSingleObject(self.event.0, wait_ms) };
                    if wait_rc == WAIT_TIMEOUT {
                        unsafe {
                            CancelIoEx(self.handle.0, &ov);
                            let mut cancelled_bytes: u32 = 0;
                            GetOverlappedResult(self.handle.0, &ov, &mut cancelled_bytes, 1);
                        }
                        return Err(ReadFrameError::Timeout);
                    }
                    if wait_rc != WAIT_OBJECT_0 {
                        let wait_err = io::Error::last_os_error();
                        unsafe {
                            CancelIoEx(self.handle.0, &ov);
                            let mut cancelled_bytes: u32 = 0;
                            GetOverlappedResult(self.handle.0, &ov, &mut cancelled_bytes, 1);
                        }
                        return Err(ReadFrameError::Io(wait_err));
                    }
                    let mut done: u32 = 0;
                    let res = unsafe { GetOverlappedResult(self.handle.0, &ov, &mut done, 1) };
                    if res == 0 {
                        let oerr = unsafe { GetLastError() };
                        if oerr == ERROR_BROKEN_PIPE {
                            return Err(ReadFrameError::Eof);
                        }
                        if oerr != ERROR_MORE_DATA {
                            return Err(ReadFrameError::Io(io::Error::from_raw_os_error(
                                oerr as i32,
                            )));
                        }
                    }
                    done
                } else if err == ERROR_BROKEN_PIPE {
                    return Err(ReadFrameError::Eof);
                } else if err == ERROR_MORE_DATA {
                    read_now
                } else {
                    return Err(ReadFrameError::Io(io::Error::from_raw_os_error(err as i32)));
                }
            };

            if transferred == 0 {
                return Err(ReadFrameError::Eof);
            }
            offset += transferred as usize;
        }
        Ok(())
    }

    pub fn read_frame(&mut self, timeout: Option<Duration>) -> Result<BackendFrame, ReadFrameError> {
        let deadline = timeout.map(|t| Instant::now() + t);
        let mut len_buf = [0u8; 4];
        self.read_exact_until(&mut len_buf, deadline)?;
        let len = u32::from_le_bytes(len_buf) as usize;
        if len == 0 || len > MAX_FRAME_BYTES {
            return Err(ReadFrameError::Contract(ContractError(format!(
                "帧长度非法：{len}（允许 1..{MAX_FRAME_BYTES}）。"
            ))));
        }
        let mut payload = vec![0u8; len];
        self.read_exact_until(&mut payload, deadline)?;
        parse_frame(&payload).map_err(ReadFrameError::Contract)
    }
}

impl PipeWriter {
    pub fn write_frame(&self, frame: &[u8]) -> io::Result<()> {
        let event = self
            .write_gate
            .lock()
            .map_err(|_| io::Error::new(io::ErrorKind::Other, "pipe writer lock poisoned"))?;
        let mut offset = 0usize;
        while offset < frame.len() {
            unsafe {
                ResetEvent(event.0);
            }
            let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
            ov.hEvent = event.0;

            let remaining = (frame.len() - offset).min(u32::MAX as usize) as u32;
            let mut written_now: u32 = 0;
            let ok = unsafe {
                WriteFile(
                    self.handle.0,
                    frame.as_ptr().add(offset),
                    remaining,
                    &mut written_now,
                    &mut ov,
                )
            };

            let transferred = if ok != 0 {
                written_now
            } else {
                let err = unsafe { GetLastError() };
                if err == ERROR_IO_PENDING {
                    let wait_rc = unsafe {
                        WaitForSingleObject(
                            event.0,
                            windows_sys::Win32::System::Threading::INFINITE,
                        )
                    };
                    if wait_rc != WAIT_OBJECT_0 {
                        let wait_err = io::Error::last_os_error();
                        unsafe {
                            CancelIoEx(self.handle.0, &ov);
                            let mut cancelled_bytes: u32 = 0;
                            GetOverlappedResult(self.handle.0, &ov, &mut cancelled_bytes, 1);
                        }
                        return Err(wait_err);
                    }
                    let mut done: u32 = 0;
                    let res = unsafe { GetOverlappedResult(self.handle.0, &ov, &mut done, 1) };
                    if res == 0 {
                        return Err(io::Error::last_os_error());
                    }
                    done
                } else {
                    return Err(io::Error::from_raw_os_error(err as i32));
                }
            };

            if transferred == 0 {
                return Err(io::Error::new(io::ErrorKind::WriteZero, "pipe write zero"));
            }
            offset += transferred as usize;
        }
        Ok(())
    }

    pub fn safe_write_frame(&self, frame: &[u8]) {
        if self.broken.load(Ordering::Acquire) {
            return;
        }
        if self.write_frame(frame).is_err() {
            self.broken.store(true, Ordering::Release);
        }
    }

    pub fn cancel_pending_io(&self) {
        unsafe {
            CancelIoEx(self.handle.0, std::ptr::null());
        }
    }
}
