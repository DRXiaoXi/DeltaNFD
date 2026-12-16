use crate::win_util::{
    app_assets_root, atomic_write, is_elevated, query_service, reg_delete_value, reg_read_dword,
    reg_read_string, reg_write_binary, reg_write_dword, reg_write_string, run_cmd,
    set_service_start_and_state, split_reg_path, NOT_ELEVATED_MSG,
};
use delta_v1_backend_sdk::{app_data_root, OperationResult};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::OnceLock;
use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

// ---------------- System Tweaks ----------------

pub const ALL_TWEAKS: &[&str] = &[
    "HyperVAndVbs",
    "MemoryCompression",
    "PageCombining",
    "Prefetch",
    "MouseAccelerationOff",
    "HardwareGpuScheduling",
    "WSearchOff",
    "SysMainMemorySupport",
];

fn tweak_backup_path() -> PathBuf {
    app_data_root().join("system_tweak_backups.json")
}

fn read_tweak_backups() -> serde_json::Map<String, Value> {
    std::fs::read_to_string(tweak_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str::<Value>(&s).ok())
        .and_then(|v| v.as_object().cloned())
        .unwrap_or_default()
}

pub fn get_backed_up_tweaks() -> Vec<String> {
    read_tweak_backups()
        .keys()
        .filter(|k| ALL_TWEAKS.iter().any(|t| t.eq_ignore_ascii_case(k)))
        .cloned()
        .collect()
}

pub fn parse_tweak_name(v: Option<&Value>) -> Option<&'static str> {
    match v {
        Some(Value::Number(n)) => ALL_TWEAKS.get(n.as_u64()? as usize).copied(),
        Some(Value::String(s)) => ALL_TWEAKS
            .iter()
            .find(|t| t.eq_ignore_ascii_case(s.trim()))
            .copied(),
        _ => None,
    }
}

fn probe_mmagent() -> (Option<bool>, Option<bool>) {
    if let Ok((0, out, _)) = run_cmd(
        "powershell.exe",
        &[
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            "$m = Get-MMAgent -ErrorAction SilentlyContinue; if ($m) { [pscustomobject]@{ mc=[bool]$m.MemoryCompression; pc=[bool]$m.PageCombining } | ConvertTo-Json -Compress }",
        ],
    ) {
        if let Ok(v) = serde_json::from_str::<Value>(out.trim()) {
            let mc = v.get("mc").and_then(Value::as_bool);
            let pc = v.get("pc").and_then(Value::as_bool);
            return (mc, pc);
        }
    }
    (None, None)
}

pub fn get_system_tweak_statuses() -> Vec<Value> {
    let mouse_speed = reg_read_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseSpeed")
        .unwrap_or_else(|| "1".to_string());
    let mouse_off = mouse_speed == "0";

    let hw_sch = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
        "HwSchMode",
    );
    let hags_on = hw_sch == Some(2);

    let prefetch = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters",
        "EnablePrefetcher",
    );
    let prefetch_off = prefetch == Some(0);

    let wsearch = query_service("WSearch");
    let wsearch_off = wsearch.exists && wsearch.start_type == 4;

    let vbs_reg = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Control\DeviceGuard",
        "EnableVirtualizationBasedSecurity",
    );
    let hv_off = vbs_reg == Some(0);

    let (mc_on, pc_on) = probe_mmagent();

    vec![
        json!({
            "tweak": "HyperVAndVbs",
            "displayName": "彻底关闭 Hyper-V / VBS / 内核隔离",
            "description": "关闭 Hypervisor 启动、VBS 与内存完整性以减少虚拟化开销（需重启）。",
            "isOptimized": hv_off,
            "stateKnown": true,
            "detail": if hv_off { "已配置关闭" } else { "默认或已开启" }
        }),
        json!({
            "tweak": "MemoryCompression",
            "displayName": "内存压缩（MemCompression）",
            "description": "大内存设备关闭内存压缩可减少 CPU 压缩/解压抖动。",
            "isOptimized": mc_on == Some(false),
            "stateKnown": mc_on.is_some(),
            "detail": match mc_on {
                Some(false) => "已关闭（优化状态）",
                Some(true) => "已开启（系统默认）",
                None => "状态读取失败（需管理员或 MMAgent 不可用）",
            }
        }),
        json!({
            "tweak": "PageCombining",
            "displayName": "分页合并（Page Combining）",
            "description": "关闭后台内存页扫描合并以降低 CPU 占用。",
            "isOptimized": pc_on == Some(false),
            "stateKnown": pc_on.is_some(),
            "detail": match pc_on {
                Some(false) => "已关闭（优化状态）",
                Some(true) => "已开启（系统默认）",
                None => "状态读取失败（需管理员或 MMAgent 不可用）",
            }
        }),
        json!({
            "tweak": "Prefetch",
            "displayName": "禁用应用启动预读取（Prefetch）",
            "description": "关闭应用启动预读取，不动 SysMain 服务。",
            "isOptimized": prefetch_off,
            "stateKnown": true,
            "detail": if prefetch_off { "已关闭" } else { "已开启" }
        }),
        json!({
            "tweak": "MouseAccelerationOff",
            "displayName": "关闭鼠标加速",
            "description": "关闭 Windows 提高指针精确度（立即生效）。",
            "isOptimized": mouse_off,
            "stateKnown": true,
            "detail": if mouse_off { "已关闭（优化状态）" } else { "已开启" }
        }),
        json!({
            "tweak": "HardwareGpuScheduling",
            "displayName": "硬件加速 GPU 调度（HAGS）",
            "description": "开启 HwSchMode=2（需显卡支持与重启）。",
            "isOptimized": hags_on,
            "stateKnown": true,
            "detail": if hags_on { "已开启（HwSchMode=2）" } else { "未开启" }
        }),
        json!({
            "tweak": "WSearchOff",
            "displayName": "禁用 Windows Search 索引服务",
            "description": "禁用 WSearch 服务减少磁盘与 CPU 后台索引。",
            "isOptimized": wsearch_off,
            "stateKnown": true,
            "detail": if wsearch_off { "已禁用" } else { "启用中" }
        }),
    ]
}

pub fn apply_system_tweak(tweak: &str, restore: bool) -> OperationResult {
    if tweak != "MouseAccelerationOff" && !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut backups = read_tweak_backups();
    match tweak {
        "MouseAccelerationOff" => {
            if restore {
                let speed = backups
                    .remove("MouseAccelerationOff")
                    .and_then(|v| v.as_str().map(String::from))
                    .unwrap_or_else(|| "1".to_string());
                let _ = reg_write_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseSpeed", &speed, false);
                let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                OperationResult::ok("已恢复鼠标加速原始设置。")
            } else {
                if !backups.contains_key("MouseAccelerationOff") {
                    let cur = reg_read_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseSpeed")
                        .unwrap_or_else(|| "1".to_string());
                    backups.insert("MouseAccelerationOff".to_string(), Value::String(cur));
                    let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                }
                let _ = reg_write_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseSpeed", "0", false);
                let _ = reg_write_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseThreshold1", "0", false);
                let _ = reg_write_string(HKEY_CURRENT_USER, r"Control Panel\Mouse", "MouseThreshold2", "0", false);
                OperationResult::ok("鼠标加速已关闭。")
            }
        }
        "Prefetch" => {
            let key = r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
            if restore {
                let orig = backups
                    .remove("Prefetch")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(3) as u32;
                let _ = reg_write_dword(HKEY_LOCAL_MACHINE, key, "EnablePrefetcher", orig);
                let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                OperationResult::ok("已按备份恢复预读取设置。")
            } else {
                if !backups.contains_key("Prefetch") {
                    let cur = reg_read_dword(HKEY_LOCAL_MACHINE, key, "EnablePrefetcher").unwrap_or(3);
                    backups.insert("Prefetch".to_string(), json!(cur));
                    let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                }
                match reg_write_dword(HKEY_LOCAL_MACHINE, key, "EnablePrefetcher", 0) {
                    Ok(()) => OperationResult::ok_reboot("已禁用预读取，重启后完全生效。"),
                    Err(e) => OperationResult::fail(e),
                }
            }
        }
        "HardwareGpuScheduling" => {
            let key = r"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
            if restore {
                let orig = backups
                    .remove("HardwareGpuScheduling")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(1) as u32;
                let _ = reg_write_dword(HKEY_LOCAL_MACHINE, key, "HwSchMode", orig);
                let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                OperationResult::ok_reboot("已按备份恢复 HAGS 设置，重启后生效。")
            } else {
                if !backups.contains_key("HardwareGpuScheduling") {
                    let cur = reg_read_dword(HKEY_LOCAL_MACHINE, key, "HwSchMode").unwrap_or(1);
                    backups.insert("HardwareGpuScheduling".to_string(), json!(cur));
                    let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                }
                match reg_write_dword(HKEY_LOCAL_MACHINE, key, "HwSchMode", 2) {
                    Ok(()) => OperationResult::ok_reboot("已开启硬件加速 GPU 调度（HwSchMode=2），重启后生效。"),
                    Err(e) => OperationResult::fail(e),
                }
            }
        }
        "WSearchOff" => {
            if restore {
                let orig = backups
                    .remove("WSearchOff")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(2) as u32;
                let _ = set_service_start_and_state("WSearch", orig, false, true);
                let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                OperationResult::ok("已按备份恢复 Windows Search 服务。")
            } else {
                if !backups.contains_key("WSearchOff") {
                    let cur = query_service("WSearch").start_type;
                    backups.insert("WSearchOff".to_string(), json!(if cur == 0 { 2 } else { cur }));
                    let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                }
                match set_service_start_and_state("WSearch", 4, true, false) {
                    Ok(()) => OperationResult::ok("已禁用并停止 Windows Search 服务。"),
                    Err(e) => OperationResult::fail(e),
                }
            }
        }
        "HyperVAndVbs" => {
            let dg_key = r"SYSTEM\CurrentControlSet\Control\DeviceGuard";
            if restore {
                let _ = run_cmd("bcdedit.exe", &["/set", "{current}", "hypervisorlaunchtype", "auto"]);
                let _ = reg_write_dword(HKEY_LOCAL_MACHINE, dg_key, "EnableVirtualizationBasedSecurity", 1);
                backups.remove("HyperVAndVbs");
                let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                OperationResult::ok_reboot("已恢复 Hyper-V / VBS 默认启动设置，重启后生效。")
            } else {
                if !backups.contains_key("HyperVAndVbs") {
                    let cur = reg_read_dword(HKEY_LOCAL_MACHINE, dg_key, "EnableVirtualizationBasedSecurity").unwrap_or(1);
                    backups.insert("HyperVAndVbs".to_string(), json!(cur));
                    let _ = atomic_write(&tweak_backup_path(), &Value::Object(backups).to_string());
                }
                let _ = run_cmd("bcdedit.exe", &["/set", "{current}", "hypervisorlaunchtype", "off"]);
                let _ = reg_write_dword(HKEY_LOCAL_MACHINE, dg_key, "EnableVirtualizationBasedSecurity", 0);
                OperationResult::ok_reboot("已禁用 Hypervisor 与 VBS 配置，重启电脑后生效。")
            }
        }
        "MemoryCompression" | "PageCombining" => {
            let flag = if tweak == "MemoryCompression" {
                "-MemoryCompression"
            } else {
                "-PageCombining"
            };
            let cmd = if restore {
                format!("Enable-MMAgent {flag}")
            } else {
                format!("Disable-MMAgent {flag}")
            };
            match run_cmd("powershell.exe", &["-NoProfile", "-NonInteractive", "-Command", &cmd]) {
                Ok((0, _, _)) => OperationResult::ok_reboot(format!("{tweak} 操作已完成。")),
                Ok((c, _, err)) => OperationResult::fail(format!("{tweak} 执行失败（退出码 {c}）：{err}")),
                Err(e) => OperationResult::fail(e),
            }
        }
        _ => OperationResult::fail(format!("未支持的系统优化项：{tweak}")),
    }
}

pub fn get_vbs_runtime_summary() -> String {
    let vbs = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Control\DeviceGuard",
        "EnableVirtualizationBasedSecurity",
    );
    match vbs {
        Some(0) => "DeviceGuard 注册表已配置关闭 VBS（如需确认内核实时状态请核对系统信息）。".to_string(),
        Some(1) => "DeviceGuard 注册表已启用 VBS。".to_string(),
        _ => "VBS 未显式配置（系统默认状态）。".to_string(),
    }
}

// ---------------- Advanced Tweak Groups (All 15 Official Groups) ----------------

#[derive(Clone, Copy)]
enum AdvRegVal {
    Dword(u32),
    Str(&'static str),
}

#[derive(Clone, Copy)]
struct AdvRegSpec {
    hkcu: bool,
    path: &'static str,
    name: &'static str,
    val: AdvRegVal,
}

#[derive(Clone, Copy)]
struct AdvGroupDef {
    id: &'static str,
    name: &'static str,
    desc: &'static str,
    risk_note: &'static str,
    risk: &'static str,
    category: &'static str,
    regs: &'static [AdvRegSpec],
    services: &'static [&'static str],
    tasks: &'static [&'static str],
}

const fn rd(hkcu: bool, path: &'static str, name: &'static str, v: u32) -> AdvRegSpec {
    AdvRegSpec { hkcu, path, name, val: AdvRegVal::Dword(v) }
}
const fn rs(hkcu: bool, path: &'static str, name: &'static str, v: &'static str) -> AdvRegSpec {
    AdvRegSpec { hkcu, path, name, val: AdvRegVal::Str(v) }
}

const ADV_GROUPS: &[AdvGroupDef] = &[
    AdvGroupDef {
        id: "telemetry",
        name: "遥测与数据采集",
        desc: "禁用诊断跟踪服务（DiagTrack/dmwappush/diagsvc）、遥测策略 AllowTelemetry=0、兼容性数据采集与 CEIP 计划任务",
        risk_note: "影响 Microsoft 诊断数据的收集能力；个别系统诊断功能将没有数据",
        risk: "High",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\SQMClient\Windows", "CEIPEnable", 0),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\CompatTelRunner.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\DeviceCensus.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\AggregatorHost.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rs(false, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\mobsync.exe", "Debugger", r"%windir%\System32\taskkill.exe"),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
        ],
        services: &["DiagTrack", "dmwappushservice", "diagsvc", "diagnosticshub.standardcollector.service"],
        tasks: &[
            r"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            r"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
            r"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
            r"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
            r"\Microsoft\Windows\Application Experience\PcaPatchDbTask",
        ],
    },
    AdvGroupDef {
        id: "wer",
        name: "错误报告（WER）",
        desc: "禁用 Windows 错误报告服务与队列上报任务，写入 Disabled=1",
        risk_note: "应用崩溃后不再上传错误报告；错误报告中心将无数据",
        risk: "Medium",
        category: "Telemetry",
        regs: &[rd(false, r"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1)],
        services: &["WerSvc", "WercplSupport"],
        tasks: &[r"\Microsoft\Windows\Windows Error Reporting\QueueReporting"],
    },
    AdvGroupDef {
        id: "cortana",
        name: "Cortana 与输入个性化",
        desc: "关闭语音激活、云端输入个性化（TIPC）、手写/墨迹隐式收集、Cortana 策略",
        risk_note: "开始菜单/输入法的云联想与语音助手能力下降",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(true, r"Software\Microsoft\Input\TIPC", "Enabled", 0),
            rd(true, r"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsActivateWithVoice", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0),
            rd(true, r"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "location",
        name: "位置与搜索",
        desc: "禁用定位服务与策略、Bing 网页搜索、搜索使用位置",
        risk_note: "开始菜单/任务栏搜索只搜本机文件；地图与天气等定位功能失效",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsAccessLocation", 2),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "DisableWebSearch", 1),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "AllowSearchToUseLocation", 0),
        ],
        services: &["lfsvc"],
        tasks: &[],
    },
    AdvGroupDef {
        id: "ads",
        name: "广告与推荐内容",
        desc: "关闭锁屏/开始菜单/设置页的推广内容与「建议」、消费者功能推送",
        risk_note: "只影响推广展示，不影响系统功能",
        risk: "Low",
        category: "Telemetry",
        regs: &[
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "ContentDeliveryAllowed", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "OemPreInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "PreInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338393Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-88000326Enabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableSoftLanding", 1),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "cloudsync",
        name: "云同步与传递优化",
        desc: "禁用设置云同步、地图自动更新、商店自动下载、传递优化（DODownloadMode=0）",
        risk_note: "多设备设置不再同步；Windows 更新不再从局域网/互联网共享下载",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSync", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSyncUserOverride", 1),
            rd(false, r"SYSTEM\Maps", "AutoUpdateEnabled", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\WindowsStore", "AutoDownload", 2),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "uwpbg",
        name: "UWP 后台应用",
        desc: "全局禁用 UWP 应用后台运行（GlobalUserDisabled、BackgroundAppGlobalToggle、embeddedmode 服务）",
        risk_note: "Microsoft Store 应用不能在后台推送/刷新",
        risk: "Medium",
        category: "Telemetry",
        regs: &[
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1),
            rd(true, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0),
        ],
        services: &["embeddedmode"],
        tasks: &[],
    },
    AdvGroupDef {
        id: "updates",
        name: "禁用 Windows 更新",
        desc: "停止并禁用更新服务（wuauserv/UsoSvc/WaaSMedicSvc/uhssvc）、策略 NoAutoUpdate=1、排除驱动更新、禁用更新计划任务",
        risk_note: "系统将不再接收安全更新；需恢复时关闭本开关或手动开启 wuauserv 服务",
        risk: "Critical",
        category: "Updates",
        regs: &[
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 1),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", 1),
        ],
        services: &["wuauserv", "UsoSvc", "WaaSMedicSvc", "uhssvc"],
        tasks: &[
            r"\Microsoft\Windows\WindowsUpdate\Scheduled Start",
            r"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan",
        ],
    },
    AdvGroupDef {
        id: "defender_rt",
        name: "Defender 实时防护",
        desc: "Set-MpPreference 关闭实时监控（含行为监控、PUA 策略归零）",
        risk_note: "系统将失去实时病毒/恶意软件拦截；若篡改保护已开启需先在安全中心手动关闭",
        risk: "Critical",
        category: "Security",
        regs: &[rd(false, r"SOFTWARE\Policies\Microsoft\Windows Defender", "PUAProtection", 0)],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "defender_svc",
        name: "Defender 服务全套",
        desc: "禁用 Microsoft Defender 相关服务与 Defender 计划任务",
        risk_note: "安全中心将显示无防病毒 provider；联网风险自负",
        risk: "Critical",
        category: "Security",
        regs: &[],
        services: &["Sense", "MsSecCore", "MsSecFlt", "wscsvc", "SgrmAgent", "webthreatdefsvc", "WinDefend"],
        tasks: &[
            r"\Microsoft\Windows\Windows Defender\Windows Defender Cache Maintenance",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Cleanup",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan",
            r"\Microsoft\Windows\Windows Defender\Windows Defender Verification",
        ],
    },
    AdvGroupDef {
        id: "smartscreen",
        name: "SmartScreen 关闭",
        desc: "Explorer SmartScreenEnabled=Off、策略 EnableSmartScreen=0、Edge SmartScreen 策略关闭",
        risk_note: "运行未知下载文件时不再弹出拦截；Edge 钓鱼网站防护关闭",
        risk: "Critical",
        category: "Security",
        regs: &[
            rs(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Off"),
            rd(false, r"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 0),
            rd(false, r"SOFTWARE\Policies\Microsoft\Edge", "SmartScreenEnabled", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "uac",
        name: "UAC 降级",
        desc: "ConsentPromptBehaviorAdmin=0 + PromptOnSecureDesktop=0：管理员提权不再弹确认",
        risk_note: "任何程序请求管理员权限时直接通过，强烈不建议日常使用",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 0),
            rd(false, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "firewall",
        name: "防火墙关闭",
        desc: "三个配置文件（域/专用/公用）EnableFirewall=0",
        risk_note: "系统完全暴露于网络环境（Xbox 联机部分功能可能受影响）",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\DomainProfile", "EnableFirewall", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile", "EnableFirewall", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile", "EnableFirewall", 0),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "miscsec",
        name: "其他安全功能",
        desc: "AMSI 反恶意软件扫描接口、WPBT 固件执行、Smart App Control、安全中心通知",
        risk_note: "AMSI 关闭后部分脚本扫描能力失效；SAC 关闭后不可再次开启，请谨慎",
        risk: "Critical",
        category: "Security",
        regs: &[
            rd(false, r"SOFTWARE\Microsoft\Wbem", "AmsiEnable", 0),
            rd(false, r"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1),
            rd(false, r"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", 0),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "UpdatesDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "FirewallDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "AntiVirusDisableNotify", 1),
            rd(false, r"SOFTWARE\Microsoft\Security Center", "AntiSpywareDisableNotify", 1),
        ],
        services: &[],
        tasks: &[],
    },
    AdvGroupDef {
        id: "tasks",
        name: "计划任务批量精简",
        desc: "禁用非必要的系统计划任务：诊断类、体验分析、地图、语言组件、WinSAT、远程协助、设备信息、设置同步上传",
        risk_note: "内存诊断、磁盘诊断等维护能力关闭；可随时还原",
        risk: "Medium",
        category: "Updates",
        regs: &[],
        services: &[],
        tasks: &[
            r"\Microsoft\Windows\Autochk\Proxy",
            r"\Microsoft\Windows\Chkdsk\ProactiveScan",
            r"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
            r"\Microsoft\Windows\MemoryDiagnostic\ProcessMemoryDiagnosticEvents",
            r"\Microsoft\Windows\MemoryDiagnostic\RunFullMemoryDiagnostic",
            r"\Microsoft\Windows\Maps\MapsToastTask",
            r"\Microsoft\Windows\Maps\MapsUpdateTask",
            r"\Microsoft\Windows\LanguageComponentsInstaller\Installation",
            r"\Microsoft\Windows\LanguageComponentsInstaller\ReconcileLanguageResources",
            r"\Microsoft\Windows\WinSAT\WinSAT",
            r"\Microsoft\Windows\RemoteAssistance\RemoteAssistanceTask",
            r"\Microsoft\Windows\Device Information\Device",
            r"\Microsoft\Windows\SettingSync\BackgroundUploadTask",
        ],
    },
];

fn adv_backup_path() -> PathBuf {
    app_data_root().join("advanced_tweak_backups.json")
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct AdvBackupRec {
    kind: String, // "none" | "dword" | "str"
    data: String,
}

fn load_adv_backups() -> HashMap<String, AdvBackupRec> {
    std::fs::read_to_string(adv_backup_path())
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

fn save_adv_backups(map: &HashMap<String, AdvBackupRec>) {
    if let Ok(txt) = serde_json::to_string_pretty(map) {
        let _ = atomic_write(&adv_backup_path(), &txt);
    }
}

fn find_adv_group(id: &str) -> Option<&'static AdvGroupDef> {
    let needle = id.trim();
    ADV_GROUPS.iter().find(|g| g.id.eq_ignore_ascii_case(needle))
}

pub fn get_advanced_groups() -> Vec<Value> {
    ADV_GROUPS
        .iter()
        .map(|g| {
            let mut applied = true;
            let mut notes = Vec::new();
            for r in g.regs {
                let hive = if r.hkcu { HKEY_CURRENT_USER } else { HKEY_LOCAL_MACHINE };
                let ok = match r.val {
                    AdvRegVal::Dword(v) => reg_read_dword(hive, r.path, r.name) == Some(v),
                    AdvRegVal::Str(s) => reg_read_string(hive, r.path, r.name)
                        .map(|cur| cur.eq_ignore_ascii_case(s))
                        .unwrap_or(false),
                };
                if !ok {
                    applied = false;
                    break;
                }
            }
            if applied {
                for &svc in g.services {
                    let st = query_service(svc);
                    if !st.exists {
                        notes.push(format!("{svc} 不存在"));
                        continue;
                    }
                    if st.start_type != 4 {
                        applied = false;
                        break;
                    }
                }
            }
            if applied && !g.tasks.is_empty() {
                let mut unknown = 0usize;
                for &t in g.tasks {
                    match query_task_disabled(t) {
                        Some(false) => {
                            applied = false;
                            break;
                        }
                        None => unknown += 1,
                        Some(true) => {}
                    }
                }
                if applied && unknown > 0 {
                    notes.push(format!("{unknown} 个计划任务状态未知"));
                }
            }
            if applied && g.regs.is_empty() && g.services.is_empty() && g.tasks.is_empty() {
                applied = false;
            }
            json!({
                "id": g.id,
                "displayName": g.name,
                "description": g.desc,
                "category": g.category,
                "risk": g.risk,
                "riskNote": g.risk_note,
                "isApplied": applied,
                "detail": if applied { notes.join("；") } else { String::new() }
            })
        })
        .collect()
}

pub fn apply_advanced_group(group_id: &str, restore: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let Some(group) = find_adv_group(group_id) else {
        return OperationResult::fail(format!("未知的高级优化分组：{group_id}"));
    };
    let mut backups = load_adv_backups();
    if !restore {
        let mut problems = Vec::new();
        for r in group.regs {
            let hive = if r.hkcu { HKEY_CURRENT_USER } else { HKEY_LOCAL_MACHINE };
            let bk_key = format!("{}|{}|{}", if r.hkcu { "HKCU" } else { "HKLM" }, r.path, r.name);
            if !backups.contains_key(&bk_key) {
                let rec = match r.val {
                    AdvRegVal::Dword(_) => match reg_read_dword(hive, r.path, r.name) {
                        Some(v) => AdvBackupRec { kind: "dword".to_string(), data: v.to_string() },
                        None => AdvBackupRec { kind: "none".to_string(), data: String::new() },
                    },
                    AdvRegVal::Str(_) => match reg_read_string(hive, r.path, r.name) {
                        Some(s) => AdvBackupRec { kind: "str".to_string(), data: s },
                        None => AdvBackupRec { kind: "none".to_string(), data: String::new() },
                    },
                };
                backups.insert(bk_key, rec);
                save_adv_backups(&backups);
            }
            let wr = match r.val {
                AdvRegVal::Dword(v) => reg_write_dword(hive, r.path, r.name, v),
                AdvRegVal::Str(s) => reg_write_string(hive, r.path, r.name, s, false),
            };
            if let Err(e) = wr {
                problems.push(format!("{}\\{}: {e}", r.path, r.name));
            }
        }
        for &svc in group.services {
            let st = query_service(svc);
            if !st.exists {
                continue;
            }
            let bk_key = format!("SVC|{svc}");
            if !backups.contains_key(&bk_key) {
                backups.insert(
                    bk_key,
                    AdvBackupRec {
                        kind: "dword".to_string(),
                        data: st.start_type.to_string(),
                    },
                );
                save_adv_backups(&backups);
            }
            if let Err(e) = set_service_start_and_state(svc, 4, true, false) {
                problems.push(format!("服务 {svc}: {e}"));
            }
        }
        let mut task_failed = 0usize;
        for &t in group.tasks {
            if !matches!(run_cmd("schtasks.exe", &["/Change", "/TN", t, "/DISABLE"]), Ok((0, _, _))) {
                task_failed += 1;
            }
        }
        if group.id == "defender_rt" {
            let cmd = "try { Set-MpPreference -DisableRealtimeMonitoring $true -ErrorAction Stop; Write-Output OK } catch { Write-Output $_.Exception.Message; exit 1 }";
            if !matches!(run_ps(cmd), Ok((0, _, _))) {
                problems.push("实时监控未能关闭（请在 Windows 安全中心手动关闭篡改防护后重试）".to_string());
            }
        }
        if !problems.is_empty() {
            return OperationResult::fail(format!(
                "应用「{}」部分失败：{}",
                group.name,
                problems.iter().take(3).cloned().collect::<Vec<_>>().join("；")
            ));
        }
        let note = if task_failed > 0 {
            format!("（{task_failed} 个计划任务因权限跳过）")
        } else {
            String::new()
        };
        OperationResult::ok(format!("已应用「{}」{note}。", group.name))
    } else {
        let mut restored = 0usize;
        for r in group.regs {
            let hive = if r.hkcu { HKEY_CURRENT_USER } else { HKEY_LOCAL_MACHINE };
            let bk_key = format!("{}|{}|{}", if r.hkcu { "HKCU" } else { "HKLM" }, r.path, r.name);
            if let Some(rec) = backups.remove(&bk_key) {
                let ok = match rec.kind.as_str() {
                    "none" => reg_delete_value(hive, r.path, r.name).is_ok(),
                    "dword" => rec
                        .data
                        .parse::<u32>()
                        .map(|v| reg_write_dword(hive, r.path, r.name, v).is_ok())
                        .unwrap_or(false),
                    _ => reg_write_string(hive, r.path, r.name, &rec.data, false).is_ok(),
                };
                if ok {
                    restored += 1;
                }
            }
        }
        for &svc in group.services {
            let bk_key = format!("SVC|{svc}");
            if let Some(rec) = backups.remove(&bk_key) {
                let start = rec.data.parse::<u32>().unwrap_or(3);
                if set_service_start_and_state(svc, start, false, false).is_ok() {
                    restored += 1;
                }
            }
        }
        save_adv_backups(&backups);
        for &t in group.tasks {
            let _ = run_cmd("schtasks.exe", &["/Change", "/TN", t, "/ENABLE"]);
        }
        if group.id == "defender_rt" {
            let _ = run_ps("Set-MpPreference -DisableRealtimeMonitoring $false -ErrorAction SilentlyContinue");
        }
        if restored > 0 || !group.tasks.is_empty() {
            OperationResult::ok(format!(
                "已还原「{}」（恢复 {restored} 项注册表/服务，计划任务已重新启用）。",
                group.name
            ))
        } else {
            OperationResult::fail(format!("「{}」没有本工具的备份记录。", group.name))
        }
    }
}

pub fn restore_all_advanced_groups() -> OperationResult {
    let mut restored = 0usize;
    for g in ADV_GROUPS {
        let r = apply_advanced_group(g.id, true);
        if r.success {
            restored += 1;
        }
    }
    OperationResult::ok(format!("已按备份还原高级优化分组（共处理 {restored} 组）。"))
}

// ---------------- Bx TweakDb Catalog & Backups ----------------

const BX_SECTIONS: &[(&str, &str)] = &[
    ("pending", "UpRecommended"),
    ("basic", "BasicSettingsTweaks"),
    ("security", "Security"),
    ("custom", "Customization"),
    ("debloat", "Debloat"),
    ("privacy", "WindowsTelemetry"),
    ("tweaks", "RegistryTweaks"),
    ("tasks", "Tasks"),
    ("tsx", "Placebo"),
];

const BX_SERVICE_GROUPS: &[(&str, &[&str])] = &[
    ("svc-print", &["Spooler", "PrintScanBroker", "PrintNotify", "Fax"]),
    ("svc-remote", &["RemoteRegistry", "TermService", "UmRdpService", "SessionEnv", "RemoteAccess"]),
    ("svc-hyperv", &["vmcompute", "HvHost", "vmickvpexchange", "vmicguestinterface", "vmicheartbeat", "vmicrdv", "vmicshutdown", "vmictimesync", "vmicvmsession", "vmicvss"]),
    ("svc-hdd", &["SysMain"]),
    ("svc-index", &["WSearch"]),
    ("svc-datausage", &["DusmSvc"]),
    ("svc-autorun", &["ShellHWDetection"]),
    ("svc-driverupd", &["DsmSvc"]),
    ("svc-clipboard", &["cbdhsvc"]),
    ("svc-store", &["InstallService", "ClipSVC"]),
    ("svc-msa", &["wlidsvc", "TokenBroker"]),
    ("svc-xbox", &["XblAuthManager", "XblGameSave", "XboxGipSvc", "XboxNetApiSvc"]),
    ("svc-defrag", &["defragsvc"]),
];

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxValueEntry {
    #[serde(default)]
    pub value_types: Vec<String>,
    #[serde(default)]
    pub value: Option<Value>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxTweak {
    #[serde(default)]
    pub tweak_type: String,
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub key: Option<String>,
    #[serde(default)]
    pub value_format: Option<String>,
    #[serde(default)]
    pub values: Vec<BxValueEntry>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxItem {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub tweaks: Vec<BxTweak>,
}

fn bx_database() -> &'static HashMap<String, Vec<BxItem>> {
    static DB: OnceLock<HashMap<String, Vec<BxItem>>> = OnceLock::new();
    DB.get_or_init(|| {
        let mut map = HashMap::new();
        let root = app_assets_root().join("TweakDb");
        for &(sec_id, file_stem) in BX_SECTIONS {
            let p = root.join(format!("{file_stem}.json"));
            if let Ok(raw) = std::fs::read_to_string(&p) {
                if let Ok(items) = serde_json::from_str::<Vec<BxItem>>(&raw) {
                    map.insert(sec_id.to_string(), items);
                }
            }
        }
        map
    })
}

pub fn find_bx_item(section_id: &str, name: &str) -> Option<&'static BxItem> {
    bx_database()
        .get(section_id)?
        .iter()
        .find(|i| i.name.eq_ignore_ascii_case(name))
}

pub fn find_bx_service_group(group_id: &str) -> Option<&'static [&'static str]> {
    BX_SERVICE_GROUPS
        .iter()
        .find(|(id, _)| id.eq_ignore_ascii_case(group_id))
        .map(|(_, svcs)| *svcs)
}

fn val_to_str(v: &Option<Value>) -> String {
    match v {
        Some(Value::String(s)) => s.clone(),
        Some(Value::Number(n)) => n.to_string(),
        Some(Value::Bool(b)) => b.to_string(),
        _ => String::new(),
    }
}

fn bx_meta() -> &'static serde_json::Map<String, Value> {
    static META: OnceLock<serde_json::Map<String, Value>> = OnceLock::new();
    META.get_or_init(|| {
        let p = app_assets_root().join("TweakDb").join("meta.json");
        std::fs::read_to_string(&p)
            .ok()
            .and_then(|raw| serde_json::from_str::<Value>(&raw).ok())
            .and_then(|v| v.as_object().cloned())
            .unwrap_or_default()
    })
}

fn is_meta_gear_item(name: &str) -> bool {
    bx_meta()
        .get(name)
        .and_then(|v| v.get("g"))
        .and_then(Value::as_str)
        .map(|g| g.eq_ignore_ascii_case("multi"))
        .unwrap_or(false)
}

fn query_task_disabled(path: &str) -> Option<bool> {
    let tn = if path.starts_with('\\') {
        path.to_string()
    } else {
        format!("\\{path}")
    };
    let (code, out, _) = run_cmd("schtasks.exe", &["/Query", "/TN", &tn, "/FO", "LIST"]).ok()?;
    if code != 0 {
        return None;
    }
    for line in out.lines() {
        let low = line.to_ascii_lowercase();
        if low.contains("status:") || line.contains("状态:") {
            return Some(low.contains("disabled") || line.contains("已禁用"));
        }
    }
    None
}

fn query_wevt_disabled(channel: &str) -> Option<bool> {
    let (code, out, _) = run_cmd("wevtutil.exe", &["gl", channel]).ok()?;
    if code != 0 {
        return None;
    }
    for line in out.lines() {
        let t = line.trim().to_ascii_lowercase();
        if let Some(rest) = t.strip_prefix("enabled:") {
            return Some(rest.trim() == "false");
        }
    }
    None
}

fn query_appx_absent(pattern: &str) -> Option<bool> {
    let safe = pattern.replace('\'', "''");
    let cmd = format!(
        "if (Get-AppxPackage -Name '*{safe}*' -ErrorAction SilentlyContinue) {{ 'PRESENT' }} else {{ 'ABSENT' }}"
    );
    let (code, out, _) = run_cmd(
        "powershell.exe",
        &["-NoProfile", "-NonInteractive", "-Command", &cmd],
    )
    .ok()?;
    if code != 0 {
        return None;
    }
    Some(out.trim().eq_ignore_ascii_case("ABSENT"))
}

pub fn read_bx_item_state(item: &BxItem) -> &'static str {
    let mut matched = 0usize;
    let mut total = 0usize;
    for t in &item.tweaks {
        match t.tweak_type.as_str() {
            "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ" => {
                let Some((hive, sub)) = split_reg_path(&t.path) else {
                    continue;
                };
                let Some(ref key) = t.key else {
                    continue;
                };
                let Some(opt) = t.values.iter().find(|v| {
                    v.value_types
                        .iter()
                        .any(|vt| vt.eq_ignore_ascii_case("OPTIMIZED") || vt.eq_ignore_ascii_case("ON"))
                }) else {
                    continue;
                };
                total += 1;
                let expected = val_to_str(&opt.value);
                if t.tweak_type == "REG_SZ" || t.tweak_type == "REG_EXPAND_SZ" {
                    let cur = reg_read_string(hive, &sub, key);
                    if (expected.eq_ignore_ascii_case("Null") && cur.is_none())
                        || cur.as_deref() == Some(expected.as_str())
                    {
                        matched += 1;
                    }
                } else {
                    let cur = reg_read_dword(hive, &sub, key);
                    if expected.eq_ignore_ascii_case("Null") {
                        if cur.is_none() {
                            matched += 1;
                        }
                    } else {
                        let radix = if t
                            .value_format
                            .as_deref()
                            .map(|f| f.eq_ignore_ascii_case("HEX"))
                            .unwrap_or(false)
                        {
                            16
                        } else {
                            10
                        };
                        if let Ok(exp_num) = u32::from_str_radix(&expected, radix) {
                            if cur == Some(exp_num) {
                                matched += 1;
                            }
                        }
                    }
                }
            }
            "TASK" => {
                if let Some(disabled) = query_task_disabled(&t.path) {
                    total += 1;
                    if disabled {
                        matched += 1;
                    }
                }
            }
            "WEVT" => {
                if let Some(disabled) = query_wevt_disabled(&t.path) {
                    total += 1;
                    if disabled {
                        matched += 1;
                    }
                }
            }
            "APPX" => {
                if let Some(absent) = query_appx_absent(&t.path) {
                    total += 1;
                    if absent {
                        matched += 1;
                    }
                }
            }
            "SVC" | "SERVICE" => {
                let svc = query_service(&t.path);
                if svc.exists {
                    total += 1;
                    if svc.start_type == 4 {
                        matched += 1;
                    }
                }
            }
            _ => {}
        }
    }
    if total == 0 {
        "Unknown"
    } else if matched == total {
        "On"
    } else if matched == 0 {
        "Off"
    } else {
        "Mixed"
    }
}

pub fn get_bx_gear_info(item: &BxItem) -> Option<Value> {
    if !is_meta_gear_item(&item.name) || item.tweaks.len() != 1 {
        return None;
    }
    let op = &item.tweaks[0];
    if !matches!(op.tweak_type.as_str(), "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ")
        || op.values.len() < 2
    {
        return None;
    }
    let (hive, sub) = split_reg_path(&op.path)?;
    let key = op.key.as_ref()?;
    let cur_str = if op.tweak_type == "REG_SZ" || op.tweak_type == "REG_EXPAND_SZ" {
        reg_read_string(hive, &sub, key)
    } else {
        reg_read_dword(hive, &sub, key).map(|d| d.to_string())
    };
    let mut options = Vec::new();
    let mut current_index: i32 = -1;
    for (idx, entry) in op.values.iter().enumerate() {
        let val = val_to_str(&entry.value);
        if val.is_empty() {
            continue;
        }
        let tag = entry.value_types.first().map(String::as_str).unwrap_or("");
        let label = match tag.to_ascii_uppercase().as_str() {
            "OPTIMIZED" => format!("最优（{val}）"),
            "DEFAULT" => format!("默认（{val}）"),
            "FAST" | "SMOOTH" => format!("流畅（{val}）"),
            _ if !tag.is_empty() => format!("{tag}（{val}）"),
            _ => val.clone(),
        };
        let is_match = if val.eq_ignore_ascii_case("Null") {
            cur_str.is_none()
        } else {
            cur_str.as_deref().map(|c| c.eq_ignore_ascii_case(&val)).unwrap_or(false)
        };
        if is_match && current_index < 0 {
            current_index = idx as i32;
        }
        options.push(json!({ "label": label, "value": val }));
    }
    if options.is_empty() {
        None
    } else {
        Some(json!({
            "options": options,
            "currentIndex": current_index
        }))
    }
}

pub fn apply_bx_gear(item: &BxItem, gear_index: usize) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    if !is_meta_gear_item(&item.name) || item.tweaks.len() != 1 {
        return OperationResult::fail(format!("条目 {} 不是多档位配置。", item.name));
    }
    let op = &item.tweaks[0];
    let Some(entry) = op.values.get(gear_index) else {
        return OperationResult::fail("档位下标超出范围，已拒绝执行。");
    };
    let mut backups = match load_bx_backups() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("备份文件读取失败，已拒绝写入：{e}")),
    };
    let Some((hive, sub)) = split_reg_path(&op.path) else {
        return OperationResult::fail("无效的注册表路径。");
    };
    let Some(ref key) = op.key else {
        return OperationResult::fail("缺少注册表值名。");
    };
    let id = format!("{}|{key}", op.path.to_uppercase());
    if !backups.iter().any(|b| b.id.eq_ignore_ascii_case(&id)) {
        let (vk, data) = if op.tweak_type == "REG_SZ" || op.tweak_type == "REG_EXPAND_SZ" {
            match reg_read_string(hive, &sub, key) {
                Some(s) => (1, Some(s)),
                None => (0, None),
            }
        } else {
            match reg_read_dword(hive, &sub, key) {
                Some(d) => (4, Some(d.to_string())),
                None => (0, None),
            }
        };
        backups.push(BxBackupEntry {
            kind: "Reg".to_string(),
            id,
            key_path: op.path.clone(),
            value_name: key.clone(),
            value_kind: vk,
            data,
            string_data: None,
        });
        let _ = save_bx_backups(&backups);
    }
    let val_str = val_to_str(&entry.value);
    if val_str.eq_ignore_ascii_case("Null") {
        let _ = reg_delete_value(hive, &sub, key);
    } else if op.tweak_type == "REG_SZ" || op.tweak_type == "REG_EXPAND_SZ" {
        if let Err(e) = reg_write_string(hive, &sub, key, &val_str, op.tweak_type == "REG_EXPAND_SZ") {
            return OperationResult::fail(e);
        }
    } else {
        let radix = if op.value_format.as_deref().map(|f| f.eq_ignore_ascii_case("HEX")).unwrap_or(false) {
            16
        } else {
            10
        };
        match u32::from_str_radix(&val_str, radix) {
            Ok(num) => {
                if let Err(e) = reg_write_dword(hive, &sub, key, num) {
                    return OperationResult::fail(e);
                }
            }
            Err(_) => return OperationResult::fail(format!("档位值格式无效：{val_str}")),
        }
    }
    OperationResult::ok(format!("已将 {} 切换为档位 #{gear_index}（值={val_str}）。", item.name))
}

fn bx_backup_path() -> PathBuf {
    app_data_root().join("optimize_backup.json")
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BxBackupEntry {
    pub kind: String,
    pub id: String,
    pub key_path: String,
    pub value_name: String,
    pub value_kind: i32,
    pub data: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub string_data: Option<Vec<String>>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase")]
struct BxBackupFile {
    #[serde(default)]
    entries: Vec<BxBackupEntry>,
}

fn load_bx_backups() -> Result<Vec<BxBackupEntry>, String> {
    let p = bx_backup_path();
    if !p.exists() {
        return Ok(Vec::new());
    }
    let raw = std::fs::read_to_string(&p).map_err(|e| e.to_string())?;
    let parsed: BxBackupFile = serde_json::from_str(&raw).map_err(|e| e.to_string())?;
    Ok(parsed.entries)
}

fn save_bx_backups(entries: &[BxBackupEntry]) -> Result<(), String> {
    let file = BxBackupFile {
        entries: entries.to_vec(),
    };
    let txt = serde_json::to_string_pretty(&file).map_err(|e| e.to_string())?;
    atomic_write(&bx_backup_path(), &txt)
}

pub fn get_bx_backup_status() -> Value {
    match load_bx_backups() {
        Ok(entries) => {
            let camel_entries: Vec<Value> = entries
                .iter()
                .map(|e| {
                    json!({
                        "kind": e.kind,
                        "id": e.id,
                        "keyPath": e.key_path,
                        "valueName": e.value_name,
                        "valueKind": e.value_kind,
                        "data": e.data,
                        "stringData": e.string_data
                    })
                })
                .collect();
            json!({
                "readable": true,
                "count": camel_entries.len(),
                "error": "",
                "entries": camel_entries
            })
        }
        Err(e) => json!({
            "readable": false,
            "count": 0,
            "error": e,
            "entries": []
        }),
    }
}

pub fn apply_bx_item(item: &BxItem, turn_on: bool) -> OperationResult {
    if !is_elevated() {
        return OperationResult::fail(NOT_ELEVATED_MSG);
    }
    let mut backups = match load_bx_backups() {
        Ok(b) => b,
        Err(e) => return OperationResult::fail(format!("备份文件读取失败，已拒绝写入：{e}")),
    };
    let target_tag = if turn_on { "OPTIMIZED" } else { "DEFAULT" };
    let mut applied = 0usize;
    for t in &item.tweaks {
        match t.tweak_type.as_str() {
            "TASK" => {
                let tn = if t.path.starts_with('\\') {
                    t.path.clone()
                } else {
                    format!("\\{}", t.path)
                };
                let id = format!("TASK|{}", tn.to_uppercase());
                if turn_on && !backups.iter().any(|b| b.id.eq_ignore_ascii_case(&id)) {
                    let was_disabled = query_task_disabled(&tn).unwrap_or(false);
                    backups.push(BxBackupEntry {
                        kind: "Task".to_string(),
                        id,
                        key_path: tn.clone(),
                        value_name: String::new(),
                        value_kind: if was_disabled { 0 } else { 1 },
                        data: None,
                        string_data: None,
                    });
                    let _ = save_bx_backups(&backups);
                }
                let flag = if turn_on { "/DISABLE" } else { "/ENABLE" };
                if let Ok((0, _, _)) = run_cmd("schtasks.exe", &["/Change", "/TN", &tn, flag]) {
                    applied += 1;
                }
                continue;
            }
            "WEVT" => {
                let id = format!("WEVT|{}", t.path.to_uppercase());
                if turn_on && !backups.iter().any(|b| b.id.eq_ignore_ascii_case(&id)) {
                    let was_disabled = query_wevt_disabled(&t.path).unwrap_or(false);
                    backups.push(BxBackupEntry {
                        kind: "Wevt".to_string(),
                        id,
                        key_path: t.path.clone(),
                        value_name: String::new(),
                        value_kind: if was_disabled { 0 } else { 1 },
                        data: None,
                        string_data: None,
                    });
                    let _ = save_bx_backups(&backups);
                }
                let flag = if turn_on { "/e:false" } else { "/e:true" };
                if let Ok((0, _, _)) = run_cmd("wevtutil.exe", &["sl", &t.path, flag]) {
                    applied += 1;
                }
                continue;
            }
            "APPX" => {
                if turn_on {
                    let safe = t.path.replace('\'', "''");
                    let cmd = format!(
                        "Get-AppxPackage -Name '*{safe}*' -AllUsers -ErrorAction SilentlyContinue | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue"
                    );
                    let _ = run_cmd("powershell.exe", &["-NoProfile", "-NonInteractive", "-Command", &cmd]);
                    applied += 1;
                }
                continue;
            }
            "SVC" | "SERVICE" => {
                let svc = query_service(&t.path);
                if svc.exists {
                    let id = format!("SVC|{}", t.path.to_uppercase());
                    if turn_on && !backups.iter().any(|b| b.id.eq_ignore_ascii_case(&id)) {
                        backups.push(BxBackupEntry {
                            kind: "Service".to_string(),
                            id,
                            key_path: t.path.clone(),
                            value_name: String::new(),
                            value_kind: svc.start_type as i32,
                            data: None,
                            string_data: None,
                        });
                        let _ = save_bx_backups(&backups);
                    }
                    let target_start = if turn_on { 4 } else { 3 };
                    if set_service_start_and_state(&t.path, target_start, turn_on, false).is_ok() {
                        applied += 1;
                    }
                }
                continue;
            }
            "REG" | "REG_DWORD" | "REG_SZ" | "REG_EXPAND_SZ" | "REG_BINARY" => {}
            _ => continue,
        }
        let Some((hive, sub)) = split_reg_path(&t.path) else {
            continue;
        };
        let Some(ref key) = t.key else {
            continue;
        };
        let Some(entry) = t.values.iter().find(|v| {
            v.value_types
                .iter()
                .any(|vt| vt.eq_ignore_ascii_case(target_tag))
        }) else {
            continue;
        };
        let val_str = val_to_str(&entry.value);
        let id = format!("{}|{key}", t.path.to_uppercase());
        if turn_on && !backups.iter().any(|b| b.id.eq_ignore_ascii_case(&id)) {
            let (vk, data) = if t.tweak_type == "REG_SZ" || t.tweak_type == "REG_EXPAND_SZ" {
                match reg_read_string(hive, &sub, key) {
                    Some(s) => (1, Some(s)),
                    None => (0, None),
                }
            } else {
                match reg_read_dword(hive, &sub, key) {
                    Some(d) => (4, Some(d.to_string())),
                    None => (0, None),
                }
            };
            backups.push(BxBackupEntry {
                kind: "Reg".to_string(),
                id,
                key_path: t.path.clone(),
                value_name: key.clone(),
                value_kind: vk,
                data,
                string_data: None,
            });
            let _ = save_bx_backups(&backups);
        }
        if val_str.eq_ignore_ascii_case("Null") {
            let _ = reg_delete_value(hive, &sub, key);
            applied += 1;
        } else if t.tweak_type == "REG_SZ" || t.tweak_type == "REG_EXPAND_SZ" {
            if let Err(e) = reg_write_string(hive, &sub, key, &val_str, t.tweak_type == "REG_EXPAND_SZ") {
                return OperationResult::fail(e);
            }
            applied += 1;
        } else if t.tweak_type == "REG_BINARY" {
            let bytes: Vec<u8> = (0..val_str.len())
                .step_by(2)
                .filter_map(|i| val_str.get(i..i + 2).and_then(|h| u8::from_str_radix(h, 16).ok()))
                .collect();
            if let Err(e) = reg_write_binary(hive, &sub, key, &bytes) {
                return OperationResult::fail(e);
            }
            applied += 1;
        } else {
            let radix = if t.value_format.as_deref().map(|f| f.eq_ignore_ascii_case("HEX")).unwrap_or(false) {
                16
            } else {
                10
            };
            if let Ok(num) = u32::from_str_radix(&val_str, radix) {
                if let Err(e) = reg_write_dword(hive, &sub, key, num) {
                    return OperationResult::fail(e);
                }
                applied += 1;
            }
        }
    }
    OperationResult::ok(format!("已应用条目 {}（处理 {} 项操作）。", item.name, applied))
}

pub fn restore_all_bx_backups() -> Value {
    let backups = match load_bx_backups() {
        Ok(b) => b,
        Err(e) => {
            return json!({
                "restored": 0,
                "failed": 1,
                "errors": [format!("读取扩展库备份失败：{e}")]
            })
        }
    };
    let mut restored = 0i32;
    let mut failed = 0i32;
    let mut errors = Vec::new();
    let mut remaining = Vec::new();
    for entry in backups {
        if entry.kind.eq_ignore_ascii_case("Reg") {
            let ok = if let Some((hive, sub)) = split_reg_path(&entry.key_path) {
                if entry.value_kind == 0 {
                    reg_delete_value(hive, &sub, &entry.value_name).is_ok()
                } else if entry.value_kind == 4 {
                    entry
                        .data
                        .as_deref()
                        .and_then(|s| s.parse::<u32>().ok())
                        .map(|n| reg_write_dword(hive, &sub, &entry.value_name, n).is_ok())
                        .unwrap_or(false)
                } else {
                    reg_write_string(
                        hive,
                        &sub,
                        &entry.value_name,
                        entry.data.as_deref().unwrap_or(""),
                        entry.value_kind == 2,
                    )
                    .is_ok()
                }
            } else {
                false
            };
            if ok {
                restored += 1;
            } else {
                failed += 1;
                errors.push(format!("恢复注册表失败：{}", entry.id));
                remaining.push(entry);
            }
        } else if entry.kind.eq_ignore_ascii_case("Service") {
            let st = if entry.value_kind > 0 {
                entry.value_kind as u32
            } else {
                3
            };
            if set_service_start_and_state(&entry.key_path, st, false, false).is_ok() {
                restored += 1;
            } else {
                failed += 1;
                errors.push(format!("恢复服务失败：{}", entry.key_path));
                remaining.push(entry);
            }
        } else if entry.kind.eq_ignore_ascii_case("Task") {
            let flag = if entry.value_kind == 0 { "/DISABLE" } else { "/ENABLE" };
            if matches!(run_cmd("schtasks.exe", &["/Change", "/TN", &entry.key_path, flag]), Ok((0, _, _))) {
                restored += 1;
            } else {
                failed += 1;
                errors.push(format!("恢复计划任务失败：{}", entry.key_path));
                remaining.push(entry);
            }
        } else if entry.kind.eq_ignore_ascii_case("Wevt") {
            let flag = if entry.value_kind == 0 { "/e:false" } else { "/e:true" };
            if matches!(run_cmd("wevtutil.exe", &["sl", &entry.key_path, flag]), Ok((0, _, _))) {
                restored += 1;
            } else {
                failed += 1;
                errors.push(format!("恢复事件日志通道失败：{}", entry.key_path));
                remaining.push(entry);
            }
        } else {
            restored += 1;
        }
    }
    let _ = save_bx_backups(&remaining);
    json!({
        "restored": restored,
        "failed": failed,
        "errors": errors
    })
}

// ---------------- Defender Guard ----------------

#[derive(Debug, Clone, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct DefenderGuardConfig {
    #[serde(default)]
    status_query: String,
    #[serde(default)]
    av_products_query: String,
    #[serde(default)]
    enable_realtime_cmd: String,
    #[serde(default)]
    start_protection_service_cmd: String,
    #[serde(default)]
    exclusions_query: String,
    #[serde(default)]
    add_exclusion_cmd: String,
    #[serde(default)]
    remove_exclusion_cmd: String,
    #[serde(default)]
    av_product_ignore_names: Vec<String>,
    #[serde(default)]
    intercept_targets: Vec<String>,
    #[serde(default)]
    defender_off_targets: Vec<String>,
}

fn strip_json_line_comments(raw: &str) -> String {
    raw.lines()
        .filter(|line| !line.trim_start().starts_with("//"))
        .collect::<Vec<_>>()
        .join("\n")
}

fn defender_config() -> &'static DefenderGuardConfig {
    static CFG: OnceLock<DefenderGuardConfig> = OnceLock::new();
    CFG.get_or_init(|| {
        let p = app_assets_root().join("TweakDb").join("DefenderGuard.json");
        std::fs::read_to_string(&p)
            .ok()
            .map(|raw| strip_json_line_comments(&raw))
            .and_then(|clean| serde_json::from_str::<DefenderGuardConfig>(&clean).ok())
            .unwrap_or_default()
    })
}

fn defender_journal_path() -> PathBuf {
    app_data_root().join("defender_session.json")
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase")]
struct DefenderSessionJournal {
    #[serde(default)]
    paths: Vec<String>,
    #[serde(default)]
    report: Option<Value>,
}

pub fn has_defender_pending_session() -> bool {
    defender_journal_path().is_file()
}

fn load_defender_journal() -> DefenderSessionJournal {
    std::fs::read_to_string(defender_journal_path())
        .ok()
        .and_then(|s| serde_json::from_str::<DefenderSessionJournal>(&s).ok())
        .unwrap_or_default()
}

fn save_defender_journal(j: &DefenderSessionJournal) -> Result<(), String> {
    let txt = serde_json::to_string_pretty(j).map_err(|e| e.to_string())?;
    atomic_write(&defender_journal_path(), &txt)
}

fn run_ps(cmd: &str) -> Result<(i32, String, String), String> {
    run_cmd(
        "powershell.exe",
        &["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", cmd],
    )
}

fn query_defender_exclusions(cfg: &DefenderGuardConfig) -> Result<Vec<String>, String> {
    if cfg.exclusions_query.is_empty() {
        return Err("缺少 Defender 排除项核对命令。".to_string());
    }
    let (code, out, err) = run_ps(&cfg.exclusions_query)?;
    if code != 0 || out.trim().is_empty() {
        return Err(format!("无法核对 Defender 排除项（PowerShell 退出码 {code}）：{err}"));
    }
    let parsed: Value = serde_json::from_str(out.trim()).map_err(|e| e.to_string())?;
    let mut list = Vec::new();
    match parsed {
        Value::Array(arr) => {
            for v in arr {
                if let Some(s) = v.as_str() {
                    if !s.is_empty() {
                        list.push(s.to_string());
                    }
                }
            }
        }
        Value::String(s) if !s.is_empty() => list.push(s),
        _ => {}
    }
    Ok(list)
}

fn query_defender_status_ps(cfg: &DefenderGuardConfig) -> Option<(bool, bool, Option<bool>)> {
    if cfg.status_query.is_empty() {
        return None;
    }
    let (code, out, _) = run_ps(&cfg.status_query).ok()?;
    if code != 0 {
        return None;
    }
    let v: Value = serde_json::from_str(out.trim()).ok()?;
    let av = v.get("av").and_then(Value::as_bool)?;
    let rtp = v.get("rtp").and_then(Value::as_bool)?;
    let tamper = v.get("tamper").and_then(Value::as_bool);
    Some((av, rtp, tamper))
}

pub fn defender_protection_state() -> (bool, bool) {
    let cfg = defender_config();
    if let Some((_, rtp, tamper)) = query_defender_status_ps(cfg) {
        return (rtp, tamper.unwrap_or(false));
    }
    let rt_disabled = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows Defender\Real-Time Protection",
        "DisableRealtimeMonitoring",
    ) == Some(1);
    let tamper = reg_read_dword(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows Defender\Features",
        "TamperProtection",
    )
    .map(|v| (v & 1) != 0)
    .unwrap_or(false);
    (!rt_disabled, tamper)
}

fn query_third_party_av(cfg: &DefenderGuardConfig) -> Vec<String> {
    if cfg.av_products_query.is_empty() {
        return Vec::new();
    }
    let Ok((_, out, _)) = run_ps(&cfg.av_products_query) else {
        return Vec::new();
    };
    let mut res = Vec::new();
    for line in out.lines() {
        let name = line.trim();
        if name.is_empty() {
            continue;
        }
        if cfg
            .av_product_ignore_names
            .iter()
            .any(|ig| ig.eq_ignore_ascii_case(name))
        {
            continue;
        }
        if !res.iter().any(|x: &String| x.eq_ignore_ascii_case(name)) {
            res.push(name.to_string());
        }
    }
    res
}

fn defender_candidate_paths() -> Vec<String> {
    let mut paths = Vec::new();
    let app_root = app_assets_root()
        .parent()
        .map(|p| p.to_string_lossy().trim_end_matches(['\\', '/']).to_string())
        .unwrap_or_default();
    if !app_root.is_empty() {
        paths.push(app_root);
    }
    let data_dir = app_data_root()
        .to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_string();
    if !data_dir.is_empty() && !paths.iter().any(|p| p.eq_ignore_ascii_case(&data_dir)) {
        paths.push(data_dir);
    }
    paths
}

pub fn defender_preflight(items: &[Value]) -> Option<Value> {
    let cfg = defender_config();
    let mut sec_names = Vec::new();
    let mut def_off = false;
    let mut def_restore = false;
    for item in items {
        let name = item.get("name").and_then(Value::as_str).unwrap_or("");
        let ops = item.get("ops").and_then(Value::as_str).unwrap_or("");
        let turn_on = item.get("turnOn").and_then(Value::as_bool).unwrap_or(true);
        let text = ops.to_ascii_lowercase();
        let fallback_text = format!("{name} {ops}").to_ascii_lowercase();
        let hit_intercept = if !cfg.intercept_targets.is_empty() {
            cfg.intercept_targets.iter().any(|t| text.contains(t))
        } else {
            fallback_text.contains("defender")
                || fallback_text.contains("security")
                || fallback_text.contains("antivirus")
        };
        if !hit_intercept {
            continue;
        }
        sec_names.push(name.to_string());
        let hit_off = if !cfg.defender_off_targets.is_empty() {
            cfg.defender_off_targets.iter().any(|t| text.contains(t))
        } else {
            fallback_text.contains("defender")
        };
        if hit_off {
            if turn_on {
                def_off = true;
            } else {
                def_restore = true;
            }
        }
    }
    if sec_names.is_empty() {
        return None;
    }
    let (present, rt_on, tamper_on) = match query_defender_status_ps(cfg) {
        Some((av, rtp, tamper)) => (av, rtp, tamper.unwrap_or(false)),
        None => {
            let (rtp, tamper) = defender_protection_state();
            (query_service("WinDefend").exists, rtp, tamper)
        }
    };
    let third_party = query_third_party_av(cfg);
    let report = json!({
        "securityItemNames": sec_names,
        "defenderPresent": present,
        "initialRealTimeProtectionOn": rt_on,
        "tamperProtectionOn": tamper_on,
        "thirdPartyAvNames": third_party,
        "defenderOffTweakInBatch": def_off,
        "defenderRestoreTweakInBatch": def_restore,
        "exclusionPaths": defender_candidate_paths()
    });
    let mut journal = load_defender_journal();
    journal.report = Some(report.clone());
    let _ = save_defender_journal(&journal);
    Some(report)
}

pub fn defender_add_session_exclusions() -> Result<(), String> {
    let cfg = defender_config();
    if cfg.add_exclusion_cmd.is_empty() {
        return Err("缺少 Defender 排除项命令。".to_string());
    }
    let mut journal = load_defender_journal();
    let existing = query_defender_exclusions(cfg)?;
    for path in defender_candidate_paths() {
        if existing.iter().any(|e| e.eq_ignore_ascii_case(&path)) {
            continue;
        }
        if !journal.paths.iter().any(|p| p.eq_ignore_ascii_case(&path)) {
            journal.paths.push(path.clone());
        }
        save_defender_journal(&journal)?;
        let ps = cfg.add_exclusion_cmd.replace("{0}", &path.replace('\'', "''"));
        let (code, _, err) = run_ps(&ps)?;
        if code != 0 {
            return Err(format!("Defender 排除项添加失败（退出码 {code}）：{err}"));
        }
        let after = query_defender_exclusions(cfg)?;
        if !after.iter().any(|e| e.eq_ignore_ascii_case(&path)) {
            return Err("Defender 排除项添加未通过复核，已保留恢复记录。".to_string());
        }
    }
    Ok(())
}

pub fn defender_post_apply(batch_not_started: bool) -> Value {
    let cfg = defender_config();
    let mut journal = load_defender_journal();
    if batch_not_started {
        if let Some(ref mut rep) = journal.report {
            rep["defenderOffTweakInBatch"] = json!(false);
            rep["defenderRestoreTweakInBatch"] = json!(false);
            let _ = save_defender_journal(&journal);
        }
    }

    // Remove only exclusions tracked in our journal
    if !journal.paths.is_empty() {
        match query_defender_exclusions(cfg) {
            Ok(existing) => {
                let mut remaining = Vec::new();
                for path in &journal.paths {
                    if existing.iter().any(|e| e.eq_ignore_ascii_case(path)) {
                        if cfg.remove_exclusion_cmd.is_empty() {
                            remaining.push(path.clone());
                            continue;
                        }
                        let ps = cfg
                            .remove_exclusion_cmd
                            .replace("{0}", &path.replace('\'', "''"));
                        let _ = run_ps(&ps);
                        let still_there = query_defender_exclusions(cfg)
                            .map(|list| list.iter().any(|e| e.eq_ignore_ascii_case(path)))
                            .unwrap_or(true);
                        if still_there {
                            remaining.push(path.clone());
                        }
                    }
                }
                journal.paths = remaining;
                let _ = save_defender_journal(&journal);
                if !journal.paths.is_empty() {
                    return json!({
                        "cleanupSucceeded": false,
                        "message": "Defender 临时排除项移除未确认，恢复记录保留。",
                        "remind": true,
                        "defenderLeftOff": false,
                        "requiresReboot": false
                    });
                }
            }
            Err(e) => {
                return json!({
                    "cleanupSucceeded": false,
                    "message": e,
                    "remind": true,
                    "defenderLeftOff": false,
                    "requiresReboot": false
                });
            }
        }
    }

    let mut remind = false;
    let mut defender_left_off = false;
    let mut message = "Defender 会话收尾已完成。".to_string();

    if let Some(ref rep) = journal.report {
        let present = rep.get("defenderPresent").and_then(Value::as_bool).unwrap_or(false);
        let init_rt = rep
            .get("initialRealTimeProtectionOn")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let off_in_batch = rep
            .get("defenderOffTweakInBatch")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let third_party = rep
            .get("thirdPartyAvNames")
            .and_then(Value::as_array)
            .map(|a| !a.is_empty())
            .unwrap_or(false);
        if present && init_rt {
            if off_in_batch {
                defender_left_off = true;
                remind = true;
                message = "临时排除项已复核清理；Defender 按本批意图保持关闭状态。".to_string();
            } else {
                let (cur_rt, _) = defender_protection_state();
                if !cur_rt {
                    if !cfg.start_protection_service_cmd.is_empty() {
                        let _ = run_ps(&cfg.start_protection_service_cmd);
                    }
                    if !cfg.enable_realtime_cmd.is_empty() {
                        let _ = run_ps(&cfg.enable_realtime_cmd);
                    }
                    let (after_rt, _) = defender_protection_state();
                    if !after_rt {
                        return json!({
                            "cleanupSucceeded": false,
                            "message": "Defender 实时保护恢复未通过复核，会话记录保留。",
                            "remind": true,
                            "defenderLeftOff": false,
                            "requiresReboot": false
                        });
                    }
                    remind = true;
                    message = "临时排除项已清理，实时保护已恢复。".to_string();
                } else {
                    remind = third_party;
                }
            }
        }
    }

    let _ = std::fs::remove_file(defender_journal_path());
    json!({
        "cleanupSucceeded": true,
        "message": message,
        "remind": remind,
        "defenderLeftOff": defender_left_off,
        "requiresReboot": false
    })
}
