use serde::Deserialize;
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::ffi::c_void;
use std::io::{self, BufRead, Write};
use std::path::{Path, PathBuf};

const CATALOG_JSON: &str = include_str!("actions_catalog.json");
const MAX_PIPE_BYTES: usize = 2 * 1024 * 1024;
const MAX_ENDPOINT_BYTES: usize = 16 * 1024;
const DOTNET_FILETIME_EPOCH_OFFSET: i64 = 504_911_232_000_000_000;
const INVALID_HANDLE_VALUE: isize = -1;
const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
const OPEN_EXISTING: u32 = 3;
const SECURITY_SQOS_PRESENT: u32 = 0x0010_0000;
const SECURITY_ANONYMOUS: u32 = 0;
const FILE_FLAG_OVERLAPPED: u32 = 0x4000_0000;
const ERROR_IO_PENDING: u32 = 997;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_TIMEOUT: u32 = 0x0000_0102;
const MCP_PIPE_IO_TIMEOUT_MS: u32 = 120_000;
const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
const TOKEN_QUERY: u32 = 0x0008;
const TOKEN_USER_INFO_CLASS: u32 = 1;
const SE_KERNEL_OBJECT: u32 = 6;
const OWNER_SECURITY_INFORMATION: u32 = 1;

#[repr(C)]
#[derive(Default)]
struct FileTime {
    low: u32,
    high: u32,
}

#[repr(C)]
#[derive(Default)]
struct Overlapped {
    internal: usize,
    internal_high: usize,
    offset: u32,
    offset_high: u32,
    h_event: isize,
}

#[link(name = "kernel32")]
extern "system" {
    fn CreateFileW(
        name: *const u16,
        access: u32,
        share: u32,
        sec: *mut c_void,
        disp: u32,
        flags: u32,
        template: isize,
    ) -> isize;
    fn WaitNamedPipeW(name: *const u16, timeout_ms: u32) -> i32;
    fn ReadFile(
        handle: isize,
        buf: *mut u8,
        len: u32,
        read: *mut u32,
        overlapped: *mut c_void,
    ) -> i32;
    fn WriteFile(
        handle: isize,
        buf: *const u8,
        len: u32,
        written: *mut u32,
        overlapped: *mut c_void,
    ) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn LocalFree(mem: *mut c_void) -> *mut c_void;
    fn GetNamedPipeServerProcessId(pipe: isize, pid: *mut u32) -> i32;
    fn OpenProcess(access: u32, inherit: i32, pid: u32) -> isize;
    fn QueryFullProcessImageNameW(
        process: isize,
        flags: u32,
        name: *mut u16,
        size: *mut u32,
    ) -> i32;
    fn GetProcessTimes(
        process: isize,
        created: *mut FileTime,
        exited: *mut FileTime,
        kernel: *mut FileTime,
        user: *mut FileTime,
    ) -> i32;
    fn GetCurrentProcess() -> isize;
    fn GetLastError() -> u32;
    fn CreateEventW(sec: *mut c_void, manual_reset: i32, initial: i32, name: *const u16) -> isize;
    fn ResetEvent(handle: isize) -> i32;
    fn WaitForSingleObject(handle: isize, timeout_ms: u32) -> u32;
    fn CancelIoEx(handle: isize, overlapped: *mut Overlapped) -> i32;
    fn GetOverlappedResult(
        handle: isize,
        overlapped: *mut Overlapped,
        transferred: *mut u32,
        wait: i32,
    ) -> i32;
}

#[link(name = "advapi32")]
extern "system" {
    fn GetSecurityInfo(
        handle: isize,
        obj_type: u32,
        sec_info: u32,
        owner: *mut *mut c_void,
        group: *mut *mut c_void,
        dacl: *mut *mut c_void,
        sacl: *mut *mut c_void,
        sd: *mut *mut c_void,
    ) -> u32;
    fn OpenProcessToken(process: isize, access: u32, token: *mut isize) -> i32;
    fn GetTokenInformation(
        token: isize,
        info_class: u32,
        buf: *mut c_void,
        buf_len: u32,
        ret_len: *mut u32,
    ) -> i32;
    fn EqualSid(sid1: *mut c_void, sid2: *mut c_void) -> i32;
}

struct OwnedHandle(isize);
impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if self.0 != 0 && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn canonical_path_string(p: &Path) -> String {
    let abs = if p.is_absolute() {
        p.to_path_buf()
    } else {
        std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join(p)
    };
    let mut stack: Vec<std::ffi::OsString> = Vec::new();
    let mut prefix = String::new();
    let mut has_root = false;
    for comp in abs.components() {
        match comp {
            std::path::Component::Prefix(pr) => prefix = pr.as_os_str().to_string_lossy().into_owned(),
            std::path::Component::RootDir => has_root = true,
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                stack.pop();
            }
            std::path::Component::Normal(n) => stack.push(n.to_os_string()),
        }
    }
    let mut out = String::new();
    out.push_str(&prefix);
    if has_root {
        out.push('\\');
    }
    for (i, seg) in stack.iter().enumerate() {
        if i > 0 {
            out.push('\\');
        }
        out.push_str(&seg.to_string_lossy());
    }
    out
}

fn endpoint_path(app_dir: &str) -> Result<PathBuf, String> {
    let canonical = canonical_path_string(Path::new(app_dir))
        .trim_end_matches('\\')
        .to_uppercase();
    let digest = Sha256::digest(canonical.as_bytes());
    let mut hex = String::with_capacity(24);
    for b in &digest[..12] {
        use std::fmt::Write as _;
        let _ = write!(&mut hex, "{:02X}", b);
    }
    let local = std::env::var("LOCALAPPDATA")
        .map_err(|_| "无法定位 LOCALAPPDATA 目录。".to_string())?;
    Ok(PathBuf::from(local)
        .join("DeltaNFD")
        .join("Mcp")
        .join(hex)
        .join("endpoint.json"))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AgentEndpoint {
    protocol: i32,
    pipe: String,
    token: String,
    pid: u32,
    start_ticks: i64,
    app_directory: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AgentResponse {
    success: bool,
    data: Option<Value>,
    #[serde(default)]
    error: String,
}

fn current_user_sid_buf() -> Result<Vec<u8>, String> {
    unsafe {
        let mut tok: isize = 0;
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut tok) == 0 {
            return Err("无法读取当前用户令牌。".to_string());
        }
        let _tok_guard = OwnedHandle(tok);
        let mut needed = 0u32;
        GetTokenInformation(tok, TOKEN_USER_INFO_CLASS, std::ptr::null_mut(), 0, &mut needed);
        if needed == 0 {
            return Err("无法查询当前用户 SID 长度。".to_string());
        }
        let mut buf = vec![0u8; needed as usize];
        if GetTokenInformation(
            tok,
            TOKEN_USER_INFO_CLASS,
            buf.as_mut_ptr() as *mut c_void,
            needed,
            &mut needed,
        ) == 0
        {
            return Err("无法读取当前用户 SID。".to_string());
        }
        Ok(buf)
    }
}

fn strip_utf8_bom_bytes(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes)
}

fn read_token_user_sid_ptr(user_buf: &[u8]) -> Result<*mut c_void, String> {
    if user_buf.len() < std::mem::size_of::<*mut c_void>() {
        return Err("当前用户 SID 缓冲区长度不足。".to_string());
    }
    Ok(unsafe { std::ptr::read_unaligned(user_buf.as_ptr() as *const *mut c_void) })
}

fn verify_pipe_server(pipe: isize, ep: &AgentEndpoint) -> Result<(), String> {
    unsafe {
        let user_buf = current_user_sid_buf()?;
        let user_sid = read_token_user_sid_ptr(&user_buf)?;

        let mut owner_sid: *mut c_void = std::ptr::null_mut();
        let mut sd: *mut c_void = std::ptr::null_mut();
        let err = GetSecurityInfo(
            pipe,
            SE_KERNEL_OBJECT,
            OWNER_SECURITY_INFORMATION,
            &mut owner_sid,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut sd,
        );
        let owner_ok = err == 0 && !owner_sid.is_null() && EqualSid(owner_sid, user_sid) != 0;
        if !sd.is_null() {
            LocalFree(sd);
        }
        if !owner_ok {
            return Err("MCP 管道不属于当前用户。".to_string());
        }

        let mut pid = 0u32;
        if GetNamedPipeServerProcessId(pipe, &mut pid) == 0 || pid != ep.pid {
            return Err("MCP 主程序 PID 不匹配。".to_string());
        }

        let proc_h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, ep.pid);
        if proc_h == 0 || proc_h == INVALID_HANDLE_VALUE {
            return Err(format!("无法核对 MCP 主程序身份（Win32 错误 {}）。", GetLastError()));
        }
        let _proc_guard = OwnedHandle(proc_h);

        let mut name_buf = vec![0u16; 32768];
        let mut name_len = name_buf.len() as u32;
        let (mut created, mut exited, mut kernel, mut user) = (
            FileTime::default(),
            FileTime::default(),
            FileTime::default(),
            FileTime::default(),
        );
        if QueryFullProcessImageNameW(proc_h, 0, name_buf.as_mut_ptr(), &mut name_len) == 0
            || GetProcessTimes(proc_h, &mut created, &mut exited, &mut kernel, &mut user) == 0
        {
            return Err("无法读取 MCP 主程序映像或创建时间。".to_string());
        }
        let image = String::from_utf16_lossy(&name_buf[..name_len as usize]);
        let ft = ((created.high as i64) << 32) | (created.low as u32 as i64);
        let ticks = ft.saturating_add(DOTNET_FILETIME_EPOCH_OFFSET);
        let expected_exe = Path::new(&ep.app_directory).join("DeltaNFD.exe");
        if ticks != ep.start_ticks
            || !image.eq_ignore_ascii_case(&expected_exe.to_string_lossy())
        {
            return Err("MCP 主程序映像或创建时间不匹配。".to_string());
        }
    }
    Ok(())
}

fn write_exact(pipe: isize, event: isize, data: &[u8]) -> Result<(), String> {
    const DISCONNECT_MSG: &str = "与主程序连接中断或超时，不能据此认定操作未执行。请先查询原操作；同一次接入内仅可用相同 requestId 和参数重查。主程序重启或重新开启接入后，请在设置核对实际状态，勿自动重提修改。";
    let mut offset = 0usize;
    while offset < data.len() {
        unsafe { ResetEvent(event) };
        let mut ov = Overlapped {
            h_event: event,
            ..Default::default()
        };
        let mut written = 0u32;
        let chunk = (data.len() - offset).min(65536) as u32;
        let ok = unsafe {
            WriteFile(
                pipe,
                data.as_ptr().add(offset),
                chunk,
                &mut written,
                &mut ov as *mut Overlapped as *mut c_void,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err != ERROR_IO_PENDING {
                return Err(DISCONNECT_MSG.to_string());
            }
            let wait_rc = unsafe { WaitForSingleObject(event, MCP_PIPE_IO_TIMEOUT_MS) };
            if wait_rc != WAIT_OBJECT_0 {
                unsafe {
                    CancelIoEx(pipe, &mut ov);
                    let mut cancelled = 0u32;
                    GetOverlappedResult(pipe, &mut ov, &mut cancelled, 1);
                }
                return Err(if wait_rc == WAIT_TIMEOUT {
                    "向主程序发送 MCP 请求超时。请核对主程序状态后再试，勿更换 requestId 盲目重试。".to_string()
                } else {
                    DISCONNECT_MSG.to_string()
                });
            }
            if unsafe { GetOverlappedResult(pipe, &mut ov, &mut written, 1) } == 0 {
                return Err(DISCONNECT_MSG.to_string());
            }
        }
        if written == 0 {
            return Err(DISCONNECT_MSG.to_string());
        }
        offset += written as usize;
    }
    Ok(())
}

fn read_exact(pipe: isize, event: isize, buf: &mut [u8]) -> Result<(), String> {
    const DISCONNECT_MSG: &str = "与主程序连接中断或超时，不能据此认定操作未执行。请先查询原操作；同一次接入内仅可用相同 requestId 和参数重查。主程序重启或重新开启接入后，请在设置核对实际状态，勿自动重提修改。";
    let mut offset = 0usize;
    while offset < buf.len() {
        unsafe { ResetEvent(event) };
        let mut ov = Overlapped {
            h_event: event,
            ..Default::default()
        };
        let mut got = 0u32;
        let chunk = (buf.len() - offset).min(65536) as u32;
        let ok = unsafe {
            ReadFile(
                pipe,
                buf.as_mut_ptr().add(offset),
                chunk,
                &mut got,
                &mut ov as *mut Overlapped as *mut c_void,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err != ERROR_IO_PENDING {
                return Err(DISCONNECT_MSG.to_string());
            }
            let wait_rc = unsafe { WaitForSingleObject(event, MCP_PIPE_IO_TIMEOUT_MS) };
            if wait_rc != WAIT_OBJECT_0 {
                unsafe {
                    CancelIoEx(pipe, &mut ov);
                    let mut cancelled = 0u32;
                    GetOverlappedResult(pipe, &mut ov, &mut cancelled, 1);
                }
                return Err(if wait_rc == WAIT_TIMEOUT {
                    "等待主程序 MCP 响应超时，不能据此认定操作未执行。请先查询原操作状态，勿更换 requestId 重试。".to_string()
                } else {
                    DISCONNECT_MSG.to_string()
                });
            }
            if unsafe { GetOverlappedResult(pipe, &mut ov, &mut got, 1) } == 0 {
                return Err(DISCONNECT_MSG.to_string());
            }
        }
        if got == 0 {
            return Err(DISCONNECT_MSG.to_string());
        }
        offset += got as usize;
    }
    Ok(())
}

fn call_pipe(app_dir: &str, method: &str, arguments: Value) -> Result<Value, String> {
    let ep_path = endpoint_path(app_dir)?;
    if !ep_path.is_file() {
        return Err("请打开同目录的三角帧不掉洲，在设置中开启本次 MCP 接入。".to_string());
    }
    let bytes = std::fs::read(&ep_path).map_err(|e| format!("无法读取 MCP 端点记录：{e}"))?;
    if bytes.len() > MAX_ENDPOINT_BYTES {
        return Err("MCP 端点记录无效。".to_string());
    }
    let ep: AgentEndpoint = serde_json::from_slice(strip_utf8_bom_bytes(&bytes))
        .map_err(|_| "MCP 端点记录解析失败。".to_string())?;
    let ep_app = canonical_path_string(Path::new(&ep.app_directory));
    let cur_app = canonical_path_string(Path::new(app_dir));
    if ep.protocol != 1
        || ep.token.len() != 64
        || !ep.pipe.starts_with("DeltaNFD.Mcp.")
        || !ep_app.trim_end_matches('\\').eq_ignore_ascii_case(cur_app.trim_end_matches('\\'))
    {
        return Err("MCP 端点身份不匹配。".to_string());
    }

    let pipe_name = format!(r"\\.\pipe\{}", ep.pipe);
    let wide = to_wide_null(&pipe_name);
    let mut handle = unsafe {
        CreateFileW(
            wide.as_ptr(),
            GENERIC_READ | GENERIC_WRITE,
            0,
            std::ptr::null_mut(),
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS,
            0,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        if unsafe { WaitNamedPipeW(wide.as_ptr(), 15_000) } == 0 {
            return Err("连接主程序超时。请确认同目录软件已开启本次接入；已提交的修改请查询原操作或到主程序核对，勿更换 requestId 重试。".to_string());
        }
        handle = unsafe {
            CreateFileW(
                wide.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                std::ptr::null_mut(),
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS,
                0,
            )
        };
        if handle == INVALID_HANDLE_VALUE {
            return Err("无法连接主程序 MCP 管道，请确认同目录软件已开启本次接入。".to_string());
        }
    }
    let _pipe_guard = OwnedHandle(handle);
    let io_event = unsafe { CreateEventW(std::ptr::null_mut(), 1, 0, std::ptr::null()) };
    if io_event == 0 {
        return Err("无法创建 MCP 管道事件句柄。".to_string());
    }
    let _event_guard = OwnedHandle(io_event);

    verify_pipe_server(handle, &ep)?;

    let req = json!({
        "token": ep.token,
        "method": method,
        "arguments": arguments,
    });
    let payload = serde_json::to_vec(&req).map_err(|e| format!("序列化 MCP 请求失败：{e}"))?;
    if payload.len() > MAX_PIPE_BYTES {
        return Err("MCP 请求超过 2MiB 上限。".to_string());
    }
    let header = (payload.len() as i32).to_le_bytes();
    write_exact(handle, io_event, &header)?;
    write_exact(handle, io_event, &payload)?;

    let mut resp_hdr = [0u8; 4];
    read_exact(handle, io_event, &mut resp_hdr)?;
    let resp_len = i32::from_le_bytes(resp_hdr);
    if resp_len <= 0 || (resp_len as usize) > MAX_PIPE_BYTES {
        return Err("MCP 数据长度无效。".to_string());
    }
    let mut resp_buf = vec![0u8; resp_len as usize];
    read_exact(handle, io_event, &mut resp_buf)?;
    let resp: AgentResponse = serde_json::from_slice(strip_utf8_bom_bytes(&resp_buf))
        .map_err(|_| "MCP 响应格式无效。".to_string())?;
    if !resp.success {
        return Err(if resp.error.is_empty() {
            "主程序返回未知错误。".to_string()
        } else {
            resp.error
        });
    }
    resp.data.ok_or_else(|| "MCP 响应数据为空。".to_string())
}

fn tool_definitions() -> Value {
    json!({
        "tools": [
            {
                "name": "deltanfd_status",
                "description": "Check the running DeltaNFD application, version, admin/game state and unresolved operations. Open DeltaNFD and enable Settings > MCP for this session first.",
                "inputSchema": { "type": "object", "properties": {} },
                "annotations": { "readOnlyHint": true, "openWorldHint": false }
            },
            {
                "name": "deltanfd_list_actions",
                "description": "List supported public actions, their inputSchema, read/write scope and description. Empty module lists all. Never assume hidden or unlisted backend commands are available.",
                "inputSchema": {
                    "type": "object",
                    "properties": {
                        "module": {
                            "type": ["string", "null"],
                            "description": "Optional module: gpu, system, runtime, ace, procman, app."
                        }
                    }
                },
                "annotations": { "readOnlyHint": true, "openWorldHint": false }
            },
            {
                "name": "deltanfd_submit_action",
                "description": "Submit one allowlisted action with arguments matching its inputSchema. Returns an operation ID immediately; queued/awaiting_confirmation/running are not success. Mutations require local UI confirmation. Poll get_operation. Reuse the SAME requestId with identical arguments after a transport error within this enabled session; never automatically resubmit after an app restart, re-enabling access, or an unknown result.",
                "inputSchema": {
                    "type": "object",
                    "properties": {
                        "action": { "type": "string" },
                        "arguments": { "type": "object" },
                        "requestId": {
                            "type": "string",
                            "description": "Unique ID (1–128 characters). Reuse exactly for transport retries to prevent duplicate writes."
                        }
                    },
                    "required": ["action", "arguments", "requestId"]
                },
                "annotations": { "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false, "openWorldHint": false }
            },
            {
                "name": "deltanfd_get_operation",
                "description": "Read action progress and the original backend result. completed/partial/failed/cancelled/requires_review are terminal. requires_review means preserve evidence and use the application's review flow; never retry or claim success. Results belong to the current enabled application session.",
                "inputSchema": {
                    "type": "object",
                    "properties": { "operationId": { "type": "string" } },
                    "required": ["operationId"]
                },
                "annotations": { "readOnlyHint": true, "openWorldHint": false }
            },
            {
                "name": "deltanfd_cancel_operation",
                "description": "Cancel a queued or not-yet-confirmed operation. Running system writes are allowed to finish; this tool never kills a backend or installer.",
                "inputSchema": {
                    "type": "object",
                    "properties": { "operationId": { "type": "string" } },
                    "required": ["operationId"]
                },
                "annotations": { "readOnlyHint": false, "destructiveHint": false, "idempotentHint": true, "openWorldHint": false }
            }
        ]
    })
}

fn list_actions_value(module: Option<&str>, catalog: &[Value]) -> Value {
    match module.filter(|m| !m.is_empty()) {
        None => Value::Array(catalog.to_vec()),
        Some(m) => Value::Array(
            catalog
                .iter()
                .filter(|item| item.get("module").and_then(Value::as_str) == Some(m))
                .cloned()
                .collect(),
        ),
    }
}

fn tool_text_result(text: String, is_error: bool) -> Value {
    if is_error {
        json!({ "content": [{ "type": "text", "text": text }], "isError": true })
    } else {
        json!({ "content": [{ "type": "text", "text": text }] })
    }
}

fn handle_request(req: &Value, app_dir: &str, catalog: &[Value]) -> Option<Value> {
    let id = req.get("id")?.clone();
    let method = req.get("method").and_then(Value::as_str).unwrap_or("");
    let params = req.get("params").cloned().unwrap_or_else(|| json!({}));

    let result = match method {
        "initialize" => {
            let proto = params
                .get("protocolVersion")
                .and_then(Value::as_str)
                .unwrap_or("2024-11-05");
            Ok(json!({
                "protocolVersion": proto,
                "capabilities": { "tools": { "listChanged": false } },
                "serverInfo": { "name": "DeltaNFD.Mcp", "version": "0.9700.0.0" }
            }))
        }
        "ping" => Ok(json!({})),
        "tools/list" => Ok(tool_definitions()),
        "tools/call" => {
            let name = params.get("name").and_then(Value::as_str).unwrap_or("");
            let args = params.get("arguments").cloned().unwrap_or_else(|| json!({}));
            let outcome = match name {
                "deltanfd_list_actions" => {
                    let module = args.get("module").and_then(Value::as_str);
                    let list = list_actions_value(module, catalog);
                    Ok(serde_json::to_string(&list).unwrap_or_else(|_| "[]".to_string()))
                }
                "deltanfd_status" => call_pipe(app_dir, "status", json!({}))
                    .map(|v| serde_json::to_string(&v).unwrap_or_else(|_| "{}".to_string())),
                "deltanfd_submit_action" => {
                    let action = args.get("action").and_then(Value::as_str).unwrap_or("");
                    let request_id = args.get("requestId").and_then(Value::as_str).unwrap_or("");
                    let act_args = args.get("arguments").cloned().unwrap_or_else(|| json!({}));
                    call_pipe(
                        app_dir,
                        "submit",
                        json!({ "action": action, "arguments": act_args, "requestId": request_id }),
                    )
                    .map(|v| serde_json::to_string(&v).unwrap_or_else(|_| "{}".to_string()))
                }
                "deltanfd_get_operation" => {
                    let op_id = args.get("operationId").and_then(Value::as_str).unwrap_or("");
                    call_pipe(app_dir, "operation", json!({ "operationId": op_id }))
                        .map(|v| serde_json::to_string(&v).unwrap_or_else(|_| "{}".to_string()))
                }
                "deltanfd_cancel_operation" => {
                    let op_id = args.get("operationId").and_then(Value::as_str).unwrap_or("");
                    call_pipe(app_dir, "cancel", json!({ "operationId": op_id }))
                        .map(|v| serde_json::to_string(&v).unwrap_or_else(|_| "{}".to_string()))
                }
                _ => Err(format!("Unknown tool: {name}")),
            };
            match outcome {
                Ok(text) => Ok(tool_text_result(text, false)),
                Err(msg) => Ok(tool_text_result(msg, true)),
            }
        }
        _ => Err((-32601, format!("Method not found: {method}"))),
    };

    Some(match result {
        Ok(res) => json!({ "jsonrpc": "2.0", "id": id, "result": res }),
        Err((code, msg)) => json!({ "jsonrpc": "2.0", "id": id, "error": { "code": code, "message": msg } }),
    })
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.len() == 1 && args[0] == "--catalog" {
        println!("{CATALOG_JSON}");
        return;
    }
    let app_dir = if args.is_empty() {
        let exe = std::env::current_exe().unwrap_or_else(|_| PathBuf::from("."));
        let dir = exe
            .parent()
            .and_then(Path::parent)
            .and_then(Path::parent)
            .unwrap_or_else(|| Path::new("."));
        canonical_path_string(dir)
    } else if args.len() == 2 && args[0] == "--app-dir" {
        canonical_path_string(Path::new(&args[1]))
    } else {
        eprintln!("Usage: DeltaNFD.Mcp.exe [--app-dir <DeltaNFD directory>]");
        std::process::exit(2);
    };

    let catalog: Vec<Value> = serde_json::from_str(CATALOG_JSON).unwrap_or_default();
    let stdin = io::stdin();
    let stdout = io::stdout();
    let mut out = io::BufWriter::new(stdout.lock());

    for line_res in stdin.lock().lines() {
        let Ok(line) = line_res else { break };
        let trimmed = line.trim().trim_start_matches('\u{FEFF}').trim();
        if trimmed.is_empty() {
            continue;
        }
        let Ok(req) = serde_json::from_str::<Value>(trimmed) else {
            let err = json!({
                "jsonrpc": "2.0",
                "id": Value::Null,
                "error": { "code": -32700, "message": "Parse error" }
            });
            let _ = writeln!(out, "{err}");
            let _ = out.flush();
            continue;
        };
        if let Some(resp) = handle_request(&req, &app_dir, &catalog) {
            let _ = writeln!(out, "{resp}");
            let _ = out.flush();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn catalog_parses_112_actions_and_filters_by_module() {
        let catalog: Vec<Value> = serde_json::from_str(CATALOG_JSON).unwrap();
        assert_eq!(catalog.len(), 112);
        let gpu = list_actions_value(Some("gpu"), &catalog);
        assert!(gpu.as_array().unwrap().len() >= 5);
        assert!(gpu
            .as_array()
            .unwrap()
            .iter()
            .all(|v| v.get("module").and_then(Value::as_str) == Some("gpu")));
    }

    #[test]
    fn mcp_handshake_tools_list_and_call_work() {
        let catalog: Vec<Value> = serde_json::from_str(CATALOG_JSON).unwrap();
        let init = handle_request(
            &json!({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}),
            r"C:\DeltaNFD",
            &catalog,
        )
        .unwrap();
        assert_eq!(init["result"]["serverInfo"]["name"], "DeltaNFD.Mcp");

        // Notification produces no response
        assert!(handle_request(
            &json!({"jsonrpc":"2.0","method":"notifications/initialized"}),
            r"C:\DeltaNFD",
            &catalog,
        )
        .is_none());

        let tools = handle_request(
            &json!({"jsonrpc":"2.0","id":2,"method":"tools/list"}),
            r"C:\DeltaNFD",
            &catalog,
        )
        .unwrap();
        assert_eq!(tools["result"]["tools"].as_array().unwrap().len(), 5);

        let call = handle_request(
            &json!({"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"deltanfd_list_actions","arguments":{"module":"runtime"}}}),
            r"C:\DeltaNFD",
            &catalog,
        )
        .unwrap();
        let text = call["result"]["content"][0]["text"].as_str().unwrap();
        let parsed: Vec<Value> = serde_json::from_str(text).unwrap();
        assert!(!parsed.is_empty());
    }

    #[test]
    fn endpoint_bom_strip_and_unaligned_user_sid_read_are_safe() {
        let mut raw = vec![0xEF, 0xBB, 0xBF];
        raw.extend_from_slice(
            br#"{"protocol":1,"pipe":"DeltaNFD.Mcp.test","token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","pid":123,"startTicks":1,"appDirectory":"C:\\DeltaNFD"}"#,
        );
        let ep: AgentEndpoint = serde_json::from_slice(strip_utf8_bom_bytes(&raw)).unwrap();
        assert_eq!(ep.protocol, 1);

        assert!(read_token_user_sid_ptr(&[0u8; 3]).is_err());
        let mut unaligned = vec![0u8; std::mem::size_of::<*mut c_void>() + 1];
        let ptr_val = 0x1234_5678usize as *mut c_void;
        let ptr_bytes = (ptr_val as usize).to_ne_bytes();
        unaligned[1..1 + ptr_bytes.len()].copy_from_slice(&ptr_bytes);
        let got = read_token_user_sid_ptr(&unaligned[1..]).unwrap();
        assert_eq!(got as usize, 0x1234_5678usize);
    }
}
