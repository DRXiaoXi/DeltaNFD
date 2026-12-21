use crate::win_helpers::{
    is_service_running, read_smbios_board_info, reg_read_dword, run_hidden_command, RegHive,
};
use base64::Engine;
use serde::Serialize;
use serde_json::Value;
use std::time::Duration;
use windows_sys::Win32::System::Threading::IsProcessorFeaturePresent;

const PF_VIRT_FIRMWARE_ENABLED: u32 = 21;
const DEVICE_GUARD_POLICY_PATH: &str = r"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard";

const CONFLICT_FEATURES: &[(&str, &str)] = &[
    ("Microsoft-Hyper-V-All", "Hyper-V"),
    ("VirtualMachinePlatform", "虚拟机平台（WSL2 / WSA 依赖）"),
    ("HypervisorPlatform", "Windows 虚拟机监控程序平台"),
    ("Containers-DisposableClientVM", "Windows 沙盒"),
];

#[link(name = "ntdll")]
extern "system" {
    fn NtQuerySystemInformation(
        info_class: i32,
        buffer: *mut u8,
        buffer_len: u32,
        return_len: *mut u32,
    ) -> i32;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub enum AceVirtStatus {
    Pass,
    Fail,
    Warn,
    Unknown,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceVirtCheckItem {
    pub id: String,
    pub name: String,
    pub category: String,
    pub status: AceVirtStatus,
    pub detail: String,
    pub advice: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AceVirtualizationCheckResult {
    pub hardware: Vec<AceVirtCheckItem>,
    pub system: Vec<AceVirtCheckItem>,
    pub board_info: String,
    pub has_failure: bool,
    pub has_unknown: bool,
    pub has_warnings: bool,
    pub has_fixable_conflict: bool,
    pub all_pass: bool,
    pub overall_summary: String,
}

fn query_hypervisor_present() -> Option<bool> {
    #[cfg(target_arch = "x86_64")]
    {
        let res = std::arch::x86_64::__cpuid(1);
        Some((res.ecx & (1u32 << 31)) != 0)
    }
    #[cfg(not(target_arch = "x86_64"))]
    {
        None
    }
}

fn query_kernel_dma_protection() -> Option<bool> {
    let mut flag: u8 = 0;
    let mut len: u32 = 0;
    let status = unsafe { NtQuerySystemInformation(202, &mut flag, 1, &mut len) };
    if status == 0 && len == 1 && flag <= 1 {
        Some(flag == 1)
    } else {
        None
    }
}

pub(crate) fn parse_hypervisor_launch_type_from_bcdedit(stdout: &str) -> (bool, bool) {
    if stdout.trim().is_empty() {
        return (false, false);
    }
    for line in stdout.lines() {
        let mut parts = line.split_whitespace();
        if let Some(key) = parts.next() {
            if key.eq_ignore_ascii_case("hypervisorlaunchtype") {
                let val = parts.next().unwrap_or("");
                if val.eq_ignore_ascii_case("Off") {
                    return (true, true);
                }
                if val.eq_ignore_ascii_case("Auto") {
                    return (true, false);
                }
                return (false, false);
            }
        }
    }
    if stdout.to_ascii_lowercase().contains("winload") {
        (true, false)
    } else {
        (false, false)
    }
}

fn query_hypervisor_launch_type() -> (bool, bool) {
    let (code, stdout, _) =
        run_hidden_command("bcdedit.exe", &["/enum", "{current}"], Duration::from_secs(20));
    if code != 0 || stdout.trim().is_empty() {
        return (false, false);
    }
    parse_hypervisor_launch_type_from_bcdedit(&stdout)
}

fn run_ps_encoded(script: &str, timeout: Duration) -> (i32, String) {
    let full = format!("[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; {script}");
    let utf16: Vec<u8> = full.encode_utf16().flat_map(|c| c.to_le_bytes()).collect();
    let encoded = base64::engine::general_purpose::STANDARD.encode(&utf16);
    let sysdir = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let ps = format!(r"{sysdir}\System32\WindowsPowerShell\v1.0\powershell.exe");
    let (code, stdout, _) = run_hidden_command(
        &ps,
        &[
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            &encoded,
        ],
        timeout,
    );
    (code, stdout)
}

#[repr(C)]
#[derive(Clone, Copy)]
struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[repr(C)]
#[derive(Clone, Copy)]
struct ComVariant {
    vt: u16,
    r1: u16,
    r2: u16,
    r3: u16,
    val: usize,
    pad: usize,
}

impl ComVariant {
    const fn empty() -> Self {
        Self {
            vt: 0,
            r1: 0,
            r2: 0,
            r3: 0,
            val: 0,
            pad: 0,
        }
    }
}

#[link(name = "ole32")]
extern "system" {
    fn CoInitializeEx(reserved: *mut std::ffi::c_void, co_init: u32) -> i32;
    fn CoUninitialize();
    fn CoCreateInstance(
        rclsid: *const Guid,
        punk_outer: *mut std::ffi::c_void,
        cls_ctx: u32,
        riid: *const Guid,
        ppv: *mut *mut std::ffi::c_void,
    ) -> i32;
    fn CoSetProxyBlanket(
        proxy: *mut std::ffi::c_void,
        authn_svc: u32,
        authz_svc: u32,
        server_princ: *const u16,
        authn_level: u32,
        imp_level: u32,
        auth_info: *mut std::ffi::c_void,
        caps: u32,
    ) -> i32;
}

#[link(name = "oleaut32")]
extern "system" {
    fn SysAllocString(s: *const u16) -> *mut u16;
    fn SysFreeString(bstr: *mut u16);
    fn VariantClear(v: *mut ComVariant) -> i32;
    fn SafeArrayGetLBound(psa: *mut std::ffi::c_void, dim: u32, lbound: *mut i32) -> i32;
    fn SafeArrayGetUBound(psa: *mut std::ffi::c_void, dim: u32, ubound: *mut i32) -> i32;
    fn SafeArrayAccessData(psa: *mut std::ffi::c_void, data: *mut *mut std::ffi::c_void) -> i32;
    fn SafeArrayUnaccessData(psa: *mut std::ffi::c_void) -> i32;
}

unsafe fn com_release(p: *mut std::ffi::c_void) {
    if p.is_null() {
        return;
    }
    let vtbl = *(p as *const *const usize);
    let release: extern "system" fn(*mut std::ffi::c_void) -> u32 =
        std::mem::transmute(*vtbl.add(2));
    release(p);
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn evaluate_running_services(
    vbs: Option<i32>,
    nums: &[i32],
) -> (Option<i32>, Option<bool>, Option<bool>) {
    if nums.iter().any(|n| !(0..=7).contains(n)) {
        return (vbs, None, None);
    }
    if nums.contains(&0) && nums.iter().any(|&x| x != 0) {
        return (None, None, None);
    }
    let hvci = nums.contains(&2);
    let cred = nums.contains(&1);
    if matches!(vbs, Some(0 | 1)) && (hvci || cred) {
        return (None, None, None);
    }
    (vbs, Some(hvci), Some(cred))
}

fn try_query_device_guard_native() -> Option<(Option<i32>, Option<bool>, Option<bool>)> {
    const CLSID_WBEM_LOCATOR: Guid = Guid {
        data1: 0x4590_F811,
        data2: 0x1D3A,
        data3: 0x11D0,
        data4: [0x89, 0x1F, 0x00, 0xAA, 0x00, 0x4B, 0x2E, 0x24],
    };
    const IID_IWBEM_LOCATOR: Guid = Guid {
        data1: 0xDC12_A687,
        data2: 0x737F,
        data3: 0x11CF,
        data4: [0x88, 0x4D, 0x00, 0xAA, 0x00, 0x4B, 0x2E, 0x24],
    };
    const RPC_E_CHANGED_MODE: i32 = 0x8001_0106u32 as i32;

    unsafe {
        let hr_init = CoInitializeEx(std::ptr::null_mut(), 0);
        let should_uninit = hr_init >= 0;
        if hr_init < 0 && hr_init != RPC_E_CHANGED_MODE {
            return None;
        }
        let mut locator: *mut std::ffi::c_void = std::ptr::null_mut();
        let mut services: *mut std::ffi::c_void = std::ptr::null_mut();
        let mut enumerator: *mut std::ffi::c_void = std::ptr::null_mut();
        let mut obj: *mut std::ffi::c_void = std::ptr::null_mut();
        let mut bstr_ns: *mut u16 = std::ptr::null_mut();
        let mut bstr_wql: *mut u16 = std::ptr::null_mut();
        let mut bstr_query: *mut u16 = std::ptr::null_mut();

        let res = (|| -> Option<(Option<i32>, Option<bool>, Option<bool>)> {
            if CoCreateInstance(
                &CLSID_WBEM_LOCATOR,
                std::ptr::null_mut(),
                1,
                &IID_IWBEM_LOCATOR,
                &mut locator,
            ) < 0
                || locator.is_null()
            {
                return None;
            }
            let ns_w = to_wide_null(r"ROOT\Microsoft\Windows\DeviceGuard");
            bstr_ns = SysAllocString(ns_w.as_ptr());
            let loc_vtbl = *(locator as *const *const usize);
            let connect_server: extern "system" fn(
                *mut std::ffi::c_void,
                *mut u16,
                *mut u16,
                *mut u16,
                *mut u16,
                i32,
                *mut u16,
                *mut std::ffi::c_void,
                *mut *mut std::ffi::c_void,
            ) -> i32 = std::mem::transmute(*loc_vtbl.add(3));
            if connect_server(
                locator,
                bstr_ns,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut services,
            ) < 0
                || services.is_null()
            {
                return None;
            }
            let _ = CoSetProxyBlanket(
                services,
                10,
                0,
                std::ptr::null(),
                3,
                3,
                std::ptr::null_mut(),
                0,
            );

            let wql_w = to_wide_null("WQL");
            let q_w = to_wide_null(
                "SELECT VirtualizationBasedSecurityStatus, SecurityServicesRunning FROM Win32_DeviceGuard",
            );
            bstr_wql = SysAllocString(wql_w.as_ptr());
            bstr_query = SysAllocString(q_w.as_ptr());
            let svc_vtbl = *(services as *const *const usize);
            let exec_query: extern "system" fn(
                *mut std::ffi::c_void,
                *mut u16,
                *mut u16,
                i32,
                *mut std::ffi::c_void,
                *mut *mut std::ffi::c_void,
            ) -> i32 = std::mem::transmute(*svc_vtbl.add(20));
            if exec_query(
                services,
                bstr_wql,
                bstr_query,
                0x30,
                std::ptr::null_mut(),
                &mut enumerator,
            ) < 0
                || enumerator.is_null()
            {
                return None;
            }
            let enum_vtbl = *(enumerator as *const *const usize);
            let next: extern "system" fn(
                *mut std::ffi::c_void,
                i32,
                u32,
                *mut *mut std::ffi::c_void,
                *mut u32,
            ) -> i32 = std::mem::transmute(*enum_vtbl.add(4));
            let mut returned = 0u32;
            if next(enumerator, 10_000, 1, &mut obj, &mut returned) < 0
                || returned == 0
                || obj.is_null()
            {
                return None;
            }

            let obj_vtbl = *(obj as *const *const usize);
            let get_prop: extern "system" fn(
                *mut std::ffi::c_void,
                *const u16,
                i32,
                *mut ComVariant,
                *mut i32,
                *mut i32,
            ) -> i32 = std::mem::transmute(*obj_vtbl.add(4));

            let mut v_vbs = ComVariant::empty();
            let p_vbs = to_wide_null("VirtualizationBasedSecurityStatus");
            let vbs = if get_prop(
                obj,
                p_vbs.as_ptr(),
                0,
                &mut v_vbs,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ) >= 0
            {
                let raw = match v_vbs.vt {
                    3 | 19 => Some((v_vbs.val as u32) as i32),
                    _ => None,
                };
                VariantClear(&mut v_vbs);
                raw.filter(|n| (0..=2).contains(n))
            } else {
                VariantClear(&mut v_vbs);
                None
            };

            let mut v_run = ComVariant::empty();
            let p_run = to_wide_null("SecurityServicesRunning");
            let mut nums = Vec::new();
            let mut has_running = false;
            if get_prop(
                obj,
                p_run.as_ptr(),
                0,
                &mut v_run,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            ) >= 0
            {
                match v_run.vt {
                    // VT_EMPTY (0) or VT_NULL (1): when VBS is known, no running services -> HVCI=false
                    0 | 1 if vbs.is_some() => {
                        has_running = true;
                    }
                    3 | 19 => {
                        has_running = true;
                        nums.push((v_run.val as u32) as i32);
                    }
                    vt if (vt & 0x2000) != 0
                        && ((vt & 0x0FFF) == 3 || (vt & 0x0FFF) == 19)
                        && v_run.val != 0 =>
                    {
                        let psa = v_run.val as *mut std::ffi::c_void;
                        let (mut lb, mut ub) = (0i32, -1i32);
                        if SafeArrayGetLBound(psa, 1, &mut lb) >= 0
                            && SafeArrayGetUBound(psa, 1, &mut ub) >= 0
                        {
                            if ub < lb {
                                // Empty SAFEARRAY (e.g. lb=0, ub=-1) means 0 running services -> HVCI=false!
                                has_running = true;
                            } else if (ub - lb) < 64 {
                                let mut data: *mut std::ffi::c_void = std::ptr::null_mut();
                                if SafeArrayAccessData(psa, &mut data) >= 0 {
                                    has_running = true;
                                    let slice = std::slice::from_raw_parts(
                                        data as *const i32,
                                        (ub - lb + 1) as usize,
                                    );
                                    nums.extend_from_slice(slice);
                                    SafeArrayUnaccessData(psa);
                                }
                            }
                        }
                    }
                    _ => {}
                }
            }
            VariantClear(&mut v_run);

            if has_running {
                Some(evaluate_running_services(vbs, &nums))
            } else {
                Some((vbs, None, None))
            }
        })();

        if !bstr_query.is_null() {
            SysFreeString(bstr_query);
        }
        if !bstr_wql.is_null() {
            SysFreeString(bstr_wql);
        }
        if !bstr_ns.is_null() {
            SysFreeString(bstr_ns);
        }
        com_release(obj);
        com_release(enumerator);
        com_release(services);
        com_release(locator);
        if should_uninit {
            CoUninitialize();
        }
        res
    }
}

pub(crate) fn parse_device_guard_json(
    stdout: &str,
) -> (Option<i32>, Option<bool>, Option<bool>) {
    let Ok(val) = serde_json::from_str::<Value>(stdout.trim()) else {
        return (None, None, None);
    };
    let vbs = val
        .get("vbs")
        .and_then(Value::as_i64)
        .and_then(|n| if (0..=2).contains(&n) { Some(n as i32) } else { None });
    match val.get("running") {
        Some(Value::Array(arr)) => {
            // Handle PowerShell `@($null)` producing `[null]` cleanly when VBS is known
            if arr.iter().all(Value::is_null) {
                return if vbs.is_some() {
                    evaluate_running_services(vbs, &[])
                } else {
                    (None, None, None)
                };
            }
            let mut nums = Vec::new();
            for v in arr {
                let Some(n) = v.as_i64().filter(|n| (0..=7).contains(n)) else {
                    return (vbs, None, None);
                };
                nums.push(n as i32);
            }
            evaluate_running_services(vbs, &nums)
        }
        Some(Value::Null) | None if vbs.is_some() => evaluate_running_services(vbs, &[]),
        Some(Value::Number(n)) => {
            if let Some(i) = n.as_i64().filter(|i| (0..=7).contains(i)) {
                evaluate_running_services(vbs, &[i as i32])
            } else {
                (vbs, None, None)
            }
        }
        _ => (vbs, None, None),
    }
}

fn query_device_guard() -> (Option<i32>, Option<bool>, Option<bool>) {
    if let Some(native) = try_query_device_guard_native() {
        return native;
    }
    let script = "$ErrorActionPreference='Stop'; \
        $dg = Get-CimInstance -Namespace root\\Microsoft\\Windows\\DeviceGuard -ClassName Win32_DeviceGuard | Select-Object -First 1; \
        @{vbs=$dg.VirtualizationBasedSecurityStatus; running=@($dg.SecurityServicesRunning | Where-Object { $null -ne $_ })} | ConvertTo-Json -Compress";
    let (code, stdout) = run_ps_encoded(script, Duration::from_secs(25));
    if code != 0 || stdout.trim().is_empty() {
        return (None, None, None);
    }
    parse_device_guard_json(&stdout)
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum FeatureState {
    Enabled,
    Disabled,
    Pending,
    NotPresent,
    Unknown,
}

fn query_conflict_features() -> Vec<(&'static str, &'static str, FeatureState)> {
    let names = CONFLICT_FEATURES
        .iter()
        .map(|(f, _)| format!("\"{f}\""))
        .collect::<Vec<_>>()
        .join(",");
    let script = format!(
        "$ErrorActionPreference='Stop'; $wanted = @({names}); \
        $all = @(Get-WindowsOptionalFeature -Online); if ($all.Count -eq 0) {{ exit 1 }}; \
        $items = @($all | Where-Object {{ $wanted -contains $_.FeatureName }} | Select-Object FeatureName,@{{Name='State';Expression={{$_.State.ToString()}}}}); \
        @{{complete=$true; items=$items}} | ConvertTo-Json -Depth 4 -Compress"
    );
    let (code, stdout) = run_ps_encoded(&script, Duration::from_secs(45));
    let mut map = std::collections::HashMap::<String, FeatureState>::new();
    let mut complete = false;
    if code == 0 && !stdout.trim().is_empty() {
        if let Ok(val) = serde_json::from_str::<Value>(stdout.trim()) {
            if val.get("complete").and_then(Value::as_bool) == Some(true) {
                if let Some(rows) = val.get("items").and_then(Value::as_array) {
                    let mut ok = true;
                    for row in rows {
                        let Some(name) = row.get("FeatureName").and_then(Value::as_str) else {
                            ok = false;
                            break;
                        };
                        let state = match row.get("State").and_then(Value::as_str) {
                            Some("Enabled") => FeatureState::Enabled,
                            Some("Disabled" | "DisabledWithPayloadRemoved") => {
                                FeatureState::Disabled
                            }
                            Some("EnablePending" | "DisablePending") => FeatureState::Pending,
                            _ => FeatureState::Unknown,
                        };
                        map.insert(name.to_ascii_lowercase(), state);
                    }
                    complete = ok;
                }
            }
        }
    }
    CONFLICT_FEATURES
        .iter()
        .map(|&(id, label)| {
            let st = if !complete {
                FeatureState::Unknown
            } else {
                map.get(&id.to_ascii_lowercase())
                    .copied()
                    .unwrap_or(FeatureState::NotPresent)
            };
            (id, label, st)
        })
        .collect()
}

pub fn run_virtualization_check() -> AceVirtualizationCheckResult {
    // Pure native hardware probes (<1ms) + parallel system probes
    let firmware_virt = Some(unsafe { IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED) } != 0);
    let hypervisor_present = query_hypervisor_present();
    let board_info = read_smbios_board_info();
    let dma = query_kernel_dma_protection();
    let policy_forces_vbs = reg_read_dword(
        RegHive::Hklm,
        DEVICE_GUARD_POLICY_PATH,
        "EnableVirtualizationBasedSecurity",
    ) == Some(1);
    let mut running_services = Vec::new();
    if is_service_running("vmms") {
        running_services.push("vmms".to_string());
    }
    if is_service_running("HvHost") {
        running_services.push("HvHost".to_string());
    }

    let h_dg = std::thread::spawn(query_device_guard);
    let h_bcd = std::thread::spawn(query_hypervisor_launch_type);
    let h_feat = std::thread::spawn(query_conflict_features);

    let (vbs_status, hvci_running, cred_running) = h_dg.join().unwrap_or((None, None, None));
    let (launch_known, launch_off) = h_bcd.join().unwrap_or((false, false));
    let features = h_feat.join().unwrap_or_default();

    // ---- Hardware layer ----
    let mut hardware = Vec::new();
    if firmware_virt.is_none()
        || (firmware_virt == Some(false)
            && (hypervisor_present == Some(true)
                || vbs_status == Some(2)
                || hvci_running == Some(true)))
    {
        hardware.push(AceVirtCheckItem {
            id: "hardware.cpu-virt".to_string(),
            name: "CPU 虚拟化（VT-x / SVM）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "无法确认固件虚拟化开关（系统未返回，或 Hypervisor 运行时字段被隐藏）".to_string(),
            advice: "打开「系统信息」(msinfo32) 查看「Hyper-V 固件中启用的虚拟化」；若为「否」，需进 BIOS 开启。".to_string(),
        });
    } else if firmware_virt == Some(true) {
        hardware.push(AceVirtCheckItem {
            id: "hardware.cpu-virt".to_string(),
            name: "CPU 虚拟化（VT-x / SVM）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Pass,
            detail: "已在 BIOS 中启用".to_string(),
            advice: String::new(),
        });
    } else {
        hardware.push(AceVirtCheckItem {
            id: "hardware.cpu-virt".to_string(),
            name: "CPU 虚拟化（VT-x / SVM）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Fail,
            detail: "BIOS 中未开启（固件虚拟化已关闭）".to_string(),
            advice: "重启进 BIOS 开启：Intel 平台开「Virtualization Technology (VT-x)」，AMD 平台开「SVM / AMD Secure Virtual Machine」。保存退出（一般 F10）后重新检测。".to_string(),
        });
    }

    hardware.push(match dma {
        None => AceVirtCheckItem {
            id: "hardware.iommu".to_string(),
            name: "内核 DMA 保护（硬件安全标准）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "无法查询内核 DMA 保护状态（可能未以管理员运行或系统接口缺失）".to_string(),
            advice: "以管理员身份运行本工具后重新检测；或打开「系统信息」(msinfo32) 查看「内核 DMA 保护」。".to_string(),
        },
        Some(true) => AceVirtCheckItem {
            id: "hardware.iommu".to_string(),
            name: "内核 DMA 保护（硬件安全标准）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Pass,
            detail: "Windows 当前已开启内核 DMA 保护".to_string(),
            advice: String::new(),
        },
        Some(false) => AceVirtCheckItem {
            id: "hardware.iommu".to_string(),
            name: "内核 DMA 保护（硬件安全标准）".to_string(),
            category: "hardware".to_string(),
            status: AceVirtStatus::Fail,
            detail: "Windows 当前未开启内核 DMA 保护".to_string(),
            advice: "通过 msinfo32 复核「内核 DMA 保护」，并核对 BIOS 的 VT-d / IOMMU 与厂商固件支持；关闭并不能单独证明 IOMMU 未开启。".to_string(),
        },
    });

    // ---- System layer (item IDs aligned 1:1 with C# AceVirtualizationCheck.cs) ----
    let mut system = Vec::new();
    let (hv_status, hv_detail, hv_advice) = match hypervisor_present {
        Some(true) => (
            AceVirtStatus::Fail,
            "系统报告 Hypervisor 正在运行，未满足本工具的无 Hypervisor 标准",
            "如需满足此兼容性标准，可关闭 Hyper-V / VBS 并重启；这会影响虚拟机和相关 Windows 安全功能。",
        ),
        Some(false) if vbs_status == Some(2) || hvci_running == Some(true) => (
            AceVirtStatus::Unknown,
            "系统与 Device Guard 的运行状态不一致，请重新检测",
            "",
        ),
        Some(false) => (AceVirtStatus::Pass, "本次开机未检测到 Hypervisor 运行", ""),
        None => (AceVirtStatus::Unknown, "系统未返回 Hypervisor 运行状态", ""),
    };
    system.push(AceVirtCheckItem {
        id: "system.hypervisor-runtime".to_string(),
        name: "Hypervisor 当前运行状态".to_string(),
        category: "system".to_string(),
        status: hv_status,
        detail: hv_detail.to_string(),
        advice: hv_advice.to_string(),
    });

    system.push(match vbs_status {
        None => AceVirtCheckItem {
            id: "system.vbs".to_string(),
            name: "基于虚拟化的安全性（VBS）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "无法查询 VBS 运行时状态（可能未以管理员运行或系统接口缺失）".to_string(),
            advice: "以管理员身份运行本工具后重新检测；或打开「系统信息」(msinfo32) 查看「基于虚拟化的安全性」。".to_string(),
        },
        Some(0) => AceVirtCheckItem {
            id: "system.vbs".to_string(),
            name: "基于虚拟化的安全性（VBS）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Pass,
            detail: "未启用（本次开机未运行）".to_string(),
            advice: String::new(),
        },
        Some(1) => AceVirtCheckItem {
            id: "system.vbs".to_string(),
            name: "基于虚拟化的安全性（VBS）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "已配置启用，但当前未运行".to_string(),
            advice: "配置不代表当前占用虚拟化；后续启动状态可能变化。".to_string(),
        },
        Some(2) => AceVirtCheckItem {
            id: "system.vbs".to_string(),
            name: "基于虚拟化的安全性（VBS）".to_string(),
            category: "system".to_string(),
            status: if hypervisor_present == Some(false) {
                AceVirtStatus::Unknown
            } else {
                AceVirtStatus::Fail
            },
            detail: if hypervisor_present == Some(false) {
                "Device Guard 报告 VBS 运行，但系统报告 Hypervisor 未运行，需复核".to_string()
            } else {
                "已启用并正在运行".to_string()
            },
            advice: if hypervisor_present == Some(false) {
                "运行状态不一致，请重新检测并通过 msinfo32 复核。".to_string()
            } else {
                "管理员 CMD 执行 bcdedit /set hypervisorlaunchtype off 并重启；若仍运行，检查组策略「计算机配置 → 管理模板 → 系统 → Device Guard → 基于虚拟化的安全」设为已禁用。".to_string()
            },
        },
        _ => AceVirtCheckItem {
            id: "system.vbs".to_string(),
            name: "基于虚拟化的安全性（VBS）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "系统返回了无法识别的 VBS 状态".to_string(),
            advice: "通过 msinfo32 复核。".to_string(),
        },
    });

    system.push(match hvci_running {
        None => AceVirtCheckItem {
            id: "system.hvci".to_string(),
            name: "内核隔离（内存完整性 HVCI）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "无法查询 HVCI 运行时状态".to_string(),
            advice: "以管理员身份运行本工具后重新检测；或在「Windows 安全中心 → 设备安全性 → 内核隔离详细信息」查看。".to_string(),
        },
        Some(false) => AceVirtCheckItem {
            id: "system.hvci".to_string(),
            name: "内核隔离（内存完整性 HVCI）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Pass,
            detail: "未运行".to_string(),
            advice: String::new(),
        },
        Some(true) => AceVirtCheckItem {
            id: "system.hvci".to_string(),
            name: "内核隔离（内存完整性 HVCI）".to_string(),
            category: "system".to_string(),
            status: if hypervisor_present == Some(false) {
                AceVirtStatus::Unknown
            } else {
                AceVirtStatus::Fail
            },
            detail: if hypervisor_present == Some(false) {
                "Device Guard 报告 HVCI 运行，但系统报告 Hypervisor 未运行，需复核".to_string()
            } else {
                "运行中".to_string()
            },
            advice: if hypervisor_present == Some(false) {
                "运行状态不一致，请重新检测并核对 Windows 安全中心。".to_string()
            } else {
                "打开「Windows 安全中心 → 设备安全性 → 内核隔离详细信息」，关闭「内存完整性」后重启。".to_string()
            },
        },
    });

    if cred_running == Some(true) {
        system.push(AceVirtCheckItem {
            id: "system.credential-guard".to_string(),
            name: "Credential Guard".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "运行中（随 VBS 占用 CPU 虚拟化）".to_string(),
            advice: "通常随 VBS 关闭而消失；企业设备可能由域策略强制开启，需联系管理员。".to_string(),
        });
    }

    if launch_known && launch_off && hypervisor_present != Some(true) && vbs_status != Some(2) {
        system.push(AceVirtCheckItem {
            id: "system.hypervisor-launch".to_string(),
            name: "hypervisor 开机启动（bcdedit）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Pass,
            detail: "已关闭（hypervisorlaunchtype off）".to_string(),
            advice: String::new(),
        });
    } else if launch_known && launch_off {
        system.push(AceVirtCheckItem {
            id: "system.hypervisor-launch".to_string(),
            name: "hypervisor 开机启动（bcdedit）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "已设为 off，但本次开机仍检测到虚拟化运行".to_string(),
            advice: "配置与本次启动状态不同，请重启后复核；不能仅凭此判断有策略强制。".to_string(),
        });
    } else if launch_known {
        system.push(AceVirtCheckItem {
            id: "system.hypervisor-launch".to_string(),
            name: "hypervisor 开机启动（bcdedit）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "配置为 Auto 或默认启动；不代表本次开机已运行".to_string(),
            advice: "实际是否占用以 Hypervisor / VBS 运行状态为准。".to_string(),
        });
    } else {
        system.push(AceVirtCheckItem {
            id: "system.hypervisor-launch".to_string(),
            name: "hypervisor 开机启动（bcdedit）".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Unknown,
            detail: "无法读取引导配置（需以管理员身份运行）".to_string(),
            advice: "以管理员身份运行本工具后重新检测。".to_string(),
        });
    }

    for (fid, label, st) in features {
        let (status, detail, advice) = match st {
            FeatureState::Enabled => (
                AceVirtStatus::Warn,
                "组件已启用；实际是否占用以运行状态为准",
                "仅安装组件无需处理；先核对 Hypervisor / VBS 是否正在运行。",
            ),
            FeatureState::Pending => (
                AceVirtStatus::Warn,
                "功能变更等待完成，不能当作已关闭",
                "重启后复核。",
            ),
            FeatureState::Disabled => (AceVirtStatus::Pass, "未启用", ""),
            FeatureState::NotPresent => (AceVirtStatus::Pass, "当前系统未提供此组件", ""),
            FeatureState::Unknown => (
                AceVirtStatus::Unknown,
                "无法查询功能状态",
                "以管理员身份运行本工具后重新检测。",
            ),
        };
        // Matches C# AceVirtualizationCheck.cs:278: "system.feature." + feature.Id (original casing!)
        system.push(AceVirtCheckItem {
            id: format!("system.feature.{fid}"),
            name: label.to_string(),
            category: "system".to_string(),
            status,
            detail: detail.to_string(),
            advice: advice.to_string(),
        });
    }

    // Matches C# AceVirtualizationCheck.cs:306-315: one item per running service ("system.service.<name>")
    for service in running_services {
        system.push(AceVirtCheckItem {
            id: format!("system.service.{service}"),
            name: format!("Hyper-V 服务 {service}"),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "服务正在运行；服务状态不能单独证明 Hypervisor 已运行".to_string(),
            advice: "请结合 Hypervisor / VBS 运行状态判断。".to_string(),
        });
    }

    // Matches C# AceVirtualizationCheck.cs:322: "system.deviceguard-policy"
    if policy_forces_vbs {
        system.push(AceVirtCheckItem {
            id: "system.deviceguard-policy".to_string(),
            name: "Device Guard 组策略".to_string(),
            category: "system".to_string(),
            status: AceVirtStatus::Warn,
            detail: "组策略已配置启用 VBS；配置不等于当前运行".to_string(),
            advice: "企业设备请联系管理员核对；不要仅凭此配置判断当前环境不合格。".to_string(),
        });
    }

    let has_failure = hardware
        .iter()
        .chain(system.iter())
        .any(|i| i.status == AceVirtStatus::Fail);
    let has_unknown = hardware.is_empty()
        || system.is_empty()
        || hardware
            .iter()
            .chain(system.iter())
            .any(|i| i.status == AceVirtStatus::Unknown);
    let has_warnings = hardware
        .iter()
        .chain(system.iter())
        .any(|i| i.status == AceVirtStatus::Warn);
    let has_fixable_conflict = system.iter().any(|i| {
        i.status == AceVirtStatus::Fail
            && matches!(
                i.id.as_str(),
                "system.hypervisor-runtime" | "system.vbs" | "system.hvci"
            )
    });
    let all_pass = !has_failure && !has_unknown && !has_warnings;
    let overall_summary = if has_failure {
        "存在已确认未达标项：请查看具体状态与处理指引。"
    } else if has_unknown {
        "存在无法确认的项：请按提示以管理员复核或打开 msinfo32 核对。"
    } else if has_warnings {
        "核心运行项已通过；存在配置/辅助提醒项，请结合实际运行状态判断。"
    } else {
        "全部检测项已通过当前硬件与无 Hypervisor 兼容性标准。"
    }
    .to_string();

    AceVirtualizationCheckResult {
        hardware,
        system,
        board_info,
        has_failure,
        has_unknown,
        has_warnings,
        has_fixable_conflict,
        all_pass,
        overall_summary,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bcdedit_parser_recognizes_off_auto_and_default() {
        assert_eq!(
            parse_hypervisor_launch_type_from_bcdedit("hypervisorlaunchtype    Off\n"),
            (true, true)
        );
        assert_eq!(
            parse_hypervisor_launch_type_from_bcdedit("hypervisorlaunchtype    Auto\n"),
            (true, false)
        );
        assert_eq!(
            parse_hypervisor_launch_type_from_bcdedit("path \\WINDOWS\\system32\\winload.efi\n"),
            (true, false)
        );
        assert_eq!(parse_hypervisor_launch_type_from_bcdedit(""), (false, false));
    }

    #[test]
    fn device_guard_json_handles_empty_array_and_null_cleanly() {
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":0,"running":[]}"#),
            (Some(0), Some(false), Some(false))
        );
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":0,"running":[null]}"#),
            (Some(0), Some(false), Some(false))
        );
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":0,"running":null}"#),
            (Some(0), Some(false), Some(false))
        );
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":2,"running":[2]}"#),
            (Some(2), Some(true), Some(false))
        );
        // Contradiction: VBS=0 with HVCI running -> all None
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":0,"running":[2]}"#),
            (None, None, None)
        );
        // Unknown VBS with null running -> stays None (never invents false)
        assert_eq!(
            parse_device_guard_json(r#"{"vbs":null,"running":[null]}"#),
            (None, None, None)
        );
    }
}
