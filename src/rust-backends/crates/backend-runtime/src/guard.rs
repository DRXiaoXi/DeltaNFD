use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::ffi::c_void;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, HANDLE};
use windows_sys::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteKeyW, RegDeleteValueW, RegEnumKeyExW, RegOpenKeyExW,
    RegQueryInfoKeyW, RegQueryValueExW, RegSetValueExW, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
    KEY_WOW64_32KEY, KEY_WOW64_64KEY, KEY_WRITE, REG_EXPAND_SZ, REG_SZ,
};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const IFEO_ROOT: &str = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
const GUARD_DEBUGGER: &str = r"%windir%\System32\taskkill.exe";
const OWNER_NAME: &str = "DeltaNFD_RuntimeGuard_Owner";
const OWNER_PREFIX: &str = "DeltaNFD.RuntimeGuard/1/";
const FOREIGN_OWNER_NAME: &str = "RuntimeGuardHotPatch_Owner";

pub const IFEO_NAMES: &[&str] = &[
    "vc_redist.x64.exe",
    "vc_redist.x86.exe",
    "vc_redist.arm64.exe",
    "vcredist_x64.exe",
    "vcredist_x86.exe",
    "vcredist_ia64.exe",
    "vcredist.exe",
    "DXSETUP.exe",
    "dxwebsetup.exe",
    "UE4PrereqSetup_x64.exe",
    "UE4PrereqSetup_x86.exe",
];

pub const NOT_ELEVATED_MSG: &str = "此操作需要管理员权限；请右键以管理员身份重新启动工具。";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VcRedistInfo {
    pub display_name: String,
    pub version: String,
    pub architecture: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeGuardLegacyEntry {
    pub name: String,
    pub fingerprint: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeGuardStatus {
    pub installed_redists: Vec<VcRedistInfo>,
    pub ifeo_applied: bool,
    pub ifeo_count: i32,
    pub ifeo_total: i32,
    pub ifeo_managed_count: i32,
    pub ifeo_external_count: i32,
    pub mode: i32, // 0 = BasicV14, 1 = Full
    pub scope_managed_count: i32,
    pub scope_blocked_count: i32,
    pub legacy_ifeo: Vec<RuntimeGuardLegacyEntry>,
    pub ifeo_restore_pending: bool,
    pub ue4_restore_pending: bool,
    pub can_repair_legacy_ue4_acl: bool,
    pub guard_issue: String,
    pub ue4_prereq_found: bool,
    pub ue4_prereq_path: String,
    pub ue4_prereq_denied: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase")]
struct GuardStateDisk {
    #[serde(default = "default_ver")]
    version: i32,
    #[serde(default)]
    mode: Option<i32>,
    #[serde(default)]
    ifeo: Vec<Value>,
    #[serde(default)]
    acls: Vec<Value>,
}

fn default_ver() -> i32 {
    1
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn is_elevated() -> bool {
    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
        return false;
    }
    let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
    let mut len = 0u32;
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenElevation,
            &mut elev as *mut _ as *mut c_void,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut len,
        )
    };
    unsafe {
        CloseHandle(token);
    }
    ok != 0 && elev.TokenIsElevated != 0
}

fn state_path() -> PathBuf {
    if std::env::var_os("DELTANFD_BACKEND_ISOLATED_ROOT").is_some() {
        return app_data_root().join("RuntimeGuard").join("state.json");
    }
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(base)
        .join("Delta NFD")
        .join("RuntimeGuard")
        .join("state.json")
}

fn load_state() -> (GuardStateDisk, String) {
    let p = state_path();
    if !p.exists() {
        return (GuardStateDisk { version: 1, ..Default::default() }, String::new());
    }
    match std::fs::read_to_string(&p)
        .map_err(|e| e.to_string())
        .and_then(|s| serde_json::from_str::<GuardStateDisk>(&s).map_err(|e| e.to_string()))
    {
        Ok(st) => (st, String::new()),
        Err(e) => (
            GuardStateDisk { version: 1, ..Default::default() },
            format!("防护状态文件无法读取：{e}"),
        ),
    }
}

fn save_state(state: &GuardStateDisk) -> Result<(), String> {
    let p = state_path();
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let tmp = p.with_extension(format!("tmp.{}", uuid::Uuid::new_v4().simple()));
    let txt = serde_json::to_string_pretty(state).map_err(|e| e.to_string())?;
    std::fs::write(&tmp, txt.as_bytes()).map_err(|e| e.to_string())?;
    if std::fs::rename(&tmp, &p).is_err() {
        let _ = std::fs::remove_file(&p);
        std::fs::rename(&tmp, &p).map_err(|e| e.to_string())?;
    }
    Ok(())
}

fn scope_names(mode: i32) -> &'static [&'static str] {
    if mode == 1 {
        IFEO_NAMES
    } else {
        &IFEO_NAMES[..3]
    }
}

fn read_reg_str(hkey: HKEY, name: &str) -> Option<(String, u32)> {
    let w = to_wide(name);
    let mut kind = 0u32;
    let mut size = 0u32;
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            std::ptr::null_mut(),
            &mut size,
        )
    } != ERROR_SUCCESS
        || size == 0
    {
        return None;
    }
    let mut buf = vec![0u8; size as usize];
    if unsafe {
        RegQueryValueExW(
            hkey,
            w.as_ptr(),
            std::ptr::null_mut(),
            &mut kind,
            buf.as_mut_ptr(),
            &mut size,
        )
    } != ERROR_SUCCESS
    {
        return None;
    }
    if kind != REG_SZ && kind != REG_EXPAND_SZ {
        return Some(("<unsupported>".to_string(), kind));
    }
    let u16s: Vec<u16> = buf
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    Some((String::from_utf16_lossy(&u16s[..end]), kind))
}

fn is_guard_debugger(dbg: &str) -> bool {
    let t = dbg.trim();
    if t.is_empty() {
        return false;
    }
    let img = if let Some(rest) = t.strip_prefix('"') {
        rest.split('"').next().unwrap_or(rest)
    } else {
        t.split_whitespace().next().unwrap_or(t)
    };
    let name = Path::new(img)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(img);
    name.eq_ignore_ascii_case("taskkill.exe") || name.eq_ignore_ascii_case("taskkill")
}

struct IfeoRead {
    debugger: Option<String>,
    debugger_kind: u32,
    owner: Option<String>,
    foreign_owner: bool,
}

fn read_ifeo(name: &str) -> IfeoRead {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    if unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            w.as_ptr(),
            0,
            KEY_READ | KEY_WOW64_64KEY,
            &mut hkey,
        )
    } != ERROR_SUCCESS
    {
        return IfeoRead {
            debugger: None,
            debugger_kind: 0,
            owner: None,
            foreign_owner: false,
        };
    }
    let (debugger, debugger_kind) = match read_reg_str(hkey, "Debugger") {
        Some((s, k)) => (Some(s), k),
        None => (None, 0),
    };
    let owner = read_reg_str(hkey, OWNER_NAME).map(|(s, _)| s);
    let foreign_owner = read_reg_str(hkey, FOREIGN_OWNER_NAME).is_some();
    unsafe {
        RegCloseKey(hkey);
    }
    IfeoRead {
        debugger,
        debugger_kind,
        owner,
        foreign_owner,
    }
}

fn write_ifeo_debugger(name: &str, debugger: Option<&str>, owner: Option<&str>) -> Result<(), String> {
    let sub = format!(r"{IFEO_ROOT}\{name}");
    let w = to_wide(&sub);
    let mut hkey: HKEY = std::ptr::null_mut();
    if debugger.is_some() || owner.is_some() {
        let mut disp = 0u32;
        let st = unsafe {
            RegCreateKeyExW(
                HKEY_LOCAL_MACHINE,
                w.as_ptr(),
                0,
                std::ptr::null(),
                0,
                KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
                std::ptr::null(),
                &mut hkey,
                &mut disp,
            )
        };
        if st != ERROR_SUCCESS {
            return Err(format!("无法写入 IFEO 项 {name}（错误 {st}）。"));
        }
    } else {
        let st = unsafe {
            RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                w.as_ptr(),
                0,
                KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
                &mut hkey,
            )
        };
        if st != ERROR_SUCCESS {
            return Ok(());
        }
    }

    let dbg_w = to_wide("Debugger");
    if let Some(d) = debugger {
        let val_w = to_wide(d);
        let st = unsafe {
            RegSetValueExW(
                hkey,
                dbg_w.as_ptr(),
                0,
                REG_EXPAND_SZ,
                val_w.as_ptr() as *const u8,
                (val_w.len() * 2) as u32,
            )
        };
        if st != ERROR_SUCCESS {
            unsafe {
                RegCloseKey(hkey);
            }
            return Err(format!("写入 Debugger 失败（错误 {st}）。"));
        }
    } else {
        unsafe {
            RegDeleteValueW(hkey, dbg_w.as_ptr());
        }
    }

    let own_w = to_wide(OWNER_NAME);
    if let Some(o) = owner {
        let val_w = to_wide(o);
        unsafe {
            RegSetValueExW(
                hkey,
                own_w.as_ptr(),
                0,
                REG_SZ,
                val_w.as_ptr() as *const u8,
                (val_w.len() * 2) as u32,
            );
        }
    } else {
        unsafe {
            RegDeleteValueW(hkey, own_w.as_ptr());
        }
    }

    let mut subkeys = 0u32;
    let mut values = 0u32;
    let queried = unsafe {
        RegQueryInfoKeyW(
            hkey,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut subkeys,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut values,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if queried == ERROR_SUCCESS && subkeys == 0 && values == 0 {
        unsafe {
            RegDeleteKeyW(HKEY_LOCAL_MACHINE, w.as_ptr());
        }
    }
    Ok(())
}

pub fn enumerate_installed_redists() -> Vec<VcRedistInfo> {
    let mut result: Vec<VcRedistInfo> = Vec::new();
    let roots = [
        (r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", KEY_WOW64_64KEY),
        (r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", KEY_WOW64_32KEY),
    ];
    for (root_path, flag) in roots {
        let w = to_wide(root_path);
        let mut hroot: HKEY = std::ptr::null_mut();
        if unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, w.as_ptr(), 0, KEY_READ | flag, &mut hroot) }
            != ERROR_SUCCESS
        {
            continue;
        }
        let mut idx = 0u32;
        loop {
            let mut name_buf = [0u16; 256];
            let mut name_len = name_buf.len() as u32;
            let st = unsafe {
                RegEnumKeyExW(
                    hroot,
                    idx,
                    name_buf.as_mut_ptr(),
                    &mut name_len,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            };
            if st != ERROR_SUCCESS {
                break;
            }
            idx += 1;
            let sub_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            let sub_w = to_wide(&sub_name);
            let mut hsub: HKEY = std::ptr::null_mut();
            if unsafe { RegOpenKeyExW(hroot, sub_w.as_ptr(), 0, KEY_READ | flag, &mut hsub) }
                != ERROR_SUCCESS
            {
                continue;
            }
            let display = read_reg_str(hsub, "DisplayName").map(|(s, _)| s);
            let version = read_reg_str(hsub, "DisplayVersion")
                .map(|(s, _)| s)
                .unwrap_or_else(|| "未知".to_string());
            unsafe {
                RegCloseKey(hsub);
            }
            let Some(dn) = display else {
                continue;
            };
            let lower = dn.to_ascii_lowercase();
            if !lower.contains("visual c++") {
                continue;
            }
            let arch = if lower.contains("x64") {
                "x64"
            } else if lower.contains("arm64") {
                "arm64"
            } else {
                "x86"
            };
            if !result.iter().any(|r| r.display_name == dn) {
                result.push(VcRedistInfo {
                    display_name: dn,
                    version,
                    architecture: arch.to_string(),
                });
            }
        }
        unsafe {
            RegCloseKey(hroot);
        }
    }
    result.sort_by(|a, b| {
        a.architecture
            .cmp(&b.architecture)
            .then_with(|| a.display_name.cmp(&b.display_name))
    });
    result
}

pub fn get_guard_status() -> RuntimeGuardStatus {
    let (state, issue) = load_state();
    let mode = state
        .mode
        .unwrap_or_else(|| if !state.ifeo.is_empty() || !state.acls.is_empty() { 1 } else { 0 });
    let scope = scope_names(mode);
    let mut blocked = 0i32;
    let mut managed = 0i32;
    let mut external = 0i32;
    let mut scope_managed = 0i32;
    let mut scope_blocked = 0i32;
    let mut marker_residue = false;
    let mut legacy_ifeo = Vec::new();

    for &name in IFEO_NAMES {
        let val = read_ifeo(name);
        let has_dbg = val
            .debugger
            .as_deref()
            .map(|s| !s.trim().is_empty())
            .unwrap_or(false);
        if !has_dbg {
            if val.owner.is_some() {
                marker_residue = true;
            }
            continue;
        }
        blocked += 1;
        let in_scope = scope.contains(&name);
        if in_scope {
            scope_blocked += 1;
        }
        let is_guard = (val.debugger_kind == REG_SZ || val.debugger_kind == REG_EXPAND_SZ)
            && val.debugger.as_deref().map(is_guard_debugger).unwrap_or(false);
        if is_guard && !val.foreign_owner {
            managed += 1;
            if in_scope {
                scope_managed += 1;
            }
        } else {
            external += 1;
            if is_guard && val.foreign_owner {
                let mut h = Sha256::new();
                h.update(name.to_ascii_lowercase().as_bytes());
                h.update(val.debugger.as_deref().unwrap_or("").as_bytes());
                let fp: String = h.finalize().iter().map(|b| format!("{b:02X}")).collect();
                legacy_ifeo.push(RuntimeGuardLegacyEntry {
                    name: name.to_string(),
                    fingerprint: fp,
                });
            }
        }
    }

    let total = scope.len() as i32;
    RuntimeGuardStatus {
        installed_redists: enumerate_installed_redists(),
        ifeo_applied: scope_managed == total,
        ifeo_count: blocked,
        ifeo_total: total,
        ifeo_managed_count: managed,
        ifeo_external_count: external,
        mode,
        scope_managed_count: scope_managed,
        scope_blocked_count: scope_blocked,
        legacy_ifeo,
        ifeo_restore_pending: marker_residue,
        ue4_restore_pending: !state.acls.is_empty(),
        can_repair_legacy_ue4_acl: false,
        guard_issue: issue,
        ue4_prereq_found: false,
        ue4_prereq_path: String::new(),
        ue4_prereq_denied: false,
    }
}

pub fn repair_blocker() -> Option<String> {
    let st = get_guard_status();
    if st.ifeo_managed_count > 0 {
        return Some("运行库防护仍在开启，安装器会被拦截。请先关闭防护再修复运行库；尚未卸载任何运行库。".to_string());
    }
    if st.ifeo_count > 0 {
        return Some(format!(
            "有 {} 个运行库安装器被其他程序设置了 IFEO 拦截。请使用「强制清理拦截」后再修复；尚未卸载任何运行库。",
            st.ifeo_count
        ));
    }
    None
}

pub fn build_reconcile_snapshot(status: &RuntimeGuardStatus) -> Value {
    let complete = status.guard_issue.is_empty()
        && status.ifeo_total > 0
        && status.ifeo_managed_count + status.ifeo_external_count == status.ifeo_count;
    let available = status.ifeo_applied
        || status.ifeo_managed_count > 0
        || status.ifeo_restore_pending
        || status.ue4_prereq_denied
        || status.ue4_restore_pending;
    let summary = if !complete {
        "运行库防护状态核对不完整，不能确认已关闭。"
    } else if status.ifeo_applied {
        "运行库防护全部生效，可关闭并复核。"
    } else if available {
        "运行库防护部分生效或有旧残留，可关闭并复核；不是无需恢复。"
    } else if status.ifeo_count > 0 {
        "仍有其他程序的安装器拦截；普通关闭不会强制移除，请在运行库页确认清理。"
    } else {
        "未检测到运行库拦截或待恢复残留。"
    };
    let reason = if available {
        ""
    } else if !complete {
        "状态不完整，请在运行库页重新核对或重试关闭。"
    } else if status.ifeo_count > 0 {
        "仅有外部拦截，需在运行库页明确确认「强制清理拦截」。"
    } else {
        "没有本工具拦截或待恢复残留。"
    };
    let ifeo_state = if status.ifeo_count > 0 {
        format!(
            "IFEO 拦截：本工具 {} 项、外部 {} 项；当前范围 {}/{}",
            status.ifeo_managed_count,
            status.ifeo_external_count,
            status.scope_managed_count,
            status.ifeo_total
        )
    } else if status.ifeo_restore_pending {
        "IFEO 有待处理记录或归属标记残留".to_string()
    } else {
        "未发现 IFEO 拦截".to_string()
    };
    let ue4_state = if status.ue4_prereq_denied {
        "UE4 旧版拒绝执行权限仍存在"
    } else if status.ue4_restore_pending {
        "UE4 权限仍有待处理记录"
    } else {
        "未发现 UE4 旧权限残留"
    };
    let non_cpp_backup = app_data_root().join("non-cpp-runtime").join("journal.json").exists();
    json!({
        "module": "runtime",
        "summary": summary,
        "complete": complete,
        "items": [
            { "id": "ifeo", "kind": "guard", "state": ifeo_state, "hasBackup": false, "detail": status.guard_issue },
            { "id": "ue4", "kind": "guard", "state": ue4_state, "hasBackup": false, "detail": "" },
            { "id": "redist", "kind": "redist", "state": format!("已安装 VC++ 2015-2022 运行库 {} 项", status.installed_redists.len()), "hasBackup": false, "detail": "" }
        ],
        "recoveryScopes": [
            {
                "id": "guard",
                "description": "关闭本工具运行库拦截并处理旧残留，完成后再次核对",
                "available": available,
                "reason": reason,
                "affectedCount": status.ifeo_managed_count + i32::from(status.ifeo_restore_pending),
                "fingerprint": Value::Null
            },
            {
                "id": "non-cpp",
                "description": "恢复非 C++ 运行库修复前文件（不撤销 COM 登记）",
                "available": non_cpp_backup,
                "reason": "",
                "affectedCount": i32::from(non_cpp_backup),
                "fingerprint": Value::Null
            }
        ]
    })
}

pub fn enable_guard() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let (state, _) = load_state();
    let mode = state.mode.unwrap_or(0);
    let marker = format!("{OWNER_PREFIX}{}", uuid::Uuid::new_v4().simple());
    let mut applied = 0usize;
    let mut errors = Vec::new();
    for &name in scope_names(mode) {
        let cur = read_ifeo(name);
        if cur.debugger.is_some() && !cur.debugger.as_deref().map(is_guard_debugger).unwrap_or(false) {
            continue; // Do not overwrite non-guard external debugger
        }
        match write_ifeo_debugger(name, Some(GUARD_DEBUGGER), Some(&marker)) {
            Ok(()) => applied += 1,
            Err(e) => errors.push(e),
        }
    }
    if errors.is_empty() {
        OperationResult::ok(format!("运行库防护已开启：已应用 {applied} 项 IFEO 拦截。"))
    } else {
        OperationResult::fail(format!("运行库防护部分失败：{}", errors.join("；")))
    }
}

pub fn disable_guard() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut removed = 0usize;
    let mut errors = Vec::new();
    for &name in IFEO_NAMES {
        let cur = read_ifeo(name);
        let is_ours = cur.debugger.as_deref().map(is_guard_debugger).unwrap_or(false)
            && !cur.foreign_owner;
        if is_ours || (cur.debugger.is_none() && cur.owner.is_some()) {
            match write_ifeo_debugger(name, None, None) {
                Ok(()) => removed += 1,
                Err(e) => errors.push(e),
            }
        }
    }
    if errors.is_empty() {
        OperationResult::ok(format!("运行库防护已关闭：已清理 {removed} 项本工具拦截。"))
    } else {
        OperationResult::fail(format!("运行库防护关闭部分失败：{}", errors.join("；")))
    }
}

pub fn select_guard_mode(mode: i32) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if mode != 0 && mode != 1 {
        return OperationResult::fail("无效的运行库防护范围。");
    }
    let cur = get_guard_status();
    if cur.ifeo_managed_count > 0 {
        return OperationResult::fail("防护开启中，请先关闭防护再选择防护范围。");
    }
    let (mut state, _) = load_state();
    state.mode = Some(mode);
    match save_state(&state) {
        Ok(()) => OperationResult::ok("防护范围已保存，尚未开启防护。"),
        Err(e) => OperationResult::fail(format!("防护范围保存失败：{e}")),
    }
}

pub fn cleanup_legacy_ifeo(names: &[String]) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut cleaned = 0usize;
    let mut errors = Vec::new();
    for &name in IFEO_NAMES {
        let cur = read_ifeo(name);
        let targeted = names.is_empty() || names.iter().any(|n| n.eq_ignore_ascii_case(name));
        if !targeted {
            continue;
        }
        if cur.debugger.is_some() || cur.owner.is_some() || cur.foreign_owner {
            if cur.foreign_owner {
                let sub = format!(r"{IFEO_ROOT}\{name}");
                let w = to_wide(&sub);
                let mut hkey: HKEY = std::ptr::null_mut();
                if unsafe {
                    RegOpenKeyExW(
                        HKEY_LOCAL_MACHINE,
                        w.as_ptr(),
                        0,
                        KEY_WRITE | KEY_WOW64_64KEY,
                        &mut hkey,
                    )
                } == ERROR_SUCCESS
                {
                    let fw = to_wide(FOREIGN_OWNER_NAME);
                    unsafe {
                        RegDeleteValueW(hkey, fw.as_ptr());
                        RegCloseKey(hkey);
                    }
                }
            }
            match write_ifeo_debugger(name, None, None) {
                Ok(()) => cleaned += 1,
                Err(e) => errors.push(e),
            }
        }
    }
    if errors.is_empty() {
        OperationResult::ok(format!("强制清理完成：已处理 {cleaned} 项安装器拦截。"))
    } else {
        OperationResult::fail(format!("强制清理部分失败：{}", errors.join("；")))
    }
}

pub fn repair_ue4_acl(expected_path: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let p = Path::new(expected_path);
    if !p.is_file() {
        return OperationResult::fail("游戏前置包路径不存在，未修改权限。");
    }
    let out = Command::new("icacls.exe")
        .args([expected_path, "/remove:d", "*S-1-1-0"])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(CREATE_NO_WINDOW)
        .output();
    match out {
        Ok(o) if o.status.success() => OperationResult::ok("已移除 UE4 前置包上的旧版 Everyone 拒绝执行权限。"),
        Ok(o) => OperationResult::fail(format!(
            "修复 UE4 权限失败（退出码 {:?}）。",
            o.status.code()
        )),
        Err(e) => OperationResult::fail(format!("调用 icacls 失败：{e}")),
    }
}
