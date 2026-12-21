use crate::tweaks_bx_defender::{apply_system_tweak, get_backed_up_tweaks};
use crate::win_util::{
    app_assets_root, atomic_write, is_elevated, query_memory, query_service, read_settings_json,
    reg_read_dword, reg_read_multi_sz, reg_read_value_checked, reg_write_multi_sz, run_cmd, run_ps,
    set_service_start_and_state_ex, sha256_upper, to_wide, tweak_backup_from_reg_value,
    tweak_backup_get_strict, tweak_backup_remove, tweak_backup_restore_reg,
    tweak_backup_save_once, tweak_backup_save_state_once, update_settings_json, RegReadValue,
    NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

#[link(name = "kernel32")]
extern "system" {
    fn GetDriveTypeW(lprootpathname: *const u16) -> u32;
    fn GetDiskFreeSpaceExW(
        lpdirectoryname: *const u16,
        lpfreebytesavailabletocaller: *mut u64,
        lptotalnumberofbytes: *mut u64,
        lptotalnumberoffreebytes: *mut u64,
    ) -> i32;
    fn GetVolumeInformationW(
        lprootpathname: *const u16,
        lpvolumenamebuffer: *mut u16,
        nvolumenamesize: u32,
        lpvolumeserialnumber: *mut u32,
        lpmaximumcomponentlength: *mut u32,
        lpfilesystemflags: *mut u32,
        lpfilesystemnamebuffer: *mut u16,
        nfilesystemnamesize: u32,
    ) -> i32;
    fn GetPhysicallyInstalledSystemMemory(total_memory_in_kilobytes: *mut u64) -> i32;
}

const DRIVE_FIXED: u32 = 3;
const MAX_PAGEFILE_MB: i32 = 1_048_576; // 1 TiB sanity cap
const PAGEFILE_FREE_HEADROOM_BYTES: u64 = 2 * 1024 * 1024 * 1024; // Keep at least 2 GiB free

pub const ULTIMATE_TEMPLATE_GUID: &str = "e9a42b02-d5df-448d-aa00-03f14749eb61";
const ULTIMATE_SCHEME_NAME: &str = "卓越性能";
const ULTIMATE_PLACEHOLDER_NAME: &str = "卓越性能（未导入，选择时自动导入）";
const NO_POWER_SAVE_SCHEME_NAME: &str = "无省电释放模式";
const NO_POWER_SAVE_SCHEME_DESC: &str = "针对延迟与性能优化的无省电电源计划（游戏优化工具导入）";
const LEGACY_NO_POWER_SAVE_NAMES: &[&str] = &["Atlas Power Scheme", "无省电极限模式"];

const SUB_PROCESSOR_GUID: &str = "54533251-82be-4824-96c1-47b60b740d00";
const HETERO_POLICY: (&str, &str, i32) = (
    "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5",
    "生效的异类策略",
    4,
);
const HETERO_SCHED: (&str, &str, i32) = (
    "93b8b6dc-0698-4d1c-9ee4-0644e900c85d",
    "异类线程调度策略",
    5,
);
const HETERO_SHORT: (&str, &str, i32) = (
    "bae08b81-2d5e-4688-ad6a-132433566544",
    "异类短线程调度策略",
    5,
);

const MEM_MGMT_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
const PREFETCH_KEY: &str =
    r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
const APP_PRELAUNCH_KEY: &str =
    r"Software\Microsoft\Windows\CurrentVersion\ApplicationPreLaunch";
const POWER_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Power";
const LOW_MEMORY_LIMIT_BYTES: u64 = 16 * 1024 * 1024 * 1024;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PowerSchemeInfo {
    pub guid: String,
    pub name: String,
    pub is_active: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HeteroPolicyInfo {
    pub setting_guid: String,
    pub title: String,
    pub supported: bool,
    pub ac_value: Option<i32>,
    pub dc_value: Option<i32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct IntelPCoreBackup {
    scheme_guid: String,
    policies: Vec<HeteroPolicyInfo>,
}

fn is_guid_token(tok: &str) -> bool {
    let t = tok.trim();
    t.len() == 36
        && t.chars().filter(|&c| c == '-').count() == 4
        && t.chars().all(|c| c == '-' || c.is_ascii_hexdigit())
}

fn extract_guid_from_text(text: &str) -> Option<String> {
    for tok in text.split(|c: char| !(c.is_ascii_hexdigit() || c == '-')) {
        if is_guid_token(tok) {
            return Some(tok.to_ascii_lowercase());
        }
    }
    None
}

fn first_non_empty_line(stdout: &str, stderr: &str) -> String {
    let raw = if stderr.trim().is_empty() {
        stdout
    } else {
        stderr
    };
    raw.lines()
        .map(str::trim)
        .find(|l| !l.is_empty())
        .unwrap_or("")
        .to_string()
}

pub fn get_active_scheme_guid() -> Option<String> {
    let Ok((0, stdout, _)) = run_cmd("powercfg.exe", &["/getactivescheme"]) else {
        return None;
    };
    extract_guid_from_text(&stdout)
}

fn list_installed_power_schemes() -> Result<Vec<PowerSchemeInfo>, String> {
    let active_guid = get_active_scheme_guid().unwrap_or_default();
    let (code, stdout, stderr) = run_cmd("powercfg.exe", &["/list"])?;
    if code != 0 {
        return Err(format!(
            "读取电源计划失败（退出码 {code}）：{}",
            first_non_empty_line(&stdout, &stderr)
        ));
    }
    let mut schemes = Vec::new();
    for line in stdout.lines() {
        let Some(pos) = line.find(':') else {
            continue;
        };
        let rest = line[pos + 1..].trim();
        let Some(raw_guid) = rest.split_whitespace().next() else {
            continue;
        };
        if !is_guid_token(raw_guid) {
            continue;
        }
        let guid = raw_guid.to_ascii_lowercase();
        let is_active = if !active_guid.is_empty() {
            guid.eq_ignore_ascii_case(&active_guid)
        } else {
            rest.ends_with('*')
        };
        let name = if let (Some(l), Some(r)) = (rest.find('('), rest.rfind(')')) {
            if r > l {
                rest[l + 1..r].trim().to_string()
            } else {
                guid.clone()
            }
        } else {
            guid.clone()
        };
        schemes.push(PowerSchemeInfo {
            guid,
            name,
            is_active,
        });
    }
    Ok(schemes)
}

pub fn get_power_schemes() -> Vec<PowerSchemeInfo> {
    let Ok(mut schemes) = list_installed_power_schemes() else {
        return Vec::new();
    };
    if !schemes.is_empty()
        && !schemes.iter().any(|s| {
            s.name == ULTIMATE_SCHEME_NAME || s.name.eq_ignore_ascii_case("Ultimate Performance")
        })
    {
        schemes.push(PowerSchemeInfo {
            guid: ULTIMATE_TEMPLATE_GUID.to_string(),
            name: ULTIMATE_PLACEHOLDER_NAME.to_string(),
            is_active: false,
        });
    }
    schemes
}

fn read_cached_setting_str(key: &str) -> String {
    read_settings_json()
        .ok()
        .and_then(|v| v.get(key).and_then(Value::as_str).map(String::from))
        .unwrap_or_default()
        .trim()
        .to_string()
}

fn write_cached_setting_str(key: &str, value: &str) {
    let _ = update_settings_json(|map| {
        map.insert(key.to_string(), Value::String(value.to_string()));
    });
}

fn ensure_ultimate_scheme() -> Result<String, String> {
    let schemes = list_installed_power_schemes()?;
    if schemes.is_empty() {
        return Err("powercfg 未返回可识别的电源计划列表，已停止导入以避免生成重复计划。".to_string());
    }

    let cached = read_cached_setting_str("UltimatePowerSchemeGuid");
    if !cached.is_empty() {
        if let Some(found) = schemes
            .iter()
            .find(|s| s.guid.eq_ignore_ascii_case(&cached))
        {
            return Ok(found.guid.clone());
        }
        write_cached_setting_str("UltimatePowerSchemeGuid", "");
    }

    if let Some(adopted) = schemes.iter().find(|s| {
        s.name == ULTIMATE_SCHEME_NAME || s.name.eq_ignore_ascii_case("Ultimate Performance")
    }) {
        write_cached_setting_str("UltimatePowerSchemeGuid", &adopted.guid);
        return Ok(adopted.guid.clone());
    }

    let (code, stdout, stderr) =
        run_cmd("powercfg.exe", &["-duplicatescheme", ULTIMATE_TEMPLATE_GUID])?;
    if code != 0 {
        return Err(format!(
            "导入卓越性能计划失败（退出码 {code}）：{}",
            first_non_empty_line(&stdout, &stderr)
        ));
    }
    let Some(new_guid) = extract_guid_from_text(&stdout) else {
        return Err("导入卓越性能计划失败（未从 powercfg 输出解析到新 GUID）。".to_string());
    };
    write_cached_setting_str("UltimatePowerSchemeGuid", &new_guid);
    Ok(new_guid)
}

pub fn set_power_scheme(guid: &str) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let target = guid.trim();
    if target.is_empty() {
        return OperationResult::fail("缺少 schemeGuid。");
    }
    let actual_guid = if target.eq_ignore_ascii_case(ULTIMATE_TEMPLATE_GUID) {
        match ensure_ultimate_scheme() {
            Ok(g) => g,
            Err(e) => return OperationResult::fail(e),
        }
    } else {
        target.to_ascii_lowercase()
    };

    match run_cmd("powercfg.exe", &["/setactive", &actual_guid]) {
        Ok((0, _, _)) => {
            let after = get_active_scheme_guid().unwrap_or_default();
            if after.is_empty() {
                return OperationResult::fail(
                    "切换电源计划后无法确认活动计划 GUID，未认定为成功。",
                );
            }
            if !after.eq_ignore_ascii_case(&actual_guid) {
                return OperationResult::fail(format!(
                    "切换电源计划后活动计划不一致：目标 {actual_guid}，实际 {after}。"
                ));
            }
            let display_name = list_installed_power_schemes()
                .ok()
                .and_then(|list| {
                    list.into_iter()
                        .find(|s| s.guid.eq_ignore_ascii_case(&actual_guid))
                        .map(|s| s.name)
                })
                .unwrap_or_else(|| actual_guid.clone());
            OperationResult::ok(format!("已切换电源计划为「{display_name}」（立即生效）。"))
        }
        Ok((c, stdout, err)) => OperationResult::fail(format!(
            "切换电源计划失败（退出码 {c}）：{}",
            first_non_empty_line(&stdout, &err)
        )),
        Err(e) => OperationResult::fail(e),
    }
}

fn is_legacy_no_power_save_name(name: &str) -> bool {
    LEGACY_NO_POWER_SAVE_NAMES.iter().any(|&n| name == n)
}

fn rename_no_power_save_scheme(guid: &str) -> bool {
    matches!(
        run_cmd(
            "powercfg.exe",
            &[
                "/changename",
                guid,
                NO_POWER_SAVE_SCHEME_NAME,
                NO_POWER_SAVE_SCHEME_DESC,
            ],
        ),
        Ok((0, _, _))
    )
}

pub fn import_no_power_save_scheme() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let schemes = match list_installed_power_schemes() {
        Ok(s) if !s.is_empty() => s,
        Ok(_) => {
            return OperationResult::fail(
                "powercfg 未返回可识别的电源计划列表，已停止导入以避免生成重复计划。",
            );
        }
        Err(e) => return OperationResult::fail(e),
    };

    let mut cached_guid = read_cached_setting_str("AtlasPowerSchemeGuid");
    if !cached_guid.is_empty()
        && !schemes
            .iter()
            .any(|s| s.guid.eq_ignore_ascii_case(&cached_guid))
    {
        write_cached_setting_str("AtlasPowerSchemeGuid", "");
        cached_guid.clear();
    }

    let mut rename_failures = 0usize;
    for s in &schemes {
        if is_legacy_no_power_save_name(&s.name) && !rename_no_power_save_scheme(&s.guid) {
            rename_failures += 1;
        }
    }

    let existing = (!cached_guid.is_empty())
        .then(|| {
            schemes
                .iter()
                .find(|s| s.guid.eq_ignore_ascii_case(&cached_guid))
        })
        .flatten()
        .or_else(|| {
            schemes.iter().find(|s| {
                s.name == NO_POWER_SAVE_SCHEME_NAME || is_legacy_no_power_save_name(&s.name)
            })
        });

    if let Some(found) = existing {
        if let Err(e) = update_settings_json(|map| {
            map.insert(
                "AtlasPowerSchemeGuid".to_string(),
                Value::String(found.guid.clone()),
            );
        }) {
            return OperationResult::fail(format!("记录无省电电源计划 GUID 失败：{e}"));
        }
        return if rename_failures == 0 {
            OperationResult::ok(format!(
                "无省电电源计划已存在（{}），无需重复导入。",
                found.guid
            ))
        } else {
            OperationResult::ok(format!(
                "无省电电源计划已存在（{}），但有 {rename_failures} 份旧名称计划改名失败，可再次点击修正。",
                found.guid
            ))
        };
    }

    let pow = app_assets_root().join("NoPowerSave-Scheme.pow");
    if !pow.is_file() {
        return OperationResult::fail(
            "未找到内置电源计划文件（Assets\\NoPowerSave-Scheme.pow），请重新部署程序。",
        );
    }

    let new_guid = uuid::Uuid::new_v4().hyphenated().to_string();
    let pow_str = pow.to_string_lossy().to_string();
    let (code, stdout, stderr) = match run_cmd("powercfg.exe", &["/import", &pow_str, &new_guid]) {
        Ok(r) => r,
        Err(e) => return OperationResult::fail(e),
    };
    let verify_ok = matches!(run_cmd("powercfg.exe", &["/query", &new_guid]), Ok((0, _, _)));
    if !verify_ok {
        return if code == 0 {
            OperationResult::fail(format!(
                "导入命令已完成，但无法查询计划 {new_guid}；请先在电源选项中核对，不要重复点击导入。"
            ))
        } else {
            OperationResult::fail(format!(
                "导入无省电电源计划失败（退出码 {code}）：{}",
                first_non_empty_line(&stdout, &stderr)
            ))
        };
    }

    if let Err(e) = update_settings_json(|map| {
        map.insert(
            "AtlasPowerSchemeGuid".to_string(),
            Value::String(new_guid.clone()),
        );
    }) {
        return OperationResult::fail(format!(
            "电源计划已导入（GUID {new_guid}），但写入设置缓存失败：{e}"
        ));
    }

    let renamed = rename_no_power_save_scheme(&new_guid);
    if renamed {
        OperationResult::ok(format!(
            "「{NO_POWER_SAVE_SCHEME_NAME}」电源计划已导入（GUID {new_guid}）。可在电源选项中查看，或一键切换启用。"
        ))
    } else {
        OperationResult::ok(format!(
            "电源计划已导入（GUID {new_guid}），但显示名暂未改成功——可在实验室点击「修正计划名称」重试。"
        ))
    }
}

pub fn ensure_no_power_save_name() -> OperationResult {
    let Ok(schemes) = list_installed_power_schemes() else {
        return OperationResult::ok("");
    };
    let mut stale_first: Option<String> = None;
    let mut renamed_any = false;
    for s in &schemes {
        if is_legacy_no_power_save_name(&s.name) {
            if stale_first.is_none() {
                stale_first = Some(s.guid.clone());
            }
            if rename_no_power_save_scheme(&s.guid) {
                renamed_any = true;
            }
        }
    }
    let cached = read_cached_setting_str("AtlasPowerSchemeGuid");
    if cached.is_empty()
        || !schemes
            .iter()
            .any(|s| s.guid.eq_ignore_ascii_case(&cached))
    {
        let adopted = schemes
            .iter()
            .find(|s| s.name == NO_POWER_SAVE_SCHEME_NAME)
            .map(|s| s.guid.clone())
            .or(stale_first);
        if let Some(guid) = adopted {
            write_cached_setting_str("AtlasPowerSchemeGuid", &guid);
        }
    }
    if renamed_any {
        OperationResult::ok("已将旧计划名称迁移为「无省电释放模式」。")
    } else {
        OperationResult::ok("")
    }
}

pub fn is_hibernate_enabled() -> bool {
    if let Ok((0, stdout, _)) = run_cmd("powercfg.exe", &["/a"]) {
        if !stdout.trim().is_empty() {
            let lower = stdout.to_ascii_lowercase();
            let cut = ["此系统上没有以下睡眠状态", "没有以下睡眠状态", "not available"]
                .iter()
                .filter_map(|needle| lower.find(&needle.to_ascii_lowercase()))
                .min()
                .unwrap_or(stdout.len());
            let available = &stdout[..cut];
            let unavailable = &stdout[cut..];
            let unavail_low = unavailable.to_ascii_lowercase();
            if unavailable.contains("休眠未启用")
                || unavail_low.contains("has not been enabled")
                || stdout.contains("休眠不可用")
                || lower.contains("hibernation unavailable")
            {
                return false;
            }
            let avail_low = available.to_ascii_lowercase();
            return available.contains("休眠")
                || avail_low.contains("hibernate")
                || avail_low.contains("hibernation");
        }
    }
    reg_read_dword(HKEY_LOCAL_MACHINE, POWER_KEY, "HibernateEnabled").unwrap_or(0) != 0
}

pub fn set_hibernate(enable: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let arg = if enable { "on" } else { "off" };
    match run_cmd("powercfg.exe", &["/hibernate", arg]) {
        Ok((0, _, _)) => OperationResult::ok(if enable { "休眠已开启。" } else { "休眠已关闭。" }),
        Ok((c, stdout, err)) => OperationResult::fail(format!(
            "设置休眠失败（退出码 {c}）：{}",
            first_non_empty_line(&stdout, &err)
        )),
        Err(e) => OperationResult::fail(e),
    }
}

fn parse_ac_dc_from_powercfg(output: &str) -> (Option<i32>, Option<i32>) {
    let mut ac = None;
    let mut dc = None;
    for line in output.lines() {
        let lower = line.to_ascii_lowercase();
        if let Some(hex_pos) = lower.rfind("0x") {
            let tail = &lower[hex_pos + 2..];
            let hex: String = tail
                .chars()
                .take_while(|c| c.is_ascii_hexdigit())
                .collect();
            if !hex.is_empty() {
                if let Ok(val) = i32::from_str_radix(&hex, 16) {
                    if lower.contains("ac power setting index")
                        || line.contains("当前交流电源设置索引")
                        || lower.contains(" ac ")
                        || line.contains("交流")
                    {
                        ac = Some(val);
                    } else if lower.contains("dc power setting index")
                        || line.contains("当前直流电源设置索引")
                        || lower.contains(" dc ")
                        || line.contains("直流")
                    {
                        dc = Some(val);
                    }
                }
            }
        }
    }
    (ac, dc)
}

fn get_hetero_policies_for_scheme(scheme_guid: &str) -> Vec<HeteroPolicyInfo> {
    let mut out = Vec::new();
    for (guid, title, _) in [HETERO_POLICY, HETERO_SCHED, HETERO_SHORT] {
        // Use `/qh` (query including hidden settings); `/q` omits hidden hetero processor settings.
        match run_cmd(
            "powercfg.exe",
            &["/qh", scheme_guid, SUB_PROCESSOR_GUID, guid],
        ) {
            Ok((0, stdout, _)) => {
                let (ac, dc) = parse_ac_dc_from_powercfg(&stdout);
                out.push(HeteroPolicyInfo {
                    setting_guid: guid.to_string(),
                    title: title.to_string(),
                    supported: ac.is_some() || dc.is_some(),
                    ac_value: ac,
                    dc_value: dc,
                });
            }
            _ => out.push(HeteroPolicyInfo {
                setting_guid: guid.to_string(),
                title: title.to_string(),
                supported: false,
                ac_value: None,
                dc_value: None,
            }),
        }
    }
    out
}

pub fn get_hetero_policies() -> Vec<HeteroPolicyInfo> {
    get_hetero_policies_for_scheme("SCHEME_CURRENT")
}

fn hetero_setting_meta(setting_guid: &str) -> Option<(&'static str, i32)> {
    for (guid, title, max_val) in [HETERO_POLICY, HETERO_SCHED, HETERO_SHORT] {
        if setting_guid.eq_ignore_ascii_case(guid) {
            return Some((title, max_val));
        }
    }
    None
}

fn set_hetero_policy_values_for_scheme(
    scheme_guid: &str,
    setting_guid: &str,
    ac: i32,
    dc: i32,
    activate_if_current: bool,
) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let Some((title, max_val)) = hetero_setting_meta(setting_guid) else {
        return OperationResult::fail("未知的异类调度策略设置。");
    };
    if ac < 0 || dc < 0 || ac > max_val || dc > max_val {
        return OperationResult::fail("异类调度策略值超出可用范围。");
    }
    let ac_s = ac.to_string();
    let dc_s = dc.to_string();
    match run_cmd(
        "powercfg.exe",
        &[
            "/setacvalueindex",
            scheme_guid,
            SUB_PROCESSOR_GUID,
            setting_guid,
            &ac_s,
        ],
    ) {
        Ok((0, _, _)) => {}
        Ok((c, stdout, err)) => {
            return OperationResult::fail(format!(
                "设置「{title}」交流值失败（退出码 {c}）：{}",
                first_non_empty_line(&stdout, &err)
            ));
        }
        Err(e) => return OperationResult::fail(e),
    }
    match run_cmd(
        "powercfg.exe",
        &[
            "/setdcvalueindex",
            scheme_guid,
            SUB_PROCESSOR_GUID,
            setting_guid,
            &dc_s,
        ],
    ) {
        Ok((0, _, _)) => {}
        Ok((c, stdout, err)) => {
            return OperationResult::fail(format!(
                "设置「{title}」直流值失败（退出码 {c}）：{}",
                first_non_empty_line(&stdout, &err)
            ));
        }
        Err(e) => return OperationResult::fail(e),
    }

    let should_activate = if scheme_guid.eq_ignore_ascii_case("SCHEME_CURRENT") {
        true
    } else if activate_if_current {
        get_active_scheme_guid()
            .map(|cur| cur.eq_ignore_ascii_case(scheme_guid))
            .unwrap_or(false)
    } else {
        false
    };
    if should_activate {
        match run_cmd("powercfg.exe", &["/setactive", scheme_guid]) {
            Ok((0, _, _)) => {}
            Ok((c, stdout, err)) => {
                return OperationResult::fail(format!(
                    "激活电源计划失败（退出码 {c}）：{}",
                    first_non_empty_line(&stdout, &err)
                ));
            }
            Err(e) => return OperationResult::fail(e),
        }
    }
    OperationResult::ok(if ac == dc {
        format!("「{title}」已设置为 {ac}（交流/直流同时生效）。")
    } else {
        format!("「{title}」已设置为 交流 {ac} / 直流 {dc}。")
    })
}

pub fn set_hetero_policy_values(setting_guid: &str, ac: i32, dc: i32) -> OperationResult {
    set_hetero_policy_values_for_scheme("SCHEME_CURRENT", setting_guid, ac, dc, true)
}

pub fn has_intel_pcore_backup() -> bool {
    app_data_root().join("intel_pcore_backup.json").is_file()
}

pub fn prefer_intel_pcores() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let Some(active_guid) = get_active_scheme_guid() else {
        return OperationResult::fail("无法确认当前活动电源计划 GUID，未修改异类调度策略。");
    };
    let before = get_hetero_policies_for_scheme(&active_guid);
    if before.len() != 3
        || before
            .iter()
            .any(|p| !p.supported || p.ac_value.is_none() || p.dc_value.is_none())
    {
        return OperationResult::fail(
            "当前电源计划无法完整读取三项异类调度策略原值，未写入备份或修改策略。",
        );
    }
    let bak_path = app_data_root().join("intel_pcore_backup.json");
    if bak_path.try_exists().unwrap_or(true) {
        let prior = std::fs::read_to_string(&bak_path).ok().and_then(|raw|
            serde_json::from_str::<IntelPCoreBackup>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)).ok());
        if !prior.is_some_and(|b| b.scheme_guid.eq_ignore_ascii_case(&active_guid)
            && b.policies.len() == 3 && before.iter().all(|p| b.policies.iter().any(|saved|
                saved.setting_guid.eq_ignore_ascii_case(&p.setting_guid) && saved.ac_value.is_some() && saved.dc_value.is_some()))) {
            return OperationResult::fail("已有其他方案或未核实的 P 核记录，请先核对恢复，未修改当前方案。");
        }
    } else {
        let backup = IntelPCoreBackup {
            scheme_guid: active_guid.clone(),
            policies: before.clone(),
        };
        let json_txt = match serde_json::to_string_pretty(&backup) {
            Ok(t) => t,
            Err(e) => return OperationResult::fail(format!("序列化 Intel P 核备份失败：{e}")),
        };
        if let Err(e) = atomic_write(&bak_path, &json_txt) {
            return OperationResult::fail(format!("保存 Intel P 核备份失败，未修改策略：{e}"));
        }
    }
    let mut attempted = Vec::new();
    for (guid, val) in [
        (HETERO_POLICY.0, 0),
        (HETERO_SCHED.0, 2),
        (HETERO_SHORT.0, 2),
    ] {
        let r = set_hetero_policy_values_for_scheme(&active_guid, guid, val, val, true);
        attempted.push(guid);
        if !r.success {
            let mut rollback = true;
            for key in attempted.into_iter().rev() {
                if let Some(p) = before.iter().find(|p| p.setting_guid.eq_ignore_ascii_case(key)) {
                    rollback &= set_hetero_policy_values_for_scheme(&active_guid, key,
                        p.ac_value.unwrap(), p.dc_value.unwrap(), true).success;
                } else { rollback = false; }
            }
            let mut failed = r;
            failed.is_partial = !rollback;
            failed.outcome_unknown |= !rollback;
            failed.message.push_str(if rollback { " 已回写本次修改前的值，保留原始备份。" } else { " 回滚未完成，保留备份待核对。" });
            return failed;
        }
    }
    OperationResult::ok("已将当前电源计划的三项异类策略设为 Intel P 核优先（0/2/2）。")
}

pub fn restore_intel_pcores() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let bak_path = app_data_root().join("intel_pcore_backup.json");
    let raw = match std::fs::read_to_string(&bak_path) {
        Ok(r) => r,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            return OperationResult::ok("无待恢复的 Intel P 核策略备份。");
        }
        Err(e) => return OperationResult::fail(format!("读取 Intel P 核策略备份失败：{e}")),
    };

    let trimmed = delta_v1_backend_sdk::strip_utf8_bom_str(&raw);
    let (target_scheme, items) = if let Ok(v2) = serde_json::from_str::<IntelPCoreBackup>(trimmed) {
        let target = if is_guid_token(&v2.scheme_guid) {
            v2.scheme_guid.to_ascii_lowercase()
        } else {
            return OperationResult::fail("Intel P 核策略备份中的电源计划 GUID 无效，已保留备份。");
        };
        (target, v2.policies)
    } else if let Ok(legacy) = serde_json::from_str::<Vec<HeteroPolicyInfo>>(trimmed) {
        ("SCHEME_CURRENT".to_string(), legacy)
    } else {
        return OperationResult::fail("Intel P 核策略备份格式无法解析，已保留备份。");
    };

    if target_scheme != "SCHEME_CURRENT" {
        let exists = list_installed_power_schemes()
            .ok()
            .map(|list| list.iter().any(|s| s.guid.eq_ignore_ascii_case(&target_scheme)))
            .unwrap_or(false);
        if !exists {
            return OperationResult::fail(format!(
                "原备份对应的电源计划 {target_scheme} 已不存在，未修改其他电源计划，备份已保留。"
            ));
        }
    }

    let mut restored_count = 0usize;
    for p in items {
        let (Some(ac), Some(dc)) = (p.ac_value, p.dc_value) else {
            return OperationResult::fail(format!(
                "备份项「{}」缺少完整的交流/直流原值，已停止恢复并保留备份。",
                p.title
            ));
        };
        let r = set_hetero_policy_values_for_scheme(&target_scheme, &p.setting_guid, ac, dc, true);
        if !r.success {
            return r;
        }
        restored_count += 1;
    }
    if restored_count == 0 {
        return OperationResult::fail("Intel P 核策略备份不含可恢复条目，未删除备份。");
    }
    let _ = std::fs::remove_file(&bak_path);
    OperationResult::ok("已按备份还原 Intel P 核优先前的异类调度策略。")
}

// ---------------- Pagefile ----------------

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PagefileInfo {
    pub automatic_managed: bool,
    pub has_pagefile: bool,
    pub raw_entries: Vec<String>,
    pub summary: String,
}

fn legacy_pagefile_backup_path() -> std::path::PathBuf {
    app_data_root().join("pagefile_backup.json")
}

pub fn has_pagefile_backup() -> bool {
    tweak_backup_get_strict("HKLM", MEM_MGMT_KEY, "PagingFiles")
        .ok()
        .flatten()
        .is_some()
        || legacy_pagefile_backup_path().is_file()
}

pub fn get_pagefile_info() -> PagefileInfo {
    let entries = reg_read_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles")
        .unwrap_or_default();
    let auto_managed = entries
        .iter()
        .any(|e| e.trim().starts_with("?:\\pagefile.sys"));
    let has_pf = !entries.is_empty();
    let summary = if auto_managed {
        "系统自动管理所有驱动器的分页文件大小".to_string()
    } else if entries.is_empty() {
        "未配置虚拟内存（页面文件已关闭）".to_string()
    } else {
        format!("自定义虚拟内存：{}", entries.join("；"))
    };
    PagefileInfo {
        automatic_managed: auto_managed,
        has_pagefile: has_pf,
        raw_entries: entries,
        summary,
    }
}

fn ensure_pagefile_backup() -> Result<(), String> {
    if tweak_backup_get_strict("HKLM", MEM_MGMT_KEY, "PagingFiles")?.is_some() {
        return Ok(());
    }
    let val = reg_read_value_checked(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles")?;
    match &val {
        RegReadValue::MultiSz(_) | RegReadValue::Missing => {}
        _ => return Err("当前分页文件登记不是多字符串，未修改。".to_string()),
    }
    let entry = tweak_backup_from_reg_value("HKLM", MEM_MGMT_KEY, "PagingFiles", &val)?;
    tweak_backup_save_once(entry)?;
    Ok(())
}

fn validate_pagefile_drive(drv: char, max_mb: i32) -> Result<(), String> {
    let root = format!("{drv}:\\");
    let root_w = to_wide(&root);
    let dtype = unsafe { GetDriveTypeW(root_w.as_ptr()) };
    if dtype != DRIVE_FIXED {
        return Err(format!(
            "目标盘 {drv}: 不是本地固定磁盘（类型={dtype}），拒绝设置虚拟内存。"
        ));
    }
    let mut fs_buf = [0u16; 64];
    let ok_vol = unsafe {
        GetVolumeInformationW(
            root_w.as_ptr(),
            std::ptr::null_mut(),
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            fs_buf.as_mut_ptr(),
            fs_buf.len() as u32,
        )
    };
    if ok_vol == 0 {
        return Err(format!("无法读取目标盘 {drv}: 的卷信息，拒绝设置虚拟内存。"));
    }
    let end = fs_buf.iter().position(|&c| c == 0).unwrap_or(fs_buf.len());
    let fs_name = String::from_utf16_lossy(&fs_buf[..end]);
    if !fs_name.eq_ignore_ascii_case("NTFS") {
        return Err(format!(
            "目标盘 {drv}: 文件系统为 {fs_name}（仅支持 NTFS 分区设置大虚拟内存）。"
        ));
    }
    let mut free_avail = 0u64;
    let mut total_bytes = 0u64;
    let mut total_free = 0u64;
    if unsafe {
        GetDiskFreeSpaceExW(
            root_w.as_ptr(),
            &mut free_avail,
            &mut total_bytes,
            &mut total_free,
        )
    } == 0
    {
        return Err(format!(
            "无法读取目标盘 {drv}: 剩余空间，拒绝设置虚拟内存。"
        ));
    }
    let existing_pf = std::fs::metadata(format!("{drv}:\\pagefile.sys"))
        .map(|m| m.len())
        .unwrap_or(0);
    let effective_free = free_avail.saturating_add(existing_pf);
    let required = (max_mb as u64)
        .saturating_mul(1024 * 1024)
        .saturating_add(PAGEFILE_FREE_HEADROOM_BYTES);
    if effective_free < required {
        let avail_gb = (effective_free as f64) / (1024.0 * 1024.0 * 1024.0);
        let need_gb = (required as f64) / (1024.0 * 1024.0 * 1024.0);
        return Err(format!(
            "目标盘 {drv}: 可用空间不足（当前约 {avail_gb:.1} GB，设置 {max_mb} MB 并保留 2 GB 余量至少需要 {need_gb:.1} GB）。"
        ));
    }
    Ok(())
}

pub fn set_custom_pagefile(min_mb: i32, max_mb: i32, drive: char) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let drv = drive.to_ascii_uppercase();
    if !drv.is_ascii_alphabetic() {
        return OperationResult::fail("driveLetter 必须是单个盘符。");
    }
    if min_mb < 16384 || max_mb < min_mb || max_mb > MAX_PAGEFILE_MB {
        return OperationResult::fail(format!(
            "虚拟内存最小与最大均须在 16384–{MAX_PAGEFILE_MB} MB 之间，且最大不得小于最小。"
        ));
    }
    if let Err(e) = validate_pagefile_drive(drv, max_mb) {
        return OperationResult::fail(e);
    }
    if let Err(e) = ensure_pagefile_backup() {
        return OperationResult::fail(format!("写入虚拟内存前备份失败：{e}"));
    }
    let entry = format!("{drv}:\\pagefile.sys {min_mb} {max_mb}");
    if let Err(e) = reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &[entry]) {
        return OperationResult::fail(e);
    }
    OperationResult::ok_reboot(format!(
        "已将 {drv}: 盘虚拟内存设为 {min_mb}–{max_mb} MB，重启电脑后生效。"
    ))
}

pub fn restore_pagefile_auto() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if let Err(e) = ensure_pagefile_backup() {
        return OperationResult::fail(format!("切换托管前备份失败：{e}"));
    }
    let auto_entry = r"?:\pagefile.sys".to_string();
    if let Err(e) =
        reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &[auto_entry])
    {
        return OperationResult::fail(e);
    }
    OperationResult::ok_reboot("已恢复系统自动管理虚拟内存，重启电脑后生效。")
}

pub fn restore_pagefile_original() -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    match tweak_backup_get_strict("HKLM", MEM_MGMT_KEY, "PagingFiles") {
        Ok(Some(entry)) => {
            if entry.value_kind != "None" && entry.value_kind != "MultiString" {
                return OperationResult::fail("虚拟内存备份类型不正确，未修改当前配置。");
            }
            if let Err(e) = tweak_backup_restore_reg(&entry) {
                return OperationResult::fail(format!("恢复虚拟内存原配置失败：{e}"));
            }
            let _ = tweak_backup_remove("HKLM", MEM_MGMT_KEY, "PagingFiles");
            let legacy = legacy_pagefile_backup_path();
            if legacy.is_file() {
                let _ = std::fs::remove_file(&legacy);
            }
            return OperationResult::ok_reboot("已恢复修改前的虚拟内存配置，重启电脑后生效。");
        }
        Ok(None) => {}
        Err(e) => {
            return OperationResult::fail(format!("读取 backups.json 中的虚拟内存备份失败：{e}"));
        }
    }

    // Legacy fallback: pagefile_backup.json
    let bak = legacy_pagefile_backup_path();
    let Ok(raw) = std::fs::read_to_string(&bak) else {
        return OperationResult::fail("没有虚拟内存原配置备份。");
    };
    let Ok(v) = serde_json::from_str::<Value>(delta_v1_backend_sdk::strip_utf8_bom_str(&raw)) else {
        return OperationResult::fail("虚拟内存备份文件损坏，已保留原文件。");
    };
    let Some(entries) = v
        .get("RawEntries")
        .or_else(|| v.get("rawEntries"))
        .and_then(Value::as_array)
        .map(|a| a.iter().filter_map(Value::as_str).map(String::from).collect::<Vec<_>>())
    else {
        return OperationResult::fail("旧版虚拟内存备份缺少 RawEntries，已保留原文件。");
    };
    if let Err(e) = reg_write_multi_sz(HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "PagingFiles", &entries) {
        return OperationResult::fail(e);
    }
    let _ = std::fs::remove_file(&bak);
    OperationResult::ok_reboot("已按原备份恢复虚拟内存配置，重启电脑后生效。")
}

// ---------------- Low Memory Apply ----------------

fn installed_memory_bytes() -> Option<u64> {
    let mut kb = 0u64;
    if unsafe { GetPhysicallyInstalledSystemMemory(&mut kb) } != 0 && kb > 0 {
        if let Some(bytes) = kb.checked_mul(1024) {
            return Some(bytes);
        }
    }
    query_memory().map(|m| m.total_phys).filter(|&b| b > 0)
}

struct LowMemorySnapshot {
    total_bytes: Option<u64>,
    sysmain_start: Option<i32>,
    sysmain_running: Option<bool>,
    compression_enabled: Option<bool>,
    combining_enabled: Option<bool>,
    prefetch_disabled: Option<bool>,
    error: String,
}

impl LowMemorySnapshot {
    fn is_low_capacity(&self) -> bool {
        self.total_bytes
            .is_some_and(|b| b > 0 && b <= LOW_MEMORY_LIMIT_BYTES)
    }

    fn complete(&self) -> bool {
        self.total_bytes.is_some_and(|b| b > 0)
            && (!self.is_low_capacity()
                || (self.error.is_empty()
                    && matches!(self.sysmain_start, Some(2 | 3 | 4))
                    && self.sysmain_running.is_some()
                    && self.compression_enabled.is_some()
                    && self.combining_enabled.is_some()
                    && self.prefetch_disabled.is_some()))
    }

    fn can_check_target(&self, action: i64) -> bool {
        self.complete()
            || (action == 0
                && matches!(self.sysmain_start, Some(2 | 3 | 4))
                && self.sysmain_running.is_some())
            || (action == 3 && self.prefetch_disabled.is_some())
    }

    fn needs(&self, action: i64) -> Option<bool> {
        match action {
            0 => {
                if self.sysmain_start == Some(4) || self.sysmain_running == Some(false) {
                    Some(true)
                } else if matches!(self.sysmain_start, Some(2 | 3))
                    && self.sysmain_running == Some(true)
                {
                    Some(false)
                } else {
                    None
                }
            }
            1 => self.compression_enabled.map(|v| !v),
            2 => self.combining_enabled.map(|v| !v),
            3 => self.prefetch_disabled.map(|v| !v),
            _ => None,
        }
    }

    /// Exact match to C# `LowMemoryStatus.Fingerprint`.
    fn fingerprint(&self) -> String {
        fn fmt_opt_u64(v: Option<u64>) -> String {
            v.map(|x| x.to_string()).unwrap_or_default()
        }
        fn fmt_opt_i32(v: Option<i32>) -> String {
            v.map(|x| x.to_string()).unwrap_or_default()
        }
        fn fmt_opt_bool(v: Option<bool>) -> &'static str {
            match v {
                Some(true) => "True",
                Some(false) => "False",
                None => "",
            }
        }
        let raw = format!(
            "{}|{}|{}|{}|{}|{}|{}",
            fmt_opt_u64(self.total_bytes),
            fmt_opt_i32(self.sysmain_start),
            fmt_opt_bool(self.sysmain_running),
            fmt_opt_bool(self.compression_enabled),
            fmt_opt_bool(self.combining_enabled),
            fmt_opt_bool(self.prefetch_disabled),
            self.error
        );
        sha256_upper(raw.as_bytes())
    }
}

fn query_mm_agent_triad() -> (Option<bool>, Option<bool>, Option<bool>) {
    let cmd = "$m = Get-MMAgent -ErrorAction Stop; [int]$m.MemoryCompression; [int]$m.PageCombining; if ($m.ApplicationPreLaunch -is [bool]) { [int]$m.ApplicationPreLaunch } else { 'UNKNOWN' }";
    let Ok((0, out, _)) = run_ps(cmd) else {
        return (None, None, None);
    };
    let lines: Vec<&str> = out.lines().map(str::trim).filter(|l| !l.is_empty()).collect();
    let parse_bit = |i: usize| -> Option<bool> {
        match lines.get(i).copied() {
            Some("0") => Some(false),
            Some("1") => Some(true),
            _ => None,
        }
    };
    (parse_bit(0), parse_bit(1), parse_bit(2))
}

fn eval_prefetch_disabled(prelaunch_on: Option<bool>) -> (Option<bool>, Option<String>) {
    let targets = [
        (HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "EnableApplicationLaunchPrefetching"),
        (HKEY_LOCAL_MACHINE, MEM_MGMT_KEY, "EnableOperationAPI"),
        (HKEY_LOCAL_MACHINE, PREFETCH_KEY, "EnablePrefetcher"),
        (HKEY_CURRENT_USER, APP_PRELAUNCH_KEY, "Enabled"),
    ];
    let mut vals = Vec::with_capacity(4);
    for (hive, path, name) in targets {
        match reg_read_value_checked(hive, path, name) {
            Ok(RegReadValue::Missing) => vals.push(None),
            Ok(RegReadValue::Dword(v)) => vals.push(Some(v as i32)),
            Ok(_) => {
                return (
                    None,
                    Some(format!("预读取状态无法确认：{name} 不是 DWORD，未按默认值处理。")),
                );
            }
            Err(e) => return (None, Some(format!("预读取状态无法确认：{e}"))),
        }
    }
    let any_not_zero = vals.iter().any(|v| *v != Some(0));
    if any_not_zero || prelaunch_on == Some(true) {
        (Some(false), None)
    } else if prelaunch_on == Some(false) {
        (Some(true), None)
    } else {
        (
            None,
            Some("状态无法确认（ApplicationPreLaunch 状态无法确认）".to_string()),
        )
    }
}

fn read_low_memory_snapshot() -> LowMemorySnapshot {
    let total_bytes = installed_memory_bytes();
    let Some(total) = total_bytes else {
        return LowMemorySnapshot {
            total_bytes: None,
            sysmain_start: None,
            sysmain_running: None,
            compression_enabled: None,
            combining_enabled: None,
            prefetch_disabled: None,
            error: "无法读取物理总内存。".to_string(),
        };
    };
    if total > LOW_MEMORY_LIMIT_BYTES {
        return LowMemorySnapshot {
            total_bytes: Some(total),
            sysmain_start: None,
            sysmain_running: None,
            compression_enabled: None,
            combining_enabled: None,
            prefetch_disabled: None,
            error: String::new(),
        };
    }

    let mut errors = Vec::new();
    let svc = query_service("SysMain");
    let sysmain_start = if svc.exists && matches!(svc.start_type, 2 | 3 | 4) {
        Some(svc.start_type as i32)
    } else {
        None
    };
    let sysmain_running = if svc.exists {
        match svc.current_state {
            4 => Some(true),
            1 => Some(false),
            _ => None,
        }
    } else {
        None
    };
    if !svc.exists || sysmain_start.is_none() || sysmain_running.is_none() {
        errors.push("SysMain 状态待确认。".to_string());
    }

    let (comp, comb, prelaunch) = query_mm_agent_triad();
    if comp.is_none() || comb.is_none() || prelaunch.is_none() {
        errors.push("MMAgent 状态读取未完成。".to_string());
    }

    let (prefetch_disabled, prefetch_err) = eval_prefetch_disabled(prelaunch);
    if prefetch_disabled.is_none() {
        if let Some(pe) = prefetch_err {
            errors.push(pe);
        }
    }

    LowMemorySnapshot {
        total_bytes: Some(total),
        sysmain_start,
        sysmain_running,
        compression_enabled: comp,
        combining_enabled: comb,
        prefetch_disabled,
        error: errors.join(" "),
    }
}

fn unconfirmed_low_memory(msg: &str) -> OperationResult {
    OperationResult {
        success: false,
        message: format!("{msg} 原始备份保留，请重新核对；未继续后续步骤。"),
        requires_reboot: true,
        outcome_unknown: true,
        ..Default::default()
    }
}

fn read_mm_bool(property: &str) -> Option<bool> {
    let cmd = format!("[int](Get-MMAgent -ErrorAction Stop).{property}");
    let Ok((0, out, _)) = run_ps(&cmd) else {
        return None;
    };
    match out.trim() {
        "0" => Some(false),
        "1" => Some(true),
        _ => None,
    }
}

pub fn apply_low_memory(args: &Value) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let action = match args.get("action") {
        Some(Value::Number(n)) => n.as_i64().unwrap_or(-1),
        Some(Value::String(s)) => match s.trim().to_ascii_lowercase().as_str() {
            "sysmain" | "0" => 0,
            "memorycompression" | "1" => 1,
            "pagecombining" | "2" => 2,
            "prefetch" | "3" => 3,
            _ => -1,
        },
        _ => -1,
    };
    if !(0..=3).contains(&action) {
        return OperationResult::fail("未知的低内存配置项。");
    }
    let restore_prefetch = args
        .get("restorePrefetch")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if restore_prefetch && action != 3 {
        return OperationResult::fail("此入口仅支持恢复预读取原始配置。");
    }

    let before = read_low_memory_snapshot();
    if !before.is_low_capacity() || !before.can_check_target(action) {
        return OperationResult::fail("物理内存或该项配置未确认，不执行低内存修正。");
    }

    let req_fp = args
        .get("fingerprint")
        .and_then(Value::as_str)
        .unwrap_or("")
        .trim();
    if req_fp.is_empty() || !req_fp.eq_ignore_ascii_case(&before.fingerprint()) {
        return OperationResult::fail("配置已变化，请重新检测并确认。");
    }

    if restore_prefetch
        && !get_backed_up_tweaks()
            .iter()
            .any(|t| t.eq_ignore_ascii_case("Prefetch"))
    {
        return OperationResult::fail("没有本工具保存的预读取原始备份，未修改。");
    }
    if !restore_prefetch && before.needs(action) != Some(true) {
        return OperationResult::ok("该项已符合建议，无需修改。");
    }

    let step_result = match action {
        0 => apply_low_memory_sysmain(),
        1 => apply_low_memory_mm("MemoryCompression"),
        2 => apply_low_memory_mm("PageCombining"),
        3 => apply_system_tweak("Prefetch", restore_prefetch),
        _ => OperationResult::fail("未知的低内存配置项。"),
    };

    if !step_result.success {
        return if action == 3 && (restore_prefetch || step_result.outcome_unknown) {
            unconfirmed_low_memory(&step_result.message)
        } else {
            step_result
        };
    }

    let after = read_low_memory_snapshot();
    if !after.is_low_capacity()
        || !after.can_check_target(action)
        || (!restore_prefetch && after.needs(action) != Some(false))
    {
        return unconfirmed_low_memory("已提交设置，但复检未通过。");
    }
    if restore_prefetch {
        let state_text = if after.prefetch_disabled == Some(true) {
            "预读取已禁用"
        } else {
            "预读取未全部禁用"
        };
        return OperationResult::ok_reboot(format!(
            "已按备份恢复预读取配置；当前检测为{state_text}。请保存工作并手动重启后再检测。"
        ));
    }
    OperationResult::ok_reboot("该项配置已复检通过；全部处理后请保存工作并手动重启电脑。")
}

fn apply_low_memory_sysmain() -> OperationResult {
    let svc = query_service("SysMain");
    if !svc.exists || !matches!(svc.start_type, 2 | 3 | 4) || !matches!(svc.current_state, 1 | 4) {
        return OperationResult::fail("SysMain 原始状态无法完整确认。");
    }
    let delayed = match reg_read_value_checked(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Services\SysMain",
        "DelayedAutoStart",
    ) {
        Ok(RegReadValue::Missing) => None,
        Ok(RegReadValue::Dword(v)) if v == 0 || v == 1 => Some(v as i32),
        _ => return OperationResult::fail("SysMain 延迟启动配置不可读，未修改。"),
    };
    let orig_json = json!({
        "Start": svc.start_type as i32,
        "Running": svc.current_state == 4,
        "Delayed": delayed,
    })
    .to_string();
    if let Err(e) = tweak_backup_save_state_once("LowMemory", "SysMain", &orig_json) {
        return OperationResult::fail(format!("保存 SysMain 备份失败，未修改：{e}"));
    }
    // Verify saved backup is valid JSON with expected fields
    match tweak_backup_get_strict("State", "LowMemory", "SysMain") {
        Ok(Some(b)) if b.value_kind == "String" => {
            let valid = serde_json::from_str::<Value>(&b.data)
                .ok()
                .is_some_and(|v| {
                    v.get("Start")
                        .and_then(Value::as_i64)
                        .is_some_and(|s| matches!(s, 2 | 3 | 4))
                        && v.get("Running").and_then(Value::as_bool).is_some()
                        && v.get("Delayed").is_some()
                });
            if !valid {
                return OperationResult::fail("已有 SysMain 备份无法核验，未修改。");
            }
        }
        _ => return OperationResult::fail("已有 SysMain 备份无法核验，未修改。"),
    }

    if let Err(e) = set_service_start_and_state_ex(
        "SysMain",
        2,
        Some(delayed == Some(1)),
        false,
        true,
        5000,
        true,
    ) {
        return unconfirmed_low_memory(&format!("SysMain 启动配置或启动未完成（{e}）。"));
    }
    let after = query_service("SysMain");
    if !after.exists || after.start_type != 2 || !after.running {
        return unconfirmed_low_memory("SysMain 复检未通过。");
    }
    OperationResult::ok_reboot("SysMain 已设为自动启动并确认运行。")
}

fn apply_low_memory_mm(property: &str) -> OperationResult {
    let Some(before) = read_mm_bool(property) else {
        return OperationResult::fail(format!("无法读取 {property} 原状态，未修改。"));
    };
    if before {
        return OperationResult::ok("该项已开启。");
    }
    if let Err(e) = tweak_backup_save_state_once("MMAgent", property, "0") {
        return OperationResult::fail(format!("保存 {property} 原状态备份失败，未修改：{e}"));
    }
    match tweak_backup_get_strict("State", "MMAgent", property) {
        Ok(Some(b)) if b.value_kind == "String" && (b.data == "0" || b.data == "1") => {}
        _ => return OperationResult::fail("已有内存功能备份无法核验，未修改。"),
    }
    let cmd = format!("Enable-MMAgent -{property} -ErrorAction Stop");
    match run_ps(&cmd) {
        Ok((0, _, _)) => {}
        Ok((c, out, err)) => {
            return unconfirmed_low_memory(&format!(
                "{property} 启用未完成（退出码 {c}：{}）。",
                first_non_empty_line(&out, &err)
            ));
        }
        Err(e) => return unconfirmed_low_memory(&format!("{property} 启用异常：{e}")),
    }
    if read_mm_bool(property) != Some(true) {
        return unconfirmed_low_memory(&format!("{property} 复检未完成。"));
    }
    OperationResult::ok_reboot(format!("{property} 已启用并复检。"))
}
