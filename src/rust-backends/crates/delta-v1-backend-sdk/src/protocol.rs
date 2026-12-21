use crate::json_strict::{
    ensure_no_extra_keys, get_bool, get_i32, get_i64, get_str, is_nonce, is_sha256,
    is_three_part_version, is_windows_fully_qualified_path, parse_strict, parse_uuid_d,
    require_non_empty_str, ContractError, ContractResult,
};
use crate::modules::is_known_module;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use uuid::Uuid;

pub const PROTOCOL_VERSION: &str = "1.0";
pub const PROTOCOL_MAJOR: i32 = 1;
pub const PROTOCOL_MINOR: i32 = 0;
pub const MAX_FRAME_BYTES: usize = 1024 * 1024;
pub const MAX_UI_TEXT_CHARS: usize = 4096;
pub const MAX_STAGE_CHARS: usize = 128;

/// Clamps outbound text to at most `max_utf16` UTF-16 code units (matching C# `string.Length`).
pub fn clamp_ui_text(s: &str, max_utf16: usize) -> String {
    let mut utf16_len = 0usize;
    let mut end_byte = 0usize;
    for (idx, ch) in s.char_indices() {
        let ch_u16 = ch.len_utf16();
        if utf16_len + ch_u16 > max_utf16 {
            return s[..end_byte].to_string();
        }
        utf16_len += ch_u16;
        end_byte = idx + ch.len_utf8();
    }
    s.to_string()
}

pub const STATE_IDLE: &str = "idle";
pub const STATE_BUSY: &str = "busy";
pub const STATE_STOPPED: &str = "stopped";

pub const STATUS_OK: &str = "ok";
pub const STATUS_FAILED: &str = "failed";
pub const STATUS_CANCELLED: &str = "cancelled";
pub const STATUS_PARTIAL: &str = "partial";

pub const VALID_ITEM_STATUSES: &[&str] = &[
    "ok",
    "failed",
    "partial",
    "cancelled",
    "applied",
    "rejected",
    "restored",
    "conflict",
    "exited",
    "unknown",
    "skipped",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BackendFrameType {
    Hello,
    Ready,
    Invoke,
    Progress,
    Result,
    Cancel,
    Stop,
    Status,
    Ping,
    Pong,
}

impl BackendFrameType {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Hello => "hello",
            Self::Ready => "ready",
            Self::Invoke => "invoke",
            Self::Progress => "progress",
            Self::Result => "result",
            Self::Cancel => "cancel",
            Self::Stop => "stop",
            Self::Status => "status",
            Self::Ping => "ping",
            Self::Pong => "pong",
        }
    }

    pub fn from_str_strict(s: &str) -> Option<Self> {
        match s {
            "hello" => Some(Self::Hello),
            "ready" => Some(Self::Ready),
            "invoke" => Some(Self::Invoke),
            "progress" => Some(Self::Progress),
            "result" => Some(Self::Result),
            "cancel" => Some(Self::Cancel),
            "stop" => Some(Self::Stop),
            "status" => Some(Self::Status),
            "ping" => Some(Self::Ping),
            "pong" => Some(Self::Pong),
            _ => None,
        }
    }
}

#[derive(Debug, Clone)]
pub struct BackendFrame {
    pub frame_type: BackendFrameType,
    pub module: String,
    pub session_id: Uuid,
    pub request_id: Uuid,
    pub payload: Map<String, Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BackendHello {
    pub nonce: String,
    pub host_version: String,
    pub data_directory: String,
}

fn is_zero(v: &i32) -> bool {
    *v == 0
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BackendReady {
    pub nonce: String,
    pub module: String,
    pub module_version: String,
    pub protocol_minor: i32,
    pub pid: i32,
    pub start_time_utc_ticks: i64,
    pub image_path: String,
    pub image_sha256: String,
    pub game_installation_scope_version: i32,
    pub clock_value_version: i32,
    pub manual_asd_version: i32,
    pub clock_environment_version: i32,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub nv_settings_save_version: i32,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub nv_display_container_version: i32,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub rtss_installer_version: i32,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub rtss_location_version: i32,
}

#[derive(Debug, Clone)]
pub struct BackendInvoke {
    pub command: String,
    pub args: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BackendProgress {
    pub percent: Option<i32>,
    pub message: String,
    pub stage: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct BackendResultItem {
    pub id: String,
    pub status: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BackendResult {
    pub status: String,
    pub code: String,
    pub message: String,
    pub items: Vec<BackendResultItem>,
    pub pending_restore: bool,
    pub data: Option<Value>,
    pub requires_review: bool,
}

impl BackendResult {
    pub fn ok(
        code: impl Into<String>,
        message: impl Into<String>,
        data: Option<Value>,
        pending_restore: bool,
    ) -> Self {
        Self {
            status: STATUS_OK.to_string(),
            code: code.into(),
            message: message.into(),
            items: Vec::new(),
            pending_restore,
            data,
            requires_review: false,
        }
    }

    pub fn failed(code: impl Into<String>, message: impl Into<String>) -> Self {
        Self {
            status: STATUS_FAILED.to_string(),
            code: code.into(),
            message: message.into(),
            items: Vec::new(),
            pending_restore: false,
            data: None,
            requires_review: false,
        }
    }

    pub fn cancelled(
        code: impl Into<String>,
        message: impl Into<String>,
        items: Vec<BackendResultItem>,
    ) -> Self {
        Self {
            status: STATUS_CANCELLED.to_string(),
            code: code.into(),
            message: message.into(),
            items,
            pending_restore: false,
            data: None,
            requires_review: false,
        }
    }

    pub fn partial(
        code: impl Into<String>,
        message: impl Into<String>,
        items: Vec<BackendResultItem>,
        data: Option<Value>,
        pending_restore: bool,
        requires_review: bool,
    ) -> Self {
        Self {
            status: STATUS_PARTIAL.to_string(),
            code: code.into(),
            message: message.into(),
            items,
            pending_restore,
            data,
            requires_review,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BackendStatus {
    pub state: String,
    pub current_request_id: Option<String>,
    pub data: Option<Value>,
}

impl BackendStatus {
    pub fn idle(data: Option<Value>) -> Self {
        Self {
            state: STATE_IDLE.to_string(),
            current_request_id: None,
            data,
        }
    }

    pub fn busy(request_id: Uuid, data: Option<Value>) -> Self {
        Self {
            state: STATE_BUSY.to_string(),
            current_request_id: Some(request_id.hyphenated().to_string()),
            data,
        }
    }

    pub fn stopped(data: Option<Value>) -> Self {
        Self {
            state: STATE_STOPPED.to_string(),
            current_request_id: None,
            data,
        }
    }
}

/// Matches V1 `DeltaNFD.Services.OperationResult` camelCase wire format.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct OperationResult {
    pub success: bool,
    pub message: String,
    #[serde(default)]
    pub requires_reboot: bool,
    #[serde(default)]
    pub requires_logoff: bool,
    #[serde(default)]
    pub requires_display_confirm: bool,
    #[serde(default)]
    pub suggest_shader_maintenance: bool,
    #[serde(default)]
    pub is_partial: bool,
    #[serde(default)]
    pub is_skipped: bool,
    #[serde(default)]
    pub outcome_unknown: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub diagnostics_directory: Option<String>,
}

impl OperationResult {
    pub fn ok(message: impl Into<String>) -> Self {
        Self {
            success: true,
            message: message.into(),
            ..Default::default()
        }
    }

    pub fn ok_reboot(message: impl Into<String>) -> Self {
        Self {
            success: true,
            message: message.into(),
            requires_reboot: true,
            ..Default::default()
        }
    }

    pub fn fail(message: impl Into<String>) -> Self {
        Self {
            success: false,
            message: message.into(),
            ..Default::default()
        }
    }

    pub fn unknown(message: impl Into<String>) -> Self {
        Self {
            success: false,
            message: message.into(),
            outcome_unknown: true,
            ..Default::default()
        }
    }

    pub fn into_backend_result(self, cmd: &str) -> BackendResult {
        let data = serde_json::to_value(&self).ok();
        if self.outcome_unknown {
            BackendResult::partial(cmd, self.message, Vec::new(), data, true, true)
        } else if self.is_partial {
            BackendResult::partial(cmd, self.message, Vec::new(), data, false, false)
        } else if self.success {
            BackendResult::ok(cmd, self.message, data, false)
        } else {
            let mut r = BackendResult::failed(cmd, self.message);
            r.data = data;
            r
        }
    }
}

pub fn encode_frame_bytes(payload_json: &str) -> ContractResult<Vec<u8>> {
    let bytes = payload_json.as_bytes();
    if bytes.is_empty() || bytes.len() > MAX_FRAME_BYTES {
        return Err(ContractError(format!("payload 长度非法：{}。", bytes.len())));
    }
    let mut out = Vec::with_capacity(4 + bytes.len());
    out.extend_from_slice(&(bytes.len() as u32).to_le_bytes());
    out.extend_from_slice(bytes);
    Ok(out)
}

pub fn encode_envelope(
    frame_type: BackendFrameType,
    module: &str,
    session_id: Uuid,
    request_id: Uuid,
    payload_json: &str,
) -> ContractResult<Vec<u8>> {
    let quoted_module = serde_json::to_string(module)
        .map_err(|e| ContractError(format!("module 编码失败：{e}")))?;
    let envelope = format!(
        r#"{{"protocol":"{PROTOCOL_VERSION}","type":"{}","module":{quoted_module},"sessionId":"{}","requestId":"{}","payload":{payload_json}}}"#,
        frame_type.as_str(),
        session_id.hyphenated(),
        request_id.hyphenated(),
    );
    encode_frame_bytes(&envelope)
}

pub fn encode_ready(
    module: &str,
    session_id: Uuid,
    request_id: Uuid,
    ready: &BackendReady,
) -> ContractResult<Vec<u8>> {
    let payload = serde_json::to_string(ready)
        .map_err(|e| ContractError(format!("ready 编码失败：{e}")))?;
    encode_envelope(BackendFrameType::Ready, module, session_id, request_id, &payload)
}

pub fn encode_progress(
    module: &str,
    session_id: Uuid,
    request_id: Uuid,
    progress: &BackendProgress,
) -> ContractResult<Vec<u8>> {
    let safe = BackendProgress {
        percent: progress.percent.map(|p| p.clamp(0, 100)),
        message: clamp_ui_text(&progress.message, MAX_UI_TEXT_CHARS),
        stage: clamp_ui_text(&progress.stage, MAX_STAGE_CHARS),
    };
    let payload = serde_json::to_string(&safe)
        .map_err(|e| ContractError(format!("progress 编码失败：{e}")))?;
    encode_envelope(
        BackendFrameType::Progress,
        module,
        session_id,
        request_id,
        &payload,
    )
}

pub fn encode_result(
    module: &str,
    session_id: Uuid,
    request_id: Uuid,
    result: &BackendResult,
) -> ContractResult<Vec<u8>> {
    let safe = BackendResult {
        status: result.status.clone(),
        code: result.code.clone(),
        message: clamp_ui_text(&result.message, MAX_UI_TEXT_CHARS),
        items: result
            .items
            .iter()
            .map(|it| BackendResultItem {
                id: it.id.clone(),
                status: it.status.clone(),
                message: clamp_ui_text(&it.message, MAX_UI_TEXT_CHARS),
            })
            .collect(),
        pending_restore: result.pending_restore,
        data: result.data.clone(),
        requires_review: result.requires_review,
    };
    let payload = serde_json::to_string(&safe)
        .map_err(|e| ContractError(format!("result 编码失败：{e}")))?;
    encode_envelope(
        BackendFrameType::Result,
        module,
        session_id,
        request_id,
        &payload,
    )
}

pub fn encode_status(
    module: &str,
    session_id: Uuid,
    request_id: Uuid,
    status: &BackendStatus,
) -> ContractResult<Vec<u8>> {
    let payload = serde_json::to_string(status)
        .map_err(|e| ContractError(format!("status 编码失败：{e}")))?;
    encode_envelope(
        BackendFrameType::Status,
        module,
        session_id,
        request_id,
        &payload,
    )
}

pub fn encode_pong(module: &str, session_id: Uuid, request_id: Uuid) -> ContractResult<Vec<u8>> {
    encode_envelope(BackendFrameType::Pong, module, session_id, request_id, "{}")
}

pub fn parse_frame(payload_utf8: &[u8]) -> ContractResult<BackendFrame> {
    let value = parse_strict(payload_utf8, "IPC 帧")?;
    let root = value
        .as_object()
        .ok_or_else(|| ContractError("IPC 帧：根节点必须是对象。".to_string()))?;
    ensure_no_extra_keys(
        root,
        &[
            "protocol",
            "type",
            "module",
            "sessionId",
            "requestId",
            "payload",
        ],
        "IPC 帧",
    )?;

    let protocol = get_str(root, "protocol").unwrap_or("");
    if protocol != PROTOCOL_VERSION {
        return Err(ContractError(format!(
            "IPC 帧：protocol 必须为“{PROTOCOL_VERSION}”。"
        )));
    }
    let type_text = get_str(root, "type").unwrap_or("");
    let frame_type = BackendFrameType::from_str_strict(type_text)
        .ok_or_else(|| ContractError(format!("IPC 帧：未知消息类型“{type_text}”。")))?;

    let module = get_str(root, "module").unwrap_or("");
    if !is_known_module(module) {
        return Err(ContractError(
            "IPC 帧：module 必须是已知官方模块 id。".to_string(),
        ));
    }

    let session_text = get_str(root, "sessionId").unwrap_or("");
    let session_id = parse_uuid_d(session_text)
        .ok_or_else(|| ContractError("IPC 帧：sessionId 必须是 UUID。".to_string()))?;

    let request_text = get_str(root, "requestId").unwrap_or("");
    let request_id = parse_uuid_d(request_text)
        .ok_or_else(|| ContractError("IPC 帧：requestId 必须是 UUID。".to_string()))?;

    let payload = root
        .get("payload")
        .and_then(Value::as_object)
        .cloned()
        .ok_or_else(|| ContractError("IPC 帧：payload 必须是对象。".to_string()))?;

    Ok(BackendFrame {
        frame_type,
        module: module.to_string(),
        session_id,
        request_id,
        payload,
    })
}

pub fn parse_hello(payload: &Map<String, Value>) -> ContractResult<BackendHello> {
    ensure_no_extra_keys(payload, &["nonce", "hostVersion", "dataDirectory"], "hello")?;
    let nonce = get_str(payload, "nonce").unwrap_or("");
    if !is_nonce(nonce) {
        return Err(ContractError(
            "hello：nonce 必须是 32 字节随机数的 Base64 文本。".to_string(),
        ));
    }
    let host_version = get_str(payload, "hostVersion").unwrap_or("");
    if !is_three_part_version(host_version) {
        return Err(ContractError(
            "hello：hostVersion 必须是三段数字版本。".to_string(),
        ));
    }
    let data_directory = get_str(payload, "dataDirectory").unwrap_or("");
    if !is_windows_fully_qualified_path(data_directory) {
        return Err(ContractError(
            "hello：dataDirectory 必须是绝对路径。".to_string(),
        ));
    }
    Ok(BackendHello {
        nonce: nonce.to_string(),
        host_version: host_version.to_string(),
        data_directory: data_directory.to_string(),
    })
}

pub fn parse_invoke(payload: &Map<String, Value>) -> ContractResult<BackendInvoke> {
    ensure_no_extra_keys(payload, &["command", "args"], "invoke")?;
    let command = require_non_empty_str(payload, "command", "invoke")?;
    let args = payload
        .get("args")
        .filter(|v| v.is_object())
        .cloned()
        .ok_or_else(|| ContractError("invoke：args 必须是对象。".to_string()))?;
    Ok(BackendInvoke {
        command: command.to_string(),
        args,
    })
}

pub fn parse_cancel(payload: &Map<String, Value>) -> ContractResult<Uuid> {
    ensure_no_extra_keys(payload, &["referencedRequestId"], "cancel")?;
    let text = get_str(payload, "referencedRequestId").unwrap_or("");
    parse_uuid_d(text)
        .ok_or_else(|| ContractError("cancel：referencedRequestId 必须是 UUID。".to_string()))
}

pub fn parse_ready(payload: &Map<String, Value>) -> ContractResult<BackendReady> {
    ensure_no_extra_keys(
        payload,
        &[
            "nonce",
            "module",
            "moduleVersion",
            "protocolMinor",
            "pid",
            "startTimeUtcTicks",
            "imagePath",
            "imageSha256",
            "gameInstallationScopeVersion",
            "clockValueVersion",
            "manualAsdVersion",
            "clockEnvironmentVersion",
            "nvSettingsSaveVersion",
            "nvDisplayContainerVersion",
            "rtssInstallerVersion",
            "rtssLocationVersion",
        ],
        "ready",
    )?;
    let nonce = get_str(payload, "nonce").unwrap_or("");
    if !is_nonce(nonce) {
        return Err(ContractError(
            "ready：nonce 必须是 32 字节随机数的 Base64 文本。".to_string(),
        ));
    }
    let module = require_non_empty_str(payload, "module", "ready")?;
    if !is_known_module(module) {
        return Err(ContractError(format!("ready：未知模块“{module}”。")));
    }
    let module_version = require_non_empty_str(payload, "moduleVersion", "ready")?;
    if !is_three_part_version(module_version) {
        return Err(ContractError(
            "ready：moduleVersion 必须是三段数字版本。".to_string(),
        ));
    }
    let protocol_minor = get_i32(payload, "protocolMinor")
        .filter(|v| (0..=PROTOCOL_MINOR).contains(v))
        .ok_or_else(|| ContractError("ready：protocolMinor 越界或不兼容。".to_string()))?;
    let pid = get_i32(payload, "pid")
        .filter(|v| *v > 0)
        .ok_or_else(|| ContractError("ready：pid 必须是正整数。".to_string()))?;
    let start_time_utc_ticks = get_i64(payload, "startTimeUtcTicks")
        .filter(|v| *v > 0)
        .ok_or_else(|| ContractError("ready：startTimeUtcTicks 必须是正数。".to_string()))?;
    let image_path = get_str(payload, "imagePath").unwrap_or("");
    if !is_windows_fully_qualified_path(image_path) {
        return Err(ContractError(
            "ready：imagePath 必须是绝对路径。".to_string(),
        ));
    }
    let image_sha256 = get_str(payload, "imageSha256").unwrap_or("");
    if !is_sha256(image_sha256) {
        return Err(ContractError(
            "ready：imageSha256 必须是 64 位十六进制。".to_string(),
        ));
    }

    let opt_int = |name: &str, min: i32, max: i32| -> ContractResult<i32> {
        if !payload.contains_key(name) {
            return Ok(0);
        }
        get_i32(payload, name)
            .filter(|v| (min..=max).contains(v))
            .ok_or_else(|| ContractError(format!("ready：{name} 无效或不兼容。")))
    };

    Ok(BackendReady {
        nonce: nonce.to_string(),
        module: module.to_string(),
        module_version: module_version.to_string(),
        protocol_minor,
        pid,
        start_time_utc_ticks,
        image_path: image_path.to_string(),
        image_sha256: image_sha256.to_ascii_lowercase(),
        game_installation_scope_version: opt_int("gameInstallationScopeVersion", 0, 1)?,
        clock_value_version: opt_int("clockValueVersion", 0, 1)?,
        manual_asd_version: opt_int("manualAsdVersion", 0, 1)?,
        clock_environment_version: opt_int("clockEnvironmentVersion", 0, 4)?,
        nv_settings_save_version: opt_int("nvSettingsSaveVersion", 0, 1)?,
        nv_display_container_version: opt_int("nvDisplayContainerVersion", 0, 4)?,
        rtss_installer_version: opt_int("rtssInstallerVersion", 0, 2)?,
        rtss_location_version: opt_int("rtssLocationVersion", 0, 1)?,
    })
}

pub fn parse_result(payload: &Map<String, Value>) -> ContractResult<BackendResult> {
    ensure_no_extra_keys(
        payload,
        &[
            "status",
            "code",
            "message",
            "items",
            "pendingRestore",
            "data",
            "requiresReview",
        ],
        "result",
    )?;
    let status = get_str(payload, "status").unwrap_or("");
    if !matches!(
        status,
        STATUS_OK | STATUS_FAILED | STATUS_CANCELLED | STATUS_PARTIAL
    ) {
        return Err(ContractError("result：status 取值非法。".to_string()));
    }
    let code = require_non_empty_str(payload, "code", "result")?;
    let message = get_str(payload, "message")
        .filter(|m| m.chars().count() <= MAX_UI_TEXT_CHARS)
        .ok_or_else(|| {
            ContractError(format!(
                "result：message 必须是 ≤{MAX_UI_TEXT_CHARS} 字符的文本。"
            ))
        })?;
    let pending_restore = get_bool(payload, "pendingRestore")
        .ok_or_else(|| ContractError("result：pendingRestore 必须是布尔值。".to_string()))?;
    let requires_review = if payload.contains_key("requiresReview") {
        get_bool(payload, "requiresReview")
            .ok_or_else(|| ContractError("result：requiresReview 必须是布尔值。".to_string()))?
    } else {
        status == STATUS_PARTIAL
    };

    let mut items = Vec::new();
    if let Some(items_val) = payload.get("items") {
        let arr = items_val
            .as_array()
            .ok_or_else(|| ContractError("result：items 必须是数组。".to_string()))?;
        for item in arr {
            let obj = item
                .as_object()
                .ok_or_else(|| ContractError("result：items 项必须是对象。".to_string()))?;
            ensure_no_extra_keys(obj, &["id", "status", "message"], "result.items")?;
            let id = require_non_empty_str(obj, "id", "result.items")?;
            let item_status = get_str(obj, "status").unwrap_or("");
            if !VALID_ITEM_STATUSES.contains(&item_status) {
                return Err(ContractError(
                    "result：items 项 status 取值非法。".to_string(),
                ));
            }
            let item_message = get_str(obj, "message").unwrap_or("");
            items.push(BackendResultItem {
                id: id.to_string(),
                status: item_status.to_string(),
                message: item_message.to_string(),
            });
        }
    }

    let data = payload
        .get("data")
        .filter(|v| !v.is_null())
        .cloned();

    Ok(BackendResult {
        status: status.to_string(),
        code: code.to_string(),
        message: message.to_string(),
        items,
        pending_restore,
        data,
        requires_review,
    })
}
