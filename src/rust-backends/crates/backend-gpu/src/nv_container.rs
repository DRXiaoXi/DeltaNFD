use crate::spoof::{from_wide_nul, is_elevated, to_wide_null, NOT_ELEVATED_MESSAGE};
use delta_v1_backend_sdk::app_data_root;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::path::PathBuf;
use std::time::{Duration, Instant};
use windows_sys::Win32::System::Services::{
    ChangeServiceConfigW, CloseServiceHandle, ControlService, OpenSCManagerW, OpenServiceW,
    QueryServiceConfigW, QueryServiceStatusEx, StartServiceW, QUERY_SERVICE_CONFIGW,
    SC_MANAGER_CONNECT, SC_STATUS_PROCESS_INFO, SERVICE_AUTO_START, SERVICE_CHANGE_CONFIG,
    SERVICE_CONTROL_STOP, SERVICE_DEMAND_START, SERVICE_DISABLED, SERVICE_NO_CHANGE,
    SERVICE_QUERY_CONFIG, SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START, SERVICE_STATUS,
    SERVICE_STATUS_PROCESS, SERVICE_STOP, SERVICE_STOPPED,
};

const SERVICE_NAME: &str = "NVDisplay.ContainerLocalSystem";
const BACKUP_FILE: &str = "nv-display-container-backup.json";

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NvDisplayContainerStatus {
    pub detail: String,
    pub fingerprint: Option<String>,
    pub restore: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct NvContainerBackup {
    image: String,
    mode: u32,
    delayed: bool,
    was_running: bool,
}

fn backup_path() -> PathBuf {
    app_data_root().join(BACKUP_FILE)
}

fn read_backup() -> Option<NvContainerBackup> {
    let bytes = std::fs::read(backup_path()).ok()?;
    serde_json::from_slice(&bytes).ok()
}

fn query_scm_state() -> Result<(String, u32, u32), String> {
    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err("无法连接服务控制管理器（SCM）。".to_string());
    }
    let wname = to_wide_null(SERVICE_NAME);
    let svc = unsafe { OpenServiceW(scm, wname.as_ptr(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS) };
    if svc.is_null() {
        unsafe { CloseServiceHandle(scm) };
        return Err("未安装 NVIDIA 显示容器服务（NVDisplay.ContainerLocalSystem）。".to_string());
    }

    let mut needed = 0u32;
    unsafe { QueryServiceConfigW(svc, std::ptr::null_mut(), 0, &mut needed) };
    let mut buf = vec![0u8; (needed as usize).max(std::mem::size_of::<QUERY_SERVICE_CONFIGW>())];
    let ok_cfg = unsafe {
        QueryServiceConfigW(
            svc,
            buf.as_mut_ptr() as *mut QUERY_SERVICE_CONFIGW,
            buf.len() as u32,
            &mut needed,
        )
    };
    let (image, start_type) = if ok_cfg != 0 {
        let cfg = unsafe { &*(buf.as_ptr() as *const QUERY_SERVICE_CONFIGW) };
        let img = if cfg.lpBinaryPathName.is_null() {
            String::new()
        } else {
            let mut len = 0usize;
            while unsafe { *cfg.lpBinaryPathName.add(len) } != 0 && len < 1024 {
                len += 1;
            }
            let slice = unsafe { std::slice::from_raw_parts(cfg.lpBinaryPathName, len) };
            from_wide_nul(slice)
        };
        (img, cfg.dwStartType)
    } else {
        (String::new(), 0)
    };

    let mut ssp: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
    let mut bytes_needed = 0u32;
    let ok_st = unsafe {
        QueryServiceStatusEx(
            svc,
            SC_STATUS_PROCESS_INFO,
            &mut ssp as *mut _ as *mut u8,
            std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut bytes_needed,
        )
    };
    let run_state = if ok_st != 0 { ssp.dwCurrentState } else { 0 };

    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    Ok((image, start_type, run_state))
}

fn is_supported_nv_display_image(raw: &str) -> bool {
    let lower = raw.to_ascii_lowercase();
    lower.contains("nvdisplay.container.exe") && lower.contains("driverstore\\filerepository")
}

fn compute_fingerprint(image: &str, mode: u32, run: u32, restore: bool) -> String {
    let payload = format!("{SERVICE_NAME}|{image}|{mode}|{run}|{restore}");
    let digest = Sha256::digest(payload.as_bytes());
    let mut s = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut s, "{b:02x}");
    }
    s
}

pub fn inspect_status() -> (NvDisplayContainerStatus, bool) {
    let (image, mode, run) = match query_scm_state() {
        Ok(v) => v,
        Err(e) => {
            return (
                NvDisplayContainerStatus {
                    detail: e,
                    fingerprint: None,
                    restore: false,
                },
                false,
            );
        }
    };
    let mode_text = match mode {
        SERVICE_AUTO_START => "自动",
        SERVICE_DEMAND_START => "手动",
        SERVICE_DISABLED => "已禁用",
        _ => "未知",
    };
    let run_text = match run {
        SERVICE_RUNNING => "运行中",
        SERVICE_STOPPED => "已停止",
        _ => "切换中",
    };
    let backup = read_backup();
    let restore = backup.is_some();
    let supported = is_supported_nv_display_image(&image);
    let stable = run == SERVICE_RUNNING || run == SERVICE_STOPPED;
    let fp = if supported && stable {
        Some(compute_fingerprint(&image, mode, run, restore))
    } else {
        None
    };
    let detail = if !supported {
        format!("NVIDIA 显示容器：启动={mode_text}，状态={run_text}（映像路径不在受支持的 DriverStore 目录，已禁止修改）。")
    } else if restore {
        format!("NVIDIA 显示容器：启动={mode_text}，状态={run_text}（已保留原值备份，可一键恢复）。")
    } else {
        format!("NVIDIA 显示容器：启动={mode_text}，状态={run_text}。")
    };
    (
        NvDisplayContainerStatus {
            detail,
            fingerprint: fp,
            restore,
        },
        stable,
    )
}

pub fn reconcile_snapshot() -> Value {
    let (st, verified) = inspect_status();
    json!({
        "module": "gpu",
        "summary": st.detail,
        "complete": verified,
        "items": [{
            "id": "nv-display-container",
            "kind": "service",
            "state": st.detail,
            "hasBackup": st.restore,
            "detail": ""
        }],
        "recoveryScopes": []
    })
}

pub fn change_container(restore: bool, fingerprint: &str) -> (bool, bool, String) {
    if !is_elevated() {
        return (false, false, NOT_ELEVATED_MESSAGE.to_string());
    }
    let (status, verified) = inspect_status();
    if !verified || status.fingerprint.as_deref() != Some(fingerprint) {
        return (
            false,
            false,
            "显示容器状态或校验指纹已变化，请刷新后再试。".to_string(),
        );
    }
    let (image, mode, run) = match query_scm_state() {
        Ok(v) => v,
        Err(e) => return (false, false, e),
    };

    let (target_mode, want_running) = if restore {
        let Some(b) = read_backup() else {
            return (false, false, "缺少原值备份，无法恢复 NVIDIA 显示容器。".to_string());
        };
        (b.mode, b.was_running)
    } else {
        if read_backup().is_none() {
            let b = NvContainerBackup {
                image: image.clone(),
                mode,
                delayed: false,
                was_running: run == SERVICE_RUNNING,
            };
            if let Some(p) = backup_path().parent() {
                let _ = std::fs::create_dir_all(p);
            }
            if let Err(e) = std::fs::write(backup_path(), serde_json::to_vec_pretty(&b).unwrap_or_default()) {
                return (false, false, format!("保存显示容器原值备份失败：{e}"));
            }
        }
        (SERVICE_DISABLED, false)
    };

    let scm = unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return (false, false, "无法连接 SCM。".to_string());
    }
    let wname = to_wide_null(SERVICE_NAME);
    let svc = unsafe {
        OpenServiceW(
            scm,
            wname.as_ptr(),
            SERVICE_CHANGE_CONFIG | SERVICE_START | SERVICE_STOP | SERVICE_QUERY_STATUS,
        )
    };
    if svc.is_null() {
        unsafe { CloseServiceHandle(scm) };
        return (false, false, "无法打开 NVIDIA 显示容器服务进行修改。".to_string());
    }

    let ok_cfg = unsafe {
        ChangeServiceConfigW(
            svc,
            SERVICE_NO_CHANGE,
            target_mode,
            SERVICE_NO_CHANGE,
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null_mut(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
        )
    };
    if ok_cfg == 0 {
        unsafe {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
        return (false, true, "修改 NVIDIA 显示容器启动类型失败。".to_string());
    }

    if want_running {
        let _ = unsafe { StartServiceW(svc, 0, std::ptr::null()) };
    } else {
        let mut st: SERVICE_STATUS = unsafe { std::mem::zeroed() };
        let _ = unsafe { ControlService(svc, SERVICE_CONTROL_STOP, &mut st) };
    }

    // Bounded wait up to 8s
    let expected_run = if want_running { SERVICE_RUNNING } else { SERVICE_STOPPED };
    let deadline = Instant::now() + Duration::from_secs(8);
    while Instant::now() < deadline {
        let mut ssp: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
        let mut needed = 0u32;
        if unsafe {
            QueryServiceStatusEx(
                svc,
                SC_STATUS_PROCESS_INFO,
                &mut ssp as *mut _ as *mut u8,
                std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
                &mut needed,
            )
        } != 0
            && ssp.dwCurrentState == expected_run
        {
            break;
        }
        std::thread::sleep(Duration::from_millis(150));
    }

    unsafe {
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }

    if restore {
        let _ = std::fs::remove_file(backup_path());
        (true, false, "已恢复 NVIDIA 显示容器原启动配置与运行状态。".to_string())
    } else {
        (true, false, "已禁用并停止 NVIDIA 显示容器（原值备份已保留）。".to_string())
    }
}
