use crate::win_proc::{reg_read_string, run_hidden_command, RegHive};
use serde::Serialize;
use std::collections::BTreeSet;
use std::time::Duration;
use windows_sys::Win32::System::SystemInformation::{
    GetLogicalProcessorInformationEx, RelationCache, RelationGroup, RelationProcessorCore,
    RelationProcessorDie,
};

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CpuCoreInfo {
    pub group: i32,
    pub mask: u64,
    pub efficiency_class: i32,
    pub smt: bool,
    pub logical_processors: Vec<i32>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CcdInfo {
    pub index: i32,
    pub group: i32,
    pub core_count: i32,
    pub logical_count: i32,
    pub mask: u64,
    pub l3_cache_mb: f64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub enum CcdDetectionSource {
    Unknown,
    ProcessorDie,
    L3Fallback,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CpuTopology {
    pub vendor: String,
    pub cpu_name: String,
    pub physical_cores: i32,
    pub logical_processors: i32,
    pub group_count: i32,
    pub is_hybrid: bool,
    pub p_core_count: i32,
    pub e_core_count: i32,
    pub has_hyper_threading: bool,
    pub is_amd: bool,
    pub is_amd_multi_ccd: bool,
    pub ccd_count: i32,
    pub model_ccd_count: i32,
    pub ccd_detection_source: CcdDetectionSource,
    pub ccds: Vec<CcdInfo>,
    pub ccd_advice: String,
    pub all_mask: u64,
    pub p_core_mask: u64,
    pub e_core_mask: u64,
    pub hybrid_advice: String,
}

#[derive(Debug, Clone, Copy)]
struct CpuDomain {
    group: u16,
    mask: u64,
    l3_mb: f64,
}

fn query_relation(rel: i32) -> Option<Vec<u8>> {
    let mut len: u32 = 0;
    unsafe {
        GetLogicalProcessorInformationEx(rel, std::ptr::null_mut(), &mut len);
    }
    if len == 0 || len > 16 * 1024 * 1024 {
        return None;
    }
    let mut buf = vec![0u8; len as usize];
    let ok = unsafe { GetLogicalProcessorInformationEx(rel, buf.as_mut_ptr() as *mut _, &mut len) };
    if ok == 0 {
        return None;
    }
    buf.truncate(len as usize);
    Some(buf)
}

fn read_u16(b: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([b[off], b[off + 1]])
}
fn read_u32(b: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([b[off], b[off + 1], b[off + 2], b[off + 3]])
}
fn read_u64(b: &[u8], off: usize) -> u64 {
    u64::from_le_bytes([
        b[off],
        b[off + 1],
        b[off + 2],
        b[off + 3],
        b[off + 4],
        b[off + 5],
        b[off + 6],
        b[off + 7],
    ])
}

fn read_cpu_identity() -> (String, String) {
    let sub = r"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    let vendor = reg_read_string(RegHive::Hklm, sub, "VendorIdentifier").unwrap_or_default();
    let raw_name = reg_read_string(RegHive::Hklm, sub, "ProcessorNameString")
        .unwrap_or_else(|| "未知处理器".to_string());
    let name = raw_name
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    (vendor, if name.is_empty() { "未知处理器".to_string() } else { name })
}

fn find_amd_dual_ccd_model(cpu_name: &str) -> Option<&'static str> {
    const DUAL_CCD_MODELS: &[&str] = &[
        "3900X", "3900XT", "3950X", "5900X", "5900XT", "5950X",
        "7900", "7900X", "7900X3D", "7950X", "7950X3D",
        "9900X", "9900X3D", "9950X", "9950X3D",
    ];
    let upper = cpu_name.to_ascii_uppercase();
    for &m in DUAL_CCD_MODELS {
        // Match token boundary so 7900 doesn't match 79000
        if upper
            .split(|c: char| !c.is_ascii_alphanumeric())
            .any(|tok| tok == m)
        {
            return Some(m);
        }
    }
    None
}

pub fn read_cpu_topology() -> CpuTopology {
    let (vendor_id, cpu_name) = read_cpu_identity();
    let is_amd = vendor_id.to_ascii_lowercase().contains("authenticamd");
    let is_intel = vendor_id.to_ascii_lowercase().contains("genuineintel");
    let vendor = if is_amd {
        "AMD"
    } else if is_intel {
        "Intel"
    } else {
        "其他"
    }
    .to_string();

    let mut cores: Vec<CpuCoreInfo> = Vec::new();
    let mut group_lp_counts: Vec<i32> = Vec::new();
    let mut die_entries: Vec<CpuDomain> = Vec::new();
    let mut l3_entries: Vec<CpuDomain> = Vec::new();

    if let Some(buf) = query_relation(RelationProcessorCore) {
        let mut off = 0usize;
        while off + 8 <= buf.len() {
            let rel = read_u32(&buf, off) as i32;
            let size = read_u32(&buf, off + 4) as usize;
            if size < 8 || off + size > buf.len() {
                break;
            }
            if rel == RelationProcessorCore && size >= 48 {
                let flags = buf[off + 8];
                let eff = buf[off + 9] as i32;
                let group_count = read_u16(&buf, off + 30) as usize;
                if group_count > 0 && group_count <= (size - 32) / 16 {
                    for g in 0..group_count {
                        let a = off + 32 + 16 * g;
                        let mask = read_u64(&buf, a);
                        let group = read_u16(&buf, a + 8) as usize;
                        if mask == 0 {
                            continue;
                        }
                        let mut lps = Vec::new();
                        for bit in 0..64 {
                            if (mask & (1u64 << bit)) != 0 {
                                lps.push(bit);
                            }
                        }
                        while group_lp_counts.len() <= group {
                            group_lp_counts.push(0);
                        }
                        group_lp_counts[group] += lps.len() as i32;
                        cores.push(CpuCoreInfo {
                            group: group as i32,
                            mask,
                            efficiency_class: eff,
                            smt: (flags & 1) != 0 && lps.len() >= 2,
                            logical_processors: lps,
                        });
                    }
                }
            }
            off += size;
        }
    }

    if let Some(buf) = query_relation(RelationProcessorDie) {
        let mut off = 0usize;
        while off + 8 <= buf.len() {
            let rel = read_u32(&buf, off) as i32;
            let size = read_u32(&buf, off + 4) as usize;
            if size < 8 || off + size > buf.len() {
                break;
            }
            if rel == RelationProcessorDie && size >= 48 && read_u16(&buf, off + 30) == 1 {
                let mask = read_u64(&buf, off + 32);
                let group = read_u16(&buf, off + 40);
                if mask != 0 {
                    die_entries.push(CpuDomain {
                        group,
                        mask,
                        l3_mb: 0.0,
                    });
                }
            }
            off += size;
        }
    }

    if let Some(buf) = query_relation(RelationCache) {
        let mut off = 0usize;
        while off + 8 <= buf.len() {
            let rel = read_u32(&buf, off) as i32;
            let size = read_u32(&buf, off + 4) as usize;
            if size < 8 || off + size > buf.len() {
                break;
            }
            // CACHE_RELATIONSHIP starts at off + 8:
            // Level(1)@+8, Associativity(1)@+9, LineSize(2)@+10, CacheSize(4)@+12, Type(4)@+16,
            // Reserved(18)@+20, GroupCount(2)@+38, GroupMask(16)@+40
            if rel == RelationCache && size >= 56 {
                let level = buf[off + 8];
                let cache_bytes = read_u32(&buf, off + 12);
                let group_count = read_u16(&buf, off + 38);
                if level == 3 && (group_count == 0 || group_count == 1) {
                    let mask = read_u64(&buf, off + 40);
                    let group = read_u16(&buf, off + 48);
                    if mask != 0 {
                        l3_entries.push(CpuDomain {
                            group,
                            mask,
                            l3_mb: (cache_bytes as f64) / (1024.0 * 1024.0),
                        });
                    }
                }
            }
            off += size;
        }
    }

    if let Some(buf) = query_relation(RelationGroup) {
        let mut off = 0usize;
        while off + 8 <= buf.len() {
            let rel = read_u32(&buf, off) as i32;
            let size = read_u32(&buf, off + 4) as usize;
            if size < 8 || off + size > buf.len() {
                break;
            }
            if rel == RelationGroup && size >= 32 {
                let active_groups = read_u16(&buf, off + 10) as usize;
                if active_groups <= (size - 32) / 48 {
                    for g in 0..active_groups {
                        let mask_off = off + 72 + 48 * g;
                        if mask_off + 8 <= off + size {
                            let mask = read_u64(&buf, mask_off);
                            while group_lp_counts.len() <= g {
                                group_lp_counts.push(0);
                            }
                            if group_lp_counts[g] == 0 {
                                group_lp_counts[g] = mask.count_ones() as i32;
                            }
                        }
                    }
                }
            }
            off += size;
        }
    }

    // Fallback if topology API returned nothing
    if cores.is_empty() {
        let n = std::thread::available_parallelism()
            .map(|p| p.get())
            .unwrap_or(1)
            .min(64);
        for i in 0..n {
            cores.push(CpuCoreInfo {
                group: 0,
                mask: 1u64 << i,
                efficiency_class: 0,
                smt: i % 2 == 1,
                logical_processors: vec![i as i32],
            });
        }
        if group_lp_counts.is_empty() {
            group_lp_counts.push(n as i32);
        }
    }

    // Hybrid classification: Win32 PROCESSOR_RELATIONSHIP.EfficiencyClass ->
    // higher value = higher performance / lower efficiency (P-core),
    // lower value (0) = higher efficiency (E-core).
    let (is_hybrid, p_core_mask, e_core_mask, p_core_count, e_core_count) =
        classify_hybrid_cores(&cores);

    let has_ht = cores.iter().any(|c| c.smt);
    let logical_processors: i32 = cores.iter().map(|c| c.logical_processors.len() as i32).sum();
    let all_mask = compute_single_group_mask(&cores, &group_lp_counts);

    // AMD CCD detection: Die first, L3 fallback
    let model = if is_amd {
        find_amd_dual_ccd_model(&cpu_name)
    } else {
        None
    };
    let (ccds, ccd_source) = if is_amd {
        detect_ccds(&cores, &die_entries, &l3_entries)
    } else {
        (Vec::new(), CcdDetectionSource::Unknown)
    };
    let is_amd_multi_ccd = is_amd && ccds.len() >= 2;
    let ccd_advice = build_ccd_advice(is_amd, &ccds, ccd_source, model, group_lp_counts.len());
    let hybrid_advice = if is_hybrid {
        format!(
            "大小核架构：{p_core_count} 性能核（P）+ {e_core_count} 效率核（E）。可把游戏锁定到 P 核降低调度延迟。"
        )
    } else {
        String::new()
    };

    CpuTopology {
        vendor,
        cpu_name,
        physical_cores: cores.len() as i32,
        logical_processors,
        group_count: group_lp_counts.len() as i32,
        is_hybrid,
        p_core_count,
        e_core_count,
        has_hyper_threading: has_ht,
        is_amd,
        is_amd_multi_ccd,
        ccd_count: if is_amd { ccds.len() as i32 } else { 0 },
        model_ccd_count: if model.is_some() { 2 } else { 0 },
        ccd_detection_source: ccd_source,
        ccds,
        ccd_advice,
        all_mask,
        p_core_mask,
        e_core_mask,
        hybrid_advice,
    }
}

pub(crate) fn classify_hybrid_cores(cores: &[CpuCoreInfo]) -> (bool, u64, u64, i32, i32) {
    let distinct: BTreeSet<i32> = cores.iter().map(|c| c.efficiency_class).collect();
    if distinct.len() >= 2 {
        let p_class = *distinct.iter().next_back().unwrap();
        let (mut pm, mut em, mut pc, mut ec) = (0u64, 0u64, 0i32, 0i32);
        for c in cores {
            if c.efficiency_class == p_class {
                pm |= c.mask;
                pc += 1;
            } else {
                em |= c.mask;
                ec += 1;
            }
        }
        (true, pm, em, pc, ec)
    } else {
        (false, 0, 0, 0, 0)
    }
}

pub fn compute_single_group_mask(cores: &[CpuCoreInfo], group_lp_counts: &[i32]) -> u64 {
    if group_lp_counts.len() != 1 || group_lp_counts[0] < 1 || group_lp_counts[0] > 64 || cores.is_empty() {
        return 0;
    }
    let mut mask = 0u64;
    for c in cores {
        if c.group != 0 || c.mask == 0 || (mask & c.mask) != 0 {
            return 0;
        }
        mask |= c.mask;
    }
    if mask.count_ones() as i32 == group_lp_counts[0] {
        mask
    } else {
        0
    }
}

fn detect_ccds(
    cores: &[CpuCoreInfo],
    dies: &[CpuDomain],
    l3s: &[CpuDomain],
) -> (Vec<CcdInfo>, CcdDetectionSource) {
    let build_from = |domains: &[CpuDomain]| -> Vec<CcdInfo> {
        let mut out = Vec::new();
        for (i, d) in domains.iter().enumerate() {
            let mut core_cnt = 0i32;
            let mut lp_cnt = 0i32;
            for c in cores {
                if c.group as u16 == d.group && (c.mask & d.mask) != 0 {
                    core_cnt += 1;
                    lp_cnt += (c.mask & d.mask).count_ones() as i32;
                }
            }
            if core_cnt == 0 {
                continue;
            }
            let l3_mb = if d.l3_mb > 0.0 {
                d.l3_mb
            } else {
                l3s.iter()
                    .filter(|l| l.group == d.group && (l.mask & d.mask) != 0)
                    .map(|l| l.l3_mb)
                    .fold(0.0f64, f64::max)
            };
            out.push(CcdInfo {
                index: i as i32,
                group: d.group as i32,
                core_count: core_cnt,
                logical_count: lp_cnt,
                mask: d.mask,
                l3_cache_mb: l3_mb,
            });
        }
        out
    };

    if !dies.is_empty() {
        let ccds = build_from(dies);
        if !ccds.is_empty() {
            return (ccds, CcdDetectionSource::ProcessorDie);
        }
    }
    if !l3s.is_empty() {
        let ccds = build_from(l3s);
        if !ccds.is_empty() {
            return (ccds, CcdDetectionSource::L3Fallback);
        }
    }
    (Vec::new(), CcdDetectionSource::Unknown)
}

fn build_ccd_advice(
    is_amd: bool,
    ccds: &[CcdInfo],
    source: CcdDetectionSource,
    model: Option<&str>,
    group_count: usize,
) -> String {
    if !is_amd {
        return "非 AMD 处理器，CCD 判定不适用。".to_string();
    }
    let design = match model {
        Some(m) => format!("{m} 为双 CCD 设计（型号表）。"),
        None => String::new(),
    };
    if ccds.is_empty() {
        return format!(
            "{design}尚未确认本机 CCD 的核心分组，双 CCD 调度暂不可用。请核对 BIOS 核心设置、Windows 版本及虚拟化环境后重新检测。"
        );
    }
    let src_text = match source {
        CcdDetectionSource::ProcessorDie => "处理器 Die 拓扑",
        _ => "L3 覆盖掩码兜底",
    };
    if ccds.len() == 1 {
        return format!(
            "{design}当前仅确认 1 个可用 CCD（{} 核，L3 {:.0} MB；依据：{src_text}），双 CCD 调度暂不可用。",
            ccds[0].core_count, ccds[0].l3_cache_mb
        );
    }
    let desc = ccds
        .iter()
        .map(|c| format!("CCD{}（{} 核，L3 {:.0} MB）", c.index, c.core_count, c.l3_cache_mb))
        .collect::<Vec<_>>()
        .join("；");
    let tail = if ccds.len() == 2 && group_count == 1 && ccds.iter().all(|c| c.group == 0) {
        "可通过双 CCD 调度把游戏绑定到指定 CCD。"
    } else {
        "当前双 CCD 调度仅支持单处理器组内的两个 CCD，此布局暂不可用。"
    };
    format!("{design}已确认 {} 个 CCD 的核心分组（依据：{src_text}）：{desc}。{tail}", ccds.len())
}

pub(crate) fn parse_memory_limit_from_bcdedit(stdout: &str) -> (bool, i32) {
    for line in stdout.lines() {
        let mut parts = line.split_whitespace();
        if let Some(key) = parts.next() {
            if key.eq_ignore_ascii_case("removememory") {
                if let Some(val_str) = parts.next() {
                    if let Ok(mb) = val_str.parse::<i32>() {
                        if mb > 0 {
                            return (true, mb);
                        }
                    }
                }
            }
        }
    }
    (false, 0)
}

pub fn detect_memory_limit() -> (bool, i32, String) {
    let (code, stdout, _) = run_hidden_command("bcdedit.exe", &["/enum", "{current}"], Duration::from_secs(15));
    if code != 0 {
        return (false, 0, stdout);
    }
    let (detected, mb) = parse_memory_limit_from_bcdedit(&stdout);
    (detected, mb, stdout)
}

pub fn remove_memory_limit() -> (bool, bool, String) {
    let (code, stdout, stderr) = run_hidden_command(
        "bcdedit.exe",
        &["/deletevalue", "{current}", "removememory"],
        Duration::from_secs(15),
    );
    if code != 0 {
        let reason = if stderr.trim().is_empty() {
            stdout.lines().next().unwrap_or("").trim()
        } else {
            stderr.lines().next().unwrap_or("").trim()
        };
        return (
            false,
            false,
            format!("移除内存限制失败：{reason}（可能本就未设置过此值）"),
        );
    }
    (
        true,
        true,
        "已移除 bcdedit removememory 内存限制。重启电脑后恢复全部可用内存。建议改用「显卡伪装」来影响游戏行为——不会损失任何内存。".to_string(),
    )
}

#[cfg(test)]
mod tests {
    use super::{classify_hybrid_cores, parse_memory_limit_from_bcdedit, CpuCoreInfo};

    #[test]
    fn hybrid_efficiency_class_selects_highest_as_p_cores() {
        // 8 P-cores (EfficiencyClass = 1, SMT 2 threads each: CPUs 0..15)
        // + 8 E-cores (EfficiencyClass = 0, 1 thread each: CPUs 16..23)
        let mut cores = Vec::new();
        for p in 0..8 {
            let lp0 = p * 2;
            let lp1 = lp0 + 1;
            cores.push(CpuCoreInfo {
                group: 0,
                mask: (1u64 << lp0) | (1u64 << lp1),
                efficiency_class: 1,
                smt: true,
                logical_processors: vec![lp0, lp1],
            });
        }
        for e in 0..8 {
            let lp = 16 + e;
            cores.push(CpuCoreInfo {
                group: 0,
                mask: 1u64 << lp,
                efficiency_class: 0,
                smt: false,
                logical_processors: vec![lp],
            });
        }
        let (is_hybrid, p_mask, e_mask, p_cnt, e_cnt) = classify_hybrid_cores(&cores);
        assert!(is_hybrid);
        assert_eq!(p_cnt, 8);
        assert_eq!(e_cnt, 8);
        assert_eq!(p_mask, 0x0000_FFFF);
        assert_eq!(e_mask, 0x00FF_0000);
    }

    #[test]
    fn hybrid_efficiency_class_three_tier_selects_class_2_as_p_and_0_1_as_e() {
        // 3-class CPU (e.g. Core Ultra: LPE=0, E=1, P=2)
        let cores = vec![
            CpuCoreInfo { group: 0, mask: 0b0000_0011, efficiency_class: 2, smt: true, logical_processors: vec![0, 1] },
            CpuCoreInfo { group: 0, mask: 0b0000_1100, efficiency_class: 2, smt: true, logical_processors: vec![2, 3] },
            CpuCoreInfo { group: 0, mask: 0b0001_0000, efficiency_class: 1, smt: false, logical_processors: vec![4] },
            CpuCoreInfo { group: 0, mask: 0b0010_0000, efficiency_class: 1, smt: false, logical_processors: vec![5] },
            CpuCoreInfo { group: 0, mask: 0b0100_0000, efficiency_class: 0, smt: false, logical_processors: vec![6] },
            CpuCoreInfo { group: 0, mask: 0b1000_0000, efficiency_class: 0, smt: false, logical_processors: vec![7] },
        ];
        let (is_hybrid, p_mask, e_mask, p_cnt, e_cnt) = classify_hybrid_cores(&cores);
        assert!(is_hybrid);
        assert_eq!(p_cnt, 2);
        assert_eq!(e_cnt, 4);
        assert_eq!(p_mask, 0b0000_1111);
        assert_eq!(e_mask, 0b1111_0000);
    }

    #[test]
    fn parse_memory_limit_handles_chinese_and_lossy_utf8_without_panic() {
        let cn_output = "\nWindows 启动加载器\n-------------------\n标识符                  {current}\ndevice                  partition=C:\npath                    \\WINDOWS\\system32\\winload.efi\ndescription             Windows 11 专业版\nlocale                  zh-CN\n";
        assert_eq!(parse_memory_limit_from_bcdedit(cn_output), (false, 0));

        // Exact byte layout produced by String::from_utf8_lossy on GBK "Windows 启动加载器":
        // byte 12 falls inside the 2nd U+FFFD (3-byte UTF-8 sequence), which previously panicked.
        let lossy_gbk = "Windows \u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\n-------------------\n\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}\u{FFFD}                  {current}\n";
        assert_eq!(parse_memory_limit_from_bcdedit(lossy_gbk), (false, 0));

        let with_limit = format!("{lossy_gbk}removememory            12288\n");
        assert_eq!(parse_memory_limit_from_bcdedit(&with_limit), (true, 12288));

        let with_case = "  RemoveMemory\t4096\r\n";
        assert_eq!(parse_memory_limit_from_bcdedit(with_case), (true, 4096));

        let with_zero = "removememory 0\n";
        assert_eq!(parse_memory_limit_from_bcdedit(with_zero), (false, 0));
    }
}
