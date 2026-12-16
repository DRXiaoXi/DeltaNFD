pub mod host;
pub mod json_strict;
pub mod modules;
pub mod paths;
pub mod pipe;
pub mod protocol;

pub use host::{
    current_exe_path_and_sha256, current_process_start_utc_ticks, run_backend_host,
    BackendCommandContext, BackendHostOptions, CancelToken, CapabilityVersions,
    APP_VERSION_NUMERIC, EXIT_HANDSHAKE, EXIT_OK, EXIT_PIPE, EXIT_PROTOCOL, EXIT_USAGE,
};
pub use json_strict::{parse_strict, ContractError, ContractResult};
pub use modules::{
    ace_module_spec, cpuframe_module_spec, gpu_module_spec, is_known_module, procman_module_spec,
    runtime_module_spec, system_module_spec, BackendModuleSpec, MODULE_ACE, MODULE_CPUFRAME,
    MODULE_GPU, MODULE_PROCMAN, MODULE_RUNTIME, MODULE_SYSTEM,
};
pub use paths::{app_data_root, configure_isolated_from_env};
pub use protocol::{
    encode_envelope, encode_frame_bytes, encode_pong, encode_progress, encode_ready,
    encode_result, encode_status, parse_cancel, parse_frame, parse_hello, parse_invoke,
    parse_ready, parse_result, BackendFrame, BackendFrameType, BackendHello, BackendInvoke,
    BackendProgress, BackendReady, BackendResult, BackendResultItem, BackendStatus,
    OperationResult, MAX_FRAME_BYTES, PROTOCOL_MAJOR, PROTOCOL_MINOR, PROTOCOL_VERSION,
};

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine;
    use uuid::Uuid;

    #[test]
    fn strict_json_rejects_duplicate_keys_comments_trailing_commas() {
        assert!(parse_strict(br#"{"a":1,"b":2}"#, "t").is_ok());
        assert!(parse_strict(br#"{"a":1,"a":2}"#, "t").is_err());
        assert!(parse_strict(br#"{"a":{"x":1,"x":2}}"#, "t").is_err());
        assert!(parse_strict(br#"{"a":1,}"#, "t").is_err());
        assert!(parse_strict(br#"/* comment */{"a":1}"#, "t").is_err());
        assert!(parse_strict(br#"{"a":1}// comment"#, "t").is_err());
        assert!(parse_strict(b"", "t").is_err());
        assert!(parse_strict(&[0xFF, 0xFE], "t").is_err());
    }

    #[test]
    fn frame_roundtrip_and_strict_validation() {
        let session = Uuid::new_v4();
        let req = Uuid::new_v4();
        let bytes = encode_progress(
            MODULE_ACE,
            session,
            req,
            &BackendProgress {
                percent: Some(42),
                message: "进行中".to_string(),
                stage: "scan".to_string(),
            },
        )
        .expect("encode progress");
        let declared = u32::from_le_bytes(bytes[0..4].try_into().unwrap()) as usize;
        assert_eq!(declared, bytes.len() - 4);
        let parsed = parse_frame(&bytes[4..]).expect("parse frame");
        assert_eq!(parsed.frame_type, BackendFrameType::Progress);
        assert_eq!(parsed.module, MODULE_ACE);
        assert_eq!(parsed.session_id, session);
        assert_eq!(parsed.request_id, req);

        // Duplicate top-level key rejected
        let dup = br#"{"protocol":"1.0","protocol":"1.0","type":"ping","module":"ace","sessionId":"11111111-1111-1111-1111-111111111111","requestId":"22222222-2222-2222-2222-222222222222","payload":{}}"#;
        assert!(parse_frame(dup).is_err());

        // Unknown frame type rejected
        let bad_type = br#"{"protocol":"1.0","type":"run-shell","module":"ace","sessionId":"11111111-1111-1111-1111-111111111111","requestId":"22222222-2222-2222-2222-222222222222","payload":{}}"#;
        assert!(parse_frame(bad_type).is_err());

        // Unknown module rejected
        let bad_mod = br#"{"protocol":"1.0","type":"ping","module":"evil","sessionId":"11111111-1111-1111-1111-111111111111","requestId":"22222222-2222-2222-2222-222222222222","payload":{}}"#;
        assert!(parse_frame(bad_mod).is_err());

        // Nil UUID rejected
        let nil_uuid = br#"{"protocol":"1.0","type":"ping","module":"ace","sessionId":"00000000-0000-0000-0000-000000000000","requestId":"22222222-2222-2222-2222-222222222222","payload":{}}"#;
        assert!(parse_frame(nil_uuid).is_err());
    }

    #[test]
    fn ready_serialization_matches_v1_camel_case_and_omits_default_optional_versions() {
        let nonce = base64::engine::general_purpose::STANDARD.encode([7u8; 32]);
        let ready = BackendReady {
            nonce: nonce.clone(),
            module: MODULE_ACE.to_string(),
            module_version: APP_VERSION_NUMERIC.to_string(),
            protocol_minor: 0,
            pid: 1234,
            start_time_utc_ticks: 639_000_000_000_000_000,
            image_path: r"C:\DeltaNFD\DeltaNFD.Backend.Ace.exe".to_string(),
            image_sha256: "a".repeat(64),
            game_installation_scope_version: 1,
            clock_value_version: 0,
            manual_asd_version: 0,
            clock_environment_version: 0,
            nv_settings_save_version: 0,
            nv_display_container_version: 0,
            rtss_installer_version: 0,
            rtss_location_version: 0,
        };
        let json = serde_json::to_string(&ready).unwrap();
        assert!(json.contains("\"gameInstallationScopeVersion\":1"));
        assert!(!json.contains("nvSettingsSaveVersion"));
        assert!(!json.contains("rtssLocationVersion"));

        let parsed_val = parse_strict(json.as_bytes(), "ready").unwrap();
        let parsed = parse_ready(parsed_val.as_object().unwrap()).unwrap();
        assert_eq!(parsed, ready);
    }

    #[test]
    fn start_ticks_and_self_sha256_are_valid() {
        let ticks = current_process_start_utc_ticks().expect("ticks");
        assert!(ticks > 600_000_000_000_000_000);
        let (path, sha) = current_exe_path_and_sha256().expect("self sha");
        assert!(json_strict::is_windows_fully_qualified_path(&path));
        assert!(json_strict::is_sha256(&sha));
    }

    #[test]
    fn ace_describe_matches_v1_format() {
        let spec = ace_module_spec();
        let (l1, l2) = spec.describe_lines();
        assert_eq!(
            l1,
            "DeltaNFD official backend: ace (ACE 清理后端) exe=DeltaNFD.Backend.Ace.exe"
        );
        assert_eq!(
            l2,
            "commands=ace.clean,ace.core,ace.core.clean,ace.reconcile,ace.scan,ace.vircheck"
        );
    }
}
