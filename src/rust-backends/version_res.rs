// Zero-dependency pure-Rust Win32 32-bit `.res` generator for `VS_VERSION_INFO`.
// Included from `build.rs` in each shipped binary crate via `include!("../../version_res.rs");`.

use std::env;
use std::fs;
use std::path::PathBuf;

pub fn emit_version_resource(file_description: &str, original_filename: &str) {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=../../version_res.rs");
    println!("cargo:rerun-if-changed=../../Cargo.toml");
    println!("cargo:rerun-if-env-changed=CARGO_PKG_VERSION");
    println!("cargo:rerun-if-env-changed=CARGO_PKG_NAME");

    if env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") {
        return;
    }

    let pkg_version = env::var("CARGO_PKG_VERSION").unwrap_or_else(|_| "0.9702.0".to_string());
    let pkg_name = env::var("CARGO_PKG_NAME").unwrap_or_else(|_| file_description.to_string());
    let (major, minor, patch, build) = parse_version_parts(&pkg_version);
    let version_str = format!("{major}.{minor}.{patch}.{build}");

    let res_bytes = build_res_file(
        (major, minor, patch, build),
        &version_str,
        file_description,
        &pkg_name,
        original_filename,
    );

    let out_dir = PathBuf::from(env::var("OUT_DIR").expect("OUT_DIR not set"));
    let res_path = out_dir.join("version_info.res");
    fs::write(&res_path, res_bytes).expect("failed to write version_info.res");

    println!("cargo:rustc-link-arg={}", res_path.display());
}

fn parse_version_parts(ver: &str) -> (u16, u16, u16, u16) {
    let clean = ver.split('-').next().unwrap_or(ver);
    let mut parts = clean.split('.').map(|p| p.parse::<u16>().unwrap_or(0));
    let major = parts.next().unwrap_or(0);
    let minor = parts.next().unwrap_or(0);
    let patch = parts.next().unwrap_or(0);
    let build = parts.next().unwrap_or(0);
    (major, minor, patch, build)
}

fn push_u16(buf: &mut Vec<u8>, v: u16) {
    buf.extend_from_slice(&v.to_le_bytes());
}

fn push_u32(buf: &mut Vec<u8>, v: u32) {
    buf.extend_from_slice(&v.to_le_bytes());
}

fn pad4(buf: &mut Vec<u8>) {
    while buf.len() % 4 != 0 {
        buf.push(0);
    }
}

fn push_utf16z(buf: &mut Vec<u8>, s: &str) -> u16 {
    let mut count: u16 = 0;
    for unit in s.encode_utf16() {
        push_u16(buf, unit);
        count = count.checked_add(1).expect("utf16 string too long");
    }
    push_u16(buf, 0);
    count.checked_add(1).expect("utf16 string too long")
}

fn write_u16_at(buf: &mut [u8], offset: usize, v: u16) {
    let bytes = v.to_le_bytes();
    buf[offset] = bytes[0];
    buf[offset + 1] = bytes[1];
}

fn build_string_entry(key: &str, value: &str) -> Vec<u8> {
    let mut buf = Vec::new();
    push_u16(&mut buf, 0); // wLength placeholder
    push_u16(&mut buf, 0); // wValueLength placeholder (in WCHARs including NUL)
    push_u16(&mut buf, 1); // wType = 1 (text)
    let _ = push_utf16z(&mut buf, key);
    pad4(&mut buf);
    let value_wchars = push_utf16z(&mut buf, value);
    let total_len = u16::try_from(buf.len()).expect("String entry exceeds u16");
    write_u16_at(&mut buf, 0, total_len);
    write_u16_at(&mut buf, 2, value_wchars);
    buf
}

fn build_string_table(lang_cp: &str, entries: &[(&str, &str)]) -> Vec<u8> {
    let mut buf = Vec::new();
    push_u16(&mut buf, 0); // wLength placeholder
    push_u16(&mut buf, 0); // wValueLength = 0
    push_u16(&mut buf, 1); // wType = 1
    let _ = push_utf16z(&mut buf, lang_cp);
    pad4(&mut buf);
    for (k, v) in entries {
        pad4(&mut buf);
        let child = build_string_entry(k, v);
        buf.extend_from_slice(&child);
    }
    let total_len = u16::try_from(buf.len()).expect("StringTable exceeds u16");
    write_u16_at(&mut buf, 0, total_len);
    buf
}

fn build_string_file_info(table: &[u8]) -> Vec<u8> {
    let mut buf = Vec::new();
    push_u16(&mut buf, 0); // wLength placeholder
    push_u16(&mut buf, 0); // wValueLength = 0
    push_u16(&mut buf, 1); // wType = 1
    let _ = push_utf16z(&mut buf, "StringFileInfo");
    pad4(&mut buf);
    buf.extend_from_slice(table);
    let total_len = u16::try_from(buf.len()).expect("StringFileInfo exceeds u16");
    write_u16_at(&mut buf, 0, total_len);
    buf
}

fn build_var_file_info(lang_id: u16, codepage: u16) -> Vec<u8> {
    let mut var_buf = Vec::new();
    push_u16(&mut var_buf, 0); // wLength placeholder
    push_u16(&mut var_buf, 4); // wValueLength = 4 bytes
    push_u16(&mut var_buf, 0); // wType = 0 (binary)
    let _ = push_utf16z(&mut var_buf, "Translation");
    pad4(&mut var_buf);
    push_u16(&mut var_buf, lang_id);
    push_u16(&mut var_buf, codepage);
    let var_len = u16::try_from(var_buf.len()).expect("Var exceeds u16");
    write_u16_at(&mut var_buf, 0, var_len);

    let mut vfi = Vec::new();
    push_u16(&mut vfi, 0); // wLength placeholder
    push_u16(&mut vfi, 0); // wValueLength = 0
    push_u16(&mut vfi, 1); // wType = 1
    let _ = push_utf16z(&mut vfi, "VarFileInfo");
    pad4(&mut vfi);
    vfi.extend_from_slice(&var_buf);
    let vfi_len = u16::try_from(vfi.len()).expect("VarFileInfo exceeds u16");
    write_u16_at(&mut vfi, 0, vfi_len);
    vfi
}

fn build_vs_version_info(
    (major, minor, patch, build): (u16, u16, u16, u16),
    version_str: &str,
    file_description: &str,
    internal_name: &str,
    original_filename: &str,
) -> Vec<u8> {
    let mut buf = Vec::new();
    push_u16(&mut buf, 0); // wLength placeholder
    push_u16(&mut buf, 52); // wValueLength = sizeof(VS_FIXEDFILEINFO) = 52 bytes
    push_u16(&mut buf, 0); // wType = 0 (binary)
    let _ = push_utf16z(&mut buf, "VS_VERSION_INFO");
    pad4(&mut buf);

    // VS_FIXEDFILEINFO (52 bytes)
    let ver_ms = ((major as u32) << 16) | (minor as u32);
    let ver_ls = ((patch as u32) << 16) | (build as u32);
    push_u32(&mut buf, 0xFEEF_04BD); // dwSignature
    push_u32(&mut buf, 0x0001_0000); // dwStrucVersion
    push_u32(&mut buf, ver_ms);      // dwFileVersionMS
    push_u32(&mut buf, ver_ls);      // dwFileVersionLS
    push_u32(&mut buf, ver_ms);      // dwProductVersionMS
    push_u32(&mut buf, ver_ls);      // dwProductVersionLS
    push_u32(&mut buf, 0x0000_003F); // dwFileFlagsMask (VS_FFI_FILEFLAGSMASK)
    push_u32(&mut buf, 0x0000_0000); // dwFileFlags
    push_u32(&mut buf, 0x0004_0004); // dwFileOS (VOS_NT_WINDOWS32)
    push_u32(&mut buf, 0x0000_0001); // dwFileType (VFT_APP)
    push_u32(&mut buf, 0x0000_0000); // dwFileSubtype
    push_u32(&mut buf, 0x0000_0000); // dwFileDateMS
    push_u32(&mut buf, 0x0000_0000); // dwFileDateLS

    pad4(&mut buf);
    let table = build_string_table(
        "040904B0",
        &[
            ("CompanyName", "DeltaNFD"),
            ("FileDescription", file_description),
            ("FileVersion", version_str),
            ("InternalName", internal_name),
            ("OriginalFilename", original_filename),
            ("ProductName", "DeltaNFD"),
            ("ProductVersion", version_str),
        ],
    );
    let sfi = build_string_file_info(&table);
    buf.extend_from_slice(&sfi);

    pad4(&mut buf);
    let vfi = build_var_file_info(0x0409, 0x04B0);
    buf.extend_from_slice(&vfi);

    let total_len = u16::try_from(buf.len()).expect("VS_VERSIONINFO exceeds u16");
    write_u16_at(&mut buf, 0, total_len);
    buf
}

fn build_res_file(
    parts: (u16, u16, u16, u16),
    version_str: &str,
    file_description: &str,
    internal_name: &str,
    original_filename: &str,
) -> Vec<u8> {
    let version_info = build_vs_version_info(
        parts,
        version_str,
        file_description,
        internal_name,
        original_filename,
    );

    let mut res = Vec::with_capacity(64 + version_info.len() + 4);

    // 1. Mandatory 32-byte empty 32-bit .res header
    push_u32(&mut res, 0);          // DataSize
    push_u32(&mut res, 32);         // HeaderSize
    push_u16(&mut res, 0xFFFF);     // TYPE ordinal prefix
    push_u16(&mut res, 0x0000);     // TYPE = 0
    push_u16(&mut res, 0xFFFF);     // NAME ordinal prefix
    push_u16(&mut res, 0x0000);     // NAME = 0
    push_u32(&mut res, 0);          // DataVersion
    push_u16(&mut res, 0);          // MemoryFlags
    push_u16(&mut res, 0);          // LanguageId
    push_u32(&mut res, 0);          // Version
    push_u32(&mut res, 0);          // Characteristics

    // 2. RT_VERSION (16), ID = 1 resource header (32 bytes)
    push_u32(&mut res, u32::try_from(version_info.len()).expect("version info too large"));
    push_u32(&mut res, 32);         // HeaderSize
    push_u16(&mut res, 0xFFFF);     // TYPE ordinal prefix
    push_u16(&mut res, 16);         // RT_VERSION
    push_u16(&mut res, 0xFFFF);     // NAME ordinal prefix
    push_u16(&mut res, 1);          // VS_VERSION_INFO (ID = 1)
    push_u32(&mut res, 0);          // DataVersion
    push_u16(&mut res, 0x0030);     // MemoryFlags (MOVEABLE | PURE)
    push_u16(&mut res, 0x0409);     // LanguageId (en-US)
    push_u32(&mut res, 0);          // Version
    push_u32(&mut res, 0);          // Characteristics

    res.extend_from_slice(&version_info);
    pad4(&mut res);
    res
}
