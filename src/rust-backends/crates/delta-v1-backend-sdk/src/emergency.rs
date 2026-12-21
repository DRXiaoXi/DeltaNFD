use crate::json_strict::parse_strict;
use crate::paths::app_data_root;
use base64::Engine;
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::ffi::c_void;
use std::path::PathBuf;
use std::time::{SystemTime, UNIX_EPOCH};

const MAX_ENVELOPE_BYTES: usize = 64 * 1024;
const MAX_PAYLOAD_BYTES: usize = 32 * 1024;
const TRUSTED_KEY_ID: &str = "emergency-2026-01";
const TRUSTED_PUBLIC_KEY_SPKI_B64: &str =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEJxUGfFJBa8rMdCQsPwu/NBY35Jwg8TpBRIqwBMbqpsyVf36Bwz1+HxiVYINa78063X32rg2jFY8o/h+f8tfeiw==";
const BCRYPT_ECDSA_PUBLIC_P256_MAGIC: u32 = 0x3153_4345; // "ECS1"

#[link(name = "bcrypt")]
extern "system" {
    fn BCryptOpenAlgorithmProvider(
        ph_algorithm: *mut *mut c_void,
        psz_alg_id: *const u16,
        psz_implementation: *const u16,
        dw_flags: u32,
    ) -> i32;
    fn BCryptCloseAlgorithmProvider(h_algorithm: *mut c_void, dw_flags: u32) -> i32;
    fn BCryptImportKeyPair(
        h_algorithm: *mut c_void,
        h_import_key: *mut c_void,
        psz_blob_type: *const u16,
        ph_key: *mut *mut c_void,
        pb_input: *const u8,
        cb_input: u32,
        dw_flags: u32,
    ) -> i32;
    fn BCryptDestroyKey(h_key: *mut c_void) -> i32;
    fn BCryptVerifySignature(
        h_key: *mut c_void,
        p_padding_info: *const c_void,
        pb_hash: *const u8,
        cb_hash: u32,
        pb_signature: *const u8,
        cb_signature: u32,
        dw_flags: u32,
    ) -> i32;
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Envelope {
    key_id: String,
    payload: String,
    signature: String,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct EmergencyPolicy {
    pub schema_version: i32,
    pub engine_version: i32,
    pub sequence: i64,
    pub id: String,
    pub channel: String,
    pub minimum_app_version: String,
    pub maximum_app_version: String,
    pub issued_utc: String,
    pub expires_utc: String,
    #[serde(default)]
    pub message: String,
    #[serde(default)]
    pub blocked_commands: Vec<String>,
    #[serde(default)]
    pub memory_clean_cooldown_seconds: Option<i32>,
    #[serde(default)]
    pub memory_clean_threshold_percent: Option<i32>,
    #[serde(default)]
    pub dwm_restart_delay_seconds: Option<i32>,
    #[serde(default = "default_memory_mode")]
    pub memory_clean_mode: String,
}

fn default_memory_mode() -> String {
    "default".to_string()
}

pub fn can_block_command(command: &str) -> bool {
    matches!(
        command,
        "ace.clean"
            | "ace.core.clean"
            | "runtime.repair"
            | "runtime.compatibility.repair"
            | "runtime.redist.uninstall"
            | "runtime.guard.enable"
            | "runtime.vc14.repair"
            | "runtime.vc14.legacy-clean"
            | "runtime.non-cpp.repair"
            | "runtime.high-fps.repair"
            | "runtime.file-use.close"
            | "cpuframe.dwm.restart"
            | "cpuframe.memory.clean"
            | "system.pendulum.global.configure"
            | "system.cleanup.run"
            | "system.cleanup.shader-cache"
            | "system.shader.recovery-clean"
    )
}

fn parse_version_4(s: &str) -> Option<(u32, u32, u32, u32)> {
    let trimmed = s.trim();
    if trimmed.is_empty() || trimmed.len() > 40 {
        return None;
    }
    let parts: Vec<&str> = trimmed.split('.').collect();
    if !(2..=4).contains(&parts.len()) {
        return None;
    }
    let a = parts[0].parse::<u32>().ok()?;
    let b = parts[1].parse::<u32>().ok()?;
    let c = parts.get(2).map(|v| v.parse::<u32>().ok()).unwrap_or(Some(0))?;
    let d = parts.get(3).map(|v| v.parse::<u32>().ok()).unwrap_or(Some(0))?;
    Some((a, b, c, d))
}

fn days_from_civil(y: i64, m: i64, d: i64) -> i64 {
    let y = y - if m <= 2 { 1 } else { 0 };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let doy = (153 * (m + if m > 2 { -3 } else { 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

/// Parses RFC3339 / ISO-8601 timestamp with `Z` or `±HH:MM` offset into UTC epoch seconds.
pub fn parse_iso8601_utc_secs(s: &str) -> Option<i64> {
    let s = s.trim();
    if s.len() < 20 || !s.is_ascii() {
        return None;
    }
    let b = s.as_bytes();
    if b[4] != b'-' || b[7] != b'-' || (b[10] != b'T' && b[10] != b't') || b[13] != b':' || b[16] != b':' {
        return None;
    }
    let year: i64 = s.get(0..4)?.parse().ok()?;
    let month: i64 = s.get(5..7)?.parse().ok()?;
    let day: i64 = s.get(8..10)?.parse().ok()?;
    let hour: i64 = s.get(11..13)?.parse().ok()?;
    let min: i64 = s.get(14..16)?.parse().ok()?;
    let sec: i64 = s.get(17..19)?.parse().ok()?;
    if !(1..=12).contains(&month)
        || !(1..=31).contains(&day)
        || !(0..=23).contains(&hour)
        || !(0..=59).contains(&min)
        || !(0..=60).contains(&sec)
    {
        return None;
    }
    let mut rest = s.get(19..)?;
    if let Some(after_dot) = rest.strip_prefix('.') {
        let digits = after_dot.bytes().take_while(|c| c.is_ascii_digit()).count();
        if digits == 0 {
            return None;
        }
        rest = after_dot.get(digits..)?;
    }
    let offset_secs: i64 = if rest == "Z" || rest == "z" {
        0
    } else if rest.len() == 6 && (rest.starts_with('+') || rest.starts_with('-')) && rest.as_bytes()[3] == b':' {
        let sign = if rest.starts_with('+') { 1 } else { -1 };
        let oh: i64 = rest.get(1..3)?.parse().ok()?;
        let om: i64 = rest.get(4..6)?.parse().ok()?;
        if oh > 23 || om > 59 {
            return None;
        }
        sign * (oh * 3600 + om * 60)
    } else {
        return None;
    };
    let days = days_from_civil(year, month, day);
    Some(days * 86_400 + hour * 3600 + min * 60 + sec - offset_secs)
}

fn verify_ecdsa_p256_spki(spki_b64: &str, payload: &[u8], sig_raw: &[u8]) -> bool {
    if sig_raw.len() != 64 {
        return false;
    }
    let Ok(spki) = base64::engine::general_purpose::STANDARD.decode(spki_b64) else {
        return false;
    };
    // Standard X.509 SPKI for P-256 is 91 bytes; last 65 bytes are uncompressed EC point 0x04 || X(32) || Y(32).
    if spki.len() < 65 || spki[spki.len() - 65] != 0x04 {
        return false;
    }
    let xy = &spki[spki.len() - 64..];
    let mut blob = [0u8; 8 + 64];
    blob[0..4].copy_from_slice(&BCRYPT_ECDSA_PUBLIC_P256_MAGIC.to_le_bytes());
    blob[4..8].copy_from_slice(&32u32.to_le_bytes());
    blob[8..72].copy_from_slice(xy);

    let hash = Sha256::digest(payload);
    let alg_name = to_wide_null("ECDSA_P256");
    let blob_type = to_wide_null("ECCPUBLICBLOB");
    let mut alg: *mut c_void = std::ptr::null_mut();
    let mut key: *mut c_void = std::ptr::null_mut();
    let ok = unsafe {
        if BCryptOpenAlgorithmProvider(&mut alg, alg_name.as_ptr(), std::ptr::null(), 0) != 0 {
            return false;
        }
        let imp = BCryptImportKeyPair(
            alg,
            std::ptr::null_mut(),
            blob_type.as_ptr(),
            &mut key,
            blob.as_ptr(),
            blob.len() as u32,
            0,
        );
        let verified = if imp == 0 && !key.is_null() {
            BCryptVerifySignature(
                key,
                std::ptr::null(),
                hash.as_ptr(),
                hash.len() as u32,
                sig_raw.as_ptr(),
                sig_raw.len() as u32,
                0,
            ) == 0
        } else {
            false
        };
        if !key.is_null() {
            BCryptDestroyKey(key);
        }
        if !alg.is_null() {
            BCryptCloseAlgorithmProvider(alg, 0);
        }
        verified
    };
    ok
}

fn verify_envelope_bytes(bytes: &[u8], expected_channel: &str, now_secs: i64) -> Option<EmergencyPolicy> {
    if bytes.is_empty() || bytes.len() > MAX_ENVELOPE_BYTES {
        return None;
    }
    // Reject duplicate keys strictly
    parse_strict(bytes, "emergency-envelope").ok()?;
    let env: Envelope = serde_json::from_slice(bytes).ok()?;
    if env.key_id != TRUSTED_KEY_ID {
        return None;
    }
    let payload = base64::engine::general_purpose::STANDARD.decode(&env.payload).ok()?;
    if payload.is_empty() || payload.len() > MAX_PAYLOAD_BYTES {
        return None;
    }
    let sig = base64::engine::general_purpose::STANDARD.decode(&env.signature).ok()?;
    if !verify_ecdsa_p256_spki(TRUSTED_PUBLIC_KEY_SPKI_B64, &payload, &sig) {
        return None;
    }
    parse_strict(&payload, "emergency-payload").ok()?;
    let policy: EmergencyPolicy = serde_json::from_slice(&payload).ok()?;

    if policy.schema_version != 1
        || policy.engine_version != 1
        || policy.sequence <= 0
        || policy.sequence > 9_007_199_254_740_991
        || policy.id.is_empty()
        || policy.id.len() > 80
        || policy.channel != expected_channel
        || policy.message.chars().count() > 1000
        || policy.blocked_commands.len() > 16
        || policy.blocked_commands.iter().any(|c| !can_block_command(c))
        || policy.memory_clean_cooldown_seconds.is_some_and(|v| !(600..=3600).contains(&v))
        || policy.memory_clean_threshold_percent.is_some_and(|v| !(30..=95).contains(&v))
        || policy.dwm_restart_delay_seconds.is_some_and(|v| !(5..=120).contains(&v))
        || (policy.memory_clean_mode != "default" && policy.memory_clean_mode != "manual-only")
    {
        return None;
    }

    let min_v = parse_version_4(&policy.minimum_app_version)?;
    let max_v = parse_version_4(&policy.maximum_app_version)?;
    if min_v > max_v {
        return None;
    }
    let issued = parse_iso8601_utc_secs(&policy.issued_utc)?;
    let expires = parse_iso8601_utc_secs(&policy.expires_utc)?;
    if expires <= issued || (expires - issued) > 30 * 86_400 || issued > now_secs + 300 || expires <= now_secs {
        return None;
    }
    let cur_v = parse_version_4(crate::host::APP_VERSION_NUMERIC)?;
    if issued <= now_secs && expires > now_secs && cur_v >= min_v && cur_v <= max_v {
        Some(policy)
    } else {
        None
    }
}

fn parse_settings_emergency_flags(raw: Option<&str>) -> (bool, bool) {
    // Returns (emergency_policy_enabled, is_internal_channel)
    // C# AppSettings defaults: EmergencyPolicyEnabled = true, UpdateChannel = UpdateChannel.Internal (0).
    let Some(raw) = raw else {
        return (true, true);
    };
    let trimmed = raw.trim_start_matches('\u{FEFF}');
    let Ok(val) = serde_json::from_str::<serde_json::Value>(trimmed) else {
        return (true, true);
    };
    let enabled = val
        .get("EmergencyPolicyEnabled")
        .or_else(|| val.get("emergencyPolicyEnabled"))
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let is_internal = match val.get("UpdateChannel").or_else(|| val.get("updateChannel")) {
        Some(serde_json::Value::Number(n)) => match n.as_i64() {
            Some(0) => true,  // UpdateChannel.Internal = 0
            Some(1) => false, // UpdateChannel.Public = 1
            _ => true,
        },
        Some(serde_json::Value::String(s)) => {
            if s.eq_ignore_ascii_case("public") || s.eq_ignore_ascii_case("beta") || s == "1" {
                false
            } else {
                true
            }
        }
        _ => true,
    };
    (enabled, is_internal)
}

fn read_settings_emergency_flags() -> (bool, bool) {
    let path = app_data_root().join("settings.json");
    let raw = std::fs::read_to_string(path).ok();
    parse_settings_emergency_flags(raw.as_deref())
}

#[derive(Debug, Clone, Default)]
pub struct EmergencyPolicyDecision {
    pub policies: Vec<EmergencyPolicy>,
}

impl EmergencyPolicyDecision {
    pub fn block_reason(&self, command: &str) -> Option<String> {
        if !can_block_command(command) {
            return None;
        }
        let p = self
            .policies
            .iter()
            .rev()
            .find(|p| p.blocked_commands.iter().any(|c| c == command))?;
        Some(format!(
            "紧急策略 {}（#{}）暂时停用了此操作：{}",
            p.id, p.sequence, p.message
        ))
    }

    pub fn memory_cooldown(&self, user_seconds: i32) -> i32 {
        let floor = self
            .policies
            .iter()
            .filter_map(|p| p.memory_clean_cooldown_seconds)
            .max()
            .unwrap_or(0);
        user_seconds.max(floor)
    }

    pub fn memory_threshold(&self, user_percent: i32) -> i32 {
        let floor = self
            .policies
            .iter()
            .filter_map(|p| p.memory_clean_threshold_percent)
            .max()
            .unwrap_or(30);
        user_percent.max(floor)
    }

    pub fn dwm_delay_seconds(&self) -> i32 {
        self.policies
            .iter()
            .filter_map(|p| p.dwm_restart_delay_seconds)
            .max()
            .unwrap_or(5)
    }

    pub fn manual_memory_clean_only(&self) -> bool {
        self.policies.iter().any(|p| p.memory_clean_mode == "manual-only")
    }
}

pub fn current_emergency_decision() -> EmergencyPolicyDecision {
    let (enabled, is_internal) = read_settings_emergency_flags();
    if !enabled {
        return EmergencyPolicyDecision::default();
    }
    let dir: PathBuf = app_data_root().join("emergency-policies");
    if !dir.is_dir() {
        return EmergencyPolicyDecision::default();
    }
    let now_secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64;
    let slots: &[&str] = if is_internal {
        &["public", "internal"]
    } else {
        &["public"]
    };
    let mut active = Vec::new();
    for &slot in slots {
        let path = dir.join(format!("{slot}.json"));
        if let Ok(bytes) = std::fs::read(&path) {
            if let Some(p) = verify_envelope_bytes(&bytes, slot, now_secs) {
                active.push(p);
            }
        }
    }
    EmergencyPolicyDecision { policies: active }
}

pub fn emergency_block_reason(command: &str) -> Option<String> {
    current_emergency_decision().block_reason(command)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn update_channel_mapping_matches_csharp_enum_and_default() {
        assert_eq!(parse_settings_emergency_flags(None), (true, true));
        assert_eq!(parse_settings_emergency_flags(Some("{}")), (true, true));
        assert_eq!(
            parse_settings_emergency_flags(Some(r#"{"UpdateChannel":0}"#)),
            (true, true)
        );
        assert_eq!(
            parse_settings_emergency_flags(Some(r#"{"UpdateChannel":1}"#)),
            (true, false)
        );
        assert_eq!(
            parse_settings_emergency_flags(Some(r#"{"updateChannel":"Public"}"#)),
            (true, false)
        );
        assert_eq!(
            parse_settings_emergency_flags(Some(r#"{"updateChannel":"Internal","EmergencyPolicyEnabled":false}"#)),
            (false, true)
        );
    }

    #[test]
    fn block_command_allowlist_uses_runtime_compatibility_repair() {
        assert!(can_block_command("runtime.compatibility.repair"));
        assert!(!can_block_command("runtime.compat.repair"));
    }

    #[test]
    fn parse_iso8601_utc_secs_rejects_multibyte_utf8_without_panic() {
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:中Z").is_none());
        assert!(parse_iso8601_utc_secs("2中-12-17T04:00:00Z").is_none());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00+0中:00").is_none());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00Z").is_some());
        assert!(parse_iso8601_utc_secs("2026-12-17T04:00:00+08:00").is_some());
    }
}
