use crate::capabilities::{
    enumerate_pids, foreground_pid, is_ace_protected, is_protected_path, open_process,
    read_working_set_bytes, try_identify, verify_identity, ProcessIdentityArgs,
};
use delta_v1_backend_sdk::app_data_root;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};
use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, LUID};
use windows_sys::Win32::Security::{
    AdjustTokenPrivileges, LookupPrivilegeValueW, SE_PRIVILEGE_ENABLED, TOKEN_ADJUST_PRIVILEGES,
    TOKEN_PRIVILEGES, TOKEN_QUERY,
};
use windows_sys::Win32::System::ProcessStatus::{
    K32EmptyWorkingSet, K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

#[link(name = "ntdll")]
extern "system" {
    fn NtSetSystemInformation(info_class: i32, info: *const i32, info_len: u32) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn GetLastError() -> u32;
}

pub const MODE_NORMAL: &str = "normal";
pub const MODE_AGGRESSIVE: &str = "aggressive";
pub const MODE_DELTA_STABLE: &str = "delta-stable";

pub fn utc_now_iso() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    format_unix_iso(secs)
}

pub fn format_unix_iso(secs: u64) -> String {
    let days = (secs / 86400) as i64;
    let rem = secs % 86400;
    let h = rem / 3600;
    let m = (rem % 3600) / 60;
    let s = rem % 60;
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = (z - era * 146097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let yr = if mo <= 2 { y + 1 } else { y };
    format!("{yr:04}-{mo:02}-{d:02}T{h:02}:{m:02}:{s:02}Z")
}

pub fn unix_now_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

fn atomic_write_json(path: &Path, content: &str) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let tmp = path.with_extension(format!("tmp.{}", uuid::Uuid::new_v4().simple()));
    std::fs::write(&tmp, content.as_bytes()).map_err(|e| e.to_string())?;
    if let Err(e) = std::fs::rename(&tmp, path) {
        let _ = std::fs::remove_file(path);
        if let Err(e2) = std::fs::rename(&tmp, path) {
            let _ = std::fs::remove_file(&tmp);
            return Err(format!("{e}; {e2}"));
        }
    }
    Ok(())
}

// ---------------- ChangeLog (procman-changes.json) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ChangeRecord {
    pub pid: i32,
    pub start_time_utc_ticks: i64,
    pub executable_path: String,
    pub capability: String,
    pub original_value: String,
    pub applied_value: String,
    pub owner: String,
    pub applied_utc: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub parent: Option<Box<ChangeRecord>>,
}

impl ChangeRecord {
    pub fn key(&self) -> String {
        format!(
            "{}|{}|{}|{}",
            self.pid,
            self.start_time_utc_ticks,
            self.executable_path.to_uppercase(),
            self.capability
        )
    }
}

pub struct ChangeLog {
    path: PathBuf,
    records: Vec<ChangeRecord>,
}

impl ChangeLog {
    pub fn open(root: &Path) -> Self {
        let path = root.join("procman-changes.json");
        let records = std::fs::read_to_string(&path)
            .ok()
            .and_then(|s| serde_json::from_str::<Vec<ChangeRecord>>(&s).ok())
            .unwrap_or_default();
        Self { path, records }
    }

    pub fn records(&self) -> &[ChangeRecord] {
        &self.records
    }

    pub fn for_process(&self, pid: i32, ticks: i64, exe: &str) -> Vec<ChangeRecord> {
        self.records
            .iter()
            .filter(|r| {
                r.pid == pid
                    && r.start_time_utc_ticks == ticks
                    && r.executable_path.eq_ignore_ascii_case(exe)
            })
            .cloned()
            .collect()
    }

    pub fn find(&self, pid: i32, ticks: i64, exe: &str, cap: &str) -> Option<ChangeRecord> {
        self.records
            .iter()
            .find(|r| {
                r.pid == pid
                    && r.start_time_utc_ticks == ticks
                    && r.executable_path.eq_ignore_ascii_case(exe)
                    && r.capability == cap
            })
            .cloned()
    }

    pub fn replace(&mut self, record: ChangeRecord) -> Result<(), String> {
        let key = record.key();
        self.records.retain(|r| !r.key().eq_ignore_ascii_case(&key));
        self.records.push(record);
        self.save()
    }

    pub fn remove_key(&mut self, key: &str) -> Result<bool, String> {
        let before = self.records.len();
        self.records.retain(|r| !r.key().eq_ignore_ascii_case(key));
        if self.records.len() != before {
            self.save()?;
            Ok(true)
        } else {
            Ok(false)
        }
    }

    fn save(&self) -> Result<(), String> {
        let txt = serde_json::to_string_pretty(&self.records).map_err(|e| e.to_string())?;
        atomic_write_json(&self.path, &txt)
    }
}

// ---------------- RuleStore (procman-rules.json) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanRuleEntry {
    #[serde(default)]
    pub executable_path: String,
    #[serde(default)]
    pub capability: String,
    #[serde(default)]
    pub value: String,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default)]
    pub auto_takeover: bool,
    #[serde(default = "utc_now_iso")]
    pub updated_utc: String,
}

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct DiskRuleEntry {
    #[serde(default)]
    executable_path: String,
    #[serde(default)]
    capability: String,
    #[serde(default)]
    value: String,
    #[serde(default = "default_true")]
    enabled: bool,
    #[serde(default)]
    auto_takeover: bool,
    #[serde(default = "utc_now_iso")]
    updated_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct DiskRuleFile {
    #[serde(default)]
    rules: Vec<DiskRuleEntry>,
    #[serde(default = "default_schema")]
    schema_version: i32,
}

fn default_schema() -> i32 {
    1
}

pub struct RuleStore {
    path: PathBuf,
}

impl RuleStore {
    pub fn new(root: &Path) -> Self {
        Self {
            path: root.join("procman-rules.json"),
        }
    }

    pub fn load(&self) -> Result<Vec<ProcmanRuleEntry>, String> {
        if !self.path.exists() {
            return Ok(Vec::new());
        }
        let raw = std::fs::read_to_string(&self.path)
            .map_err(|_| "进程规则文件无法读取，已暂停规则；原文件保留。".to_string())?;
        if let Ok(file) = serde_json::from_str::<DiskRuleFile>(&raw) {
            return Ok(file
                .rules
                .into_iter()
                .map(|r| ProcmanRuleEntry {
                    executable_path: r.executable_path,
                    capability: r.capability,
                    value: r.value,
                    enabled: r.enabled,
                    auto_takeover: r.auto_takeover,
                    updated_utc: r.updated_utc,
                })
                .collect());
        }
        Err("进程规则文件无法读取，已暂停规则；原文件保留。".to_string())
    }

    pub fn save(&self, mut rule: ProcmanRuleEntry) -> Result<(), String> {
        let p = rule.executable_path.trim();
        if p.is_empty() || !Path::new(p).is_absolute() {
            return Err("规则必须按完整 EXE 路径保存。".to_string());
        }
        if !p.to_ascii_lowercase().ends_with(".exe") {
            return Err("规则目标必须是 EXE。".to_string());
        }
        if is_ace_protected(p) {
            return Err(crate::capabilities::ACE_REASON.to_string());
        }
        if rule.capability.trim().is_empty() {
            return Err("规则能力名不能为空。".to_string());
        }
        rule.executable_path = p.to_string();
        rule.updated_utc = utc_now_iso();
        let mut all = self.load()?;
        all.retain(|r| {
            !(r.executable_path.eq_ignore_ascii_case(&rule.executable_path)
                && r.capability == rule.capability)
        });
        all.push(rule);
        self.write_all(&all)
    }

    pub fn delete(&self, executable_path: &str, capability: &str) -> Result<bool, String> {
        let mut all = self.load()?;
        let before = all.len();
        all.retain(|r| {
            !(r.executable_path.eq_ignore_ascii_case(executable_path)
                && r.capability == capability)
        });
        if all.len() != before {
            self.write_all(&all)?;
            Ok(true)
        } else {
            Ok(false)
        }
    }

    fn write_all(&self, rules: &[ProcmanRuleEntry]) -> Result<(), String> {
        let disk = DiskRuleFile {
            rules: rules
                .iter()
                .map(|r| DiskRuleEntry {
                    executable_path: r.executable_path.clone(),
                    capability: r.capability.clone(),
                    value: r.value.clone(),
                    enabled: r.enabled,
                    auto_takeover: r.auto_takeover,
                    updated_utc: r.updated_utc.clone(),
                })
                .collect(),
            schema_version: 1,
        };
        let txt = serde_json::to_string_pretty(&disk).map_err(|e| e.to_string())?;
        atomic_write_json(&self.path, &txt)
    }
}

// ---------------- BackgroundStore (procman-background.json) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanBackgroundConfig {
    #[serde(default = "default_schema")]
    pub schema_version: i32,
    #[serde(default)]
    pub automatic_memory_enabled: bool,
    #[serde(default = "default_pressure")]
    pub memory_pressure_percent: i32,
    #[serde(default = "default_batch")]
    pub memory_batch_limit: i32,
    #[serde(default = "default_cooldown")]
    pub memory_cooldown_seconds: i32,
    #[serde(default = "default_mode")]
    pub memory_mode: String,
    #[serde(default)]
    pub excluded_executable_paths: Vec<String>,
}

fn default_pressure() -> i32 {
    85
}
fn default_batch() -> i32 {
    5
}
fn default_cooldown() -> i32 {
    600
}
fn default_mode() -> String {
    MODE_NORMAL.to_string()
}

impl Default for ProcmanBackgroundConfig {
    fn default() -> Self {
        Self {
            schema_version: 1,
            automatic_memory_enabled: false,
            memory_pressure_percent: 85,
            memory_batch_limit: 5,
            memory_cooldown_seconds: 600,
            memory_mode: MODE_NORMAL.to_string(),
            excluded_executable_paths: Vec::new(),
        }
    }
}

pub fn validate_background_config(mut cfg: ProcmanBackgroundConfig) -> Result<ProcmanBackgroundConfig, String> {
    if cfg.schema_version != 1
        || !(30..=95).contains(&cfg.memory_pressure_percent)
        || !(1..=256).contains(&cfg.memory_batch_limit)
        || !(60..=86400).contains(&cfg.memory_cooldown_seconds)
        || !matches!(
            cfg.memory_mode.as_str(),
            MODE_NORMAL | MODE_AGGRESSIVE | MODE_DELTA_STABLE
        )
        || cfg.excluded_executable_paths.len() > 256
    {
        return Err("后台管理配置无效：内存阈值需为 30–95%，单次回收进程数需为 1–256，回收间隔需为 60–86400 秒，排除项最多 256 个。".to_string());
    }
    let mut seen = HashSet::new();
    let mut clean = Vec::new();
    for p in cfg.excluded_executable_paths {
        let trimmed = p.trim();
        if trimmed.is_empty()
            || !Path::new(trimmed).is_absolute()
            || trimmed.len() > 32760
            || trimmed.contains('*')
            || trimmed.contains('?')
            || !trimmed.to_ascii_lowercase().ends_with(".exe")
        {
            return Err("排除项必须为完整 EXE 路径，不支持名称通配。".to_string());
        }
        let key = trimmed.to_ascii_lowercase();
        if seen.insert(key) {
            clean.push(trimmed.to_string());
        }
    }
    cfg.excluded_executable_paths = clean;
    Ok(cfg)
}

pub struct BackgroundStore {
    path: PathBuf,
}

impl BackgroundStore {
    pub fn new(root: &Path) -> Self {
        Self {
            path: root.join("procman-background.json"),
        }
    }

    pub fn load(&self) -> Result<ProcmanBackgroundConfig, String> {
        if !self.path.exists() {
            return Ok(ProcmanBackgroundConfig::default());
        }
        let raw = std::fs::read_to_string(&self.path)
            .map_err(|_| "后台管理配置无法读取，已暂停自动回收；原文件保留。".to_string())?;
        let val: Value = serde_json::from_str(&raw)
            .map_err(|_| "后台管理配置无法读取，已暂停自动回收；原文件保留。".to_string())?;
        // Support both PascalCase (C# disk default) and camelCase
        let get_i32 = |a: &str, b: &str, d: i32| {
            val.get(a)
                .or_else(|| val.get(b))
                .and_then(Value::as_i64)
                .map(|v| v as i32)
                .unwrap_or(d)
        };
        let get_bool = |a: &str, b: &str, d: bool| {
            val.get(a)
                .or_else(|| val.get(b))
                .and_then(Value::as_bool)
                .unwrap_or(d)
        };
        let get_str = |a: &str, b: &str, d: &str| {
            val.get(a)
                .or_else(|| val.get(b))
                .and_then(Value::as_str)
                .unwrap_or(d)
                .to_string()
        };
        let excluded = val
            .get("ExcludedExecutablePaths")
            .or_else(|| val.get("excludedExecutablePaths"))
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .map(String::from)
                    .collect()
            })
            .unwrap_or_default();
        validate_background_config(ProcmanBackgroundConfig {
            schema_version: get_i32("SchemaVersion", "schemaVersion", 1),
            automatic_memory_enabled: get_bool(
                "AutomaticMemoryEnabled",
                "automaticMemoryEnabled",
                false,
            ),
            memory_pressure_percent: get_i32("MemoryPressurePercent", "memoryPressurePercent", 85),
            memory_batch_limit: get_i32("MemoryBatchLimit", "memoryBatchLimit", 5),
            memory_cooldown_seconds: get_i32(
                "MemoryCooldownSeconds",
                "memoryCooldownSeconds",
                600,
            ),
            memory_mode: get_str("MemoryMode", "memoryMode", MODE_NORMAL),
            excluded_executable_paths: excluded,
        })
    }

    pub fn save(&self, cfg: &ProcmanBackgroundConfig) -> Result<(), String> {
        let valid = validate_background_config(cfg.clone())?;
        let disk = json!({
            "SchemaVersion": valid.schema_version,
            "AutomaticMemoryEnabled": valid.automatic_memory_enabled,
            "MemoryPressurePercent": valid.memory_pressure_percent,
            "MemoryBatchLimit": valid.memory_batch_limit,
            "MemoryCooldownSeconds": valid.memory_cooldown_seconds,
            "MemoryMode": valid.memory_mode,
            "ExcludedExecutablePaths": valid.excluded_executable_paths,
        });
        let txt = serde_json::to_string_pretty(&disk).map_err(|e| e.to_string())?;
        atomic_write_json(&self.path, &txt)
    }
}

// ---------------- AppSettings helper (settings.json) ----------------

pub fn read_app_settings_json() -> Value {
    let path = app_data_root().join("settings.json");
    std::fs::read_to_string(&path)
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(&s).ok())
        .unwrap_or_else(|| json!({}))
}

pub fn update_app_settings_json<F>(mutate: F) -> Result<(), String>
where
    F: FnOnce(&mut serde_json::Map<String, Value>),
{
    let path = app_data_root().join("settings.json");
    let mut obj = read_app_settings_json()
        .as_object()
        .cloned()
        .unwrap_or_default();
    mutate(&mut obj);
    let txt = serde_json::to_string_pretty(&Value::Object(obj)).map_err(|e| e.to_string())?;
    atomic_write_json(&path, &txt)
}

pub fn settings_bool(v: &Value, key: &str, default: bool) -> bool {
    v.get(key).and_then(Value::as_bool).unwrap_or(default)
}

pub fn settings_u32(v: &Value, key: &str, default: u32) -> u32 {
    v.get(key)
        .and_then(Value::as_u64)
        .map(|n| n as u32)
        .unwrap_or(default)
}

pub fn settings_str<'a>(v: &'a Value, key: &str) -> &'a str {
    v.get(key).and_then(Value::as_str).unwrap_or("")
}

// ---------------- Memory Telemetry & Trimming ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryTelemetry {
    pub total_physical_bytes: u64,
    pub available_physical_bytes: u64,
    pub load_percent: u32,
    pub commit_bytes: Option<u64>,
    pub commit_limit_bytes: Option<u64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryCandidate {
    pub identity: ProcessIdentityArgs,
    pub name: String,
    pub working_set_bytes: i64,
    pub cpu_percent: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryPreview {
    pub id: String,
    pub expires_utc: String,
    pub candidates: Vec<ProcmanMemoryCandidate>,
    pub message: String,
    pub mode: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryTrimArgs {
    #[serde(default)]
    pub preview_id: String,
    #[serde(default)]
    pub processes: Vec<ProcessIdentityArgs>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryTrimItem {
    pub pid: i32,
    pub name: String,
    pub status: String,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub before_bytes: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub after_bytes: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanMemoryTrimReport {
    pub items: Vec<ProcmanMemoryTrimItem>,
    pub message: String,
    pub before: Option<ProcmanMemoryTelemetry>,
    pub after: Option<ProcmanMemoryTelemetry>,
}

pub fn read_memory_telemetry() -> Option<ProcmanMemoryTelemetry> {
    let mut status: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
    status.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
    if unsafe { GlobalMemoryStatusEx(&mut status) } == 0 {
        return None;
    }
    Some(ProcmanMemoryTelemetry {
        total_physical_bytes: status.ullTotalPhys,
        available_physical_bytes: status.ullAvailPhys,
        load_percent: status.dwMemoryLoad,
        commit_bytes: status.ullTotalPageFile.checked_sub(status.ullAvailPageFile),
        commit_limit_bytes: Some(status.ullTotalPageFile),
    })
}

fn is_tool_process(path: &str) -> bool {
    let name = Path::new(path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    name.starts_with("deltanfd") || name.starts_with("delta-backend-")
}

fn is_delta_game(path: &str) -> bool {
    Path::new(path)
        .file_stem()
        .and_then(|s| s.to_str())
        .map(|s| s.eq_ignore_ascii_case("DeltaForceClient-Win64-Shipping"))
        .unwrap_or(false)
}

pub fn build_memory_preview(
    cfg: &ProcmanBackgroundConfig,
    rules: &[ProcmanRuleEntry],
    change_log: &ChangeLog,
    last_trims: &HashMap<String, u64>,
) -> (ProcmanMemoryPreview, u64) {
    let now_secs = unix_now_secs();
    let expires_secs = now_secs + 120;
    let mode = cfg.memory_mode.clone();
    if mode == MODE_AGGRESSIVE {
        let preview = ProcmanMemoryPreview {
            id: uuid::Uuid::new_v4().to_string(),
            expires_utc: format_unix_iso(expires_secs),
            candidates: Vec::new(),
            message: format!(
                "激进回收：不统计进程，请求全局工作集及低优先级待备列表回收，忽略逐进程保护与排除名单，可能影响 ACE、游戏和系统。保留其他待备缓存，不强制写回修改页列表；需要管理员权限，仍可能造成换页或卡顿。 最短重复间隔 {:.1} 分钟；预览 2 分钟内有效。",
                cfg.memory_cooldown_seconds as f64 / 60.0
            ),
            mode,
        };
        return (preview, expires_secs);
    }

    let fg = if mode == MODE_DELTA_STABLE {
        0
    } else {
        foreground_pid()
    };
    let self_pid = std::process::id() as i32;
    let settings = read_app_settings_json();
    let custom_game_on = settings_bool(&settings, "CustomGameModeEnabled", false);
    let custom_game_path = settings_str(&settings, "CustomGameExecutablePath");

    let mut candidates = Vec::new();
    for pid in enumerate_pids() {
        let Some(id) = try_identify(pid) else {
            continue;
        };
        if is_ace_protected(&id.executable_path) || is_delta_game(&id.executable_path) {
            continue;
        }
        if custom_game_on
            && !custom_game_path.is_empty()
            && id.executable_path.eq_ignore_ascii_case(custom_game_path)
        {
            continue;
        }
        if mode == MODE_DELTA_STABLE {
            if is_protected_path(&id.executable_path) {
                continue;
            }
            if rules
                .iter()
                .any(|r| r.executable_path.eq_ignore_ascii_case(&id.executable_path))
            {
                continue;
            }
        } else {
            if pid == self_pid || (fg > 0 && pid == fg) || fg <= 0 {
                continue;
            }
            if is_protected_path(&id.executable_path) || is_tool_process(&id.executable_path) {
                continue;
            }
            if cfg
                .excluded_executable_paths
                .iter()
                .any(|p| p.eq_ignore_ascii_case(&id.executable_path))
            {
                continue;
            }
            if rules.iter().any(|r| {
                r.enabled && r.executable_path.eq_ignore_ascii_case(&id.executable_path)
            }) {
                continue;
            }
            if !change_log
                .for_process(id.pid, id.start_time_utc_ticks, &id.executable_path)
                .is_empty()
            {
                continue;
            }
        }
        let mkey = format!(
            "{}:{}:{}",
            id.pid,
            id.start_time_utc_ticks,
            id.executable_path.to_ascii_lowercase()
        );
        if let Some(&prev) = last_trims.get(&mkey) {
            if now_secs.saturating_sub(prev) < cfg.memory_cooldown_seconds as u64 {
                continue;
            }
        }
        let Some(ws) = read_working_set_bytes(pid) else {
            continue;
        };
        let name = Path::new(&id.executable_path)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("")
            .to_string();
        candidates.push(ProcmanMemoryCandidate {
            identity: id,
            name,
            working_set_bytes: ws as i64,
            cpu_percent: 0.0,
        });
    }
    candidates.sort_by(|a, b| b.working_set_bytes.cmp(&a.working_set_bytes));
    if mode != MODE_DELTA_STABLE {
        candidates.truncate(cfg.memory_batch_limit.max(1) as usize);
    }

    let note = if mode == MODE_DELTA_STABLE {
        "稳洲回收：跳过当前所选游戏、三角洲主进程、系统进程、ACE 保护进程和有规则的进程（含停用规则）；其余进程包括前台和工具。不受普通模式数量或排除名单限制，不清空全局待备缓存、不强制写回修改页列表。权限不足、身份不明、冷却中的进程跳过。".to_string()
    } else {
        format!(
            "普通回收：不设内存大小门槛、不检测 CPU 占用，每次最多 {} 个后台应用。保护当前所选游戏、三角洲、工具、系统、前台、排除名单及已有设置/规则的进程。",
            cfg.memory_batch_limit
        )
    };
    let preview = ProcmanMemoryPreview {
        id: uuid::Uuid::new_v4().to_string(),
        expires_utc: format_unix_iso(expires_secs),
        candidates,
        message: format!(
            "{note} 最短重复间隔 {:.1} 分钟；预览 2 分钟内有效。",
            cfg.memory_cooldown_seconds as f64 / 60.0
        ),
        mode,
    };
    (preview, expires_secs)
}

pub fn trim_single_process(id: &ProcessIdentityArgs) -> ProcmanMemoryTrimItem {
    let name = Path::new(&id.executable_path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_string();
    let Some(h) = open_process(id.pid, 0x1000 | 0x0100) else {
        return ProcmanMemoryTrimItem {
            pid: id.pid,
            name,
            status: "skipped".to_string(),
            message: "无法确认进程身份或没有工作集操作权限。".to_string(),
            before_bytes: None,
            after_bytes: None,
        };
    };
    if !verify_identity(id) {
        return ProcmanMemoryTrimItem {
            pid: id.pid,
            name,
            status: "skipped".to_string(),
            message: "无法确认进程身份或没有工作集操作权限。".to_string(),
            before_bytes: None,
            after_bytes: None,
        };
    }
    let mut before: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
    before.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
    if unsafe { K32GetProcessMemoryInfo(h.0, &mut before, before.cb) } == 0 {
        return ProcmanMemoryTrimItem {
            pid: id.pid,
            name,
            status: "skipped".to_string(),
            message: "无法读取操作前工作集，未执行回收。".to_string(),
            before_bytes: None,
            after_bytes: None,
        };
    }
    if unsafe { K32EmptyWorkingSet(h.0) } == 0 {
        return ProcmanMemoryTrimItem {
            pid: id.pid,
            name,
            status: "failed".to_string(),
            message: format!("EmptyWorkingSet 失败（Win32 {}）。", unsafe { GetLastError() }),
            before_bytes: Some(before.WorkingSetSize as i64),
            after_bytes: None,
        };
    }
    let mut after: PROCESS_MEMORY_COUNTERS = unsafe { std::mem::zeroed() };
    after.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
    if unsafe { K32GetProcessMemoryInfo(h.0, &mut after, after.cb) } == 0 {
        return ProcmanMemoryTrimItem {
            pid: id.pid,
            name,
            status: "requested".to_string(),
            message: "工作集回收请求成功，回读失败，效果未知。".to_string(),
            before_bytes: Some(before.WorkingSetSize as i64),
            after_bytes: None,
        };
    }
    ProcmanMemoryTrimItem {
        pid: id.pid,
        name,
        status: "completed".to_string(),
        message: "请求已完成并回读；仅表示工作集变化，不等于释放了等量物理内存。".to_string(),
        before_bytes: Some(before.WorkingSetSize as i64),
        after_bytes: Some(after.WorkingSetSize as i64),
    }
}

pub fn trim_global_memory() -> ProcmanMemoryTrimReport {
    let before = read_memory_telemetry();
    let mut items = Vec::new();
    let mut token: HANDLE = std::ptr::null_mut();
    let opened = unsafe {
        OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
            &mut token,
        )
    };
    if opened == 0 {
        items.push(ProcmanMemoryTrimItem {
            pid: 0,
            name: "全局回收".to_string(),
            status: "failed".to_string(),
            message: format!("无法打开进程令牌（Win32 {}）。", unsafe { GetLastError() }),
            before_bytes: None,
            after_bytes: None,
        });
    } else {
        let priv_name: Vec<u16> = "SeProfileSingleProcessPrivilege\0".encode_utf16().collect();
        let mut luid = LUID {
            LowPart: 0,
            HighPart: 0,
        };
        if unsafe { LookupPrivilegeValueW(std::ptr::null(), priv_name.as_ptr(), &mut luid) } == 0 {
            items.push(ProcmanMemoryTrimItem {
                pid: 0,
                name: "全局回收".to_string(),
                status: "failed".to_string(),
                message: "查找全局回收特权失败。".to_string(),
                before_bytes: None,
                after_bytes: None,
            });
        } else {
            let mut next = TOKEN_PRIVILEGES {
                PrivilegeCount: 1,
                Privileges: [windows_sys::Win32::Security::LUID_AND_ATTRIBUTES {
                    Luid: luid,
                    Attributes: SE_PRIVILEGE_ENABLED,
                }],
            };
            let mut prev: TOKEN_PRIVILEGES = unsafe { std::mem::zeroed() };
            let mut ret_len = 0u32;
            let adj = unsafe {
                AdjustTokenPrivileges(
                    token,
                    0,
                    &mut next,
                    std::mem::size_of::<TOKEN_PRIVILEGES>() as u32,
                    &mut prev,
                    &mut ret_len,
                )
            };
            let err = unsafe { GetLastError() };
            if adj == 0 || err == 1300 {
                items.push(ProcmanMemoryTrimItem {
                    pid: 0,
                    name: "全局回收".to_string(),
                    status: "failed".to_string(),
                    message: "当前令牌缺少全局回收特权，请以管理员身份运行。".to_string(),
                    before_bytes: None,
                    after_bytes: None,
                });
            } else {
                // Commands: 2 = EmptyWorkingSets, 5 = PurgeLowPriorityStandbyList (never 3 or 4)
                for (cmd, label) in [
                    (2i32, "系统全局工作集回收"),
                    (5i32, "低优先级待备列表回收"),
                ] {
                    let st = unsafe { NtSetSystemInformation(80, &cmd, 4) };
                    items.push(ProcmanMemoryTrimItem {
                        pid: 0,
                        name: label.to_string(),
                        status: if st >= 0 { "completed" } else { "failed" }.to_string(),
                        message: if st >= 0 {
                            "系统已接受全局回收请求；不保证可用内存永久增加。".to_string()
                        } else {
                            format!("系统拒绝全局回收，NTSTATUS=0x{:08X}。", st as u32)
                        },
                        before_bytes: None,
                        after_bytes: None,
                    });
                }
                if prev.PrivilegeCount > 0 {
                    unsafe {
                        AdjustTokenPrivileges(
                            token,
                            0,
                            &prev,
                            0,
                            std::ptr::null_mut(),
                            std::ptr::null_mut(),
                        );
                    }
                }
            }
        }
        unsafe {
            CloseHandle(token);
        }
    }
    ProcmanMemoryTrimReport {
        items,
        message: "激进回收：请求系统全局工作集与低优先级待备列表回收；保留其他待备缓存，不强制写回修改页列表。范围包括三角洲、前台和系统，仍可能导致重新调页及短暂卡顿。".to_string(),
        before,
        after: read_memory_telemetry(),
    }
}
