use crate::win_util::{
    acquire_file_mutex, acquire_global_mutex, apply_sddl_to_path, atomic_write,
    atomic_write_bytes, current_user_sid, ensure_admin_protected_dir, expand_env_strings,
    has_reparse_point_in_ancestors, is_elevated, kernel_boot_id, machine_id_hash, query_service,
    reg_delete_value, reg_delete_value_wow, reg_enum_string_values, reg_read_multi_sz,
    reg_read_string, reg_read_string_wow, reg_read_value_checked, reg_write_dword,
    reg_write_string_wow, run_cmd, set_service_start_and_state_ex, sha256_upper, to_wide,
    tweak_backup_from_reg_value, tweak_backup_save_once, utc_now_iso, wide_ptr_to_string,
    RegReadValue, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{
    app_data_root, ensure_admin_only_directory, has_reparse_point_in_chain,
    verify_authenticode_signer, OperationResult,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashSet, VecDeque};
use std::ffi::c_void;
use std::io::Write as _;
use std::os::windows::fs::MetadataExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use windows_sys::Win32::Foundation::HANDLE;
use windows_sys::Win32::System::Registry::{
    HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, KEY_WOW64_64KEY,
};

/// Exact match to .NET `System.Text.Json.JsonSerializer.Serialize` with
/// `JavaScriptEncoder.Default` (compact JSON, declaration order from typed Rust structs,
/// HTML/JS-sensitive ASCII chars `&`, `'`, `+`, `<`, `>`, `"`, `` ` ``, control chars, DEL,
/// and all non-ASCII chars escaped as uppercase `\uXXXX` / UTF-16 surrogate pairs).
struct CSharpDefaultFormatter;

impl serde_json::ser::Formatter for CSharpDefaultFormatter {
    fn write_char_escape<W>(
        &mut self,
        writer: &mut W,
        char_escape: serde_json::ser::CharEscape,
    ) -> std::io::Result<()>
    where
        W: ?Sized + std::io::Write,
    {
        use serde_json::ser::CharEscape;
        match char_escape {
            CharEscape::Quote => writer.write_all(b"\\u0022"),
            CharEscape::ReverseSolidus => writer.write_all(b"\\\\"),
            CharEscape::Solidus => writer.write_all(b"/"),
            CharEscape::Backspace => writer.write_all(b"\\b"),
            CharEscape::FormFeed => writer.write_all(b"\\f"),
            CharEscape::LineFeed => writer.write_all(b"\\n"),
            CharEscape::CarriageReturn => writer.write_all(b"\\r"),
            CharEscape::Tab => writer.write_all(b"\\t"),
            CharEscape::AsciiControl(b) => write!(writer, "\\u{:04X}", b),
        }
    }

    fn write_string_fragment<W>(&mut self, writer: &mut W, fragment: &str) -> std::io::Result<()>
    where
        W: ?Sized + std::io::Write,
    {
        let mut start = 0usize;
        for (idx, ch) in fragment.char_indices() {
            let needs_escape = matches!(ch, '&' | '\'' | '+' | '<' | '>' | '`' | '\x7F')
                || !ch.is_ascii();
            if needs_escape {
                if idx > start {
                    writer.write_all(&fragment.as_bytes()[start..idx])?;
                }
                if ch.is_ascii() {
                    write!(writer, "\\u{:04X}", ch as u32)?;
                } else {
                    let mut utf16 = [0u16; 2];
                    for unit in ch.encode_utf16(&mut utf16) {
                        write!(writer, "\\u{:04X}", unit)?;
                    }
                }
                start = idx + ch.len_utf8();
            }
        }
        if start < fragment.len() {
            writer.write_all(&fragment.as_bytes()[start..])?;
        }
        Ok(())
    }
}

fn to_csharp_default_json<T: Serialize>(value: &T) -> String {
    let mut buf = Vec::new();
    let mut ser = serde_json::Serializer::with_formatter(&mut buf, CSharpDefaultFormatter);
    if value.serialize(&mut ser).is_ok() {
        String::from_utf8(buf).unwrap_or_default()
    } else {
        String::new()
    }
}

/// Normalizes an ISO-8601 timestamp string to match .NET `DateTimeOffset` JSON serialization:
/// trailing `Z`/`z` becomes `+00:00`, and trailing fractional zeros (e.g. `.0000000`) are trimmed.
fn normalize_csharp_datetime_offset(raw: &str) -> String {
    let s = raw.trim();
    if s.is_empty() {
        return String::new();
    }
    let (body, tz) = if let Some(stripped) = s.strip_suffix('Z').or_else(|| s.strip_suffix('z')) {
        (stripped, "+00:00")
    } else if s.len() >= 6 {
        let split = s.len() - 6;
        let tail = &s[split..];
        if (tail.starts_with('+') || tail.starts_with('-'))
            && tail.as_bytes()[3] == b':'
            && tail.as_bytes()[1].is_ascii_digit()
            && tail.as_bytes()[2].is_ascii_digit()
            && tail.as_bytes()[4].is_ascii_digit()
            && tail.as_bytes()[5].is_ascii_digit()
        {
            (&s[..split], tail)
        } else {
            return s.to_string();
        }
    } else {
        return s.to_string();
    };
    if let Some((prefix, frac)) = body.split_once('.') {
        if !frac.is_empty() && frac.bytes().all(|b| b.is_ascii_digit()) {
            let trimmed = frac.trim_end_matches('0');
            if trimmed.is_empty() {
                return format!("{prefix}{tz}");
            }
            return format!("{prefix}.{trimmed}{tz}");
        }
    }
    format!("{body}{tz}")
}

/// Restores literal `+` in a serialized .NET `DateTimeOffset` JSON field (`Utf8JsonWriter.WriteStringValue(DateTimeOffset)`
/// writes `+00:00` directly without `JavaScriptEncoder.Default` escaping `+` to `\u002B`).
fn unescape_csharp_datetime_offset_field(json: String, field_name: &str) -> String {
    let needle = format!("\"{field_name}\":\"");
    let Some(pos) = json.find(&needle) else {
        return json;
    };
    let val_start = pos + needle.len();
    let Some(rel_end) = json[val_start..].find('"') else {
        return json;
    };
    let val_end = val_start + rel_end;
    let val = &json[val_start..val_end];
    if !val.contains("\\u002B") {
        return json;
    }
    let mut out = String::with_capacity(json.len());
    out.push_str(&json[..val_start]);
    out.push_str(&val.replace("\\u002B", "+"));
    out.push_str(&json[val_end..]);
    out
}

fn utc_now_csharp_offset() -> String {
    normalize_csharp_datetime_offset(&utc_now_iso())
}

const DN_STARTED: u32 = 0x0000_0008;
const CM_DISABLE_PERSIST: u32 = 0x0000_0008;
const CM_GETIDLIST_FILTER_PRESENT: u32 = 0x0000_0100;
const CM_DRP_HARDWAREID: u32 = 2;
const DIGCF_PRESENT: u32 = 0x0000_0002;
const DOTNET_FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
const CSIDL_STARTUP: i32 = 0x0007;
const CSIDL_COMMON_STARTUP: i32 = 0x0018;
const SE_FILE_OBJECT: u32 = 1;
const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
const SDDL_REVISION_1: u32 = 1;

#[repr(C)]
#[derive(Clone, Copy)]
struct WinGuid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

const DISPLAY_CLASS_WIN_GUID: WinGuid = WinGuid {
    data1: 0x4d36e968,
    data2: 0xe325,
    data3: 0x11ce,
    data4: [0xbf, 0xc1, 0x08, 0x00, 0x2b, 0xe1, 0x03, 0x18],
};

#[repr(C)]
struct SpDevInfoData {
    cb_size: u32,
    class_guid: WinGuid,
    dev_inst: u32,
    reserved: usize,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct WinFileTime {
    low: u32,
    high: u32,
}

#[link(name = "cfgmgr32")]
extern "system" {
    fn CM_Locate_DevNodeW(devinst: *mut u32, device_id: *const u16, flags: u32) -> u32;
    fn CM_Get_DevNode_Status(
        status: *mut u32,
        problem: *mut u32,
        devinst: u32,
        flags: u32,
    ) -> u32;
    fn CM_Disable_DevNode(devinst: u32, flags: u32) -> u32;
    fn CM_Enable_DevNode(devinst: u32, flags: u32) -> u32;
    fn CM_Get_Device_ID_List_SizeW(pul_len: *mut u32, filter: *const u16, flags: u32) -> u32;
    fn CM_Get_Device_ID_ListW(
        filter: *const u16,
        buffer: *mut u16,
        buffer_len: u32,
        flags: u32,
    ) -> u32;
    fn CM_Get_DevNode_Registry_PropertyW(
        devinst: u32,
        property: u32,
        reg_data_type: *mut u32,
        buffer: *mut u8,
        length: *mut u32,
        flags: u32,
    ) -> u32;
}

#[link(name = "setupapi")]
extern "system" {
    fn SetupDiGetClassDevsW(
        class_guid: *const c_void,
        enumerator: *const u16,
        hwnd_parent: *mut c_void,
        flags: u32,
    ) -> *mut c_void;
    fn SetupDiEnumDeviceInfo(
        dev_info_set: *mut c_void,
        member_index: u32,
        dev_info_data: *mut c_void,
    ) -> i32;
    fn SetupDiGetDeviceInstanceIdW(
        dev_info_set: *mut c_void,
        dev_info_data: *mut c_void,
        device_instance_id: *mut u16,
        device_instance_id_size: u32,
        required_size: *mut u32,
    ) -> i32;
    fn SetupDiDestroyDeviceInfoList(dev_info_set: *mut c_void) -> i32;
}

#[link(name = "shell32")]
extern "system" {
    fn SHGetFolderPathW(
        hwnd: *mut c_void,
        csidl: i32,
        token: HANDLE,
        flags: u32,
        psz_path: *mut u16,
    ) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn LocalFree(hmem: *mut c_void) -> *mut c_void;
    fn SetFileTime(
        h_file: HANDLE,
        creation: *const WinFileTime,
        last_access: *const WinFileTime,
        last_write: *const WinFileTime,
    ) -> i32;
    fn SetFileAttributesW(lp_file_name: *const u16, dw_file_attributes: u32) -> i32;
}

#[link(name = "advapi32")]
extern "system" {
    fn GetNamedSecurityInfoW(
        p_object_name: *const u16,
        object_type: u32,
        security_info: u32,
        ppsid_owner: *mut *mut c_void,
        ppsid_group: *mut *mut c_void,
        pp_dacl: *mut *mut c_void,
        pp_sacl: *mut *mut c_void,
        pp_security_descriptor: *mut *mut c_void,
    ) -> u32;
    fn ConvertSecurityDescriptorToStringSecurityDescriptorW(
        security_descriptor: *const c_void,
        requested_string_sd_revision: u32,
        security_information: u32,
        string_security_descriptor: *mut *mut u16,
        string_security_descriptor_len: *mut u32,
    ) -> i32;
}

const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
const RUN32_KEY: &str = r"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
const KERNEL_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
const DISPLAY_CLASS_GUID: &str = "{4d36e968-e325-11ce-bfc1-08002be10318}";

fn is_isolated_mode() -> bool {
    std::env::var("DELTANFD_BACKEND_ISOLATED_ROOT")
        .ok()
        .is_some_and(|s| !s.trim().is_empty())
}

// ---------------- Minimal RFC 4648 Base64 ----------------

const B64_TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

fn base64_encode(input: &[u8]) -> String {
    let mut out = String::with_capacity(((input.len() + 2) / 3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(B64_TABLE[((triple >> 18) & 0x3F) as usize] as char);
        out.push(B64_TABLE[((triple >> 12) & 0x3F) as usize] as char);
        if chunk.len() > 1 {
            out.push(B64_TABLE[((triple >> 6) & 0x3F) as usize] as char);
        } else {
            out.push('=');
        }
        if chunk.len() > 2 {
            out.push(B64_TABLE[(triple & 0x3F) as usize] as char);
        } else {
            out.push('=');
        }
    }
    out
}

fn base64_decode(input: &str) -> Result<Vec<u8>, String> {
    let clean: Vec<u8> = input
        .bytes()
        .filter(|b| !b.is_ascii_whitespace())
        .collect();
    if clean.len() % 4 != 0 {
        return Err("Base64 长度无效。".to_string());
    }
    let val = |b: u8| -> Result<u8, String> {
        match b {
            b'A'..=b'Z' => Ok(b - b'A'),
            b'a'..=b'z' => Ok(b - b'a' + 26),
            b'0'..=b'9' => Ok(b - b'0' + 52),
            b'+' => Ok(62),
            b'/' => Ok(63),
            _ => Err("Base64 包含非法字符。".to_string()),
        }
    };
    let mut out = Vec::with_capacity((clean.len() / 4) * 3);
    for chunk in clean.chunks_exact(4) {
        let a = val(chunk[0])? as u32;
        let b = val(chunk[1])? as u32;
        let c_pad = chunk[2] == b'=';
        let d_pad = chunk[3] == b'=';
        if c_pad && !d_pad {
            return Err("Base64 填充无效。".to_string());
        }
        let c = if c_pad { 0 } else { val(chunk[2])? as u32 };
        let d = if d_pad { 0 } else { val(chunk[3])? as u32 };
        let triple = (a << 18) | (b << 12) | (c << 6) | d;
        out.push(((triple >> 16) & 0xFF) as u8);
        if !c_pad {
            out.push(((triple >> 8) & 0xFF) as u8);
        }
        if !d_pad {
            out.push((triple & 0xFF) as u8);
        }
    }
    Ok(out)
}

// ---------------- BCD Normalization ----------------

fn normalize_bcd_bool(raw: &str) -> Option<&'static str> {
    let t = raw.trim();
    if t.is_empty() {
        return Some("");
    }
    match t.to_lowercase().as_str() {
        "yes" | "true" | "1" | "是" => Some("yes"),
        "no" | "false" | "0" | "否" => Some("no"),
        _ => None,
    }
}

fn is_braced_guid(s: &str) -> bool {
    let t = s.trim();
    t.len() == 38
        && t.starts_with('{')
        && t.ends_with('}')
        && uuid::Uuid::parse_str(&t[1..37]).is_ok()
}

fn extract_braced_guids(line: &str) -> Vec<String> {
    let mut out = Vec::new();
    let bytes = line.as_bytes();
    let mut i = 0usize;
    while i + 38 <= bytes.len() {
        if bytes[i] == b'{' && bytes[i + 37] == b'}' {
            if let Ok(seg) = std::str::from_utf8(&bytes[i..i + 38]) {
                if is_braced_guid(seg) {
                    out.push(seg.to_ascii_lowercase());
                    i += 38;
                    continue;
                }
            }
        }
        i += 1;
    }
    out
}

#[derive(Debug, Clone, Serialize)]
struct ParsedBcdNode {
    #[serde(rename = "Id")]
    id: String,
    #[serde(rename = "Clock")]
    clock: String,
    #[serde(rename = "Tick")]
    tick: String,
    #[serde(rename = "Inherits")]
    inherits: Vec<String>,
}

fn parse_bcd_entry(output: &str) -> Result<ParsedBcdNode, String> {
    if output.len() > 128 * 1024 {
        return Err("BCD 输出超过上限。".to_string());
    }
    let first_guid = output
        .lines()
        .find_map(|l| extract_braced_guids(l).into_iter().next())
        .ok_or_else(|| "未读取到明确的启动项身份。".to_string())?;

    let mut clock: Option<String> = None;
    let mut tick: Option<String> = None;
    let mut inherits = Vec::new();
    let mut in_inherit = false;

    for raw in output.lines() {
        let line = raw.trim();
        if line.is_empty() {
            continue;
        }
        let parts: Vec<&str> = line.split_whitespace().collect();
        if parts.is_empty() {
            continue;
        }
        if parts[0].eq_ignore_ascii_case("inherit") {
            in_inherit = true;
        } else if !is_braced_guid(line) {
            in_inherit = false;
        }
        if in_inherit {
            for g in extract_braced_guids(line) {
                if !inherits.iter().any(|x| x == &g) {
                    inherits.push(g);
                }
            }
        }
        if parts[0].eq_ignore_ascii_case("useplatformclock") {
            if parts.len() != 2 || clock.is_some() {
                return Err("BCD useplatformclock 覆盖重复或格式异常。".to_string());
            }
            let norm = normalize_bcd_bool(parts[1])
                .filter(|v| !v.is_empty())
                .ok_or_else(|| format!("BCD useplatformclock 值无法识别：{}", parts[1]))?;
            clock = Some(norm.to_string());
        } else if parts[0].eq_ignore_ascii_case("useplatformtick") {
            if parts.len() != 2 || tick.is_some() {
                return Err("BCD useplatformtick 覆盖重复或格式异常。".to_string());
            }
            let norm = normalize_bcd_bool(parts[1])
                .filter(|v| !v.is_empty())
                .ok_or_else(|| format!("BCD useplatformtick 值无法识别：{}", parts[1]))?;
            tick = Some(norm.to_string());
        }
    }

    Ok(ParsedBcdNode {
        id: first_guid,
        clock: clock.unwrap_or_default(),
        tick: tick.unwrap_or_default(),
        inherits,
    })
}

#[derive(Debug, Clone)]
struct ClockBcdState {
    entry_id: String,
    clock: String,
    tick: String,
    inheritance: String,
    inherited_override: bool,
}

fn read_bcd_clock_state() -> Result<ClockBcdState, String> {
    let query = |id: &str| -> Result<String, String> {
        let (code, out, err) = run_cmd("bcdedit.exe", &["/enum", id, "/v"])?;
        if code != 0 {
            return Err(format!("BCD 工具退出码 {code}：{}", err.trim()));
        }
        Ok(out)
    };
    let current = parse_bcd_entry(&query("{current}")?)?;
    let mut pending: VecDeque<String> = current.inherits.iter().cloned().collect();
    let mut inherited: BTreeMap<String, ParsedBcdNode> = BTreeMap::new();
    while let Some(id) = pending.pop_front() {
        if id == current.id {
            return Err("启动项继承存在循环。".to_string());
        }
        if inherited.contains_key(&id) {
            continue;
        }
        if inherited.len() >= 12 {
            return Err("启动项继承超过核对上限。".to_string());
        }
        let node = parse_bcd_entry(&query(&id)?)?;
        if node.id != id {
            return Err("继承启动项身份不匹配。".to_string());
        }
        for p in &node.inherits {
            pending.push_back(p.clone());
        }
        inherited.insert(id, node);
    }
    #[derive(Serialize)]
    struct ParsedBcdKv<'a> {
        #[serde(rename = "Key")]
        key: &'a str,
        #[serde(rename = "Value")]
        value: &'a ParsedBcdNode,
    }
    let pairs: Vec<ParsedBcdKv<'_>> = inherited
        .iter()
        .map(|(k, v)| ParsedBcdKv {
            key: k.as_str(),
            value: v,
        })
        .collect();
    let inheritance = sha256_upper(to_csharp_default_json(&pairs).as_bytes());
    let inherited_override = inherited
        .values()
        .any(|v| !v.clock.is_empty() || !v.tick.is_empty());
    Ok(ClockBcdState {
        entry_id: current.id,
        clock: current.clock,
        tick: current.tick,
        inheritance,
        inherited_override,
    })
}

fn read_bcd_raw_for_timer_recovery() -> (i32, String) {
    match run_cmd("bcdedit.exe", &["/enum", "{current}"]) {
        Ok((code, out, _)) => (code, out),
        Err(_) => (-1, String::new()),
    }
}

// ---------------- Clock Environment v4 (HPET Device-Only + BCD Source) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HpetDeviceState {
    pub instance_id: String,
    pub identity: String,
    pub name: String,
    pub status: u32,
    pub problem: u32,
}

impl HpetDeviceState {
    fn disabled(&self) -> bool {
        self.problem == 22
    }
    fn can_disable(&self) -> bool {
        self.problem == 0 && (self.status & 0x2000) != 0
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct ClockEnvironmentStep {
    #[serde(rename = "Key")]
    key: String,
    #[serde(rename = "Identity")]
    identity: String,
    #[serde(rename = "Original")]
    original: String,
    #[serde(rename = "Applied")]
    applied: String,
    #[serde(rename = "Attempted", default)]
    attempted: bool,
    #[serde(rename = "Verified", default)]
    verified: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct ClockEnvironmentBackup {
    #[serde(rename = "Schema")]
    schema: i32,
    #[serde(rename = "Id")]
    id: String,
    #[serde(rename = "Kind")]
    kind: String,
    #[serde(rename = "Machine")]
    machine: String,
    #[serde(rename = "Sid")]
    sid: String,
    #[serde(rename = "EntryId")]
    entry_id: String,
    #[serde(rename = "Inheritance")]
    inheritance: String,
    #[serde(rename = "BootId")]
    boot_id: String,
    #[serde(rename = "Phase")]
    phase: String,
    #[serde(rename = "UpdatedUtc")]
    updated_utc: String,
    #[serde(rename = "Steps")]
    steps: Vec<ClockEnvironmentStep>,
}

impl ClockEnvironmentBackup {
    fn restored(&self) -> bool {
        self.phase == "Restored"
    }
    fn settled(&self) -> bool {
        self.phase == "Applied" || self.phase == "Restored"
    }
    fn attempted(&self) -> bool {
        self.steps.iter().any(|s| s.attempted)
    }
    fn has_source(&self) -> bool {
        self.kind == "source" || (self.kind == "hpet" && (self.schema == 2 || self.schema == 3))
    }
    fn digest(&self) -> String {
        #[derive(Serialize)]
        struct ClockEnvBackupDigestPayload<'a> {
            #[serde(rename = "Schema")]
            schema: i32,
            #[serde(rename = "Id")]
            id: &'a str,
            #[serde(rename = "Kind")]
            kind: &'a str,
            #[serde(rename = "Machine")]
            machine: &'a str,
            #[serde(rename = "Sid")]
            sid: &'a str,
            #[serde(rename = "EntryId")]
            entry_id: &'a str,
            #[serde(rename = "Inheritance")]
            inheritance: &'a str,
            #[serde(rename = "BootId")]
            boot_id: &'a str,
            #[serde(rename = "Phase")]
            phase: &'a str,
            #[serde(rename = "UpdatedUtc")]
            updated_utc: String,
            #[serde(rename = "Steps")]
            steps: &'a [ClockEnvironmentStep],
            #[serde(rename = "Restored")]
            restored: bool,
            #[serde(rename = "Settled")]
            settled: bool,
            #[serde(rename = "Attempted")]
            attempted: bool,
        }
        let payload = ClockEnvBackupDigestPayload {
            schema: self.schema,
            id: &self.id,
            kind: &self.kind,
            machine: &self.machine,
            sid: &self.sid,
            entry_id: &self.entry_id,
            inheritance: &self.inheritance,
            boot_id: &self.boot_id,
            phase: &self.phase,
            updated_utc: normalize_csharp_datetime_offset(&self.updated_utc),
            steps: &self.steps,
            restored: self.restored(),
            settled: self.settled(),
            attempted: self.attempted(),
        };
        let json = unescape_csharp_datetime_offset_field(
            to_csharp_default_json(&payload),
            "UpdatedUtc",
        );
        sha256_upper(json.as_bytes())
    }
}

fn clock_env_store_dir() -> PathBuf {
    if is_isolated_mode() {
        return app_data_root().join("DeltaNFD Clock Environment");
    }
    let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(pd).join("DeltaNFD Clock Environment")
}

fn clock_env_file(kind: &str) -> PathBuf {
    clock_env_store_dir().join(format!("{kind}.json"))
}

fn legacy_appdata_hpet_backup_path() -> PathBuf {
    app_data_root().join("clock-environment-hpet-v4.json")
}

fn legacy_appdata_source_backup_path() -> PathBuf {
    app_data_root().join("clock-environment-source.json")
}

fn is_valid_hpet_device_id(id: &str) -> bool {
    let up = id.to_ascii_uppercase();
    if id.len() > 512 || !up.starts_with("ACPI\\PNP0103\\") || id.contains("..") {
        return false;
    }
    let tail = &id["ACPI\\PNP0103\\".len()..];
    !tail.is_empty()
        && tail
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '&' | '.' | '-'))
}

fn read_hpet_device(id: &str) -> Result<HpetDeviceState, String> {
    if !is_valid_hpet_device_id(id) {
        return Err("设备不在 HPET 固定范围。".to_string());
    }
    let w = to_wide(id);
    let mut node = 0u32;
    let loc = unsafe { CM_Locate_DevNodeW(&mut node, w.as_ptr(), 0) };
    if loc != 0 {
        return Err(format!("设备定位失败（CR=0x{loc:X}）。"));
    }
    let mut hw_buf = vec![0u8; 8192];
    let mut reg_type = 0u32;
    let mut len = hw_buf.len() as u32;
    let prop_rc = unsafe {
        CM_Get_DevNode_Registry_PropertyW(
            node,
            CM_DRP_HARDWAREID,
            &mut reg_type,
            hw_buf.as_mut_ptr(),
            &mut len,
            0,
        )
    };
    if prop_rc != 0 || reg_type != 7 || (len as usize) > hw_buf.len() || len % 2 != 0 {
        return Err("HPET 硬件标识格式异常。".to_string());
    }
    let u16s: Vec<u16> = hw_buf[..len as usize]
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let mut hw_vals: Vec<String> = u16s
        .split(|&c| c == 0)
        .filter(|part| !part.is_empty())
        .map(String::from_utf16_lossy)
        .collect();
    if !hw_vals
        .iter()
        .any(|v| v.eq_ignore_ascii_case(r"ACPI\PNP0103"))
    {
        return Err("HPET 硬件标识未通过交叉核对。".to_string());
    }
    let mut status = 0u32;
    let mut problem = 0u32;
    let st_rc = unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, node, 0) };
    if st_rc != 0 {
        return Err(format!("设备状态读取失败（CR=0x{st_rc:X}）。"));
    }
    let reg_key = format!(r"SYSTEM\CurrentControlSet\Enum\{id}");
    let class_guid = reg_read_string(HKEY_LOCAL_MACHINE, &reg_key, "ClassGUID").unwrap_or_default();
    let service = reg_read_string(HKEY_LOCAL_MACHINE, &reg_key, "Service").unwrap_or_default();
    let driver = reg_read_string(HKEY_LOCAL_MACHINE, &reg_key, "Driver").unwrap_or_default();
    for v in &mut hw_vals {
        *v = v.to_uppercase();
    }
    hw_vals.sort();
    // Exact match to C# InspectionJsonContext.HpetDeviceIdentityFingerprint
    #[derive(Serialize)]
    struct HpetDeviceIdentityPayload<'a> {
        #[serde(rename = "Id")]
        id: String,
        #[serde(rename = "Hardware")]
        hardware: &'a [String],
        #[serde(rename = "Class")]
        class: &'a str,
        #[serde(rename = "Service")]
        service: &'a str,
        #[serde(rename = "Driver")]
        driver: &'a str,
    }
    let fp_json = to_csharp_default_json(&HpetDeviceIdentityPayload {
        id: id.to_uppercase(),
        hardware: &hw_vals,
        class: &class_guid,
        service: &service,
        driver: &driver,
    });
    let identity = sha256_upper(fp_json.as_bytes());
    Ok(HpetDeviceState {
        instance_id: id.to_string(),
        identity,
        name: "高精度事件计时器".to_string(),
        status,
        problem,
    })
}

fn find_hpet_devices_checked() -> Result<Vec<HpetDeviceState>, String> {
    let mut raw_ids: Option<Vec<String>> = None;
    for _ in 0..3 {
        let mut size = 0u32;
        let rc = unsafe {
            CM_Get_Device_ID_List_SizeW(&mut size, std::ptr::null(), CM_GETIDLIST_FILTER_PRESENT)
        };
        if rc != 0 || size < 1 || size > 1_048_576 {
            return Err(format!("读取现存设备列表大小失败（CR=0x{rc:X}）。"));
        }
        let mut buf = vec![0u16; size as usize];
        let rc2 = unsafe {
            CM_Get_Device_ID_ListW(
                std::ptr::null(),
                buf.as_mut_ptr(),
                size,
                CM_GETIDLIST_FILTER_PRESENT,
            )
        };
        if rc2 == 0x1a {
            continue;
        }
        if rc2 != 0 {
            return Err(format!("读取现存设备列表失败（CR=0x{rc2:X}）。"));
        }
        let ids: Vec<String> = buf
            .split(|&c| c == 0)
            .filter(|part| !part.is_empty())
            .map(String::from_utf16_lossy)
            .collect();
        raw_ids = Some(ids);
        break;
    }
    let Some(ids) = raw_ids else {
        return Err("设备列表持续变化，未提供修改入口。".to_string());
    };
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for id in ids {
        if is_valid_hpet_device_id(&id) {
            let dev = read_hpet_device(&id)?;
            if !seen.insert(dev.instance_id.to_uppercase()) {
                return Err("HPET 设备存在重复条目。".to_string());
            }
            out.push(dev);
        }
    }
    if out.len() > 16 {
        return Err("HPET 设备数量异常。".to_string());
    }
    Ok(out)
}

fn read_clock_env_records() -> Result<Vec<ClockEnvironmentBackup>, String> {
    let dir = clock_env_store_dir();
    if has_reparse_point_in_ancestors(&dir)? {
        return Err("计时源记录路径包含链接。".to_string());
    }
    if !dir.is_dir() {
        return Ok(Vec::new());
    }
    let mut out = Vec::new();
    for kind in ["source", "hpet"] {
        let p = clock_env_file(kind);
        if p.is_file() {
            if has_reparse_point_in_ancestors(&p)? {
                return Err("计时源记录文件为链接。".to_string());
            }
            let raw =
                std::fs::read_to_string(&p).map_err(|e| format!("读取计时源记录失败：{e}"))?;
            let rec: ClockEnvironmentBackup = serde_json::from_str(
                delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
            )
            .map_err(|e| format!("计时源记录损坏：{e}"))?;
            if rec.kind != kind {
                return Err("计时源记录类别不匹配。".to_string());
            }
            out.push(rec);
        }
    }
    Ok(out)
}

fn save_clock_env_record(rec: &ClockEnvironmentBackup) -> Result<(), String> {
    let dir = clock_env_store_dir();
    if is_isolated_mode() {
        std::fs::create_dir_all(&dir).map_err(|e| format!("创建隔离计时源目录失败：{e}"))?;
    } else {
        ensure_admin_protected_dir(&dir, true)?;
    }
    let path = clock_env_file(&rec.kind);
    if has_reparse_point_in_ancestors(&path)? {
        return Err("计时源记录路径包含链接。".to_string());
    }
    let body = serde_json::to_string(rec).map_err(|e| format!("序列化计时源记录失败：{e}"))?;
    atomic_write(&path, &body)?;
    if !is_isolated_mode() && is_elevated() {
        let _ = apply_sddl_to_path(&path, "O:BA", false);
    }
    Ok(())
}

fn preserve_previous_clock_record(prev: &ClockEnvironmentBackup) -> Result<(), String> {
    if !prev.restored() {
        return Err("仍有原始备份待恢复。".to_string());
    }
    let archive = clock_env_store_dir().join("archive");
    if has_reparse_point_in_ancestors(&archive)? {
        return Err("计时源归档路径包含链接。".to_string());
    }
    std::fs::create_dir_all(&archive).map_err(|e| format!("创建计时源归档目录失败：{e}"))?;
    let dest = archive.join(format!("{}-{}.json", prev.kind, prev.id));
    if !dest.exists() {
        let body = serde_json::to_string(prev).map_err(|e| e.to_string())?;
        atomic_write(&dest, &body)?;
        if !is_isolated_mode() && is_elevated() {
            let _ = apply_sddl_to_path(&dest, "O:BA", false);
        }
    }
    Ok(())
}

fn clock_env_step_current(
    bcd: Option<&ClockBcdState>,
    devices: &[HpetDeviceState],
    devices_readable: bool,
    record: &ClockEnvironmentBackup,
    step: &ClockEnvironmentStep,
) -> Option<String> {
    if step.key == "useplatformclock" || step.key == "useplatformtick" {
        if !record.has_source() {
            return None;
        }
        let b = bcd?;
        if b.entry_id != record.entry_id
            || b.inheritance != record.inheritance
            || (record.kind == "hpet" && b.inherited_override)
        {
            return None;
        }
        return Some(if step.key == "useplatformclock" {
            b.clock.clone()
        } else {
            b.tick.clone()
        });
    }
    if !devices_readable {
        return None;
    }
    let dev = devices
        .iter()
        .find(|d| d.instance_id.eq_ignore_ascii_case(&step.key))?;
    if dev.identity != step.identity {
        return None;
    }
    if dev.problem == 22 {
        Some("disabled".to_string())
    } else if dev.problem == 0 {
        Some("enabled".to_string())
    } else {
        None
    }
}

fn clock_env_record_matches(
    machine: &str,
    bcd: Option<&ClockBcdState>,
    devices: &[HpetDeviceState],
    devices_readable: bool,
    record: &ClockEnvironmentBackup,
    allow_original: bool,
) -> bool {
    if machine != record.machine {
        return false;
    }
    if record.has_source() {
        let Some(b) = bcd else {
            return false;
        };
        if b.entry_id != record.entry_id
            || b.inheritance != record.inheritance
            || (record.kind == "hpet" && b.inherited_override)
        {
            return false;
        }
    }
    for step in &record.steps {
        let Some(cur) = clock_env_step_current(bcd, devices, devices_readable, record, step) else {
            return false;
        };
        let expected = if record.restored() {
            &step.original
        } else {
            &step.applied
        };
        if cur != *expected && !(allow_original && cur == step.original) {
            return false;
        }
    }
    true
}

pub fn read_clock_environment() -> Value {
    let machine = machine_id_hash().unwrap_or_default();
    let vendor = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        "VendorIdentifier",
    )
    .unwrap_or_default();
    let boot_id = kernel_boot_id();
    let sid = current_user_sid().unwrap_or_default();

    let mut errors = Vec::new();
    let bcd = match read_bcd_clock_state() {
        Ok(b) => Some(b),
        Err(e) => {
            errors.push(format!("启动计时源读取失败：{e}"));
            None
        }
    };
    let (devices, devices_readable) = match find_hpet_devices_checked() {
        Ok(d) => (d, true),
        Err(e) => {
            errors.push(format!("HPET 设备读取失败：{e}"));
            (Vec::new(), false)
        }
    };
    let sys_err = errors.join("；");

    let records = match read_clock_env_records() {
        Ok(r) => r,
        Err(e) => {
            return json!({
                "system": Value::Null,
                "recordsReadable": false,
                "canDefaultSource": false,
                "canDisableHpet": false,
                "canRestoreSource": false,
                "canRestoreHpet": false,
                "sourceBackup": false,
                "hpetBackup": false,
                "pendingRestart": false,
                "incomplete": true,
                "revision": "",
                "fingerprint": "",
                "message": format!("计时源或原始记录待核对：{e}")
            });
        }
    };

    let source_rec = records.iter().find(|r| r.kind == "source");
    let hpet_rec = records.iter().find(|r| r.kind == "hpet");
    let legacy_src = legacy_appdata_source_backup_path().is_file();
    let legacy_hpet = legacy_appdata_hpet_backup_path().is_file();

    let incomplete = records.iter().any(|r| !r.settled());
    let pending_restart = records
        .iter()
        .any(|r| r.attempted() && (boot_id.is_empty() || r.boot_id == boot_id));
    let is_amd = vendor == "AuthenticAMD" && !boot_id.is_empty();
    let devices_disabled =
        devices_readable && !devices.is_empty() && devices.iter().all(|d| d.disabled());

    let can_restore_rec = |rec: Option<&ClockEnvironmentBackup>| -> bool {
        let Some(r) = rec else {
            return false;
        };
        !r.restored()
            && r.sid == sid
            && r.machine == machine
            && clock_env_record_matches(&machine, bcd.as_ref(), &devices, devices_readable, r, true)
    };
    let mismatches = records.iter().any(|r| {
        r.settled()
            && !r.restored()
            && !clock_env_record_matches(
                &machine,
                bcd.as_ref(),
                &devices,
                devices_readable,
                r,
                false,
            )
    });

    let revision = if records.is_empty() {
        String::new()
    } else {
        let digests: Vec<String> = records.iter().map(|r| r.digest()).collect();
        sha256_upper(
            serde_json::to_string(&digests)
                .unwrap_or_else(|_| "[]".to_string())
                .as_bytes(),
        )
    };

    let source_backup_active = source_rec.is_some_and(|r| !r.restored()) || legacy_src;
    let hpet_backup_active = hpet_rec.is_some_and(|r| !r.restored()) || legacy_hpet;

    let can_default_source = is_amd
        && !incomplete
        && !mismatches
        && !pending_restart
        && !source_backup_active
        && !hpet_backup_active
        && bcd
            .as_ref()
            .is_some_and(|b| !b.inherited_override && (!b.clock.is_empty() || !b.tick.is_empty()));

    let can_disable_hpet = is_amd
        && !incomplete
        && !mismatches
        && !pending_restart
        && !hpet_backup_active
        && devices_readable
        && !devices.is_empty()
        && devices.iter().all(|d| d.disabled() || d.can_disable())
        && !devices_disabled;

    let can_restore_hpet = can_restore_rec(hpet_rec) || legacy_hpet;
    let can_restore_source = !hpet_backup_active && (can_restore_rec(source_rec) || legacy_src);

    let mut msg = if incomplete {
        "上次操作未完成，请按原始备份恢复或人工核对；不会自动重放操作。".to_string()
    } else if mismatches {
        "当前状态与记录不符，钟摆验证已停止准入，请核对原始备份。".to_string()
    } else if pending_restart {
        "设置已回读；请手动重启电脑，再重新扫描或验证钟摆精度。".to_string()
    } else if !is_amd {
        "本项应用仅开放 AMD CPU 平台；已有匹配备份仍可恢复。".to_string()
    } else if devices_disabled {
        "HPET 设备已禁用；本方案不修改 BCD 启动计时源，动态节拍保持原样。".to_string()
    } else if !devices_readable {
        sys_err.clone()
    } else {
        "HPET 设备已读取；禁用操作只修改设备状态，BCD 启动计时源和动态节拍保持原样。".to_string()
    };
    if !sys_err.is_empty() && devices_readable {
        msg.push('\n');
        msg.push_str(&sys_err);
    }

    // Build typed C# `ClockEnvStatusFingerprint` payload in exact declaration order!
    #[derive(Serialize)]
    struct ClockBcdPayload<'a> {
        #[serde(rename = "EntryId")]
        entry_id: &'a str,
        #[serde(rename = "Clock")]
        clock: &'a str,
        #[serde(rename = "Tick")]
        tick: &'a str,
        #[serde(rename = "Inheritance")]
        inheritance: &'a str,
        #[serde(rename = "InheritedOverride")]
        inherited_override: bool,
    }
    #[derive(Serialize)]
    struct HpetDevicePayload<'a> {
        #[serde(rename = "InstanceId")]
        instance_id: &'a str,
        #[serde(rename = "Identity")]
        identity: &'a str,
        #[serde(rename = "Name")]
        name: &'a str,
        #[serde(rename = "Status")]
        status: u32,
        #[serde(rename = "Problem")]
        problem: u32,
        #[serde(rename = "Disabled")]
        disabled: bool,
        #[serde(rename = "CanDisable")]
        can_disable: bool,
    }
    #[derive(Serialize)]
    struct ClockEnvSystemPayload<'a> {
        #[serde(rename = "Machine")]
        machine: &'a str,
        #[serde(rename = "CpuVendor")]
        cpu_vendor: &'a str,
        #[serde(rename = "BootId")]
        boot_id: &'a str,
        #[serde(rename = "Bcd")]
        bcd: Option<ClockBcdPayload<'a>>,
        #[serde(rename = "Devices")]
        devices: Vec<HpetDevicePayload<'a>>,
        #[serde(rename = "DevicesReadable")]
        devices_readable: bool,
        #[serde(rename = "Error")]
        error: &'a str,
    }
    #[derive(Serialize)]
    struct ClockEnvStatusFingerprintPayload<'a> {
        system: ClockEnvSystemPayload<'a>,
        revision: &'a str,
    }
    let bcd_payload = bcd.as_ref().map(|b| ClockBcdPayload {
        entry_id: &b.entry_id,
        clock: &b.clock,
        tick: &b.tick,
        inheritance: &b.inheritance,
        inherited_override: b.inherited_override,
    });
    let devices_payload: Vec<HpetDevicePayload<'_>> = devices
        .iter()
        .map(|d| HpetDevicePayload {
            instance_id: &d.instance_id,
            identity: &d.identity,
            name: &d.name,
            status: d.status,
            problem: d.problem,
            disabled: d.disabled(),
            can_disable: d.can_disable(),
        })
        .collect();
    let fp_payload = ClockEnvStatusFingerprintPayload {
        system: ClockEnvSystemPayload {
            machine: &machine,
            cpu_vendor: &vendor,
            boot_id: &boot_id,
            bcd: bcd_payload,
            devices: devices_payload,
            devices_readable,
            error: &sys_err,
        },
        revision: &revision,
    };
    let fp = sha256_upper(to_csharp_default_json(&fp_payload).as_bytes());

    let bcd_camel = bcd.as_ref().map(|b| {
        json!({
            "entryId": b.entry_id,
            "clock": b.clock,
            "tick": b.tick,
            "inheritance": b.inheritance,
            "inheritedOverride": b.inherited_override,
        })
    });
    let system_camel = json!({
        "machine": machine,
        "cpuVendor": vendor,
        "bootId": boot_id,
        "bcd": bcd_camel,
        "devices": devices,
        "devicesReadable": devices_readable,
        "error": sys_err,
    });

    json!({
        "system": system_camel,
        "recordsReadable": true,
        "canDefaultSource": can_default_source,
        "canDisableHpet": can_disable_hpet,
        "canRestoreSource": can_restore_source,
        "canRestoreHpet": can_restore_hpet,
        "sourceBackup": source_backup_active,
        "hpetBackup": hpet_backup_active,
        "pendingRestart": pending_restart,
        "incomplete": incomplete || mismatches,
        "revision": revision,
        "fingerprint": fp,
        "message": msg
    })
}

fn verify_hpet_device_problem(instance_id: &str, expected_problem: u32) -> Result<(), String> {
    let w = to_wide(instance_id);
    let mut devinst = 0u32;
    let loc = unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 0) };
    if loc != 0 {
        return Err(format!("无法定位设备 {instance_id} 进行回读（CR=0x{loc:X}）。"));
    }
    let mut status = 0u32;
    let mut problem = 0u32;
    let st = unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, devinst, 0) };
    if st != 0 {
        return Err(format!("无法读取设备 {instance_id} 状态（CR=0x{st:X}）。"));
    }
    if problem != expected_problem {
        return Err(format!(
            "设备 {instance_id} 状态回读不符合预期（期望 problem={expected_problem}，实际 problem={problem}）。"
        ));
    }
    Ok(())
}

fn apply_bcd_value(entry_id: &str, key: &str, orig_or_desired: &str) -> Result<(), String> {
    let target_entry = if is_braced_guid(entry_id) {
        entry_id
    } else {
        "{current}"
    };
    let norm = normalize_bcd_bool(orig_or_desired)
        .ok_or_else(|| format!("无效的 BCD 计时源目标值：{orig_or_desired}"))?;
    let args: Vec<&str> = if norm.is_empty() {
        vec!["/deletevalue", target_entry, key]
    } else if norm == "no" {
        vec!["/set", target_entry, key, "false"]
    } else {
        vec!["/set", target_entry, key, "true"]
    };
    match run_cmd("bcdedit.exe", &args)? {
        (0, _, _) => Ok(()),
        (code, out, err) => {
            if norm.is_empty() {
                if let Ok(b) = read_bcd_clock_state() {
                    let cur = if key == "useplatformclock" {
                        b.clock
                    } else {
                        b.tick
                    };
                    if cur.is_empty() {
                        return Ok(());
                    }
                }
            }
            Err(format!(
                "写入 BCD {key} 失败（退出码 {code}）：{}",
                if err.trim().is_empty() {
                    out.trim()
                } else {
                    err.trim()
                }
            ))
        }
    }
}

pub fn change_clock_environment(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let confirmed = args
        .get("confirmed")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if !confirmed {
        return OperationResult::fail("操作未确认，未修改计时器或 HPET 设备。");
    }
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "restoredefaultsource" | "0" => 0,
            "disablehpet" | "1" => 1,
            "restoresource" | "2" => 2,
            "restorehpet" | "3" => 3,
            _ => -1,
        },
        _ => -1,
    };
    if !(0..=3).contains(&action) {
        return OperationResult::fail("未知的计时环境操作。");
    }

    let selected = read_clock_environment();
    let expected_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if expected_fp.len() != 64 || !expected_fp.chars().all(|c| c.is_ascii_hexdigit()) {
        return OperationResult::fail("计时源操作确认指纹无效。");
    }
    let cur_fp = selected
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if !expected_fp.eq_ignore_ascii_case(cur_fp) {
        return OperationResult::fail("计时源、设备或备份已变化，请刷新后重新确认。");
    }

    let allowed_key = match action {
        0 => "canDefaultSource",
        1 => "canDisableHpet",
        2 => "canRestoreSource",
        3 => "canRestoreHpet",
        _ => "",
    };
    if !selected
        .get(allowed_key)
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return OperationResult::fail("当前平台、原始备份或设备状态不允许执行此操作。请刷新核对。");
    }

    let boot_id = kernel_boot_id();
    if boot_id.is_empty() {
        return OperationResult::fail("无法确认本次系统启动身份，未执行计时源操作。");
    }

    match action {
        0 => apply_default_clock_source(&boot_id),
        1 => apply_disable_hpet_devices(&boot_id),
        2 => restore_clock_source(),
        3 => restore_hpet_devices(),
        _ => OperationResult::fail("未知的计时环境操作。"),
    }
}

fn apply_default_clock_source(boot_id: &str) -> OperationResult {
    let vendor = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        "VendorIdentifier",
    )
    .unwrap_or_default();
    if vendor != "AuthenticAMD" {
        return OperationResult::fail("本项应用仅开放 AMD CPU 平台。");
    }
    let machine = match machine_id_hash() {
        Ok(m) => m,
        Err(e) => return OperationResult::fail(e),
    };
    let sid = match current_user_sid() {
        Some(s) => s,
        None => return OperationResult::fail("无法确认当前用户 SID。"),
    };
    let bcd = match read_bcd_clock_state() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("当前启动项不可读，未修改计时源：{e}")),
    };
    if bcd.inherited_override || (bcd.clock.is_empty() && bcd.tick.is_empty()) {
        return OperationResult::fail("当前启动项无需或不允许清除平台计时源覆盖。");
    }
    if let Ok(records) = read_clock_env_records() {
        if let Some(prev) = records.iter().find(|r| r.kind == "source") {
            if let Err(e) = preserve_previous_clock_record(prev) {
                return OperationResult::fail(e);
            }
        }
    }

    let mut journal = ClockEnvironmentBackup {
        schema: 1,
        id: uuid::Uuid::new_v4().simple().to_string(),
        kind: "source".to_string(),
        machine,
        sid,
        entry_id: bcd.entry_id.clone(),
        inheritance: bcd.inheritance.clone(),
        boot_id: boot_id.to_string(),
        phase: "Prepared".to_string(),
        updated_utc: utc_now_iso(),
        steps: vec![
            ClockEnvironmentStep {
                key: "useplatformclock".to_string(),
                identity: bcd.entry_id.clone(),
                original: bcd.clock.clone(),
                applied: String::new(),
                attempted: false,
                verified: false,
            },
            ClockEnvironmentStep {
                key: "useplatformtick".to_string(),
                identity: bcd.entry_id.clone(),
                original: bcd.tick.clone(),
                applied: String::new(),
                attempted: false,
                verified: false,
            },
        ],
    };
    if let Err(e) = save_clock_env_record(&journal) {
        return OperationResult::fail(format!("保存计时源记录失败，未修改：{e}"));
    }

    let mut submitted = false;
    for i in 0..journal.steps.len() {
        let key = journal.steps[i].key.clone();
        let orig = journal.steps[i].original.clone();
        if !orig.is_empty() {
            journal.phase = "Writing".to_string();
            journal.steps[i].attempted = true;
            journal.steps[i].verified = false;
            journal.updated_utc = utc_now_iso();
            if let Err(e) = save_clock_env_record(&journal) {
                return OperationResult::unknown(format!("更新计时源记录失败：{e}"));
            }
            submitted = true;
            if let Err(e) = apply_bcd_value(&journal.entry_id, &key, "") {
                return OperationResult {
                    success: false,
                    is_partial: true,
                    outcome_unknown: true,
                    requires_reboot: true,
                    message: format!("{e} 原始记录保留，请刷新核对。"),
                    ..Default::default()
                };
            }
        }
        let after = match read_bcd_clock_state() {
            Ok(b) => b,
            Err(e) => {
                return OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("写后回读 BCD 失败：{e} 原始记录保留。"),
                    ..Default::default()
                };
            }
        };
        let cur_val = if key == "useplatformclock" {
            after.clock
        } else {
            after.tick
        };
        if !cur_val.is_empty() {
            return OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("BCD {key} 写后回读未确认清空，原始记录保留。"),
                ..Default::default()
            };
        }
        journal.steps[i].verified = true;
        journal.updated_utc = utc_now_iso();
        let _ = save_clock_env_record(&journal);
    }

    journal.phase = "Applied".to_string();
    journal.updated_utc = utc_now_iso();
    if let Err(e) = save_clock_env_record(&journal) {
        return OperationResult::unknown(format!("计时源已修改但保存终态记录失败：{e}"));
    }
    OperationResult {
        success: true,
        requires_reboot: journal.attempted(),
        message: "已移除两项平台计时源覆盖，恢复 Windows 自动选择并完成回读。动态节拍未修改。请手动重启电脑，再重新扫描或验证钟摆精度。".to_string(),
        ..Default::default()
    }
}

fn apply_disable_hpet_devices(boot_id: &str) -> OperationResult {
    let vendor = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        "VendorIdentifier",
    )
    .unwrap_or_default();
    if vendor != "AuthenticAMD" {
        return OperationResult::fail("本项应用仅开放 AMD CPU 平台。");
    }
    let machine = match machine_id_hash() {
        Ok(m) => m,
        Err(e) => return OperationResult::fail(e),
    };
    let sid = match current_user_sid() {
        Some(s) => s,
        None => return OperationResult::fail("无法确认当前用户 SID。"),
    };
    let devices = match find_hpet_devices_checked() {
        Ok(d) if !d.is_empty() => d,
        Ok(_) => return OperationResult::fail("未找到可禁用的 ACPI HPET 设备。"),
        Err(e) => return OperationResult::fail(e),
    };
    if let Ok(records) = read_clock_env_records() {
        if let Some(prev) = records.iter().find(|r| r.kind == "hpet") {
            if let Err(e) = preserve_previous_clock_record(prev) {
                return OperationResult::fail(e);
            }
        }
    }

    let steps: Vec<ClockEnvironmentStep> = devices
        .iter()
        .map(|d| ClockEnvironmentStep {
            key: d.instance_id.clone(),
            identity: d.identity.clone(),
            original: if d.disabled() {
                "disabled".to_string()
            } else {
                "enabled".to_string()
            },
            applied: "disabled".to_string(),
            attempted: false,
            verified: false,
        })
        .collect();
    let mut journal = ClockEnvironmentBackup {
        schema: 4,
        id: uuid::Uuid::new_v4().simple().to_string(),
        kind: "hpet".to_string(),
        machine,
        sid,
        entry_id: String::new(),
        inheritance: String::new(),
        boot_id: boot_id.to_string(),
        phase: "Prepared".to_string(),
        updated_utc: utc_now_iso(),
        steps,
    };
    if let Err(e) = save_clock_env_record(&journal) {
        return OperationResult::fail(format!("保存 HPET 原始备份失败，未禁用设备：{e}"));
    }

    let mut submitted = false;
    for i in 0..journal.steps.len() {
        let id = journal.steps[i].key.clone();
        let identity = journal.steps[i].identity.clone();
        let fresh = match read_hpet_device(&id) {
            Ok(d) => d,
            Err(e) => {
                return OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("读取 HPET 设备 {id} 失败：{e} 原始备份保留。"),
                    ..Default::default()
                };
            }
        };
        if fresh.identity != identity {
            return OperationResult::fail("HPET 设备身份已变化，原始备份保留。");
        }
        if !fresh.disabled() {
            if !fresh.can_disable() {
                return OperationResult::fail("HPET 设备当前不允许禁用，未强制执行。");
            }
            journal.phase = "Writing".to_string();
            journal.steps[i].attempted = true;
            journal.steps[i].verified = false;
            journal.updated_utc = utc_now_iso();
            if let Err(e) = save_clock_env_record(&journal) {
                return OperationResult::unknown(format!("更新 HPET 备份记录失败：{e}"));
            }
            let w = to_wide(&id);
            let mut devinst = 0u32;
            let loc = unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 0) };
            if loc != 0 {
                return OperationResult::fail(format!(
                    "定位 HPET 设备 {id} 失败（CR=0x{loc:X}），原始备份保留。"
                ));
            }
            submitted = true;
            // P0-16: MUST pass CM_DISABLE_PERSIST (8) so HPET stays disabled across reboots!
            let st = unsafe { CM_Disable_DevNode(devinst, CM_DISABLE_PERSIST) };
            if st != 0 {
                return OperationResult {
                    success: false,
                    is_partial: true,
                    outcome_unknown: true,
                    requires_reboot: true,
                    message: format!("禁用 HPET 设备 {id} 失败（CR=0x{st:X}），原始备份保留。"),
                    ..Default::default()
                };
            }
        }
        if let Err(e) = verify_hpet_device_problem(&id, 22) {
            return OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("{e} 原始备份保留。"),
                ..Default::default()
            };
        }
        journal.steps[i].verified = true;
        journal.updated_utc = utc_now_iso();
        let _ = save_clock_env_record(&journal);
    }

    journal.phase = "Applied".to_string();
    journal.updated_utc = utc_now_iso();
    if let Err(e) = save_clock_env_record(&journal) {
        return OperationResult::unknown(format!("HPET 已禁用但保存终态记录失败：{e}"));
    }
    OperationResult {
        success: true,
        requires_reboot: journal.attempted(),
        message: "已确认所列 HPET 设备已禁用，未修改 BCD 启动计时源并完成回读。动态节拍未修改。请手动重启电脑，再重新扫描或验证钟摆精度。".to_string(),
        ..Default::default()
    }
}

fn restore_clock_env_record(kind: &str) -> Option<OperationResult> {
    let path = clock_env_file(kind);
    if !path.is_file() {
        return None;
    }
    if has_reparse_point_in_ancestors(&path).unwrap_or(true) {
        return Some(OperationResult::fail("计时源记录路径包含链接。"));
    }
    let raw = match std::fs::read_to_string(&path) {
        Ok(s) => s,
        Err(e) => return Some(OperationResult::fail(format!("读取计时源备份失败：{e}"))),
    };
    let mut rec: ClockEnvironmentBackup = match serde_json::from_str(
        delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
    ) {
        Ok(r) => r,
        Err(e) => return Some(OperationResult::fail(format!("计时源备份损坏：{e}"))),
    };
    if rec.restored() {
        return None;
    }

    // H-27: Validate schema, machine, SID, and step values BEFORE persisting Phase="Restoring"!
    if !(1..=4).contains(&rec.schema)
        || (rec.schema != 1 && kind != "hpet")
        || rec.kind != kind
        || rec.steps.is_empty()
    {
        return Some(OperationResult::fail(
            "计时源原始记录格式或版本无效，已拒绝恢复，原记录保留。",
        ));
    }
    let machine = match machine_id_hash() {
        Ok(m) => m,
        Err(e) => return Some(OperationResult::fail(format!("无法核对本机身份：{e}"))),
    };
    let Some(sid) = current_user_sid() else {
        return Some(OperationResult::fail("无法核对当前用户 SID，未恢复计时源。"));
    };
    if rec.machine != machine || rec.sid != sid {
        return Some(OperationResult::fail(
            "计时源原始记录的本机或用户身份不匹配，已拒绝恢复，原记录保留。",
        ));
    }
    for s in &rec.steps {
        if s.key == "useplatformclock" || s.key == "useplatformtick" {
            if !rec.has_source()
                || s.identity != rec.entry_id
                || normalize_bcd_bool(&s.original).is_none()
            {
                return Some(OperationResult::fail(format!(
                    "计时源原始记录包含损坏或无效的 BCD 值（{}），已拒绝恢复，原记录保留。",
                    s.key
                )));
            }
        } else {
            if kind != "hpet"
                || !is_valid_hpet_device_id(&s.key)
                || s.identity.len() != 64
                || !s.identity.chars().all(|c| c.is_ascii_hexdigit())
                || (s.original != "enabled" && s.original != "disabled")
                || s.applied != "disabled"
            {
                return Some(OperationResult::fail(format!(
                    "HPET 原始记录设备或状态无效（{}），已拒绝恢复，原记录保留。",
                    s.key
                )));
            }
        }
    }

    // Read current BCD and HPET devices BEFORE mutating Phase="Restoring" so read errors don't strand the record.
    let pre_bcd = if rec.has_source() {
        match read_bcd_clock_state() {
            Ok(b) => Some(b),
            Err(e) => {
                return Some(OperationResult::fail(format!(
                    "读取当前启动项失败，未进入恢复阶段：{e}"
                )));
            }
        }
    } else {
        None
    };
    let has_hpet_steps = rec
        .steps
        .iter()
        .any(|s| s.key != "useplatformclock" && s.key != "useplatformtick");
    let (pre_devices, pre_devices_readable) = if has_hpet_steps {
        match find_hpet_devices_checked() {
            Ok(d) => (d, true),
            Err(e) => {
                return Some(OperationResult::fail(format!(
                    "读取当前 HPET 设备失败，未进入恢复阶段：{e}"
                )));
            }
        }
    } else {
        (Vec::new(), false)
    };
    if !clock_env_record_matches(
        &machine,
        pre_bcd.as_ref(),
        &pre_devices,
        pre_devices_readable,
        &rec,
        true,
    ) {
        return Some(OperationResult::fail(
            "设备身份、启动项继承关系或当前状态存在外部变更，已拒绝覆盖，原记录保留。",
        ));
    }

    let boot_id = kernel_boot_id();
    if !boot_id.is_empty() {
        rec.boot_id = boot_id;
    }
    rec.phase = "Restoring".to_string();
    for s in &mut rec.steps {
        s.verified = false;
    }
    rec.updated_utc = utc_now_csharp_offset();
    if let Err(e) = save_clock_env_record(&rec) {
        return Some(OperationResult::fail(format!("更新恢复阶段记录失败：{e}")));
    }

    let mut submitted = false;
    let mut bcd_touched = false;

    // Restore HPET devices FIRST (reverse order for linked Schema 2/3, matching ClockEnvironmentService.cs:67)
    for i in (0..rec.steps.len()).rev() {
        if rec.steps[i].key == "useplatformclock" || rec.steps[i].key == "useplatformtick" {
            continue;
        }
        let key = rec.steps[i].key.clone();
        let expected_identity = rec.steps[i].identity.clone();
        let orig = rec.steps[i].original.clone();
        let applied = rec.steps[i].applied.clone();
        let want_disabled = orig == "disabled";
        let expected_problem = if want_disabled { 22 } else { 0 };
        let cur_dev = match read_hpet_device(&key) {
            Ok(d) => d,
            Err(e) => {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("读取 HPET 设备 {key} 失败：{e}，备份保留。"),
                    ..Default::default()
                });
            }
        };
        if cur_dev.identity != expected_identity {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("HPET 设备 {key} 身份已变化，已拒绝恢复，备份保留。"),
                ..Default::default()
            });
        }
        let cur_state_str = if cur_dev.problem == 22 {
            "disabled"
        } else if cur_dev.problem == 0 {
            "enabled"
        } else {
            ""
        };
        if cur_state_str != orig && cur_state_str != applied {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("HPET 设备 {key} 当前状态异常（problem={}），已拒绝恢复，备份保留。", cur_dev.problem),
                ..Default::default()
            });
        }
        if cur_dev.problem != expected_problem {
            let w = to_wide(&key);
            let mut devinst = 0u32;
            let loc = unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 0) };
            if loc != 0 {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("定位 HPET 设备 {key} 失败（CR=0x{loc:X}），备份保留。"),
                    ..Default::default()
                });
            }
            rec.steps[i].attempted = true;
            rec.updated_utc = utc_now_csharp_offset();
            let _ = save_clock_env_record(&rec);
            submitted = true;
            let rc = if want_disabled {
                unsafe { CM_Disable_DevNode(devinst, CM_DISABLE_PERSIST) }
            } else {
                unsafe { CM_Enable_DevNode(devinst, 0) }
            };
            if rc != 0 {
                return Some(OperationResult {
                    success: false,
                    is_partial: true,
                    outcome_unknown: true,
                    requires_reboot: true,
                    message: format!("恢复 HPET 设备 {key} 失败（CR=0x{rc:X}），备份保留。"),
                    ..Default::default()
                });
            }
        }
        if let Err(e) = verify_hpet_device_problem(&key, expected_problem) {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("{e} 备份保留。"),
                ..Default::default()
            });
        }
        rec.steps[i].verified = true;
        rec.updated_utc = utc_now_csharp_offset();
        let _ = save_clock_env_record(&rec);
    }

    // For linked Schema 2/3 records, verify ALL HPET devices have been restored before touching BCD.
    if has_hpet_steps && rec.has_source() {
        let post_devs = match find_hpet_devices_checked() {
            Ok(d) => d,
            Err(e) => {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("恢复 BCD 前复核 HPET 设备失败：{e}，未修改 BCD，备份保留。"),
                    ..Default::default()
                });
            }
        };
        for s in &rec.steps {
            if s.key == "useplatformclock" || s.key == "useplatformtick" {
                continue;
            }
            let cur = clock_env_step_current(None, &post_devs, true, &rec, s);
            if cur.as_deref() != Some(s.original.as_str()) {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: "HPET 设备尚未全部恢复，未还原计时源覆盖，备份保留。".to_string(),
                    ..Default::default()
                });
            }
        }
    }

    // Restore BCD keys AFTER devices
    for i in (0..rec.steps.len()).rev() {
        let key = rec.steps[i].key.clone();
        if key != "useplatformclock" && key != "useplatformtick" {
            continue;
        }
        bcd_touched = true;
        let orig = rec.steps[i].original.clone();
        let applied = rec.steps[i].applied.clone();
        let Some(desired_norm) = normalize_bcd_bool(&orig) else {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("BCD {key} 备份原值损坏（{orig}），已拒绝删除或覆盖，备份保留。"),
                ..Default::default()
            });
        };
        let cur_bcd = match read_bcd_clock_state() {
            Ok(b) => b,
            Err(e) => {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("读取当前 BCD 失败：{e} 备份保留。"),
                    ..Default::default()
                });
            }
        };
        if cur_bcd.entry_id != rec.entry_id
            || cur_bcd.inheritance != rec.inheritance
            || (rec.kind == "hpet" && cur_bcd.inherited_override)
        {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: "启动项身份或继承关系已变化，未还原 BCD，备份保留。".to_string(),
                ..Default::default()
            });
        }
        let cur_val = if key == "useplatformclock" {
            cur_bcd.clock
        } else {
            cur_bcd.tick
        };
        if cur_val != desired_norm && cur_val != applied {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("BCD {key} 存在外部修改（当前：{cur_val}），未覆盖，备份保留。"),
                ..Default::default()
            });
        }
        if cur_val != desired_norm {
            rec.steps[i].attempted = true;
            rec.updated_utc = utc_now_csharp_offset();
            let _ = save_clock_env_record(&rec);
            submitted = true;
            if let Err(e) = apply_bcd_value(&rec.entry_id, &key, desired_norm) {
                return Some(OperationResult {
                    success: false,
                    is_partial: true,
                    outcome_unknown: true,
                    requires_reboot: true,
                    message: format!("{e} 备份保留。"),
                    ..Default::default()
                });
            }
        }
        let after = match read_bcd_clock_state() {
            Ok(b) => b,
            Err(e) => {
                return Some(OperationResult {
                    success: false,
                    is_partial: submitted,
                    outcome_unknown: submitted,
                    requires_reboot: submitted,
                    message: format!("写后回读 BCD 失败：{e} 备份保留。"),
                    ..Default::default()
                });
            }
        };
        let after_val = if key == "useplatformclock" {
            after.clock
        } else {
            after.tick
        };
        if after_val != desired_norm {
            return Some(OperationResult {
                success: false,
                is_partial: submitted,
                outcome_unknown: submitted,
                requires_reboot: submitted,
                message: format!("BCD {key} 恢复回读不符，备份保留。"),
                ..Default::default()
            });
        }
        rec.steps[i].verified = true;
        rec.updated_utc = utc_now_csharp_offset();
        let _ = save_clock_env_record(&rec);
    }

    // P1-19: Ensure every step has Verified=true before setting Phase="Restored"!
    for s in &mut rec.steps {
        s.verified = true;
    }
    rec.phase = "Restored".to_string();
    rec.updated_utc = utc_now_csharp_offset();
    if let Err(e) = save_clock_env_record(&rec) {
        return Some(OperationResult::unknown(format!("已恢复但保存终态记录失败：{e}")));
    }
    Some(OperationResult {
        success: true,
        requires_reboot: bcd_touched || rec.attempted(),
        message: "已按原始备份恢复并完成回读。动态节拍未修改。请手动重启电脑。".to_string(),
        ..Default::default()
    })
}

pub fn restore_clock_source() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(res) = restore_clock_env_record("source") {
        let legacy = legacy_appdata_source_backup_path();
        if res.success && legacy.is_file() {
            let _ = std::fs::remove_file(&legacy);
        }
        return res;
    }
    // Fallback: legacy %APPDATA%\clock-environment-source.json
    let bak = legacy_appdata_source_backup_path();
    if !bak.is_file() {
        return OperationResult::ok("无待恢复的平台计时源备份。");
    }
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::fail("平台计时源备份读取失败，已保留原文件。");
    };
    let Ok(v) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) else {
        return OperationResult::fail("平台计时源备份损坏，已保留原文件。");
    };
    let c = v.get("clock").and_then(Value::as_str).unwrap_or("");
    let t = v.get("tick").and_then(Value::as_str).unwrap_or("");
    if let Err(e) = apply_bcd_value("{current}", "useplatformclock", c) {
        return OperationResult::fail(format!("{e} 备份已保留。"));
    }
    if let Err(e) = apply_bcd_value("{current}", "useplatformtick", t) {
        return OperationResult::fail(format!("{e} 备份已保留。"));
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok_reboot("已按原始备份恢复平台计时源设置。")
}

pub fn restore_hpet_devices() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(res) = restore_clock_env_record("hpet") {
        let legacy = legacy_appdata_hpet_backup_path();
        if res.success && legacy.is_file() {
            let _ = std::fs::remove_file(&legacy);
        }
        return res;
    }
    // Fallback: legacy %APPDATA%\clock-environment-hpet-v4.json
    let bak = legacy_appdata_hpet_backup_path();
    if !bak.is_file() {
        return OperationResult::ok("无待恢复的 HPET 设备备份。");
    }
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::fail("HPET 设备备份读取失败，已保留原文件。");
    };
    let Ok(v) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) else {
        return OperationResult::fail("HPET 设备备份损坏，已保留原文件。");
    };
    let Some(arr) = v.get("devices").and_then(Value::as_array) else {
        return OperationResult::fail("HPET 设备备份格式无效，已保留原文件。");
    };
    for item in arr {
        if item
            .get("wasDisabled")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        {
            continue;
        }
        let Some(id) = item.get("instanceId").and_then(Value::as_str) else {
            return OperationResult::fail("HPET 设备备份缺少 instanceId，已保留原文件。");
        };
        if !is_valid_hpet_device_id(id) {
            return OperationResult::fail(format!("HPET 设备备份包含无效 ID：{id}"));
        }
        let w = to_wide(id);
        let mut devinst = 0u32;
        let loc = unsafe { CM_Locate_DevNodeW(&mut devinst, w.as_ptr(), 0) };
        if loc != 0 {
            return OperationResult::fail(format!(
                "定位 HPET 设备 {id} 失败（CR=0x{loc:X}），原始备份保留。"
            ));
        }
        let en = unsafe { CM_Enable_DevNode(devinst, 0) };
        if en != 0 {
            return OperationResult::fail(format!(
                "启用 HPET 设备 {id} 失败（CR=0x{en:X}），原始备份保留。"
            ));
        }
        if let Err(e) = verify_hpet_device_problem(id, 0) {
            return OperationResult::unknown(format!("{e} 原始备份保留。"));
        }
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok("已按原始备份恢复 HPET 设备状态并通过回读。")
}

pub fn restore_clock_environment_all() -> OperationResult {
    let a = restore_hpet_devices();
    if !a.success {
        // H-27: Do NOT proceed to BCD source restore if HPET restore failed.
        return a;
    }
    let b = restore_clock_source();
    if b.success {
        OperationResult {
            success: true,
            requires_reboot: a.requires_reboot || b.requires_reboot,
            message: "已按原始备份恢复平台计时源与 HPET 设备。".to_string(),
            ..Default::default()
        }
    } else {
        OperationResult {
            success: false,
            is_partial: a.is_partial || b.is_partial || a.requires_reboot,
            outcome_unknown: a.outcome_unknown || b.outcome_unknown,
            requires_reboot: a.requires_reboot || b.requires_reboot,
            message: format!("{}；{}", a.message, b.message),
            ..Default::default()
        }
    }
}

// ---------------- P0-9: Pendulum Global Settings (Win11) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
struct PendulumRegistryValue {
    #[serde(rename = "Exists")]
    exists: bool,
    #[serde(rename = "Value")]
    value: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct PendulumGlobalRecord {
    #[serde(rename = "Id")]
    id: String,
    #[serde(rename = "CreatedUtc")]
    created_utc: String,
    #[serde(rename = "Original")]
    original: PendulumRegistryValue,
    #[serde(rename = "WrittenBootId")]
    written_boot_id: String,
    #[serde(rename = "TargetEnabled")]
    target_enabled: bool,
    #[serde(rename = "Completed")]
    completed: bool,
}

fn read_pendulum_reg_value() -> Result<PendulumRegistryValue, String> {
    match reg_read_value_checked(
        HKEY_LOCAL_MACHINE,
        KERNEL_KEY,
        "GlobalTimerResolutionRequests",
    )? {
        RegReadValue::Missing => Ok(PendulumRegistryValue {
            exists: false,
            value: 0,
        }),
        RegReadValue::Dword(v) if v == 0 || v == 1 => Ok(PendulumRegistryValue {
            exists: true,
            value: v as i32,
        }),
        _ => Err("全局精度配置类型或数值异常，未将其视为已启用。".to_string()),
    }
}

fn pendulum_global_fingerprint(
    supported: bool,
    value: &PendulumRegistryValue,
    boot_id: &str,
    record: Option<&PendulumGlobalRecord>,
) -> String {
    #[derive(Serialize)]
    struct PendulumRecordPayload<'a> {
        #[serde(rename = "Id")]
        id: &'a str,
        #[serde(rename = "CreatedUtc")]
        created_utc: String,
        #[serde(rename = "Original")]
        original: &'a PendulumRegistryValue,
        #[serde(rename = "WrittenBootId")]
        written_boot_id: &'a str,
        #[serde(rename = "TargetEnabled")]
        target_enabled: bool,
        #[serde(rename = "Completed")]
        completed: bool,
    }
    #[derive(Serialize)]
    struct PendulumGlobalFingerprintPayload<'a> {
        supported: bool,
        value: &'a PendulumRegistryValue,
        #[serde(rename = "bootId")]
        boot_id: &'a str,
        record: Option<PendulumRecordPayload<'a>>,
    }
    let rec_payload = record.map(|r| PendulumRecordPayload {
        id: &r.id,
        created_utc: normalize_csharp_datetime_offset(&r.created_utc),
        original: &r.original,
        written_boot_id: &r.written_boot_id,
        target_enabled: r.target_enabled,
        completed: r.completed,
    });
    let json = unescape_csharp_datetime_offset_field(
        to_csharp_default_json(&PendulumGlobalFingerprintPayload {
            supported,
            value,
            boot_id,
            record: rec_payload,
        }),
        "CreatedUtc",
    );
    sha256_upper(json.as_bytes())
}

pub fn configure_pendulum_global(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let build: u32 = reg_read_string(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows NT\CurrentVersion",
        "CurrentBuildNumber",
    )
    .and_then(|s| s.trim().parse().ok())
    .unwrap_or(0);
    if build < 22000 {
        return OperationResult::fail("此设置仅用于 Windows 11。Windows 10 请使用兼容性检测。");
    }

    let enabled = args.get("enabled").and_then(Value::as_bool).unwrap_or(false);
    let req_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if req_fp.len() != 64 || !req_fp.chars().all(|c| c.is_ascii_hexdigit()) {
        return OperationResult::fail("全局精度配置已变化，请刷新后重新确认。");
    }
    let boot_id = kernel_boot_id();
    if boot_id.is_empty() {
        return OperationResult::fail("无法确认本次系统启动身份，全局精度设置暂不可用。");
    }

    let original = match read_pendulum_reg_value() {
        Ok(v) => v,
        Err(e) => return OperationResult::fail(e),
    };

    let record_path = app_data_root().join("pendulum-global-settings.json");
    if has_reparse_point_in_ancestors(&record_path).unwrap_or(true) {
        return OperationResult::fail("全局精度设置记录路径包含重解析点，未写入。");
    }

    let old_record: Option<PendulumGlobalRecord> = if record_path.is_file() {
        match std::fs::read_to_string(&record_path)
            .ok()
            .and_then(|s| serde_json::from_str::<PendulumGlobalRecord>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).ok())
        {
            Some(r)
                if r.id.len() == 32
                    && r.id.chars().all(|c| c.is_ascii_hexdigit())
                    && (r.original.value == 0 || r.original.value == 1)
                    && !r.written_boot_id.trim().is_empty() =>
            {
                Some(r)
            }
            _ => return OperationResult::fail("全局精度设置记录损坏，未覆盖。"),
        }
    } else {
        None
    };

    // M-33: Enforce TOCTOU fingerprint check matching PendulumGlobalSettings.cs:30-31!
    let current_fp = pendulum_global_fingerprint(true, &original, &boot_id, old_record.as_ref());
    if !req_fp.eq_ignore_ascii_case(&current_fp) {
        return OperationResult::fail("全局精度配置已变化，请刷新后重新确认。");
    }

    let mut record = PendulumGlobalRecord {
        id: old_record
            .as_ref()
            .map(|r| r.id.clone())
            .unwrap_or_else(|| uuid::Uuid::new_v4().simple().to_string()),
        created_utc: old_record
            .as_ref()
            .map(|r| r.created_utc.clone())
            .unwrap_or_else(utc_now_csharp_offset),
        original: old_record
            .as_ref()
            .map(|r| r.original.clone())
            .unwrap_or_else(|| original.clone()),
        written_boot_id: boot_id,
        target_enabled: enabled,
        completed: false,
    };

    // Backup original value into C#-compatible backups.json
    let orig_reg = if record.original.exists {
        RegReadValue::Dword(record.original.value as u32)
    } else {
        RegReadValue::Missing
    };
    if let Ok(entry) = tweak_backup_from_reg_value(
        "HKLM",
        KERNEL_KEY,
        "GlobalTimerResolutionRequests",
        &orig_reg,
    ) {
        if let Err(e) = tweak_backup_save_once(entry) {
            return OperationResult::fail(format!("保存全局精度原始备份失败，未写入：{e}"));
        }
    }

    // Persist record BEFORE registry write (Completed=false)
    let pre_json = match serde_json::to_string_pretty(&record) {
        Ok(s) => s,
        Err(e) => return OperationResult::fail(format!("序列化全局精度记录失败：{e}")),
    };
    if let Err(e) = atomic_write(&record_path, &pre_json) {
        return OperationResult::fail(format!("保存全局精度登记文件失败，未写入注册表：{e}"));
    }

    // Re-verify registry value right before write (matching PendulumGlobalSettings.cs:40)
    match read_pendulum_reg_value() {
        Ok(cur) if cur.exists == original.exists && cur.value == original.value => {}
        Ok(_) => return OperationResult::fail("配置发生外部变化，未写入；操作记录保留。"),
        Err(e) => return OperationResult::fail(format!("写入前复核全局精度失败，未写入：{e}")),
    }

    let target_val = if enabled { 1u32 } else { 0u32 };
    let mut wrote = false;
    if !original.exists || (original.value == 1) != enabled {
        wrote = true;
        if let Err(e) = reg_write_dword(
            HKEY_LOCAL_MACHINE,
            KERNEL_KEY,
            "GlobalTimerResolutionRequests",
            target_val,
        ) {
            return OperationResult {
                success: false,
                is_partial: true,
                outcome_unknown: true,
                requires_reboot: true,
                message: format!("写入全局精度注册表失败：{e}"),
                ..Default::default()
            };
        }
    }

    let after = match read_pendulum_reg_value() {
        Ok(v) => v,
        Err(e) => {
            return OperationResult {
                success: false,
                is_partial: wrote,
                outcome_unknown: true,
                requires_reboot: wrote,
                message: format!("全局精度配置回读失败：{e} 记录保留，请重新核对。"),
                ..Default::default()
            };
        }
    };
    if !after.exists || after.value != (target_val as i32) {
        return OperationResult {
            success: false,
            is_partial: wrote,
            outcome_unknown: true,
            requires_reboot: wrote,
            message: "全局精度配置回读未确认，记录保留，请重新核对。".to_string(),
            ..Default::default()
        };
    }

    record.completed = true;
    let post_json = match serde_json::to_string_pretty(&record) {
        Ok(s) => s,
        Err(e) => return OperationResult::unknown(format!("序列化完成记录失败：{e}")),
    };
    if let Err(e) = atomic_write(&record_path, &post_json) {
        return OperationResult::unknown(format!("全局精度已写入但完成登记保存失败：{e}"));
    }

    OperationResult::ok_reboot(if enabled {
        "全局生效精度已开启并登记；请手动重启电脑后使用钟摆计划。"
    } else {
        "已关闭全局生效精度并登记；请手动重启电脑。"
    })
}

// ---------------- P1-19: Timer Configuration Recovery ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
struct TimerRecoveryStatusRecord {
    #[serde(rename = "BcdReadable")]
    bcd_readable: bool,
    #[serde(rename = "DynamicTick")]
    dynamic_tick: String,
    #[serde(rename = "PlatformTick")]
    platform_tick: String,
    #[serde(rename = "DevicesReadable")]
    devices_readable: bool,
    #[serde(rename = "Devices")]
    devices: Vec<Value>,
    #[serde(rename = "BootId")]
    boot_id: String,
    #[serde(rename = "Error")]
    error: String,
    #[serde(rename = "RecoveryIncomplete")]
    recovery_incomplete: bool,
    #[serde(rename = "PendingRestart")]
    pending_restart: bool,
    #[serde(rename = "Fingerprint")]
    fingerprint: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct TimerRecoveryJournal {
    #[serde(rename = "Id")]
    id: String,
    #[serde(rename = "CreatedUtc")]
    created_utc: String,
    #[serde(rename = "Before")]
    before: TimerRecoveryStatusRecord,
    #[serde(rename = "Completed")]
    completed: bool,
    #[serde(rename = "Changed")]
    changed: bool,
    #[serde(rename = "Steps")]
    steps: Vec<String>,
}

fn read_timer_recovery_status() -> TimerRecoveryStatusRecord {
    let mut errors = Vec::new();
    let (code, out) = read_bcd_raw_for_timer_recovery();
    let mut dynamic_tick = String::new();
    let mut platform_tick = String::new();
    let mut bcd_readable = false;
    if code == 0 && !out.trim().is_empty() {
        for line in out.lines() {
            let parts: Vec<&str> = line.split_whitespace().collect();
            if parts.len() >= 2 {
                if parts[0].eq_ignore_ascii_case("disabledynamictick") && dynamic_tick.is_empty() {
                    dynamic_tick = parts[1].to_string();
                } else if parts[0].eq_ignore_ascii_case("useplatformtick")
                    && platform_tick.is_empty()
                {
                    platform_tick = parts[1].to_string();
                }
            }
        }
        let has_entry = out.to_ascii_lowercase().contains("{current}")
            || out.lines().any(|l| !extract_braced_guids(l).is_empty());
        bcd_readable = has_entry
            && normalize_bcd_bool(&dynamic_tick).is_some()
            && normalize_bcd_bool(&platform_tick).is_some();
    }
    if !bcd_readable {
        errors.push(format!(
            "无法读取当前启动项（退出码 {code}），请以管理员运行工具"
        ));
    }

    let boot_id = kernel_boot_id();
    let mut incomplete = false;
    let mut pending_restart = false;
    let latest_path = app_data_root().join("timer-recovery-latest.json");
    if latest_path.exists() {
        if has_reparse_point_in_ancestors(&latest_path).unwrap_or(true)
            || std::fs::metadata(&latest_path)
                .map(|m| m.len() > 512 * 1024)
                .unwrap_or(true)
        {
            incomplete = true;
            errors.push("恢复记录待核对：恢复记录大小或文件类型不安全".to_string());
        } else {
            match std::fs::read_to_string(&latest_path)
                .ok()
                .and_then(|s| serde_json::from_str::<TimerRecoveryJournal>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).ok())
            {
                Some(rec) => {
                    incomplete = !rec.completed;
                    let recorded_boot = rec.before.boot_id.trim();
                    pending_restart = rec.changed
                        && (boot_id.is_empty()
                            || recorded_boot.is_empty()
                            || boot_id == recorded_boot);
                }
                None => {
                    incomplete = true;
                    errors.push("恢复记录待核对：恢复记录解析失败".to_string());
                }
            }
        }
    }

    // Exact C# TimerRecoveryFingerprint JSON (declaration order + JavaScriptEncoder.Default)
    #[derive(Serialize)]
    struct TimerRecoveryFingerprintPayload<'a> {
        #[serde(rename = "BcdReadable")]
        bcd_readable: bool,
        #[serde(rename = "DynamicTick")]
        dynamic_tick: &'a str,
        #[serde(rename = "PlatformTick")]
        platform_tick: &'a str,
        #[serde(rename = "BootId")]
        boot_id: &'a str,
        #[serde(rename = "RecoveryIncomplete")]
        recovery_incomplete: bool,
        #[serde(rename = "PendingRestart")]
        pending_restart: bool,
    }
    let fp_json = to_csharp_default_json(&TimerRecoveryFingerprintPayload {
        bcd_readable,
        dynamic_tick: &dynamic_tick,
        platform_tick: &platform_tick,
        boot_id: &boot_id,
        recovery_incomplete: incomplete,
        pending_restart,
    });
    let fingerprint = sha256_upper(fp_json.as_bytes());

    TimerRecoveryStatusRecord {
        bcd_readable,
        dynamic_tick,
        platform_tick,
        devices_readable: false,
        devices: Vec::new(),
        boot_id,
        error: errors.join("；"),
        recovery_incomplete: incomplete,
        pending_restart,
        fingerprint,
    }
}

fn save_timer_recovery_journal(journal: &TimerRecoveryJournal) -> Result<(), String> {
    let dir = app_data_root().join("timer-recovery");
    if has_reparse_point_in_ancestors(&dir)? {
        return Err("恢复目录为链接，已停止。".to_string());
    }
    std::fs::create_dir_all(&dir).map_err(|e| format!("创建恢复目录失败：{e}"))?;
    let latest = app_data_root().join("timer-recovery-latest.json");
    if has_reparse_point_in_ancestors(&latest)? {
        return Err("恢复记录为链接，已停止。".to_string());
    }
    let body = serde_json::to_string_pretty(journal).map_err(|e| e.to_string())?;
    atomic_write(&dir.join(format!("{}.json", journal.id)), &body)?;
    atomic_write(&latest, &body)?;
    Ok(())
}

pub fn run_timer_recovery(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Some(false) = args.get("confirmed").and_then(Value::as_bool) {
        return OperationResult::fail("操作未确认，未执行计时器恢复。");
    }
    let restore_dev = args
        .get("restoreDisabledDevices")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if restore_dev {
        return OperationResult::fail(
            "HPET 设备检测与启用入口已移除，请刷新后只确认启动计时器恢复。",
        );
    }

    let before = read_timer_recovery_status();
    if !before.bcd_readable {
        return OperationResult::fail("无法读取当前启动配置，未执行恢复。");
    }
    let req_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if req_fp.is_empty() || !req_fp.eq_ignore_ascii_case(&before.fingerprint) {
        return OperationResult::fail("配置已变化，请刷新并重新确认恢复范围。");
    }

    let mut journal = TimerRecoveryJournal {
        id: uuid::Uuid::new_v4().simple().to_string(),
        created_utc: utc_now_iso(),
        before: before.clone(),
        completed: false,
        changed: before.pending_restart,
        steps: Vec::new(),
    };
    if let Err(e) = save_timer_recovery_journal(&journal) {
        return OperationResult::fail(format!("保存计时器恢复记录失败，未修改启动配置：{e}"));
    }

    let stop = |reason: String, unknown: bool, changed: bool| OperationResult {
        success: false,
        is_partial: changed,
        outcome_unknown: unknown,
        requires_reboot: changed,
        message: format!("{reason} 原始状态和恢复记录保留，请在此页重新检测核对。"),
        ..Default::default()
    };

    for name in ["disabledynamictick", "useplatformtick"] {
        let orig = if name == "disabledynamictick" {
            before.dynamic_tick.as_str()
        } else {
            before.platform_tick.as_str()
        };
        let current = read_timer_recovery_status();
        let cur_val = if name == "disabledynamictick" {
            current.dynamic_tick.as_str()
        } else {
            current.platform_tick.as_str()
        };
        if !current.bcd_readable || cur_val != orig {
            return stop(
                "启动配置发生外部变化，停止后续步骤。".to_string(),
                false,
                journal.changed,
            );
        }
        if cur_val.is_empty() {
            journal.steps.push(format!("{name} 已不存在，无需删除"));
            if let Err(e) = save_timer_recovery_journal(&journal) {
                return stop(format!("保存恢复记录失败：{e}"), false, journal.changed);
            }
            continue;
        }
        journal.changed = true;
        if let Err(e) = save_timer_recovery_journal(&journal) {
            return stop(format!("保存恢复记录失败：{e}"), false, journal.changed);
        }
        let code = match run_cmd("bcdedit.exe", &["/deletevalue", "{current}", name]) {
            Ok((c, _, _)) => c,
            Err(e) => {
                return stop(
                    format!("启动项 {name} 恢复命令失败或超时：{e}"),
                    true,
                    journal.changed,
                );
            }
        };
        let after = read_timer_recovery_status();
        let remaining = if name == "disabledynamictick" {
            after.dynamic_tick.as_str()
        } else {
            after.platform_tick.as_str()
        };
        if code < 0 {
            return stop(
                "启动项恢复执行超时，结果尚未确认。".to_string(),
                true,
                journal.changed,
            );
        }
        if !after.bcd_readable || !remaining.is_empty() {
            return stop(
                format!("启动项 {name} 尚未确认恢复（退出码 {code}）。"),
                false,
                journal.changed,
            );
        }
        journal
            .steps
            .push(format!("{name} 已独立复检为不存在；退出码 {code}"));
        if let Err(e) = save_timer_recovery_journal(&journal) {
            return stop(format!("保存恢复记录失败：{e}"), false, journal.changed);
        }
    }

    let final_state = read_timer_recovery_status();
    if !final_state.bcd_readable
        || !final_state.dynamic_tick.is_empty()
        || !final_state.platform_tick.is_empty()
    {
        return stop(
            "最终启动配置复检未通过。".to_string(),
            false,
            journal.changed,
        );
    }

    journal.completed = true;
    if let Err(e) = save_timer_recovery_journal(&journal) {
        return stop(format!("保存最终恢复记录失败：{e}"), true, journal.changed);
    }

    let reboot = journal.changed || before.pending_restart;
    OperationResult {
        success: true,
        requires_reboot: reboot,
        message: format!(
            "{} 未修改运行库、useplatformclock 或其他启动配置。原始状态已归档。",
            if reboot {
                "恢复已完成，必须手动重启电脑后再检测；当前启动的计时器行为不会立即改变。"
            } else {
                "启动配置已核对为 Windows 默认。"
            }
        ),
        ..Default::default()
    }
}

// ---------------- Display Interrupt Priority (ProgramData + Present PCI GPUs) ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
struct DisplayInterruptBackup {
    #[serde(rename = "Schema")]
    schema: i32,
    #[serde(rename = "Machine")]
    machine: String,
    #[serde(rename = "InstanceId")]
    instance_id: String,
    #[serde(rename = "Identity")]
    identity: String,
    #[serde(rename = "Original")]
    original: Option<u32>,
    #[serde(rename = "SavedUtc")]
    saved_utc: String,
}

impl DisplayInterruptBackup {
    fn id(&self) -> String {
        sha256_upper(self.instance_id.to_uppercase().as_bytes())
    }
    fn digest(&self) -> String {
        #[derive(Serialize)]
        struct DisplayInterruptBackupDigestPayload<'a> {
            #[serde(rename = "Schema")]
            schema: i32,
            #[serde(rename = "Machine")]
            machine: &'a str,
            #[serde(rename = "InstanceId")]
            instance_id: &'a str,
            #[serde(rename = "Identity")]
            identity: &'a str,
            #[serde(rename = "Original")]
            original: Option<u32>,
            #[serde(rename = "SavedUtc")]
            saved_utc: String,
        }
        let payload = DisplayInterruptBackupDigestPayload {
            schema: self.schema,
            machine: &self.machine,
            instance_id: &self.instance_id,
            identity: &self.identity,
            original: self.original,
            saved_utc: normalize_csharp_datetime_offset(&self.saved_utc),
        };
        let json = unescape_csharp_datetime_offset_field(
            to_csharp_default_json(&payload),
            "SavedUtc",
        );
        sha256_upper(json.as_bytes())
    }
}

fn display_interrupt_store_dir() -> PathBuf {
    if is_isolated_mode() {
        return app_data_root().join("DeltaNFD Display Interrupt Priority");
    }
    let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(pd).join("DeltaNFD Display Interrupt Priority")
}

fn legacy_appdata_display_interrupt_path() -> PathBuf {
    app_data_root().join("display-interrupt-backups.json")
}

fn is_valid_pci_display_instance_id(inst_id: &str) -> bool {
    if inst_id.len() > 512 || inst_id.contains("..") || inst_id.contains('/') {
        return false;
    }
    let parts: Vec<&str> = inst_id.split('\\').collect();
    if parts.len() != 3 {
        return false;
    }
    if !parts[0].eq_ignore_ascii_case("PCI") {
        return false;
    }
    if !parts[1].to_ascii_uppercase().starts_with("VEN_") {
        return false;
    }
    let seg_ok = |s: &str| {
        !s.is_empty()
            && s.len() <= 256
            && s != "."
            && s != ".."
            && s.chars().all(|c| {
                c.is_ascii_alphanumeric() || matches!(c, '_' | '&' | '.' | '-' | '{' | '}')
            })
    };
    seg_ok(parts[1]) && seg_ok(parts[2])
}

fn enumerate_present_pci_display_adapters() -> Result<Vec<(String, bool)>, String> {
    let pci_w = to_wide("PCI");
    let handle = unsafe {
        SetupDiGetClassDevsW(
            (&DISPLAY_CLASS_WIN_GUID as *const WinGuid).cast::<c_void>(),
            pci_w.as_ptr(),
            std::ptr::null_mut(),
            DIGCF_PRESENT,
        )
    };
    if handle.is_null() || handle == (-1isize) as *mut c_void {
        return Err("枚举当前显示适配器失败。".to_string());
    }
    let mut out = Vec::new();
    for idx in 0u32..128 {
        let mut data = SpDevInfoData {
            cb_size: std::mem::size_of::<SpDevInfoData>() as u32,
            class_guid: WinGuid {
                data1: 0,
                data2: 0,
                data3: 0,
                data4: [0; 8],
            },
            dev_inst: 0,
            reserved: 0,
        };
        if unsafe {
            SetupDiEnumDeviceInfo(handle, idx, (&mut data as *mut SpDevInfoData).cast::<c_void>())
        } == 0
        {
            break;
        }
        let mut buf = [0u16; 513];
        let mut req = 0u32;
        if unsafe {
            SetupDiGetDeviceInstanceIdW(
                handle,
                (&mut data as *mut SpDevInfoData).cast::<c_void>(),
                buf.as_mut_ptr(),
                buf.len() as u32,
                &mut req,
            )
        } == 0
        {
            continue;
        }
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        let inst = String::from_utf16_lossy(&buf[..end]);
        if !is_valid_pci_display_instance_id(&inst) {
            continue;
        }
        let mut status = 0u32;
        let mut problem = 0u32;
        let started = unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, data.dev_inst, 0) }
            == 0
            && problem == 0
            && (status & DN_STARTED) != 0;
        out.push((inst, started));
    }
    unsafe {
        SetupDiDestroyDeviceInfoList(handle);
    }
    Ok(out)
}

#[derive(Debug, Clone)]
struct DisplayAdapterSnapshot {
    instance_id: String,
    name: String,
    driver_version: String,
    driver_key: String,
    identity: String,
    started: bool,
    readable: bool,
    priority: Option<u32>,
    detail: String,
}

fn read_display_adapter_snapshot(inst_id: &str, started: bool) -> DisplayAdapterSnapshot {
    let full = format!(r"SYSTEM\CurrentControlSet\Enum\{inst_id}");
    let class_guid = reg_read_string(HKEY_LOCAL_MACHINE, &full, "ClassGUID").unwrap_or_default();
    if !class_guid.eq_ignore_ascii_case(DISPLAY_CLASS_GUID) {
        return DisplayAdapterSnapshot {
            instance_id: inst_id.to_string(),
            name: inst_id.to_string(),
            driver_version: String::new(),
            driver_key: String::new(),
            identity: String::new(),
            started,
            readable: false,
            priority: None,
            detail: "设备类别已变化，未确认是显示适配器。".to_string(),
        };
    }

    let mut name = reg_read_string(HKEY_LOCAL_MACHINE, &full, "FriendlyName")
        .or_else(|| reg_read_string(HKEY_LOCAL_MACHINE, &full, "DeviceDesc"))
        .map(|s| s.rsplit(';').next().unwrap_or(&s).to_string())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| inst_id.to_string());
    let driver_key = reg_read_string(HKEY_LOCAL_MACHINE, &full, "Driver").unwrap_or_default();
    let expected_prefix = format!("{DISPLAY_CLASS_GUID}\\");
    if driver_key.len() != expected_prefix.len() + 4
        || !driver_key
            .to_ascii_lowercase()
            .starts_with(&expected_prefix)
        || !driver_key[expected_prefix.len()..]
            .chars()
            .all(|c| c.is_ascii_digit())
    {
        return DisplayAdapterSnapshot {
            instance_id: inst_id.to_string(),
            name,
            driver_version: String::new(),
            driver_key,
            identity: String::new(),
            started,
            readable: false,
            priority: None,
            detail: "尚未确认显卡驱动身份。".to_string(),
        };
    }

    let drv_reg = format!(r"SYSTEM\CurrentControlSet\Control\Class\{driver_key}");
    let version = reg_read_string(HKEY_LOCAL_MACHINE, &drv_reg, "DriverVersion").unwrap_or_default();
    let inf = reg_read_string(HKEY_LOCAL_MACHINE, &drv_reg, "InfPath").unwrap_or_default();
    let service = reg_read_string(HKEY_LOCAL_MACHINE, &full, "Service").unwrap_or_default();
    let hardware = reg_read_multi_sz(HKEY_LOCAL_MACHINE, &full, "HardwareID").unwrap_or_default();
    if version.trim().is_empty()
        || inf.trim().is_empty()
        || service.trim().is_empty()
        || hardware.is_empty()
    {
        return DisplayAdapterSnapshot {
            instance_id: inst_id.to_string(),
            name,
            driver_version: version,
            driver_key,
            identity: String::new(),
            started,
            readable: false,
            priority: None,
            detail: "显卡硬件或驱动身份读取不完整。".to_string(),
        };
    }
    if let Some(desc) = reg_read_string(HKEY_LOCAL_MACHINE, &drv_reg, "DriverDesc") {
        if !desc.is_empty() && desc.len() <= 512 {
            name = desc;
        }
    }

    let aff_key = format!(r"{full}\Device Parameters\Interrupt Management\Affinity Policy");
    let priority = match reg_read_value_checked(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority") {
        Ok(RegReadValue::Missing) => None,
        Ok(RegReadValue::Dword(v)) => Some(v),
        Ok(_) => {
            return DisplayAdapterSnapshot {
                instance_id: inst_id.to_string(),
                name,
                driver_version: version,
                driver_key,
                identity: String::new(),
                started,
                readable: false,
                priority: None,
                detail: "当前中断优先级的登记类型无法核对。".to_string(),
            };
        }
        Err(e) => {
            return DisplayAdapterSnapshot {
                instance_id: inst_id.to_string(),
                name,
                driver_version: version,
                driver_key,
                identity: String::new(),
                started,
                readable: false,
                priority: None,
                detail: e,
            };
        }
    };

    // Exact match to C# DisplayInterruptInspection.cs:79
    let identity = sha256_upper(
        format!(
            "{}|{}|{}|{}|{}|{}",
            inst_id.to_uppercase(),
            driver_key.to_uppercase(),
            version,
            inf,
            service,
            hardware.join(";")
        )
        .as_bytes(),
    );

    DisplayAdapterSnapshot {
        instance_id: inst_id.to_string(),
        name,
        driver_version: version,
        driver_key,
        identity,
        started,
        readable: true,
        priority,
        detail: String::new(),
    }
}

fn display_interrupt_fingerprint(
    adapter: &DisplayAdapterSnapshot,
    backup_digest: Option<&str>,
) -> String {
    // Exact match to C# DisplayInterruptFingerprintPayload (declaration order + JavaScriptEncoder.Default)
    #[derive(Serialize)]
    struct DisplayInterruptFingerprintPayload<'a> {
        #[serde(rename = "InstanceId")]
        instance_id: &'a str,
        #[serde(rename = "Identity")]
        identity: &'a str,
        #[serde(rename = "Started")]
        started: bool,
        #[serde(rename = "Readable")]
        readable: bool,
        #[serde(rename = "Priority")]
        priority: Option<u32>,
        #[serde(rename = "backupDigest")]
        backup_digest: Option<&'a str>,
    }
    let payload = to_csharp_default_json(&DisplayInterruptFingerprintPayload {
        instance_id: &adapter.instance_id,
        identity: &adapter.identity,
        started: adapter.started,
        readable: adapter.readable,
        priority: adapter.priority,
        backup_digest,
    });
    sha256_upper(payload.as_bytes())
}

fn read_programdata_display_backups() -> Result<Vec<DisplayInterruptBackup>, String> {
    let dir = display_interrupt_store_dir();
    if has_reparse_point_in_ancestors(&dir)? {
        return Err("显卡中断备份路径包含重解析点。".to_string());
    }
    if !dir.is_dir() {
        return Ok(Vec::new());
    }
    let machine = machine_id_hash().unwrap_or_default();
    let mut out = Vec::new();
    let rd = std::fs::read_dir(&dir).map_err(|e| format!("读取显卡中断备份目录失败：{e}"))?;
    for entry in rd.flatten() {
        let p = entry.path();
        if !p.is_file()
            || !p
                .extension()
                .and_then(|s| s.to_str())
                .is_some_and(|s| s.eq_ignore_ascii_case("json"))
        {
            continue;
        }
        if has_reparse_point_in_ancestors(&p)? {
            return Err("显卡中断备份文件为重解析点。".to_string());
        }
        let raw =
            std::fs::read_to_string(&p).map_err(|e| format!("读取显卡中断备份失败：{e}"))?;
        let b: DisplayInterruptBackup = serde_json::from_str(
            delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
        )
        .map_err(|e| format!("显卡中断备份损坏：{e}"))?;
        let stem = p.file_stem().and_then(|s| s.to_str()).unwrap_or("");
        if b.schema != 1
            || (!machine.is_empty() && b.machine != machine)
            || !stem.eq_ignore_ascii_case(&b.id())
        {
            return Err("显卡中断备份的本机身份或设备标识无法核对。".to_string());
        }
        out.push(b);
    }
    Ok(out)
}

fn read_legacy_appdata_display_backups() -> Result<serde_json::Map<String, Value>, String> {
    let p = legacy_appdata_display_interrupt_path();
    if !p.is_file() {
        return Ok(serde_json::Map::new());
    }
    let raw = std::fs::read_to_string(&p).map_err(|e| format!("读取旧版中断备份失败：{e}"))?;
    let v: Value = serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(&raw))
        .map_err(|e| format!("旧版中断备份损坏：{e}"))?;
    v.as_object()
        .cloned()
        .ok_or_else(|| "旧版中断备份格式无效。".to_string())
}

fn save_programdata_display_backup(b: &DisplayInterruptBackup) -> Result<(), String> {
    let dir = display_interrupt_store_dir();
    if is_isolated_mode() {
        std::fs::create_dir_all(&dir).map_err(|e| format!("创建隔离中断目录失败：{e}"))?;
    } else {
        ensure_admin_protected_dir(&dir, false)?;
    }
    let path = dir.join(format!("{}.json", b.id()));
    if has_reparse_point_in_ancestors(&path)? {
        return Err("显卡中断备份路径包含链接。".to_string());
    }
    let body = serde_json::to_string(b).map_err(|e| e.to_string())?;
    atomic_write(&path, &body)?;
    if !is_isolated_mode() && is_elevated() {
        let _ = apply_sddl_to_path(&path, "O:BA", false);
    }
    Ok(())
}

fn archive_programdata_display_backup(b: &DisplayInterruptBackup) -> Result<(), String> {
    let dir = display_interrupt_store_dir();
    let src = dir.join(format!("{}.json", b.id()));
    let archive = dir.join("archive");
    if is_isolated_mode() {
        std::fs::create_dir_all(&archive).map_err(|e| e.to_string())?;
    } else {
        ensure_admin_protected_dir(&archive, false)?;
    }
    let dst = archive.join(format!("{}-{}.json", b.id(), uuid::Uuid::new_v4().simple()));
    std::fs::rename(&src, &dst).map_err(|e| format!("归档显卡中断备份失败：{e}"))
}

fn inspect_display_interrupts(backups_only: bool) -> Value {
    let _guard = acquire_global_mutex(r"Global\DeltaNFD.DriverPriority.System.v1", 10_000).ok();
    let pd_backups = match read_programdata_display_backups() {
        Ok(b) => b,
        Err(e) => {
            return json!({
                "items": [],
                "complete": false,
                "backupCount": 0,
                "message": format!("显卡中断状态未能核对。{e}")
            });
        }
    };
    let legacy_backups = read_legacy_appdata_display_backups().unwrap_or_default();

    let total_backup_count = pd_backups.len()
        + legacy_backups
            .keys()
            .filter(|k| {
                !pd_backups
                    .iter()
                    .any(|b| b.instance_id.eq_ignore_ascii_case(k))
            })
            .count();

    if backups_only && total_backup_count == 0 {
        return json!({
            "items": [],
            "complete": true,
            "backupCount": 0,
            "message": "没有待恢复的显卡中断备份。"
        });
    }

    let present = match enumerate_present_pci_display_adapters() {
        Ok(p) => p,
        Err(e) => {
            return json!({
                "items": [],
                "complete": false,
                "backupCount": total_backup_count,
                "message": format!("显卡中断状态未能核对。{e}")
            });
        }
    };

    let mut adapters: Vec<DisplayAdapterSnapshot> = present
        .into_iter()
        .map(|(id, started)| read_display_adapter_snapshot(&id, started))
        .collect();

    // Add disconnected adapters that still have backups
    for b in &pd_backups {
        if !adapters
            .iter()
            .any(|a| a.instance_id.eq_ignore_ascii_case(&b.instance_id))
        {
            adapters.push(DisplayAdapterSnapshot {
                instance_id: b.instance_id.clone(),
                name: "未连接的显卡".to_string(),
                driver_version: String::new(),
                driver_key: String::new(),
                identity: String::new(),
                started: false,
                readable: false,
                priority: None,
                detail: String::new(),
            });
        }
    }
    for k in legacy_backups.keys() {
        if !adapters
            .iter()
            .any(|a| a.instance_id.eq_ignore_ascii_case(k))
        {
            adapters.push(DisplayAdapterSnapshot {
                instance_id: k.clone(),
                name: "未连接的显卡".to_string(),
                driver_version: String::new(),
                driver_key: String::new(),
                identity: String::new(),
                started: false,
                readable: false,
                priority: None,
                detail: String::new(),
            });
        }
    }

    let mut items = Vec::new();
    for a in &adapters {
        let pd_bak = pd_backups
            .iter()
            .find(|b| b.instance_id.eq_ignore_ascii_case(&a.instance_id));
        let legacy_bak = if pd_bak.is_none() {
            legacy_backups
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(&a.instance_id))
                .map(|(_, v)| v.as_u64().map(|n| n as u32))
        } else {
            None
        };
        let has_bak = pd_bak.is_some() || legacy_bak.is_some();
        if backups_only && !has_bak {
            continue;
        }
        let same = pd_bak.map(|b| b.identity == a.identity).unwrap_or(true);
        let orig_prio = pd_bak.map(|b| b.original).or(legacy_bak);
        let known = orig_prio
            .map(|o| a.priority == Some(3) || a.priority == o)
            .unwrap_or(true);
        let readable = a.readable && a.identity.len() == 64;
        let backup_digest = pd_bak.map(|b| b.digest());
        let fp = display_interrupt_fingerprint(a, backup_digest.as_deref());
        // P1-19: Only allow canApply for present, started, readable GPUs without backup and not already High (3)
        let can_apply = !has_bak && readable && a.started && a.priority != Some(3);
        let can_restore = has_bak && readable && same && known;
        let detail = if !readable {
            a.detail.clone()
        } else if !same {
            "设备或驱动身份已变化，原值备份保留。".to_string()
        } else if !known {
            "当前设置有外部改动，原值备份保留。".to_string()
        } else if has_bak {
            "已有原值备份。".to_string()
        } else if !a.started {
            "请先启用设备。".to_string()
        } else {
            String::new()
        };
        items.push(json!({
            "adapter": {
                "instanceId": a.instance_id,
                "name": a.name,
                "driverVersion": a.driver_version,
                "driverKey": a.driver_key,
                "identity": a.identity,
                "started": a.started,
                "readable": a.readable,
                "priority": a.priority,
                "detail": a.detail,
            },
            "fingerprint": fp,
            "hasBackup": has_bak,
            "canApply": can_apply,
            "canRestore": can_restore,
            "detail": detail,
        }));
    }

    let msg = if items.is_empty() {
        "没有可识别的 PCI 显卡。"
    } else {
        "显卡中断优先级已读取。"
    };
    json!({
        "items": items,
        "complete": true,
        "backupCount": total_backup_count,
        "message": msg,
    })
}

pub fn list_display_interrupts() -> Value {
    inspect_display_interrupts(false)
}

/// Exact match to C# `DisplayInterruptPriorityService.Reconcile()` and `BackendRecovery.cs:235`.
pub fn reconcile_display_interrupts() -> Value {
    let report = inspect_display_interrupts(true);
    let report_complete = report
        .get("complete")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let backup_count = report
        .get("backupCount")
        .and_then(Value::as_i64)
        .unwrap_or(0);
    let summary = report
        .get("message")
        .and_then(Value::as_str)
        .unwrap_or("显卡中断优先级已核对。");
    let items_arr = report
        .get("items")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let all_readable = items_arr.iter().all(|it| {
        it.get("adapter")
            .and_then(|a| a.get("readable"))
            .and_then(Value::as_bool)
            .unwrap_or(false)
    });
    let complete = report_complete && all_readable;
    let any_can_restore = items_arr.iter().any(|it| {
        it.get("canRestore")
            .and_then(Value::as_bool)
            .unwrap_or(false)
    });
    let reconcile_items: Vec<Value> = items_arr
        .iter()
        .map(|it| {
            let id = it
                .get("adapter")
                .and_then(|a| a.get("instanceId"))
                .and_then(Value::as_str)
                .unwrap_or("");
            let can_r = it
                .get("canRestore")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let det = it.get("detail").and_then(Value::as_str).unwrap_or("");
            json!({
                "id": id,
                "kind": "display-interrupt-priority",
                "hasBackup": true,
                "state": if can_r { "可恢复" } else { "待核对" },
                "detail": det,
            })
        })
        .collect();

    json!({
        "module": "system",
        "summary": summary,
        "complete": complete,
        "items": reconcile_items,
        "recoveryScopes": [{
            "id": "display-interrupt-priority",
            "description": "按备份恢复本功能改过的显卡中断优先级，随后手动重启",
            "available": complete && any_can_restore,
            "affectedCount": backup_count,
        }]
    })
}

pub fn change_display_interrupt(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let inst_id = args
        .get("instanceId")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    let restore = args
        .get("restore")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let confirmed = args
        .get("confirmed")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let expected_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if !confirmed
        || !is_valid_pci_display_instance_id(inst_id)
        || expected_fp.len() != 64
        || !expected_fp.chars().all(|c| c.is_ascii_hexdigit())
    {
        return OperationResult::fail("显卡身份、状态或确认信息无效。");
    }

    let _guard = match acquire_global_mutex(r"Global\DeltaNFD.DriverPriority.System.v1", 10_000) {
        Ok(g) => g,
        Err(e) => return OperationResult::fail(e),
    };

    let cur_report = inspect_display_interrupts(false);
    let matched_item = cur_report
        .get("items")
        .and_then(Value::as_array)
        .and_then(|arr| {
            arr.iter().find(|it| {
                it.get("adapter")
                    .and_then(|a| a.get("instanceId"))
                    .and_then(Value::as_str)
                    .is_some_and(|id| id.eq_ignore_ascii_case(inst_id))
            })
        })
        .cloned();
    let Some(item) = matched_item else {
        return OperationResult::fail("设备或设置已变化，请重新检测。");
    };
    let cur_fp = item
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if !expected_fp.eq_ignore_ascii_case(cur_fp) {
        return OperationResult::fail("设备或设置已变化，请重新检测。");
    }
    let allowed = if restore {
        item.get("canRestore")
            .and_then(Value::as_bool)
            .unwrap_or(false)
    } else {
        item.get("canApply")
            .and_then(Value::as_bool)
            .unwrap_or(false)
    };
    if !allowed {
        let det = item.get("detail").and_then(Value::as_str).unwrap_or("");
        return OperationResult::fail(format!("当前显卡状态不允许执行此操作。{det}"));
    }

    let pd_backups = match read_programdata_display_backups() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("读取显卡中断备份失败：{e}")),
    };
    let mut legacy_backups = read_legacy_appdata_display_backups().unwrap_or_default();
    let canonical_id = item
        .get("adapter")
        .and_then(|a| a.get("instanceId"))
        .and_then(Value::as_str)
        .unwrap_or(inst_id);
    let aff_key = format!(
        r"SYSTEM\CurrentControlSet\Enum\{canonical_id}\Device Parameters\Interrupt Management\Affinity Policy"
    );

    if restore {
        let pd_bak = pd_backups
            .iter()
            .find(|b| b.instance_id.eq_ignore_ascii_case(canonical_id))
            .cloned();
        let legacy_key = legacy_backups
            .keys()
            .find(|k| k.eq_ignore_ascii_case(canonical_id))
            .cloned();
        let orig_prio = if let Some(ref b) = pd_bak {
            b.original
        } else if let Some(ref k) = legacy_key {
            legacy_backups
                .get(k)
                .and_then(Value::as_u64)
                .map(|n| n as u32)
        } else {
            return OperationResult::fail("原值备份已变化，请重新检测。");
        };

        if let Some(v) = orig_prio {
            if let Err(e) = reg_write_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority", v) {
                return OperationResult::unknown(format!("显卡中断恢复写入失败：{e}"));
            }
        } else if let Err(e) = reg_delete_value(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority") {
            return OperationResult::unknown(format!("显卡中断恢复删除失败：{e}"));
        }

        // Readback verification
        let after = read_display_adapter_snapshot(canonical_id, true);
        if !after.readable || after.priority != orig_prio {
            return OperationResult::unknown("中断优先级写后回读不符，原值备份保留。");
        }

        if let Some(ref b) = pd_bak {
            if let Err(e) = archive_programdata_display_backup(b) {
                return OperationResult::unknown(format!("已恢复但归档备份失败：{e}"));
            }
        }
        if let Some(ref k) = legacy_key {
            legacy_backups.remove(k);
            let lp = legacy_appdata_display_interrupt_path();
            if legacy_backups.is_empty() {
                let _ = std::fs::remove_file(&lp);
            } else {
                let _ = atomic_write(&lp, &Value::Object(legacy_backups).to_string());
            }
        }
        OperationResult::ok_reboot("已核对原始中断优先级，请手动重启电脑。")
    } else {
        let machine = match machine_id_hash() {
            Ok(m) => m,
            Err(e) => return OperationResult::fail(e),
        };
        let identity = item
            .get("adapter")
            .and_then(|a| a.get("identity"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let orig_prio = item
            .get("adapter")
            .and_then(|a| a.get("priority"))
            .and_then(Value::as_u64)
            .map(|n| n as u32);
        let backup = DisplayInterruptBackup {
            schema: 1,
            machine,
            instance_id: canonical_id.to_string(),
            identity,
            original: orig_prio,
            saved_utc: utc_now_iso(),
        };
        if let Err(e) = save_programdata_display_backup(&backup) {
            return OperationResult::fail(format!("保存中断优先级备份失败，拒绝写入：{e}"));
        }
        if let Err(e) = reg_write_dword(HKEY_LOCAL_MACHINE, &aff_key, "DevicePriority", 3) {
            return OperationResult::unknown(format!("写入中断优先级失败：{e}"));
        }
        let after = read_display_adapter_snapshot(canonical_id, true);
        if !after.readable || after.priority != Some(3) {
            return OperationResult::unknown("中断优先级写后回读不符，原值备份保留。");
        }
        OperationResult::ok_reboot(
            "已保存并回读 High。请手动重启电脑，让 Windows 按新配置重新分配中断。",
        )
    }
}

pub fn restore_all_display_interrupts() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let report = inspect_display_interrupts(true);
    let items = report
        .get("items")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    if items.is_empty() {
        return OperationResult::ok("没有待恢复的显卡中断备份。");
    }
    let mut results = Vec::new();
    let mut all_ok = true;
    let mut any_unknown = false;
    let mut any_reboot = false;
    for it in items {
        let inst = it
            .get("adapter")
            .and_then(|a| a.get("instanceId"))
            .and_then(Value::as_str)
            .unwrap_or("");
        let fp = it.get("fingerprint").and_then(Value::as_str).unwrap_or("");
        let r = change_display_interrupt(&json!({
            "instanceId": inst,
            "fingerprint": fp,
            "restore": true,
            "confirmed": true,
        }));
        all_ok &= r.success;
        any_unknown |= r.outcome_unknown;
        any_reboot |= r.requires_reboot;
        results.push(r.message);
    }
    OperationResult {
        success: all_ok,
        is_partial: !all_ok,
        outcome_unknown: any_unknown,
        requires_reboot: any_reboot,
        message: results.join("\n"),
        ..Default::default()
    }
}

// ---------------- P0-17: Startup Items (C# StartupItems\{sha256}.json + Folders + Legacy) ----------------

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
struct StartupItemOriginal {
    #[serde(rename = "Scope")]
    scope: i32,
    #[serde(rename = "Name")]
    name: String,
    #[serde(rename = "Kind")]
    kind: i32,
    #[serde(rename = "Data")]
    data: String,
    #[serde(rename = "CreatedUtcTicks", default)]
    created_utc_ticks: i64,
    #[serde(rename = "WrittenUtcTicks", default)]
    written_utc_ticks: i64,
    #[serde(rename = "Attributes", default)]
    attributes: i32,
    #[serde(rename = "ZoneIdentifier", default)]
    zone_identifier: Option<String>,
    #[serde(rename = "SecurityDescriptor", default)]
    security_descriptor: String,
}

impl StartupItemOriginal {
    fn id(&self) -> String {
        sha256_upper(format!("{}|{}", self.scope, self.name.to_uppercase()).as_bytes())
    }
    fn fingerprint(&self) -> String {
        sha256_upper(to_csharp_default_json(self).as_bytes())
    }
    fn same_content(&self, other: &Self) -> bool {
        self.scope == other.scope
            && self.name.eq_ignore_ascii_case(&other.name)
            && self.kind == other.kind
            && self.data == other.data
            && self.zone_identifier == other.zone_identifier
            && self.security_descriptor == other.security_descriptor
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct StartupItemBackup {
    #[serde(rename = "Schema")]
    schema: i32,
    #[serde(rename = "UserSid")]
    user_sid: String,
    #[serde(rename = "Original")]
    original: StartupItemOriginal,
}

impl StartupItemBackup {
    fn fingerprint(&self) -> String {
        sha256_upper(to_csharp_default_json(self).as_bytes())
    }
}

fn startup_items_dir() -> PathBuf {
    app_data_root().join("StartupItems")
}

fn legacy_startup_backup_path() -> PathBuf {
    app_data_root().join("startup-item-backups.json")
}

fn startup_scope_label(scope: i32) -> &'static str {
    match scope {
        0 => "当前用户 · Run",
        1 => "所有用户 · Run",
        2 => "所有用户 · 32位Run",
        3 => "当前用户 · 启动文件夹",
        _ => "所有用户 · 启动文件夹",
    }
}

fn startup_folder_path(scope: i32) -> Result<PathBuf, String> {
    let csidl = match scope {
        3 => CSIDL_STARTUP,
        4 => CSIDL_COMMON_STARTUP,
        _ => return Err("不是启动目录范围。".to_string()),
    };
    let mut buf = [0u16; 32768];
    let hr = unsafe {
        SHGetFolderPathW(
            std::ptr::null_mut(),
            csidl,
            std::ptr::null_mut(),
            0,
            buf.as_mut_ptr(),
        )
    };
    let path_str = if hr == 0 {
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        String::from_utf16_lossy(&buf[..end])
    } else if scope == 3 {
        let ad = std::env::var("APPDATA").map_err(|_| "无法定位当前用户启动目录。".to_string())?;
        format!(r"{ad}\Microsoft\Windows\Start Menu\Programs\Startup")
    } else {
        let pd = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        format!(r"{pd}\Microsoft\Windows\Start Menu\Programs\Startup")
    };
    if path_str.is_empty() || path_str.starts_with(r"\\") {
        return Err("启动目录不是可核对的本地绝对路径。".to_string());
    }
    let pb = PathBuf::from(&path_str);
    if has_reparse_point_in_ancestors(&pb)? {
        return Err("自启动项目路径包含重解析点，已拒绝操作。".to_string());
    }
    Ok(pb)
}

fn read_file_dacl_sddl(path: &Path) -> Result<String, String> {
    let w = to_wide(&path.to_string_lossy());
    let mut sd: *mut c_void = std::ptr::null_mut();
    let rc = unsafe {
        GetNamedSecurityInfoW(
            w.as_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc != 0 || sd.is_null() {
        return Err(format!("读取文件访问权限失败（Win32 {rc}）。"));
    }
    let mut str_ptr: *mut u16 = std::ptr::null_mut();
    let ok = unsafe {
        ConvertSecurityDescriptorToStringSecurityDescriptorW(
            sd,
            SDDL_REVISION_1,
            DACL_SECURITY_INFORMATION,
            &mut str_ptr,
            std::ptr::null_mut(),
        )
    };
    unsafe { LocalFree(sd) };
    if ok == 0 || str_ptr.is_null() {
        return Err("转换文件安全描述符 SDDL 失败。".to_string());
    }
    let sddl = wide_ptr_to_string(str_ptr);
    unsafe { LocalFree(str_ptr as *mut c_void) };
    if sddl.is_empty() {
        return Err("文件安全描述符为空。".to_string());
    }
    Ok(sddl)
}

fn is_valid_shortcut_name(name: &str) -> bool {
    if name.is_empty()
        || name.len() > 512
        || name.contains('\\')
        || name.contains('/')
        || name.contains(':')
        || name.chars().any(|c| c.is_control())
    {
        return false;
    }
    let low = name.to_ascii_lowercase();
    low.ends_with(".lnk") || low.ends_with(".url")
}

/// Restorable Windows file attributes matching C# `StartupItemStore.cs:92-94`:
/// `ReadOnly(0x1) | Hidden(0x2) | System(0x4) | Archive(0x20) | Normal(0x80) | Temporary(0x100) | NotContentIndexed(0x2000)`.
const STARTUP_RESTORABLE_FILE_ATTRIBUTES: u32 =
    0x0001 | 0x0002 | 0x0004 | 0x0020 | 0x0080 | 0x0100 | 0x2000;

fn validate_startup_shortcut_attributes(attrs: u32) -> Result<(), String> {
    if (attrs & 0x0410) != 0 {
        return Err("启动项路径不是普通快捷方式文件。".to_string());
    }
    if (attrs & !STARTUP_RESTORABLE_FILE_ATTRIBUTES) != 0 {
        return Err("快捷方式包含无法完整恢复的文件属性，保留只读。".to_string());
    }
    Ok(())
}

fn read_startup_shortcut(scope: i32, name: &str) -> Result<Option<StartupItemOriginal>, String> {
    if !is_valid_shortcut_name(name) {
        return Err("启动快捷方式名称无效。".to_string());
    }
    let folder = startup_folder_path(scope)?;
    let path = folder.join(name);
    if has_reparse_point_in_ancestors(&path)? {
        return Err("启动快捷方式包含重解析点。".to_string());
    }
    let meta = match std::fs::symlink_metadata(&path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("读取快捷方式属性失败：{e}")),
    };
    let attrs = meta.file_attributes();
    validate_startup_shortcut_attributes(attrs)?;
    if meta.len() > 1024 * 1024 {
        return Err("快捷方式超过 1 MiB，保留只读。".to_string());
    }
    let bytes = std::fs::read(&path).map_err(|e| format!("读取快捷方式内容失败：{e}"))?;
    let created_ticks = (meta.creation_time() as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS);
    let written_ticks = (meta.last_write_time() as i64).saturating_add(DOTNET_FILETIME_EPOCH_TICKS);
    let zone_path = format!("{}:Zone.Identifier", path.to_string_lossy());
    let zone_id = match std::fs::read(&zone_path) {
        Ok(zb) if zb.len() <= 65536 => Some(base64_encode(&zb)),
        Ok(_) => return Err("快捷方式来源标记过大，保留只读。".to_string()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        Err(_) => None,
    };
    let sddl = read_file_dacl_sddl(&path)?;
    Ok(Some(StartupItemOriginal {
        scope,
        name: name.to_string(),
        kind: 0,
        data: base64_encode(&bytes),
        created_utc_ticks: created_ticks,
        written_utc_ticks: written_ticks,
        attributes: attrs as i32,
        zone_identifier: zone_id,
        security_descriptor: sddl,
    }))
}

fn read_startup_target(scope: i32, name: &str) -> Result<Option<StartupItemOriginal>, String> {
    if scope == 3 || scope == 4 {
        return read_startup_shortcut(scope, name);
    }
    let (hive, key_path, wow) = match scope {
        0 => (HKEY_CURRENT_USER, RUN_KEY, KEY_WOW64_64KEY),
        1 => (HKEY_LOCAL_MACHINE, RUN_KEY, KEY_WOW64_64KEY),
        2 => (HKEY_LOCAL_MACHINE, RUN32_KEY, KEY_WOW64_64KEY),
        _ => return Err("不支持的自启动作用域。".to_string()),
    };
    match reg_read_string_wow(hive, key_path, name, wow)? {
        None => Ok(None),
        Some((data, is_expand)) => Ok(Some(StartupItemOriginal {
            scope,
            name: name.to_string(),
            kind: if is_expand { 2 } else { 1 },
            data,
            created_utc_ticks: 0,
            written_utc_ticks: 0,
            attributes: 0,
            zone_identifier: None,
            security_descriptor: String::new(),
        })),
    }
}

fn read_all_startup_backups_strict() -> Result<Vec<StartupItemBackup>, String> {
    let dir = startup_items_dir();
    if has_reparse_point_in_ancestors(&dir)? {
        return Err("自启动备份路径包含重解析点。".to_string());
    }
    if !dir.is_dir() {
        return Ok(Vec::new());
    }
    let sid = current_user_sid().ok_or_else(|| "无法核对当前用户身份。".to_string())?;
    let mut out = Vec::new();
    let rd = std::fs::read_dir(&dir).map_err(|e| format!("读取自启动备份目录失败：{e}"))?;
    for entry in rd.flatten() {
        let p = entry.path();
        if !p.is_file()
            || !p
                .extension()
                .and_then(|s| s.to_str())
                .is_some_and(|s| s.eq_ignore_ascii_case("json"))
        {
            continue;
        }
        if has_reparse_point_in_ancestors(&p)? {
            return Err("自启动备份文件为重解析点。".to_string());
        }
        let stem = p.file_stem().and_then(|s| s.to_str()).unwrap_or("");
        if stem.len() != 64 || !stem.chars().all(|c| c.is_ascii_hexdigit()) {
            return Err(format!("自启动备份文件名标识无效：{stem}"));
        }
        let raw = std::fs::read_to_string(&p).map_err(|e| format!("读取自启动备份失败：{e}"))?;
        let b: StartupItemBackup = serde_json::from_str(
            delta_v1_backend_sdk::strip_utf8_bom_str(&raw),
        )
        .map_err(|e| format!("自启动备份损坏：{e}"))?;
        if b.schema != 1 || b.user_sid != sid || !b.original.id().eq_ignore_ascii_case(stem) {
            return Err("自启动备份版本、用户或标识无法核对。".to_string());
        }
        if b.original.scope == 3 || b.original.scope == 4 {
            validate_startup_shortcut_attributes(b.original.attributes as u32)?;
        }
        out.push(b);
    }
    Ok(out)
}

fn save_startup_backup(orig: &StartupItemOriginal) -> Result<StartupItemBackup, String> {
    let dir = startup_items_dir();
    if has_reparse_point_in_ancestors(&dir)? {
        return Err("自启动备份目录包含重解析点。".to_string());
    }
    std::fs::create_dir_all(&dir).map_err(|e| format!("创建自启动备份目录失败：{e}"))?;
    let sid = current_user_sid().ok_or_else(|| "无法核对当前用户身份。".to_string())?;
    let id = orig.id();
    let path = dir.join(format!("{id}.json"));
    if path.exists() {
        return Err("已有原始备份，请先处理该项恢复记录。".to_string());
    }
    let rec = StartupItemBackup {
        schema: 1,
        user_sid: sid,
        original: orig.clone(),
    };
    let body = serde_json::to_string(&rec).map_err(|e| e.to_string())?;
    atomic_write(&path, &body)?;
    Ok(rec)
}

fn archive_startup_backup(id: &str) -> Result<(), String> {
    let dir = startup_items_dir();
    let src = dir.join(format!("{id}.json"));
    let reviewed = dir.join("reviewed");
    if has_reparse_point_in_ancestors(&reviewed)? {
        return Err("自启动归档目录包含重解析点。".to_string());
    }
    std::fs::create_dir_all(&reviewed).map_err(|e| format!("创建自启动归档目录失败：{e}"))?;
    let dst = reviewed.join(format!("{id}-{}.json", uuid::Uuid::new_v4().simple()));
    std::fs::rename(&src, &dst).map_err(|e| format!("归档自启动备份失败：{e}"))
}

fn read_legacy_startup_backups() -> serde_json::Map<String, Value> {
    std::fs::read_to_string(legacy_startup_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&s)).ok())
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

fn startup_item_fingerprint(
    id: &str,
    current: Option<&StartupItemOriginal>,
    backup: Option<&StartupItemBackup>,
) -> String {
    let cur_fp = current
        .map(|c| c.fingerprint())
        .unwrap_or_else(|| "absent".to_string());
    let bak_fp = backup
        .map(|b| b.fingerprint())
        .unwrap_or_else(|| "none".to_string());
    sha256_upper(format!("{id}|{cur_fp}|{bak_fp}").as_bytes())
}

fn discover_startup_items() -> (Vec<StartupItemOriginal>, Vec<String>) {
    let mut items = Vec::new();
    let mut errors = Vec::new();
    for scope in 0..=4 {
        if scope <= 2 {
            let (hive, key_path, wow) = match scope {
                0 => (HKEY_CURRENT_USER, RUN_KEY, KEY_WOW64_64KEY),
                1 => (HKEY_LOCAL_MACHINE, RUN_KEY, KEY_WOW64_64KEY),
                _ => (HKEY_LOCAL_MACHINE, RUN32_KEY, KEY_WOW64_64KEY),
            };
            for (name, _) in reg_enum_string_values(hive, key_path, wow) {
                match read_startup_target(scope, &name) {
                    Ok(Some(it)) => items.push(it),
                    Ok(None) => {}
                    Err(e) => errors.push(format!("{} / {name}：{e}", startup_scope_label(scope))),
                }
            }
        } else {
            match startup_folder_path(scope) {
                Ok(folder) if folder.is_dir() => {
                    if let Ok(rd) = std::fs::read_dir(&folder) {
                        for entry in rd.flatten() {
                            let p = entry.path();
                            if let Some(fname) = p.file_name().and_then(|s| s.to_str()) {
                                if is_valid_shortcut_name(fname) {
                                    match read_startup_shortcut(scope, fname) {
                                        Ok(Some(it)) => items.push(it),
                                        Ok(None) => {}
                                        Err(e) => errors.push(format!(
                                            "{} / {fname}：{e}",
                                            startup_scope_label(scope)
                                        )),
                                    }
                                }
                            }
                        }
                    }
                }
                Ok(_) => {}
                Err(e) => errors.push(format!("{}：{e}", startup_scope_label(scope))),
            }
        }
    }
    (items, errors)
}

fn write_startup_shortcut(orig: &StartupItemOriginal) -> Result<(), String> {
    validate_startup_shortcut_attributes(orig.attributes as u32)?;
    let folder = startup_folder_path(orig.scope)?;
    std::fs::create_dir_all(&folder).map_err(|e| format!("创建启动目录失败：{e}"))?;
    let path = folder.join(&orig.name);
    if has_reparse_point_in_ancestors(&path)? {
        return Err("启动快捷方式路径包含重解析点。".to_string());
    }
    if path.exists() {
        return Err("同名启动快捷方式已存在，未覆盖。".to_string());
    }
    let bytes = base64_decode(&orig.data)?;
    if bytes.len() > 1024 * 1024 {
        return Err("启动快捷方式过大。".to_string());
    }
    atomic_write_bytes(&path, &bytes)?;
    if let Some(ref z_b64) = orig.zone_identifier {
        let zb = base64_decode(z_b64)?;
        let zpath = format!("{}:Zone.Identifier", path.to_string_lossy());
        std::fs::write(&zpath, &zb).map_err(|e| format!("恢复快捷方式来源标记失败：{e}"))?;
    }
    // H-24: Restore timestamps BEFORE applying potentially restrictive DACL / ReadOnly attribute.
    if orig.created_utc_ticks > DOTNET_FILETIME_EPOCH_TICKS
        && orig.written_utc_ticks > DOTNET_FILETIME_EPOCH_TICKS
    {
        let c_ft = (orig.created_utc_ticks - DOTNET_FILETIME_EPOCH_TICKS) as u64;
        let w_ft = (orig.written_utc_ticks - DOTNET_FILETIME_EPOCH_TICKS) as u64;
        let c_win = WinFileTime {
            low: (c_ft & 0xFFFF_FFFF) as u32,
            high: (c_ft >> 32) as u32,
        };
        let w_win = WinFileTime {
            low: (w_ft & 0xFFFF_FFFF) as u32,
            high: (w_ft >> 32) as u32,
        };
        let f = std::fs::OpenOptions::new()
            .write(true)
            .open(&path)
            .map_err(|e| format!("打开快捷方式恢复时间戳失败：{e}"))?;
        let ok = unsafe {
            SetFileTime(
                f.as_raw_handle() as HANDLE,
                &c_win,
                std::ptr::null(),
                &w_win,
            )
        };
        if ok == 0 {
            return Err("恢复快捷方式时间戳失败。".to_string());
        }
    }
    if !orig.security_descriptor.is_empty() {
        apply_sddl_to_path(&path, &orig.security_descriptor, true)?;
    }
    if orig.attributes != 0 {
        let w = to_wide(&path.to_string_lossy());
        let ok = unsafe { SetFileAttributesW(w.as_ptr(), orig.attributes as u32) };
        if ok == 0 {
            return Err("恢复快捷方式文件属性失败。".to_string());
        }
    }
    Ok(())
}

fn remove_startup_target(orig: &StartupItemOriginal) -> Result<(), String> {
    if orig.scope == 3 || orig.scope == 4 {
        let folder = startup_folder_path(orig.scope)?;
        let path = folder.join(&orig.name);
        if has_reparse_point_in_ancestors(&path)? {
            return Err("启动快捷方式包含重解析点。".to_string());
        }
        // Clear read-only if present so removal succeeds
        let w = to_wide(&path.to_string_lossy());
        if let Ok(m) = std::fs::symlink_metadata(&path) {
            let attrs = m.file_attributes();
            if (attrs & 1) != 0 {
                unsafe {
                    SetFileAttributesW(w.as_ptr(), attrs & !1);
                }
            }
        }
        std::fs::remove_file(&path).map_err(|e| format!("移除启动快捷方式失败：{e}"))?;
        return Ok(());
    }
    let (hive, key_path, wow) = match orig.scope {
        0 => (HKEY_CURRENT_USER, RUN_KEY, KEY_WOW64_64KEY),
        1 => (HKEY_LOCAL_MACHINE, RUN_KEY, KEY_WOW64_64KEY),
        2 => (HKEY_LOCAL_MACHINE, RUN32_KEY, KEY_WOW64_64KEY),
        _ => return Err("不支持的自启动作用域。".to_string()),
    };
    reg_delete_value_wow(hive, key_path, &orig.name, wow)
}

fn create_startup_target(orig: &StartupItemOriginal) -> Result<(), String> {
    if orig.scope == 3 || orig.scope == 4 {
        return write_startup_shortcut(orig);
    }
    let (hive, key_path, wow) = match orig.scope {
        0 => (HKEY_CURRENT_USER, RUN_KEY, KEY_WOW64_64KEY),
        1 => (HKEY_LOCAL_MACHINE, RUN_KEY, KEY_WOW64_64KEY),
        2 => (HKEY_LOCAL_MACHINE, RUN32_KEY, KEY_WOW64_64KEY),
        _ => return Err("不支持的自启动作用域。".to_string()),
    };
    reg_write_string_wow(hive, key_path, &orig.name, &orig.data, orig.kind == 2, wow)
}

pub fn list_startup_items() -> Value {
    let dir = startup_items_dir();
    let _guard = acquire_file_mutex(r"Global\DeltaNFD.StartupItems.", &dir, 10_000).ok();
    let (discovered, mut errors) = discover_startup_items();
    let backups = match read_all_startup_backups_strict() {
        Ok(b) => b,
        Err(e) => {
            errors.push(format!("原始备份读取失败：{e}"));
            return json!({ "items": [], "errors": errors, "complete": false });
        }
    };

    let mut all_ids = Vec::new();
    let mut seen = HashSet::new();
    for it in &discovered {
        let id = it.id();
        if seen.insert(id.clone()) {
            all_ids.push(id);
        }
    }
    for b in &backups {
        let id = b.original.id();
        if seen.insert(id.clone()) {
            all_ids.push(id);
        }
    }

    let mut rows = Vec::new();
    for id in all_ids {
        let bak = backups.iter().find(|b| b.original.id() == id);
        let cur = discovered.iter().find(|it| it.id() == id);
        let Some(orig) = cur.or_else(|| bak.map(|b| &b.original)) else {
            continue;
        };
        let conflict = cur.is_some()
            && bak.is_some()
            && !cur.unwrap().same_content(&bak.unwrap().original);
        let state = if bak.is_none() {
            "登记存在"
        } else if cur.is_none() {
            "本工具已停用"
        } else if conflict {
            "登记已变化，需核对"
        } else {
            "原登记存在，备份待收尾"
        };
        let command = if orig.scope == 3 || orig.scope == 4 {
            format!("启动快捷方式：{}", orig.name)
        } else {
            orig.data.clone()
        };
        let detail = if conflict {
            "当前登记与原始备份不同，已阻止恢复；可核对后保留当前并归档备份。"
        } else if bak.is_none() {
            "仅表示登记存在；Windows设置或应用自身可能另行禁用。"
        } else {
            "原始备份保存在软件数据目录。"
        };
        let fp = startup_item_fingerprint(&id, cur, bak);
        rows.push(json!({
            "id": id,
            "name": if orig.name.is_empty() { "（默认值）" } else { &orig.name },
            "source": startup_scope_label(orig.scope),
            "command": command,
            "state": state,
            "detail": detail,
            "fingerprint": fp,
            "hasBackup": bak.is_some(),
            "canDisable": bak.is_none() && cur.is_some(),
            "canRestore": bak.is_some() && !conflict,
            "canKeepCurrent": conflict,
        }));
    }

    // Also surface any legacy startup-item-backups.json items
    let legacy = read_legacy_startup_backups();
    for (legacy_id, entry) in &legacy {
        if rows
            .iter()
            .any(|r| r.get("id").and_then(Value::as_str) == Some(legacy_id.as_str()))
        {
            continue;
        }
        let name = entry
            .get("name")
            .and_then(Value::as_str)
            .unwrap_or(legacy_id);
        let source = entry.get("source").and_then(Value::as_str).unwrap_or("");
        let cmd = entry.get("command").and_then(Value::as_str).unwrap_or("");
        let fp = sha256_upper(format!("{legacy_id}|disabled|{cmd}").as_bytes());
        rows.push(json!({
            "id": legacy_id,
            "name": name,
            "source": source,
            "command": cmd,
            "state": "本工具已停用",
            "detail": "旧版备份保存在软件数据目录。",
            "fingerprint": fp,
            "hasBackup": true,
            "canDisable": false,
            "canRestore": true,
            "canKeepCurrent": true,
        }));
    }

    rows.sort_by(|a, b| {
        let ab = a.get("hasBackup").and_then(Value::as_bool).unwrap_or(false);
        let bb = b.get("hasBackup").and_then(Value::as_bool).unwrap_or(false);
        let an = a.get("name").and_then(Value::as_str).unwrap_or("");
        let bn = b.get("name").and_then(Value::as_str).unwrap_or("");
        bb.cmp(&ab).then_with(|| an.to_lowercase().cmp(&bn.to_lowercase()))
    });

    let complete = errors.is_empty();
    json!({
        "items": rows,
        "errors": errors,
        "complete": complete,
    })
}

fn change_legacy_startup_item(id: &str, action: i64, expected_fp: Option<&str>) -> OperationResult {
    let Some((scope, name)) = id.split_once(':') else {
        return OperationResult::fail("无效的自启动项标识。");
    };
    let (hive, wow_flag) = match scope {
        "UserRun" => (HKEY_CURRENT_USER, KEY_WOW64_64KEY),
        "MachineRun" => (HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY),
        "MachineRun32" => (HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY),
        _ => return OperationResult::fail("不支持的自启动项作用域。"),
    };
    if hive == HKEY_LOCAL_MACHINE && !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut legacy = read_legacy_startup_backups();
    let Some(entry) = legacy.get(id).cloned() else {
        return OperationResult::fail("没有找到该旧版自启动项的原始备份。");
    };
    let cmd = entry.get("command").and_then(Value::as_str).unwrap_or("");
    if let Some(req_fp) = expected_fp {
        let cur_fp = sha256_upper(format!("{id}|disabled|{cmd}").as_bytes());
        if req_fp.len() != 64
            || !req_fp.chars().all(|c| c.is_ascii_hexdigit())
            || !req_fp.eq_ignore_ascii_case(&cur_fp)
        {
            return OperationResult::fail("旧版自启动备份状态已变化，请刷新后重新确认。");
        }
    }
    match action {
        1 => {
            let expand = entry.get("expand").and_then(Value::as_bool).unwrap_or(false);
            if let Err(e) = reg_write_string_wow(hive, RUN_KEY, name, cmd, expand, wow_flag) {
                return OperationResult::fail(e);
            }
            legacy.remove(id);
            let lp = legacy_startup_backup_path();
            if legacy.is_empty() {
                if let Err(e) = std::fs::remove_file(&lp) {
                    if e.kind() != std::io::ErrorKind::NotFound {
                        return OperationResult::unknown(format!(
                            "已恢复旧版自启动项，但清理旧备份文件失败：{e}"
                        ));
                    }
                }
            } else if let Err(e) = atomic_write(&lp, &Value::Object(legacy).to_string()) {
                return OperationResult::unknown(format!(
                    "已恢复旧版自启动项，但更新旧备份文件失败：{e}"
                ));
            }
            OperationResult::ok(format!("已按旧版备份恢复自启动项「{name}」。"))
        }
        2 => {
            legacy.remove(id);
            let lp = legacy_startup_backup_path();
            if legacy.is_empty() {
                if let Err(e) = std::fs::remove_file(&lp) {
                    if e.kind() != std::io::ErrorKind::NotFound {
                        return OperationResult::fail(format!("清理旧版备份文件失败：{e}"));
                    }
                }
            } else if let Err(e) = atomic_write(&lp, &Value::Object(legacy).to_string()) {
                return OperationResult::fail(format!("更新旧版备份文件失败：{e}"));
            }
            OperationResult::ok("已保留当前状态并清理旧版备份记录。")
        }
        _ => OperationResult::fail("旧版备份项不支持停用操作。"),
    }
}

pub fn change_startup_item(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let id = args.get("id").and_then(Value::as_str).unwrap_or("").trim();
    let expected_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "disable" | "0" => 0,
            "restore" | "1" => 1,
            "keepcurrent" | "2" => 2,
            _ => -1,
        },
        _ => -1,
    };
    if !(0..=2).contains(&action) {
        return OperationResult::fail("未知的自启动项操作。");
    }

    // Legacy `Scope:Name` IDs from old startup-item-backups.json
    if id.contains(':') {
        return change_legacy_startup_item(id, action, Some(expected_fp));
    }

    if id.len() != 64
        || !id.chars().all(|c| c.is_ascii_hexdigit())
        || expected_fp.len() != 64
        || !expected_fp.chars().all(|c| c.is_ascii_hexdigit())
    {
        return OperationResult::fail("自启动请求无效，未修改。");
    }

    let dir = startup_items_dir();
    let _guard = match acquire_file_mutex(r"Global\DeltaNFD.StartupItems.", &dir, 10_000) {
        Ok(g) => g,
        Err(e) => return OperationResult::fail(e),
    };

    let backups = match read_all_startup_backups_strict() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("自启动备份读取失败，未修改：{e}")),
    };
    let backup = backups
        .iter()
        .find(|b| b.original.id().eq_ignore_ascii_case(id))
        .cloned();
    let target = if let Some(ref b) = backup {
        b.original.clone()
    } else {
        let (discovered, _) = discover_startup_items();
        match discovered
            .into_iter()
            .find(|it| it.id().eq_ignore_ascii_case(id))
        {
            Some(it) => it,
            None => return OperationResult::fail("启动登记已消失，请刷新列表。"),
        }
    };

    let current = match read_startup_target(target.scope, &target.name) {
        Ok(c) => c,
        Err(e) => return OperationResult::fail(format!("读取启动登记失败：{e}")),
    };
    let cur_fp = startup_item_fingerprint(&target.id(), current.as_ref(), backup.as_ref());
    if !expected_fp.eq_ignore_ascii_case(&cur_fp) {
        return OperationResult::fail("启动登记或原始备份已变化，请刷新后重新确认。");
    }

    match action {
        2 => {
            let (Some(ref bak), Some(ref cur)) = (backup, current) else {
                return OperationResult::fail("当前没有需要保留的冲突登记。");
            };
            if cur.same_content(&bak.original) {
                return OperationResult::fail("当前没有需要保留的冲突登记。");
            }
            if let Err(e) = archive_startup_backup(&target.id()) {
                return OperationResult::fail(e);
            }
            OperationResult::ok("已保留当前登记，旧备份归档到软件数据目录；没有修改该启动登记。")
        }
        0 => {
            if backup.is_some() {
                return OperationResult::fail("该项已有原始备份，请先恢复或核对记录。");
            }
            let Some(ref cur) = current else {
                return OperationResult::fail("启动登记已不存在，未执行。");
            };
            if let Err(e) = save_startup_backup(cur) {
                return OperationResult::fail(format!("保存自启动原始备份失败，未修改：{e}"));
            }
            if let Err(e) = remove_startup_target(cur) {
                return OperationResult::unknown(format!(
                    "停用自启动项失败，原始备份保留：{e}"
                ));
            }
            match read_startup_target(target.scope, &target.name) {
                Ok(None) => OperationResult::ok(
                    "已停用该启动登记，原始备份已保存；下次登录生效，不会结束当前程序。",
                ),
                _ => OperationResult::unknown("停用后仍存在启动登记，原始备份保留，请核对。"),
            }
        }
        1 => {
            let Some(ref bak) = backup else {
                return OperationResult::fail("没有本工具保存的原始备份，未创建猜测的启动项。");
            };
            if let Some(ref cur) = current {
                if !cur.same_content(&bak.original) {
                    return OperationResult::fail(
                        "当前已有不同的同名登记，未覆盖；请核对后选择保留当前，原始备份仍在。",
                    );
                }
            } else {
                if let Err(e) = create_startup_target(&bak.original) {
                    return OperationResult::unknown(format!(
                        "恢复启动登记失败，原始备份保留：{e}"
                    ));
                }
                match read_startup_target(target.scope, &target.name) {
                    Ok(Some(ref after)) if after.same_content(&bak.original) => {}
                    _ => {
                        return OperationResult::unknown(
                            "恢复后的启动登记与备份不一致，原始备份保留，请核对。",
                        );
                    }
                }
            }
            if let Err(e) = archive_startup_backup(&target.id()) {
                return OperationResult::unknown(format!("已恢复但归档备份失败：{e}"));
            }
            OperationResult::ok(
                "已按原始备份恢复该启动登记；Windows或应用自身的其他启动开关保持原状，下次登录时生效。",
            )
        }
        _ => OperationResult::fail("未知的自启动项操作。"),
    }
}

pub fn restore_all_startup_items() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut restored = 0usize;
    let mut errors = Vec::new();
    let mut unknown = false;

    match read_all_startup_backups_strict() {
        Ok(backups) => {
            for bak in backups {
                let id = bak.original.id();
                let current = match read_startup_target(bak.original.scope, &bak.original.name) {
                    Ok(c) => c,
                    Err(e) => {
                        errors.push(format!("{}：{e}", bak.original.name));
                        continue;
                    }
                };
                let fp = startup_item_fingerprint(&id, current.as_ref(), Some(&bak));
                let r = change_startup_item(&json!({
                    "id": id,
                    "fingerprint": fp,
                    "action": "Restore",
                }));
                if r.success {
                    restored += 1;
                } else {
                    errors.push(format!("{}：{}", bak.original.name, r.message));
                }
                if r.outcome_unknown {
                    unknown = true;
                    break;
                }
            }
        }
        Err(e) => errors.push(format!("读取自启动备份失败：{e}")),
    }

    if !unknown {
        let legacy = read_legacy_startup_backups();
        for (legacy_id, _) in legacy {
            let r = change_legacy_startup_item(&legacy_id, 1, None);
            if r.success {
                restored += 1;
            } else {
                errors.push(format!("{legacy_id}：{}", r.message));
            }
            if r.outcome_unknown {
                unknown = true;
                break;
            }
        }
    }

    OperationResult {
        success: errors.is_empty(),
        is_partial: restored > 0 && !errors.is_empty(),
        outcome_unknown: unknown,
        message: if errors.is_empty() {
            format!("自启动原始登记已恢复 {restored} 项。")
        } else {
            format!("自启动原始登记已恢复 {restored} 项。\n{}", errors.join("\n"))
        },
        ..Default::default()
    }
}

// ---------------- NVIDIA 3 Containers (Display / Telemetry / LocalSystem) ----------------

fn nv_container_programdata_path(svc_name: &str) -> PathBuf {
    let base = if is_isolated_mode() {
        app_data_root()
    } else {
        PathBuf::from(std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string()))
    };
    match svc_name {
        "NvTelemetryContainer" => base
            .join("DeltaNFD NVIDIA Telemetry")
            .join("telemetry-container.json"),
        "NvContainerLocalSystem" => base
            .join("DeltaNFD NVIDIA LocalSystem Container")
            .join("local-system-container.json"),
        _ => base
            .join("DeltaNFD NVIDIA Display Container")
            .join("display-container.json"),
    }
}

fn nv_container_legacy_appdata_path(svc_name: &str) -> PathBuf {
    app_data_root().join(format!("nv-container-{}.json", svc_name.to_ascii_lowercase()))
}

#[derive(Debug, Clone)]
struct NvContainerOrigBackup {
    start_type: u32,
    delayed: bool,
    was_running: bool,
    image: String,
    source: &'static str, // "programdata" | "appdata" | "nds1"
}

fn decode_nds1_registry_backup() -> Result<Option<NvContainerOrigBackup>, String> {
    let bytes = match reg_read_value_checked(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\DeltaNFD.NVIDIA-Display-Container-Switch",
        "OriginalServiceState-v1",
    )? {
        RegReadValue::Missing => return Ok(None),
        RegReadValue::Binary(b) => b,
        _ => return Err("旧版 NVIDIA 容器注册表备份值类型无效。".to_string()),
    };
    if bytes.len() < 7 || bytes.len() > 4096 {
        return Err("旧版 NVIDIA 容器注册表备份长度异常。".to_string());
    }
    let magic = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
    if magic != 0x3153_444E {
        return Err("旧版 NVIDIA 容器注册表备份标识不匹配。".to_string());
    }
    let mode = bytes[4];
    let flags = bytes[5];
    if flags > 3 || (mode != 2 && mode != 3) {
        return Err("旧版 NVIDIA 容器注册表备份模式或标志无效。".to_string());
    }
    let mut idx = 6usize;
    let mut len = 0usize;
    let mut shift = 0u32;
    loop {
        if idx >= bytes.len() || shift >= 35 {
            return Err("旧版 NVIDIA 容器注册表备份编码损坏。".to_string());
        }
        let b = bytes[idx];
        idx += 1;
        len |= ((b & 0x7F) as usize) << shift;
        if (b & 0x80) == 0 {
            break;
        }
        shift += 7;
    }
    if idx + len != bytes.len() {
        return Err("旧版 NVIDIA 容器注册表备份映像长度不匹配。".to_string());
    }
    let image = std::str::from_utf8(&bytes[idx..])
        .map_err(|_| "旧版 NVIDIA 容器注册表备份映像编码无效。".to_string())?
        .to_string();
    Ok(Some(NvContainerOrigBackup {
        start_type: mode as u32,
        delayed: (flags & 1) != 0,
        was_running: (flags & 2) != 0,
        image,
        source: "nds1",
    }))
}

fn read_nv_container_backup(svc_name: &str) -> Result<Option<NvContainerOrigBackup>, String> {
    let pd_path = nv_container_programdata_path(svc_name);
    if pd_path.is_file() {
        if has_reparse_point_in_chain(&pd_path) {
            return Err("NVIDIA 容器备份路径包含重解析点。".to_string());
        }
        let raw = std::fs::read_to_string(&pd_path)
            .map_err(|e| format!("读取 NVIDIA 容器备份失败：{e}"))?;
        let v: Value = serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(&raw))
            .map_err(|e| format!("NVIDIA 容器备份损坏：{e}"))?;
        if v.get("Restored").and_then(Value::as_bool) == Some(true) {
            return Ok(None);
        }
        let bk = v
            .get("Backup")
            .ok_or_else(|| "NVIDIA 容器备份缺少 Backup 字段。".to_string())?;
        let start_type = match bk.get("Mode") {
            Some(Value::Number(n)) => n.as_u64().and_then(|v| u32::try_from(v).ok()).unwrap_or(0),
            Some(Value::String(s)) if s.eq_ignore_ascii_case("Automatic") => 2,
            Some(Value::String(s)) if s.eq_ignore_ascii_case("Manual") => 3,
            _ => 0,
        };
        if start_type != 2 && start_type != 3 {
            return Err("NVIDIA 容器备份的启动类型不受支持。".to_string());
        }
        let delayed = bk.get("Delayed").and_then(Value::as_bool).unwrap_or(false);
        let was_running = bk
            .get("WasRunning")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let image = bk
            .get("Image")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        return Ok(Some(NvContainerOrigBackup {
            start_type,
            delayed,
            was_running,
            image,
            source: "programdata",
        }));
    }

    let app_path = nv_container_legacy_appdata_path(svc_name);
    if app_path.is_file() {
        if has_reparse_point_in_chain(&app_path) {
            return Err("旧版 NVIDIA 容器备份路径包含重解析点。".to_string());
        }
        let raw = std::fs::read_to_string(&app_path)
            .map_err(|e| format!("读取旧版 NVIDIA 容器备份失败：{e}"))?;
        let v: Value = serde_json::from_str(delta_v1_backend_sdk::strip_utf8_bom_str(&raw))
            .map_err(|e| format!("旧版 NVIDIA 容器备份损坏：{e}"))?;
        let start_type = v
            .get("startType")
            .and_then(Value::as_u64)
            .and_then(|n| u32::try_from(n).ok())
            .ok_or_else(|| "旧版 NVIDIA 容器备份缺少有效 startType。".to_string())?;
        if start_type != 2 && start_type != 3 {
            return Err("旧版 NVIDIA 容器备份的启动类型不受支持。".to_string());
        }
        let delayed = v
            .get("delayedAutoStart")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let was_running = v
            .get("wasRunning")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let image = v
            .get("image")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        return Ok(Some(NvContainerOrigBackup {
            start_type,
            delayed,
            was_running,
            image,
            source: "appdata",
        }));
    }

    if svc_name.eq_ignore_ascii_case("NVDisplay.ContainerLocalSystem") {
        if let Some(nds1) = decode_nds1_registry_backup()? {
            return Ok(Some(nds1));
        }
    }
    Ok(None)
}

fn has_nv_container_backup(svc_name: &str) -> bool {
    matches!(read_nv_container_backup(svc_name), Ok(Some(_)))
}

fn extract_exe_from_command_line(cmd: &str) -> String {
    let trimmed = cmd.trim();
    if let Some(rest) = trimmed.strip_prefix('"') {
        if let Some(end) = rest.find('"') {
            return rest[..end].to_string();
        }
    }
    let lower = trimmed.to_ascii_lowercase();
    if let Some(pos) = lower.find(".exe") {
        return trimmed[..pos + 4].to_string();
    }
    trimmed.split_whitespace().next().unwrap_or("").to_string()
}

fn expand_service_image_path(raw: &str) -> String {
    let mut s = expand_env_strings(raw.trim());
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let low = s.to_ascii_lowercase();
    if low.starts_with(r"\systemroot\") {
        s = format!(r"{win}\{}", &s[r"\systemroot\".len()..]);
    } else if low.starts_with(r"\??\") {
        s = s[4..].to_string();
    } else if low.starts_with(r"system32\") {
        s = format!(r"{win}\{s}");
    }
    s
}

fn verify_nv_container_binary(svc_name: &str, binary_path: &str) -> Result<String, String> {
    let raw_exe = extract_exe_from_command_line(binary_path);
    let exe_str = expand_service_image_path(&raw_exe);
    if exe_str.is_empty() {
        return Err(format!("无法解析服务 {svc_name} 的可执行文件路径。"));
    }
    let exe_path = Path::new(&exe_str);
    if !exe_path.is_file() {
        return Err(format!("服务 {svc_name} 的可执行文件不存在：{exe_str}"));
    }
    if has_reparse_point_in_chain(exe_path) {
        return Err(format!("服务 {svc_name} 路径包含重解析点，拒绝操作：{exe_str}"));
    }
    let low = exe_str.to_ascii_lowercase();
    let win = std::env::var("SystemRoot")
        .unwrap_or_else(|_| r"C:\Windows".to_string())
        .to_ascii_lowercase();
    let pf = std::env::var("ProgramFiles")
        .unwrap_or_else(|_| r"C:\Program Files".to_string())
        .to_ascii_lowercase();
    let pf86 = std::env::var("ProgramFiles(x86)")
        .unwrap_or_else(|_| r"C:\Program Files (x86)".to_string())
        .to_ascii_lowercase();
    // P1-19: Allow %ProgramFiles(x86)%\NVIDIA Corporation\ (e.g. NvTelemetryContainer) as well as ProgramFiles & DriverStore!
    let trusted_prefix = low.starts_with(&format!(r"{win}\system32\driverstore\filerepository\"))
        || low.starts_with(&format!(r"{pf}\nvidia corporation\"))
        || low.starts_with(&format!(r"{pf86}\nvidia corporation\"));
    if !trusted_prefix {
        return Err(format!(
            "服务 {svc_name} 可执行文件不在受信任的 NVIDIA/DriverStore 目录下，拒绝操作：{exe_str}"
        ));
    }
    let signer = verify_authenticode_signer(exe_path)
        .map_err(|e| format!("服务 {svc_name} 可执行文件未通过 Authenticode 签名核验：{e}"))?;
    if !signer.to_ascii_uppercase().contains("NVIDIA") {
        return Err(format!(
            "服务 {svc_name} 签名方不是 NVIDIA（实际：{signer}），拒绝操作。"
        ));
    }
    Ok(exe_str)
}

fn write_nv_container_backup(
    svc_name: &str,
    image: &str,
    start_type: u32,
    delayed: bool,
    was_running: bool,
    account: Option<&str>,
    restored: bool,
) -> Result<(), String> {
    let pd_path = nv_container_programdata_path(svc_name);
    if let Some(parent) = pd_path.parent() {
        if is_isolated_mode() {
            std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
        } else {
            ensure_admin_only_directory(parent)?;
        }
    }
    if has_reparse_point_in_chain(&pd_path) {
        return Err("NVIDIA 容器备份路径包含重解析点。".to_string());
    }
    let machine = machine_id_hash()?;
    let mut backup_obj = json!({
        "Image": image,
        "Mode": start_type,
        "Delayed": delayed,
        "WasRunning": was_running
    });
    if let Some(acc) = account {
        backup_obj["Account"] = json!(acc);
    }
    let rec = json!({
        "Schema": 1,
        "Machine": machine,
        "Backup": backup_obj,
        "Restored": restored
    });
    atomic_write(&pd_path, &rec.to_string())
}

/// Canonical cross-backend `nv-container` fingerprint shared identically by
/// `backend-gpu/src/nv_container.rs` and `backend-system/src/clock_startup_gpu.rs` (H-21).
fn compute_nv_container_fingerprint(
    svc_name: &str,
    exists: bool,
    start_type: u32,
    run_state: u32,
    delayed: bool,
    image: &str,
    backup: Option<&NvContainerOrigBackup>,
    restore: bool,
) -> String {
    let backup_desc = match backup {
        Some(b) => format!(
            "1|{}|{}|{}|{}",
            b.image.to_ascii_lowercase(),
            b.start_type,
            b.delayed,
            b.was_running
        ),
        None => "0||||".to_string(),
    };
    let payload = format!(
        "nv-container-v2|{svc_name}|{exists}|{start_type}|{run_state}|{delayed}|{}|{backup_desc}|{restore}",
        image.to_ascii_lowercase()
    );
    sha256_upper(payload.as_bytes())
}

fn nv_container_backup_conflict(
    svc: &crate::win_util::ServiceSnapshot,
    backup: &NvContainerOrigBackup,
) -> Vec<&'static str> {
    let mut diffs = Vec::new();
    if !backup.image.is_empty() && !svc.binary_path.eq_ignore_ascii_case(&backup.image) {
        diffs.push("映像路径或启动参数");
    }
    if svc.delayed_auto_start != backup.delayed {
        diffs.push("延迟启动标记");
    }
    if svc.start_type != 4 && svc.start_type != backup.start_type {
        diffs.push("启动类型");
    }
    diffs
}

fn nv_container_inspect(svc_name: &str, label: &str) -> (Value, bool, bool) {
    let svc = query_service(svc_name);
    if let Some(err) = svc.query_error {
        let detail = format!("无法核验 {label}（{svc_name}）：读取服务状态失败（Win32 {err}）。");
        return (
            json!({
                "detail": detail,
                "fingerprint": Value::Null,
                "restore": false
            }),
            false,
            false,
        );
    }
    if !svc.exists {
        let detail = format!("本机未检测到 {label}（{svc_name}）。");
        // Matches C# NvDisplayContainerService.cs:190-195: non-display services missing is complete, display missing is not.
        let complete = !svc_name.eq_ignore_ascii_case("NVDisplay.ContainerLocalSystem");
        return (
            json!({
                "detail": detail,
                "fingerprint": Value::Null,
                "restore": false
            }),
            complete,
            false,
        );
    }
    if let Err(e) = verify_nv_container_binary(svc_name, &svc.binary_path) {
        return (
            json!({
                "detail": format!("无法核验 {label}（映像核验）：{e}"),
                "fingerprint": Value::Null,
                "restore": false
            }),
            false,
            false,
        );
    }
    let stable = svc.current_state == 4 || svc.current_state == 1;
    let start_str = match svc.start_type {
        2 => {
            if svc.delayed_auto_start {
                "自动（延迟启动）"
            } else {
                "自动"
            }
        }
        3 => "手动",
        4 => "已禁用",
        _ => "其他",
    };
    let run_str = if svc.running {
        "运行中".to_string()
    } else if svc.current_state == 1 {
        "已停止".to_string()
    } else {
        format!("状态切换中（SCM {}）", svc.current_state)
    };
    let base_detail = format!("{label}（{svc_name}）：启动类型={start_str}，状态={run_str}。");
    let backup = match read_nv_container_backup(svc_name) {
        Ok(b) => b,
        Err(e) => {
            return (
                json!({
                    "detail": format!("{base_detail}原设置备份无法核验：{e} 当前无法执行切换。"),
                    "fingerprint": Value::Null,
                    "restore": false
                }),
                false,
                false,
            );
        }
    };
    if !stable {
        return (
            json!({
                "detail": format!("{base_detail}请稍后刷新。"),
                "fingerprint": Value::Null,
                "restore": false
            }),
            false,
            backup.is_some(),
        );
    }
    if backup.is_none() && svc.start_type == 4 {
        return (
            json!({
                "detail": format!("{base_detail}没有恢复备份，不猜测原设置。"),
                "fingerprint": Value::Null,
                "restore": false
            }),
            true,
            false,
        );
    }
    let diffs = backup
        .as_ref()
        .map(|b| nv_container_backup_conflict(&svc, b))
        .unwrap_or_default();
    let conflict = !diffs.is_empty();
    if conflict && (svc.start_type != 2 && svc.start_type != 3) {
        return (
            json!({
                "detail": format!("{base_detail}服务配置与备份不匹配（{}），无法安全切换。", diffs.join("、")),
                "fingerprint": Value::Null,
                "restore": false
            }),
            true,
            false,
        );
    }
    let restore = backup.is_some() && !conflict;
    let can_act = restore || svc.start_type == 2 || svc.start_type == 3;
    let fp = if can_act {
        Value::String(compute_nv_container_fingerprint(
            svc_name,
            svc.exists,
            svc.start_type,
            svc.current_state,
            svc.delayed_auto_start,
            &svc.binary_path,
            backup.as_ref(),
            restore,
        ))
    } else {
        Value::Null
    };
    (
        json!({
            "detail": base_detail,
            "fingerprint": fp,
            "restore": restore
        }),
        true,
        restore,
    )
}

pub fn nv_container_status(svc_name: &str, label: &str) -> Value {
    nv_container_inspect(svc_name, label).0
}

pub fn nv_container_change(svc_name: &str, label: &str, args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let restore = args
        .get("restore")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let fp = args.get("fingerprint").and_then(Value::as_str).unwrap_or("");
    if fp.len() != 64 || !fp.chars().all(|c| c.is_ascii_hexdigit()) {
        return OperationResult::fail("确认指纹无效，未修改 NVIDIA 服务。");
    }
    let cur_status = nv_container_status(svc_name, label);
    let cur_fp = cur_status
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("");
    if cur_fp.is_empty() || !fp.eq_ignore_ascii_case(cur_fp) {
        return OperationResult::fail("NVIDIA 服务状态已变化，请刷新后再操作。");
    }
    let svc = query_service(svc_name);
    if let Some(err) = svc.query_error {
        return OperationResult::fail(format!("读取服务 {svc_name} 状态失败（Win32 {err}）。"));
    }
    if !svc.exists {
        return OperationResult::fail(format!("未找到服务 {svc_name}。"));
    }
    if let Err(e) = verify_nv_container_binary(svc_name, &svc.binary_path) {
        return OperationResult::fail(e);
    }
    let account_hint = match svc_name {
        "NvTelemetryContainer" => {
            if svc
                .service_start_name
                .to_ascii_lowercase()
                .contains("networkservice")
            {
                Some("NetworkService")
            } else {
                Some("LocalSystem")
            }
        }
        "NvContainerLocalSystem" => Some("LocalSystem"),
        _ => None,
    };

    if restore {
        let orig = match read_nv_container_backup(svc_name) {
            Ok(Some(b)) => b,
            Ok(None) => {
                return OperationResult::fail(format!(
                    "没有找到 {label} 的有效原值备份，拒绝猜测启动类型。"
                ));
            }
            Err(e) => {
                return OperationResult::fail(format!("读取 {label} 备份失败，未修改服务：{e}"));
            }
        };
        if let Err(e) = set_service_start_and_state_ex(
            svc_name,
            orig.start_type,
            Some(orig.delayed),
            false,
            orig.was_running,
            8000,
            true,
        ) {
            return OperationResult::unknown(format!("{e} 原值备份保留，请重试或核对服务状态。"));
        }
        // Post-write SCM readback verification
        let after = query_service(svc_name);
        if after.query_error.is_some()
            || !after.exists
            || after.start_type != orig.start_type
            || (orig.start_type == 2 && after.delayed_auto_start != orig.delayed)
            || (orig.was_running && !after.running)
        {
            return OperationResult::unknown(format!(
                "恢复 {label} 后回读状态与预期不符，原值备份保留，请刷新核对。"
            ));
        }
        let img = if orig.image.is_empty() {
            svc.binary_path.as_str()
        } else {
            orig.image.as_str()
        };
        if let Err(e) = write_nv_container_backup(
            svc_name,
            img,
            orig.start_type,
            orig.delayed,
            orig.was_running,
            account_hint,
            true,
        ) {
            return OperationResult::unknown(format!("服务已恢复但更新备份收尾状态失败：{e}"));
        }
        if orig.source == "appdata" {
            let _ = std::fs::remove_file(nv_container_legacy_appdata_path(svc_name));
        }
        OperationResult::ok(format!("已按原始备份恢复 {label}（{svc_name}）并核对运行状态。"))
    } else {
        if svc.start_type != 2 && svc.start_type != 3 {
            return OperationResult::fail(format!(
                "{label} 当前启动类型（{}）不是自动/手动，未修改。",
                svc.start_type
            ));
        }
        match read_nv_container_backup(svc_name) {
            Ok(Some(_)) => {}
            Ok(None) => {
                if let Err(e) = write_nv_container_backup(
                    svc_name,
                    &svc.binary_path,
                    svc.start_type,
                    svc.delayed_auto_start,
                    svc.running,
                    account_hint,
                    false,
                ) {
                    return OperationResult::fail(format!(
                        "保存 {label} 原值备份失败，未修改服务：{e}"
                    ));
                }
            }
            Err(e) => {
                return OperationResult::fail(format!("现有 {label} 备份不可读，未修改服务：{e}"));
            }
        }
        if let Err(e) = set_service_start_and_state_ex(svc_name, 4, None, true, false, 8000, true) {
            return OperationResult::unknown(format!("{e} 原值备份保留。"));
        }
        let after = query_service(svc_name);
        if after.query_error.is_some() || !after.exists || after.start_type != 4 || after.running {
            return OperationResult::unknown(format!(
                "停用 {label} 后回读状态未确认禁用且停止，原值备份保留。"
            ));
        }
        OperationResult::ok(format!("已停用并禁用 {label}（{svc_name}），原配置已安全备份。"))
    }
}

pub fn nv_container_reconcile(module: &str, scope_id: &str, svc_name: &str, label: &str) -> Value {
    let (status, verified, has_bak) = nv_container_inspect(svc_name, label);
    let detail = status.get("detail").and_then(Value::as_str).unwrap_or("");
    let fp = status.get("fingerprint").cloned().unwrap_or(Value::Null);
    // P0-10 & M-33: Only emit recoveryScope when verified && has_bak && valid fingerprint!
    let recovery_scopes = if verified && has_bak && fp.as_str().is_some_and(|s| s.len() == 64) {
        json!([{
            "id": scope_id,
            "description": format!("按原值备份恢复 {label}（{svc_name}）"),
            "available": true,
            "reason": "",
            "affectedCount": 1,
            "fingerprint": fp
        }])
    } else {
        json!([])
    };
    json!({
        "module": module,
        "summary": detail,
        "complete": verified,
        "items": [{
            "id": scope_id,
            "kind": "service",
            "state": detail,
            "hasBackup": has_bak,
            "detail": ""
        }],
        "recoveryScopes": recovery_scopes
    })
}

pub fn nv_container_recover(
    module: &str,
    scope_id: &str,
    svc_name: &str,
    label: &str,
    fp: &str,
) -> Value {
    let op = nv_container_change(
        svc_name,
        label,
        &json!({ "restore": true, "fingerprint": fp }),
    );
    let snap = nv_container_reconcile(module, scope_id, svc_name, label);
    let verified = op.success && !has_nv_container_backup(svc_name);
    json!({
        "scope": scope_id,
        "success": op.success,
        "verified": verified,
        "message": op.message,
        "verifiedSnapshot": snap
    })
}

pub fn is_reparse_point(path: &Path) -> bool {
    std::fs::symlink_metadata(path)
        .map(|m| (m.file_attributes() & 0x0400) != 0)
        .unwrap_or(false)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_bcd_bool_handles_zh_and_en() {
        assert_eq!(normalize_bcd_bool("是"), Some("yes"));
        assert_eq!(normalize_bcd_bool("Yes"), Some("yes"));
        assert_eq!(normalize_bcd_bool("true"), Some("yes"));
        assert_eq!(normalize_bcd_bool("否"), Some("no"));
        assert_eq!(normalize_bcd_bool("No"), Some("no"));
        assert_eq!(normalize_bcd_bool("FALSE"), Some("no"));
        assert_eq!(normalize_bcd_bool("invalid"), None);
    }

    #[test]
    fn expand_service_image_path_handles_systemroot() {
        let expanded = expand_service_image_path(r"\SystemRoot\System32\DriverStore\test.exe");
        assert!(expanded.to_ascii_lowercase().ends_with(r"\system32\driverstore\test.exe"));
        assert!(!expanded.to_ascii_lowercase().starts_with(r"\systemroot\"));
    }

    #[test]
    fn base64_roundtrip_all_remainders() {
        for len in [0usize, 1, 2, 3, 4, 15, 16, 17, 255] {
            let input: Vec<u8> = (0..len).map(|i| (i * 37 + 13) as u8).collect();
            let enc = base64_encode(&input);
            let dec = base64_decode(&enc).expect("valid base64");
            assert_eq!(dec, input, "len={len}");
        }
    }

    #[test]
    fn csharp_default_json_escaping_matches_dotnet_exact() {
        #[derive(Serialize)]
        struct Sample<'a> {
            #[serde(rename = "A")]
            a: &'a str,
            #[serde(rename = "B")]
            b: &'a str,
            #[serde(rename = "Q")]
            q: &'a str,
        }
        let s = to_csharp_default_json(&Sample {
            a: "&<>+'`/",
            b: "高精度事件计时器",
            q: "\"\\",
        });
        assert_eq!(
            s,
            r#"{"A":"\u0026\u003C\u003E\u002B\u0027\u0060/","B":"\u9AD8\u7CBE\u5EA6\u4E8B\u4EF6\u8BA1\u65F6\u5668","Q":"\u0022\\"}"#
        );
    }

    #[test]
    fn normalize_csharp_datetime_offset_matches_dotnet() {
        assert_eq!(
            normalize_csharp_datetime_offset("2026-12-17T08:00:00Z"),
            "2026-12-17T08:00:00+00:00"
        );
        assert_eq!(
            normalize_csharp_datetime_offset("2026-12-17T08:00:00.0000000Z"),
            "2026-12-17T08:00:00+00:00"
        );
        assert_eq!(
            normalize_csharp_datetime_offset("2026-12-17T08:00:00.1230000Z"),
            "2026-12-17T08:00:00.123+00:00"
        );
        assert_eq!(
            normalize_csharp_datetime_offset("2026-12-17T08:00:00.1234567+00:00"),
            "2026-12-17T08:00:00.1234567+00:00"
        );
    }

    #[test]
    fn c02_cross_language_fingerprints_and_digests_match_dotnet_sha256() {
        // 1. TimerRecoveryFingerprint
        #[derive(Serialize)]
        struct Tr<'a> {
            #[serde(rename = "BcdReadable")]
            bcd_readable: bool,
            #[serde(rename = "DynamicTick")]
            dynamic_tick: &'a str,
            #[serde(rename = "PlatformTick")]
            platform_tick: &'a str,
            #[serde(rename = "BootId")]
            boot_id: &'a str,
            #[serde(rename = "RecoveryIncomplete")]
            recovery_incomplete: bool,
            #[serde(rename = "PendingRestart")]
            pending_restart: bool,
        }
        let tr_sha = sha256_upper(
            to_csharp_default_json(&Tr {
                bcd_readable: true,
                dynamic_tick: "yes",
                platform_tick: "",
                boot_id: "638700000000000000",
                recovery_incomplete: false,
                pending_restart: false,
            })
            .as_bytes(),
        );
        assert_eq!(
            tr_sha,
            "653D456CF562D9C934C06E3C04F25CDE94D8DC9AFA70666BAD09F8DB32A313A3"
        );

        // 2. HpetDeviceIdentityFingerprint (with & escaping)
        #[derive(Serialize)]
        struct HpetFp<'a> {
            #[serde(rename = "Id")]
            id: &'a str,
            #[serde(rename = "Hardware")]
            hardware: &'a [&'a str],
            #[serde(rename = "Class")]
            class: &'a str,
            #[serde(rename = "Service")]
            service: &'a str,
            #[serde(rename = "Driver")]
            driver: &'a str,
        }
        let hpet_sha = sha256_upper(
            to_csharp_default_json(&HpetFp {
                id: r"ACPI\PNP0103\2&DABA3FF&0",
                hardware: &[r"ACPI\PNP0103", r"ACPI\VEN_PNP&DEV_0103"],
                class: "{4d36e97d-e325-11ce-bfc1-08002be10318}",
                service: "",
                driver: r"{4d36e97d-e325-11ce-bfc1-08002be10318}\0005",
            })
            .as_bytes(),
        );
        assert_eq!(
            hpet_sha,
            "22E438FCCFB30C94BFA1642A0C0286F4260D822FC0AEC20531026CA1A550996A"
        );

        // 3. ClockEnvironmentBackup::digest() (14 fields + Z->+00:00 + & escaping)
        let bak = ClockEnvironmentBackup {
            schema: 4,
            id: "0123456789abcdef0123456789abcdef".to_string(),
            kind: "hpet".to_string(),
            machine: "MACH".to_string(),
            sid: "S-1-5-21-1".to_string(),
            entry_id: String::new(),
            inheritance: String::new(),
            boot_id: "12345".to_string(),
            phase: "Applied".to_string(),
            updated_utc: "2026-12-17T08:00:00Z".to_string(),
            steps: vec![ClockEnvironmentStep {
                key: r"ACPI\PNP0103\2&DABA3FF&0".to_string(),
                identity: "ID1".to_string(),
                original: "enabled".to_string(),
                applied: "disabled".to_string(),
                attempted: true,
                verified: true,
            }],
        };
        assert_eq!(
            bak.digest(),
            "4BFC9A02A68C3E8B2270D669E055EF49DBF1E897D8AD0327E7BBBC696D1ED74B"
        );

        // 4. DisplayInterruptFingerprintPayload
        let adapter = DisplayAdapterSnapshot {
            instance_id: r"PCI\VEN_10DE&DEV_2684\0000".to_string(),
            name: "GPU".to_string(),
            driver_version: "1.0".to_string(),
            driver_key: "k".to_string(),
            identity: "ID2".to_string(),
            started: true,
            readable: true,
            priority: Some(3),
            detail: String::new(),
        };
        assert_eq!(
            display_interrupt_fingerprint(&adapter, None),
            "723371E401B8706DD6F713F49A71B9A104FADF7E90F527E788BD1F9A72510473"
        );

        // 5. ClockEnvStatusFingerprint (with Chinese name)
        #[derive(Serialize)]
        struct DevP<'a> {
            #[serde(rename = "InstanceId")]
            instance_id: &'a str,
            #[serde(rename = "Identity")]
            identity: &'a str,
            #[serde(rename = "Name")]
            name: &'a str,
            #[serde(rename = "Status")]
            status: u32,
            #[serde(rename = "Problem")]
            problem: u32,
            #[serde(rename = "Disabled")]
            disabled: bool,
            #[serde(rename = "CanDisable")]
            can_disable: bool,
        }
        #[derive(Serialize)]
        struct SysP<'a> {
            #[serde(rename = "Machine")]
            machine: &'a str,
            #[serde(rename = "CpuVendor")]
            cpu_vendor: &'a str,
            #[serde(rename = "BootId")]
            boot_id: &'a str,
            #[serde(rename = "Bcd")]
            bcd: Option<u8>,
            #[serde(rename = "Devices")]
            devices: Vec<DevP<'a>>,
            #[serde(rename = "DevicesReadable")]
            devices_readable: bool,
            #[serde(rename = "Error")]
            error: &'a str,
        }
        #[derive(Serialize)]
        struct CesP<'a> {
            system: SysP<'a>,
            revision: &'a str,
        }
        let ces_sha = sha256_upper(
            to_csharp_default_json(&CesP {
                system: SysP {
                    machine: "MACH",
                    cpu_vendor: "AuthenticAMD",
                    boot_id: "12345",
                    bcd: None,
                    devices: vec![DevP {
                        instance_id: r"ACPI\PNP0103\0",
                        identity: "ID1",
                        name: "高精度事件计时器",
                        status: 18022410,
                        problem: 0,
                        disabled: false,
                        can_disable: true,
                    }],
                    devices_readable: true,
                    error: "",
                },
                revision: "REV1",
            })
            .as_bytes(),
        );
        assert_eq!(
            ces_sha,
            "653D95ED23750B6CE737B30023D4BD48026288B8A6B72D985E0A2C56B0F3AF5D"
        );

        // 6. PendulumGlobalFingerprint
        let pg_rec = PendulumGlobalRecord {
            id: "0123456789abcdef0123456789abcdef".to_string(),
            created_utc: "2026-12-17T08:00:00Z".to_string(),
            original: PendulumRegistryValue {
                exists: false,
                value: 0,
            },
            written_boot_id: "12345".to_string(),
            target_enabled: true,
            completed: true,
        };
        let pg_sha = pendulum_global_fingerprint(
            true,
            &PendulumRegistryValue {
                exists: true,
                value: 1,
            },
            "12345",
            Some(&pg_rec),
        );
        assert_eq!(
            pg_sha,
            "066454DD8EF3D7ED904823D842B5350AECA9E0BD5C5E38384CEDDD88573BD7C9"
        );
    }

    #[test]
    fn h21_nv_container_canonical_fingerprint_is_deterministic() {
        let bak = NvContainerOrigBackup {
            start_type: 2,
            delayed: false,
            was_running: true,
            image: r"C:\Windows\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_1234\Display.NvContainer\NVDisplay.Container.exe".to_string(),
            source: "programdata",
        };
        let fp = compute_nv_container_fingerprint(
            "NVDisplay.ContainerLocalSystem",
            true,
            4,
            1,
            false,
            r"C:\WINDOWS\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_1234\Display.NvContainer\NVDisplay.Container.exe",
            Some(&bak),
            true,
        );
        assert_eq!(fp.len(), 64);
        // Must be case-insensitive on image path and match backend-gpu's exact formula
        let expected_payload = concat!(
            "nv-container-v2|NVDisplay.ContainerLocalSystem|true|4|1|false|",
            r"c:\windows\system32\driverstore\filerepository\nv_dispi.inf_amd64_1234\display.nvcontainer\nvdisplay.container.exe|",
            "1|",
            r"c:\windows\system32\driverstore\filerepository\nv_dispi.inf_amd64_1234\display.nvcontainer\nvdisplay.container.exe",
            "|2|false|true|true"
        );
        assert_eq!(fp, sha256_upper(expected_payload.as_bytes()));
    }

    #[test]
    fn h24_apply_sddl_preserves_inherited_dacl_without_forcing_protected() {
        let dir = std::env::temp_dir().join(format!(
            "deltanfd-h24-sddl-{}",
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("test.lnk");
        std::fs::write(&file, b"lnk-bytes").unwrap();
        let before = read_file_dacl_sddl(&file).expect("read initial sddl");
        assert!(
            !before.starts_with("D:P"),
            "temp file should inherit DACL initially: {before}"
        );
        apply_sddl_to_path(&file, &before, true).expect("apply inherited sddl");
        let after = read_file_dacl_sddl(&file).expect("read restored sddl");
        assert_eq!(after, before, "D:AI SDDL must roundtrip without becoming D:P");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn m34_startup_shortcut_attribute_mask_rejects_unrestorable_flags() {
        // Normal / Archive / ReadOnly / Hidden / System / NotContentIndexed are allowed
        assert!(validate_startup_shortcut_attributes(0x0020).is_ok()); // Archive
        assert!(validate_startup_shortcut_attributes(0x0021).is_ok()); // ReadOnly | Archive
        assert!(validate_startup_shortcut_attributes(0x2020).is_ok()); // Archive | NotContentIndexed
        // Compressed (0x0800), Encrypted (0x4000), Offline (0x1000), Pinned (0x80000) must be rejected
        assert!(validate_startup_shortcut_attributes(0x0820).is_err());
        assert!(validate_startup_shortcut_attributes(0x4020).is_err());
        assert!(validate_startup_shortcut_attributes(0x1020).is_err());
        assert!(validate_startup_shortcut_attributes(0x0008_0020).is_err());
    }
}
