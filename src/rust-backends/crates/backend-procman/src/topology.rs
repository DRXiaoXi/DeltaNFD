use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::c_void;
use std::sync::OnceLock;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanGroupMask {
    pub group: u16,
    pub mask: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanLogicalCpu {
    pub group: u16,
    pub index: i32,
    pub core: Option<i32>,
    pub thread: Option<i32>,
    pub thread_count: i32,
    pub cpu_set_id: Option<u32>,
    pub efficiency_class: Option<u8>,
    pub core_kind: String,
    pub package: Option<i32>,
    pub die: Option<i32>,
    pub numa_node: Option<i32>,
    pub l3: Option<i32>,
    pub l3_bytes: Option<u32>,
    pub ccd: Option<i32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcmanTopologyResult {
    pub groups: Vec<ProcmanGroupMask>,
    pub processors: Vec<ProcmanLogicalCpu>,
    pub processor_name: String,
    pub detection_note: String,
    pub cpu_set_masks_supported: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct GroupAffinity {
    mask: usize,
    group: u16,
    reserved: [u16; 3],
}

#[link(name = "kernel32")]
extern "system" {
    fn GetLogicalProcessorInformationEx(
        relationship: u32,
        buffer: *mut u8,
        returned_length: *mut u32,
    ) -> i32;
    fn GetSystemCpuSetInformation(
        information: *mut u8,
        buffer_length: u32,
        returned_length: *mut u32,
        process: isize,
        flags: u32,
    ) -> i32;
    fn GetCurrentThread() -> isize;
    fn SetThreadGroupAffinity(
        thread: isize,
        group_affinity: *const GroupAffinity,
        previous_group_affinity: *mut GroupAffinity,
    ) -> i32;
    fn GetModuleHandleW(module_name: *const u16) -> isize;
    fn GetProcAddress(module: isize, proc_name: *const u8) -> *const c_void;
    fn GetLastError() -> u32;
}

const RELATION_ALL: u32 = 0xffff;
const RELATION_GROUP: u32 = 4;
const MAX_BUFFER: usize = 16 * 1024 * 1024;

pub fn win11_cpu_set_masks_supported() -> bool {
    static SUPPORTED: OnceLock<bool> = OnceLock::new();
    *SUPPORTED.get_or_init(|| unsafe {
        let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
        let h = GetModuleHandleW(name.as_ptr());
        if h == 0 {
            return false;
        }
        let get_fn = GetProcAddress(h, b"GetProcessDefaultCpuSetMasks\0".as_ptr());
        let set_fn = GetProcAddress(h, b"SetProcessDefaultCpuSetMasks\0".as_ptr());
        !get_fn.is_null() && !set_fn.is_null()
    })
}

/// Cached mapping of (group, logical_processor_index, cpu_set_id) from GetSystemCpuSetInformation (Win10 1809+ / Win11).
pub fn cpu_set_id_map() -> &'static [(u16, u8, u32)] {
    static MAP: OnceLock<Vec<(u16, u8, u32)>> = OnceLock::new();
    MAP.get_or_init(|| {
        let bytes = query_buffer(|ptr, len| unsafe {
            GetSystemCpuSetInformation(ptr, *len, len, 0, 0)
        });
        let mut out = Vec::new();
        if let Ok(recs) = iterate_records(&bytes, true) {
            for (off, size) in recs {
                let span = &bytes[off..off + size];
                if span.len() >= 32 && u32_le(span, 4) == 0 {
                    let id = u32_le(span, 8);
                    let group = u16_le(span, 12);
                    let logical_idx = span[14];
                    if logical_idx < 64 {
                        out.push((group, logical_idx, id));
                    }
                }
            }
        }
        out.sort_unstable();
        out.dedup();
        out
    })
}

pub fn cpu_set_id_api_supported() -> bool {
    static SUPPORTED: OnceLock<bool> = OnceLock::new();
    *SUPPORTED.get_or_init(|| unsafe {
        let name: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
        let h = GetModuleHandleW(name.as_ptr());
        if h == 0 {
            return false;
        }
        let get_fn = GetProcAddress(h, b"GetProcessDefaultCpuSets\0".as_ptr());
        let set_fn = GetProcAddress(h, b"SetProcessDefaultCpuSets\0".as_ptr());
        !get_fn.is_null() && !set_fn.is_null() && !cpu_set_id_map().is_empty()
    })
}

/// Soft core-pinning (CPU Sets) works on both Windows 11 (*CpuSetMasks) and Windows 10 (*CpuSets ID API).
pub fn cpu_set_masks_supported() -> bool {
    win11_cpu_set_masks_supported() || cpu_set_id_api_supported()
}

fn query_buffer<F>(mut f: F) -> Vec<u8>
where
    F: FnMut(*mut u8, &mut u32) -> i32,
{
    let mut len: u32 = 0;
    f(std::ptr::null_mut(), &mut len);
    for _ in 0..3 {
        if len == 0 || (len as usize) > MAX_BUFFER {
            return Vec::new();
        }
        let cap = len as usize;
        let mut buf = vec![0u8; cap];
        if f(buf.as_mut_ptr(), &mut len) != 0 {
            if (len as usize) <= cap {
                buf.truncate(len as usize);
                return buf;
            }
            return Vec::new();
        }
        if unsafe { GetLastError() } != 122 {
            break;
        }
    }
    Vec::new()
}

pub fn system_group_masks() -> Vec<ProcmanGroupMask> {
    let bytes = query_buffer(|ptr, len| unsafe {
        GetLogicalProcessorInformationEx(RELATION_GROUP, ptr, len)
    });
    if !bytes.is_empty() {
        if let Ok(decoded) = decode_topology(Vec::new(), &bytes, &[], "") {
            if !decoded.groups.is_empty() {
                return decoded.groups;
            }
        }
    }
    let count = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1)
        .min(64);
    let mask = if count >= 64 {
        u64::MAX
    } else {
        (1u64 << count) - 1
    };
    vec![ProcmanGroupMask { group: 0, mask }]
}

pub fn read_topology() -> ProcmanTopologyResult {
    let groups = system_group_masks();
    let mut notes = Vec::new();
    let relations = query_buffer(|ptr, len| unsafe {
        GetLogicalProcessorInformationEx(RELATION_ALL, ptr, len)
    });
    let cpu_sets = query_buffer(|ptr, len| unsafe {
        GetSystemCpuSetInformation(ptr, *len, len, 0, 0)
    });
    let name = read_cpu_brand();

    let mut result = match decode_topology(groups.clone(), &relations, &cpu_sets, &name) {
        Ok(r) => r,
        Err(_) => {
            notes.push("拓扑记录不完整，仅提供逻辑 CPU 编号。".to_string());
            decode_topology(groups, &[], &[], &name).unwrap_or(ProcmanTopologyResult {
                groups: Vec::new(),
                processors: Vec::new(),
                processor_name: name.clone(),
                detection_note: String::new(),
                cpu_set_masks_supported: cpu_set_masks_supported(),
            })
        }
    };

    detect_intel_core_kinds(&mut result.processors);

    if relations.is_empty() {
        notes.push("Windows 核/缓存关系不可用。".to_string());
    }
    if cpu_sets.is_empty() {
        notes.push("CPU 集合信息不可用。".to_string());
    }
    if result.processors.iter().any(|p| !p.core_kind.is_empty()) {
        notes.push("P/E 类型由逐核 CPUID 确认。".to_string());
    } else {
        notes.push("P/E 类型未确认，不按编号或性能等级猜测。".to_string());
    }
    if result.processors.iter().any(|p| p.ccd.is_some()) {
        notes.push("CCD 为已知 Ryzen 芯粒型号的共享 L3 分组推定；编号是本工具本机编号。".to_string());
    } else {
        notes.push("CCD 未确认；可按已识别的 L3 或物理 Die 分组选择。".to_string());
    }

    result.processor_name = name;
    result.detection_note = notes.join(" ");
    result.cpu_set_masks_supported = cpu_set_masks_supported();
    result
}

fn u16_le(slice: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([slice[off], slice[off + 1]])
}
fn u32_le(slice: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([slice[off], slice[off + 1], slice[off + 2], slice[off + 3]])
}
fn u64_le(slice: &[u8], off: usize) -> u64 {
    u64::from_le_bytes([
        slice[off],
        slice[off + 1],
        slice[off + 2],
        slice[off + 3],
        slice[off + 4],
        slice[off + 5],
        slice[off + 6],
        slice[off + 7],
    ])
}

fn iterate_records(bytes: &[u8], size_first: bool) -> Result<Vec<(usize, usize)>, &'static str> {
    let mut out = Vec::new();
    let mut offset = 0usize;
    while offset < bytes.len() {
        if bytes.len() - offset < 8 {
            return Err("truncated header");
        }
        let length = u32_le(bytes, offset + if size_first { 0 } else { 4 }) as usize;
        if length < 8 || length > bytes.len() - offset {
            return Err("invalid record length");
        }
        out.push((offset, length));
        offset += length;
    }
    Ok(out)
}

fn member_indices(
    cpus: &[ProcmanLogicalCpu],
    span: &[u8],
    offset: usize,
    count: usize,
) -> Result<Vec<usize>, &'static str> {
    if count == 0 || count > 4096 || span.len() < offset + count * 16 {
        return Err("invalid group count");
    }
    let mut keys = BTreeSet::new();
    for g in 0..count {
        let mask = u64_le(span, offset + g * 16);
        let group = u16_le(span, offset + g * 16 + 8);
        for i in 0..64 {
            if (mask & (1u64 << i)) != 0 {
                keys.insert((group, i as i32));
            }
        }
    }
    let mut indices = Vec::new();
    for (idx, cpu) in cpus.iter().enumerate() {
        if keys.contains(&(cpu.group, cpu.index)) {
            indices.push(idx);
        }
    }
    indices.sort_by_key(|&i| (cpus[i].group, cpus[i].index));
    Ok(indices)
}

fn decode_topology(
    mut groups: Vec<ProcmanGroupMask>,
    relations: &[u8],
    cpu_sets: &[u8],
    name: &str,
) -> Result<ProcmanTopologyResult, &'static str> {
    let rel_recs = iterate_records(relations, false)?;
    for &(off, size) in &rel_recs {
        let span = &relations[off..off + size];
        if u32_le(span, 0) != 4 {
            continue;
        }
        if span.len() < 32 {
            return Err("truncated group");
        }
        let count = u16_le(span, 10) as usize;
        if count == 0 || count > 4096 || span.len() < 32 + count * 48 {
            return Err("invalid group count");
        }
        groups = (0..count)
            .filter_map(|g| {
                let mask = u64_le(span, 32 + g * 48 + 40);
                if mask != 0 {
                    Some(ProcmanGroupMask {
                        group: g as u16,
                        mask,
                    })
                } else {
                    None
                }
            })
            .collect();
    }

    groups.sort_by_key(|g| g.group);
    let mut cpus = Vec::new();
    for g in &groups {
        for i in 0..64 {
            if (g.mask & (1u64 << i)) != 0 {
                cpus.push(ProcmanLogicalCpu {
                    group: g.group,
                    index: i,
                    core: None,
                    thread: None,
                    thread_count: 0,
                    cpu_set_id: None,
                    efficiency_class: None,
                    core_kind: String::new(),
                    package: None,
                    die: None,
                    numa_node: None,
                    l3: None,
                    l3_bytes: None,
                    ccd: None,
                });
            }
        }
    }

    let (mut cores, mut packages, mut dies, mut caches) = (0i32, 0i32, 0i32, 0i32);
    for &(off, size) in &rel_recs {
        let span = &relations[off..off + size];
        let kind = u32_le(span, 0);
        if kind == 0 || kind == 3 || kind == 5 {
            if span.len() < 32 {
                return Err("truncated processor");
            }
            let members = member_indices(&cpus, span, 32, u16_le(span, 30) as usize)?;
            let id = match kind {
                0 => {
                    let v = cores;
                    cores += 1;
                    v
                }
                3 => {
                    let v = packages;
                    packages += 1;
                    v
                }
                _ => {
                    let v = dies;
                    dies += 1;
                    v
                }
            };
            let mcount = members.len() as i32;
            for (t, &idx) in members.iter().enumerate() {
                if kind == 0 {
                    if cpus[idx].core.is_some() {
                        return Err("overlapping core");
                    }
                    cpus[idx].core = Some(id);
                    cpus[idx].thread = Some(t as i32);
                    cpus[idx].thread_count = mcount;
                    cpus[idx].efficiency_class = Some(span[9]);
                } else if kind == 3 {
                    cpus[idx].package = Some(id);
                } else {
                    cpus[idx].die = Some(id);
                }
            }
        } else if kind == 2 {
            if span.len() < 40 {
                return Err("truncated cache");
            }
            if span[8] != 3 || u32_le(span, 16) != 0 {
                continue;
            }
            let cnt = u16_le(span, 38) as usize;
            let members = member_indices(&cpus, span, 40, if cnt == 0 { 1 } else { cnt })?;
            let l3_bytes = u32_le(span, 12);
            for idx in members {
                if cpus[idx].l3.is_some() {
                    return Err("overlapping l3");
                }
                cpus[idx].l3 = Some(caches);
                cpus[idx].l3_bytes = Some(l3_bytes);
            }
            caches += 1;
        } else if kind == 1 || kind == 6 {
            if span.len() < 32 {
                return Err("truncated numa");
            }
            let cnt = if kind == 1 {
                1
            } else {
                u16_le(span, 30) as usize
            };
            let node = u32_le(span, 8) as i32;
            for idx in member_indices(&cpus, span, 32, cnt)? {
                cpus[idx].numa_node = Some(node);
            }
        }
    }

    let mut set_core_keys: BTreeMap<(u16, u8), Vec<usize>> = BTreeMap::new();
    for &(off, size) in &iterate_records(cpu_sets, true)? {
        let span = &cpu_sets[off..off + size];
        if u32_le(span, 4) != 0 {
            continue;
        }
        if span.len() < 32 {
            return Err("truncated cpuset");
        }
        let set_group = u16_le(span, 12);
        let set_index = span[14] as i32;
        if let Some(pos) = cpus
            .iter()
            .position(|c| c.group == set_group && c.index == set_index)
        {
            if cpus[pos].cpu_set_id.is_some() {
                return Err("duplicate cpuset");
            }
            cpus[pos].cpu_set_id = Some(u32_le(span, 8));
            cpus[pos].efficiency_class = Some(span[18]);
            set_core_keys
                .entry((set_group, span[15]))
                .or_default()
                .push(pos);
        }
    }

    for members in set_core_keys.values() {
        let mut known: Vec<i32> = members
            .iter()
            .filter_map(|&idx| cpus[idx].core)
            .collect();
        known.sort_unstable();
        known.dedup();
        if known.len() > 1 {
            return Err("cpuset core conflict");
        }
        let id = if known.len() == 1 {
            known[0]
        } else {
            let v = cores;
            cores += 1;
            v
        };
        for &idx in members {
            if cpus[idx].core.is_none() {
                cpus[idx].core = Some(id);
            }
        }
    }

    let mut by_core: BTreeMap<i32, Vec<usize>> = BTreeMap::new();
    for (idx, c) in cpus.iter().enumerate() {
        if let Some(core_id) = c.core {
            by_core.entry(core_id).or_default().push(idx);
        }
    }
    for mut siblings in by_core.into_values() {
        siblings.sort_by_key(|&i| (cpus[i].group, cpus[i].index));
        let count = siblings.len() as i32;
        for (t, idx) in siblings.into_iter().enumerate() {
            cpus[idx].thread = Some(t as i32);
            cpus[idx].thread_count = count;
        }
    }

    infer_known_ryzen_ccd(&mut cpus, name);

    Ok(ProcmanTopologyResult {
        groups,
        processors: cpus,
        processor_name: name.to_string(),
        detection_note: String::new(),
        cpu_set_masks_supported: cpu_set_masks_supported(),
    })
}

fn infer_known_ryzen_ccd(cpus: &mut [ProcmanLogicalCpu], name: &str) {
    if cpus.is_empty()
        || cpus
            .iter()
            .any(|c| c.core.is_none() || c.package.is_none() || c.l3.is_none())
    {
        return;
    }
    let known = is_known_ryzen_chiplet_name(name);
    if !known {
        return;
    }
    let mut domains: BTreeMap<i32, Vec<usize>> = BTreeMap::new();
    for (idx, c) in cpus.iter().enumerate() {
        if let Some(l3) = c.l3 {
            domains.entry(l3).or_default().push(idx);
        }
    }
    if domains.is_empty() || domains.len() > 2 {
        return;
    }
    for members in domains.values() {
        let pkgs: BTreeSet<_> = members.iter().filter_map(|&i| cpus[i].package).collect();
        let cores: BTreeSet<_> = members.iter().filter_map(|&i| cpus[i].core).collect();
        let valid_l3 = members
            .iter()
            .all(|&i| matches!(cpus[i].l3_bytes, Some(33554432) | Some(100663296)));
        if pkgs.len() != 1 || cores.len() > 8 || !valid_l3 {
            return;
        }
    }
    for (ccd_id, members) in domains.into_values().enumerate() {
        for idx in members {
            cpus[idx].ccd = Some(ccd_id as i32);
        }
    }
}

fn is_known_ryzen_chiplet_name(name: &str) -> bool {
    let Some(rest) = name.strip_prefix("AMD Ryzen ") else {
        return false;
    };
    let mut parts = rest.split_whitespace();
    let Some(tier) = parts.next() else {
        return false;
    };
    let Some(model) = parts.next() else {
        return false;
    };
    if tier == "9" && (model == "7940HX" || model == "7945HX") {
        return true;
    }
    if !matches!(tier, "5" | "7" | "9") {
        return false;
    }
    let digits = model.trim_end_matches(|c: char| !c.is_ascii_digit());
    let suffix = &model[digits.len()..];
    if !matches!(suffix, "" | "X" | "XT" | "X3D") || digits.len() != 4 {
        return false;
    }
    let bytes = digits.as_bytes();
    matches!(bytes[0], b'5' | b'7' | b'9') && matches!(bytes[1], b'6'..=b'9')
}

pub fn read_cpu_brand() -> String {
    #[cfg(target_arch = "x86_64")]
    {
        use core::arch::x86_64::__cpuid;
        let max_ext = __cpuid(0x8000_0000).eax;
        if max_ext < 0x8000_0004 {
            return String::new();
        }
        let mut raw = [0u8; 48];
        for i in 0..3u32 {
            let r = __cpuid(0x8000_0002 + i);
            let off = (i as usize) * 16;
            raw[off..off + 4].copy_from_slice(&r.eax.to_le_bytes());
            raw[off + 4..off + 8].copy_from_slice(&r.ebx.to_le_bytes());
            raw[off + 8..off + 12].copy_from_slice(&r.ecx.to_le_bytes());
            raw[off + 12..off + 16].copy_from_slice(&r.edx.to_le_bytes());
        }
        let end = raw.iter().position(|&b| b == 0).unwrap_or(raw.len());
        String::from_utf8_lossy(&raw[..end]).trim().to_string()
    }
    #[cfg(not(target_arch = "x86_64"))]
    {
        String::new()
    }
}

fn detect_intel_core_kinds(cpus: &mut [ProcmanLogicalCpu]) {
    #[cfg(target_arch = "x86_64")]
    unsafe {
        use core::arch::x86_64::__cpuid;
        let leaf0 = __cpuid(0);
        let mut vendor = [0u8; 12];
        vendor[0..4].copy_from_slice(&leaf0.ebx.to_le_bytes());
        vendor[4..8].copy_from_slice(&leaf0.edx.to_le_bytes());
        vendor[8..12].copy_from_slice(&leaf0.ecx.to_le_bytes());
        if &vendor != b"GenuineIntel" || leaf0.eax < 0x1A {
            return;
        }
        let leaf7 = core::arch::x86_64::__cpuid_count(7, 0);
        if (leaf7.edx & (1 << 15)) == 0 {
            return; // not hybrid
        }
        let coords: Vec<(u16, i32)> = cpus.iter().map(|c| (c.group, c.index)).collect();
        let kinds = std::thread::spawn(move || {
            let mut out = Vec::with_capacity(coords.len());
            let thread = GetCurrentThread();
            for (group, index) in coords {
                let mut kind = String::new();
                if (0..64).contains(&index) {
                    let aff = GroupAffinity {
                        mask: 1usize << (index as usize),
                        group,
                        reserved: [0; 3],
                    };
                    let mut prev = GroupAffinity::default();
                    if SetThreadGroupAffinity(thread, &aff, &mut prev) != 0 {
                        let r = __cpuid(0x1A);
                        match (r.eax >> 24) & 0xFF {
                            0x40 => kind = "P".to_string(),
                            0x20 => kind = "E".to_string(),
                            _ => {}
                        }
                    }
                }
                out.push(kind);
            }
            out
        })
        .join()
        .unwrap_or_default();
        for (cpu, kind) in cpus.iter_mut().zip(kinds) {
            cpu.core_kind = kind;
        }
    }
}
