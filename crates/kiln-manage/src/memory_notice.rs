// SPDX-License-Identifier: MIT
//! Pre-Play memory estimate and notice (Kiln 1.0).
//!
//! Where the mod-memory formula lives: [`HoldPolicy::for_kiln_v1`] and [`estimate_profile`] in this file.
//! When Kiln changes what stays in RAM (for example, serving cooked blobs from disk on Windows 10, Proton/Wine or
//! dedicated servers, not only on Windows 11's disk container), update [`HoldPolicy::for_kiln_v1`] here so the launcher's
//! estimate stays true to what Kiln holds.
//!
//! Rules:
//! - Nothing here ever refuses a game start.
//! - No text suggests turning off, disabling, or removing a mod (items in a world could be lost).
//! - Any value that cannot be read is `None`: say nothing, never guess.
//! - The game's own need comes from this PC's `<game>/kiln/state/memory.json` (written by `Kiln.Host/MemoryLine.cs`).
//!   Without a record, only the mods' breakdown is shown; no comparison and no guess.
//! - Mod names stay local (UI, local log, local report); never sent in usage counts.

use crate::game::{GameInstall, GameKind, Platform};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::Result;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::path::{Path, PathBuf};

/// Minimum shortage before the launcher shows a note or asks to confirm commit memory (1 GiB).
/// Smaller shortages are written only to `kiln.log`.
pub const SHORT_THRESHOLD_BYTES: u64 = 1 << 30;
/// How much a shortage must grow before a previously shown notice speaks again (1 GiB).
pub const GAP_GROWTH_BYTES: u64 = 1 << 30;
/// Headroom added to the Windows commit limit need (0.5 GiB).
pub const COMMIT_HEADROOM_BYTES: u64 = 512 << 20;

/// Base RAM held by Kiln + .NET runtime + overlay/fonts/maps on a client (~450 MiB: 300 MiB .NET base + 150 MiB Kiln).
pub const BASE_KILN_CLIENT_BYTES: u64 = 450 << 20;
/// Base RAM held by Kiln + .NET runtime on a dedicated server (no overlay/UI/icons: ~250 MiB).
pub const BASE_KILN_SERVER_BYTES: u64 = 250 << 20;
/// Per-enabled-mod managed/metadata overhead (~3 MiB per mod).
pub const PER_MOD_BASE_BYTES: u64 = 3 << 20;

// Mirrors `native/services/vfx/texture_pool.h` so the GPU effect pool estimate matches Kiln's runtime pool plan.
const VFX_MIB: u64 = 1 << 20;
const VFX_PAGE: u64 = 64 * 1024;
const VFX_DRIVER_ROOM: u64 = 128 * 1024;
const VFX_RESERVE: u64 = 16 * VFX_MIB;
const VFX_MOD_ROOM: u64 = 32 * VFX_MIB;
const VFX_POOL_MAX: u64 = 1024 * VFX_MIB;
const VFX_GAME_POOL_NORMAL: u64 = 256 * VFX_MIB;
const VFX_GAME_POOL_SMALL: u64 = 80 * VFX_MIB;
const VFX_SMALL_CARD_CUTOFF: u64 = 4596 * VFX_MIB;

// ---------------------------------------------------------------- Kiln 1.0 RAM hold policy

/// What this Kiln version holds in RAM during play.
///
/// **Maintainer note:** update [`HoldPolicy::for_kiln_v1`] whenever Kiln moves another class of mod data out of RAM
/// (for instance, when cooked blobs move off RAM on Windows 10, Wine/Proton, or dedicated servers).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HoldPolicy {
    /// Whole `.kiln` packages held in RAM. `false` in Kiln 1.0 (`ModPackage.ReadFrom` frees `PackageMemory` once unpacked).
    pub packages_in_ram: bool,
    /// Cooked blobs (`assets.json` `kind: "blob"` and resource patch blobs) held in RAM.
    /// `false` on Windows 11 clients using `assets.disk_container` (`ioRing` `"auto"` or `"disk"`);
    /// `true` on Windows 10, Proton/Wine, Linux, dedicated servers, or `ioRing: "off"`.
    pub blobs_in_ram: bool,
    /// Cooked resources (`assets.json` `kind: "resource"`): the game keeps pointers, so they stay in RAM.
    pub resources_in_ram: bool,
    /// Effect texture blobs (`kiln.vfx` via `kiln.assets`): freed on Windows 11 disk container, kept in RAM elsewhere.
    pub effects_in_ram: bool,
    /// Kiln runtime + .NET base bytes.
    pub base_kiln_bytes: u64,
    /// Per-mod base bytes.
    pub per_mod_bytes: u64,
    /// Dedicated server skips client-only assets (models, textures, icons, effects).
    pub client: bool,
}

impl HoldPolicy {
    /// Exact RAM-holding behavior of Kiln 1.0 for this install.
    pub fn for_kiln_v1(kind: GameKind, disk_container_active: bool) -> Self {
        let client = kind == GameKind::Client;
        let blobs_in_ram = !(client && disk_container_active);
        HoldPolicy {
            packages_in_ram: false,
            blobs_in_ram,
            resources_in_ram: true,
            effects_in_ram: client && blobs_in_ram,
            base_kiln_bytes: if client { BASE_KILN_CLIENT_BYTES } else { BASE_KILN_SERVER_BYTES },
            per_mod_bytes: PER_MOD_BASE_BYTES,
            client,
        }
    }
}

/// Whether a game install uses Windows 11's `assets.disk_container` (`ioRing` `"auto"` or `"disk"` on Windows 11 client).
pub fn disk_container_expected(install: &GameInstall, is_windows_11: bool) -> bool {
    if install.kind != GameKind::Client || install.platform != Platform::Windows || !is_windows_11 {
        return false;
    }
    // Check kiln.json `assets.ioRing` (default is "auto" -> disk container on Windows 11).
    let kiln_json = install.path.join("kiln").join("kiln.json");
    if let Ok(text) = std::fs::read_to_string(&kiln_json) {
        if let Some(mode) = parse_ioring_mode(&text) {
            return matches!(mode.as_str(), "auto" | "disk");
        }
    }
    true
}

/// Reads `assets.ioRing` from kiln.json (accepting JSON or JSONC comments as the core does).
fn parse_ioring_mode(text: &str) -> Option<String> {
    let v = crate::jsonc::parse(text).ok()?;
    let r = v.get("assets")?.get("ioRing")?;
    if let Some(b) = r.as_bool() {
        return Some(if b { "on" } else { "off" }.to_string());
    }
    let s = r.as_str()?.trim().to_ascii_lowercase();
    match s.as_str() {
        "off" | "0" | "false" => Some("off".into()),
        "on" | "1" | "true" => Some("on".into()),
        "auto" => Some("auto".into()),
        "disk" => Some("disk".into()),
        _ => None,
    }
}

// ---------------------------------------------------------------- previous session peaks (kiln/state/memory.json)

/// Previous session peaks read from `<game>/kiln/state/memory.json` (written by `managed/Kiln.Host/MemoryLine.cs`).
/// Field names match the JSON schema verbatim.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionMemoryFile {
    pub format: u32,
    #[serde(default)]
    pub side: Option<String>,
    #[serde(default)]
    pub started: Option<String>,
    #[serde(default)]
    pub updated: Option<String>,
    #[serde(default)]
    pub peaks: SessionPeaks,
    #[serde(default)]
    pub ram_total: Option<u64>,
    #[serde(default)]
    pub video_budget: Option<u64>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionPeaks {
    #[serde(default)]
    pub process: Option<u64>,
    #[serde(default)]
    pub commit: Option<u64>,
    #[serde(default)]
    pub dotnet: Option<u64>,
    #[serde(default)]
    pub kiln: Option<u64>,
    #[serde(default)]
    pub video: Option<u64>,
    #[serde(default)]
    pub game_video: Option<u64>,
}

impl SessionPeaks {
    fn non_zero(v: Option<u64>) -> Option<u64> {
        v.filter(|&n| n > 0)
    }

    pub fn sanitized(&self) -> Self {
        SessionPeaks {
            process: Self::non_zero(self.process),
            commit: Self::non_zero(self.commit),
            dotnet: Self::non_zero(self.dotnet),
            kiln: self.kiln, // A measured zero is valid when no mod files are held.
            video: Self::non_zero(self.video),
            game_video: Self::non_zero(self.game_video),
        }
    }

    /// A missing reading is different from a measured zero. Without both we cannot
    /// separate the old profile from the game's own memory use.
    pub fn kiln_and_dotnet(&self) -> Option<u64> {
        self.kiln?.checked_add(self.dotnet?)
    }

    pub fn any(&self) -> bool {
        self.process.is_some() || self.commit.is_some() || self.video.is_some() || self.game_video.is_some()
    }
}

/// Reads `<game>/kiln/state/memory.json` if present and format 1. Returns `None` if missing, unreadable, or unsupported.
pub fn read_session_memory(game_dir: &Path, expected_side: GameKind) -> Option<SessionMemoryFile> {
    let path = game_dir.join("kiln").join("state").join("memory.json");
    let text = std::fs::read_to_string(&path).ok()?;
    parse_session_memory(&text, expected_side)
}

pub fn parse_session_memory(text: &str, expected_side: GameKind) -> Option<SessionMemoryFile> {
    let mut parsed: SessionMemoryFile = serde_json::from_str(text).ok()?;
    if parsed.format != 1 {
        return None;
    }
    let want = match expected_side {
        GameKind::Client => "client",
        GameKind::Server => "server",
    };
    if let Some(side) = parsed.side.as_deref() {
        if !side.eq_ignore_ascii_case(want) {
            return None;
        }
    }
    parsed.peaks = parsed.peaks.sanitized();
    parsed.ram_total = parsed.ram_total.filter(|&n| n > 0);
    parsed.video_budget = parsed.video_budget.filter(|&n| n > 0);
    Some(parsed)
}

// ---------------------------------------------------------------- machine memory & VRAM readers

/// Live memory snapshot of this PC before the game starts. Every unreadable field is `None` (never guessed).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MachineMemory {
    /// Available physical RAM (bytes).
    pub ram_free: Option<u64>,
    /// Total physical RAM (bytes).
    pub ram_total: Option<u64>,
    /// Free swap on Linux/Proton (bytes).
    pub swap_free: Option<u64>,
    /// Available Windows commit limit (bytes). `None` on Linux/Proton/macOS.
    pub commit_free: Option<u64>,
    /// Total Windows commit limit (bytes). `None` on Linux/Proton/macOS.
    pub commit_total: Option<u64>,
    /// Free graphics memory before the game starts (bytes). `None` on Steam Deck or when unreadable.
    pub video_free: Option<u64>,
    /// Total dedicated graphics memory (bytes).
    pub video_total: Option<u64>,
    /// Graphics memory currently held by other programs (bytes).
    pub video_held_by_others: Option<u64>,
    /// True on Steam Deck (RAM and video memory share one pool).
    pub steam_deck: bool,
    /// True when the game runs under Proton/Wine (no Windows commit limit; compare RAM + swap).
    pub proton_or_wine: bool,
    /// True on native Windows 11 (build >= 22000).
    pub windows_11: bool,
}

impl MachineMemory {
    /// Reads live host RAM, commit/swap, and graphics memory for `platform`.
    pub fn read(platform: Platform) -> Self {
        let proton_or_wine = matches!(platform, Platform::Proton | Platform::Wine);
        #[cfg(target_os = "linux")]
        {
            read_machine_linux(proton_or_wine)
        }
        #[cfg(windows)]
        {
            read_machine_windows(proton_or_wine)
        }
        #[cfg(not(any(target_os = "linux", windows)))]
        {
            MachineMemory { proton_or_wine, ..Default::default() }
        }
    }
}

#[cfg(target_os = "linux")]
fn read_machine_linux(_proton_or_wine: bool) -> MachineMemory {
    let meminfo = std::fs::read_to_string("/proc/meminfo").ok();
    let (ram_free, ram_total, swap_free) = meminfo.as_deref().map(parse_proc_meminfo).unwrap_or((None, None, None));
    let (cg_avail, cg_limit) = linux_cgroup_memory();
    let ram_free = match (ram_free, cg_avail) {
        (Some(a), Some(c)) => Some(a.min(c)),
        (a, c) => a.or(c),
    };
    let ram_total = match (ram_total, cg_limit) {
        (Some(t), Some(c)) => Some(t.min(c)),
        (t, c) => t.or(c),
    };
    let sys = crate::community::hardware::Sys::default();
    let steam_deck = std::env::var_os("SteamDeck").is_some_and(|v| v == "1")
        || crate::community::hardware::deck_model(&sys.dmi).is_some();
    let (video_total, video_held_by_others, video_free) = if steam_deck {
        (None, None, None)
    } else {
        read_linux_vram(&sys)
    };
    MachineMemory {
        ram_free,
        ram_total,
        swap_free,
        commit_free: None,
        commit_total: None,
        video_free,
        video_total,
        video_held_by_others,
        steam_deck,
        proton_or_wine: true, // Linux host always runs Enshrouded via Proton or Wine
        windows_11: false,
    }
}

/// Parses `MemAvailable`, `MemTotal`, and `SwapFree` from `/proc/meminfo` (bytes).
#[cfg(any(target_os = "linux", test))]
pub(crate) fn parse_proc_meminfo(text: &str) -> (Option<u64>, Option<u64>, Option<u64>) {
    let (mut avail, mut total, mut swap_free) = (None, None, None);
    for line in text.lines() {
        let parse_kb = |rest: &str| rest.split_whitespace().next().and_then(|s| s.parse::<u64>().ok()).map(|kb| kb.saturating_mul(1024));
        if let Some(rest) = line.strip_prefix("MemAvailable:") {
            avail = parse_kb(rest);
        } else if let Some(rest) = line.strip_prefix("MemTotal:") {
            total = parse_kb(rest);
        } else if let Some(rest) = line.strip_prefix("SwapFree:") {
            swap_free = parse_kb(rest);
        }
    }
    (avail, total.filter(|&n| n > 0), swap_free)
}

#[cfg(target_os = "linux")]
fn linux_cgroup_memory() -> (Option<u64>, Option<u64>) {
    let read_u64 = |p: &str| std::fs::read_to_string(p).ok().and_then(|s| s.trim().parse::<u64>().ok());
    if let Some(max) = read_u64("/sys/fs/cgroup/memory.max") {
        let cur = read_u64("/sys/fs/cgroup/memory.current").unwrap_or(0);
        return (Some(max.saturating_sub(cur)), Some(max));
    }
    if let Some(max) = read_u64("/sys/fs/cgroup/memory/memory.limit_in_bytes") {
        if max < (1u64 << 60) {
            let cur = read_u64("/sys/fs/cgroup/memory/memory.usage_in_bytes").unwrap_or(0);
            return (Some(max.saturating_sub(cur)), Some(max));
        }
    }
    (None, None)
}

#[cfg(target_os = "linux")]
fn read_linux_vram(sys: &crate::community::hardware::Sys) -> (Option<u64>, Option<u64>, Option<u64>) {
    // Check sysfs `mem_info_vram_total` and `mem_info_vram_used` for AMD/Intel cards, picking the largest discrete card.
    if let Ok(rd) = std::fs::read_dir(&sys.drm) {
        let mut cards: Vec<String> = rd
            .flatten()
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .filter(|n| n.strip_prefix("card").is_some_and(|r| !r.is_empty() && r.bytes().all(|b| b.is_ascii_digit())))
            .collect();
        cards.sort();
        let mut best: Option<(u64, u64)> = None;
        let mut has_nvidia = false;
        for c in cards {
            let dev = sys.drm.join(&c).join("device");
            let driver = std::fs::read_link(dev.join("driver"))
                .ok()
                .and_then(|l| l.file_name().map(|n| n.to_string_lossy().into_owned()))
                .unwrap_or_default();
            if driver == "nvidia" {
                has_nvidia = true;
            }
            let total = std::fs::read_to_string(dev.join("mem_info_vram_total"))
                .ok()
                .and_then(|t| t.trim().parse::<u64>().ok())
                .filter(|&n| n > 0);
            let used = std::fs::read_to_string(dev.join("mem_info_vram_used"))
                .ok()
                .and_then(|t| t.trim().parse::<u64>().ok());
            if let (Some(t), Some(u)) = (total, used) {
                if best.is_none_or(|(bt, _)| t > bt) {
                    best = Some((t, u));
                }
            }
        }
        if let Some((total, used)) = best {
            return (Some(total), Some(used), Some(total.saturating_sub(used)));
        }
        if has_nvidia && sys.nvidia_smi {
            if let Some((total, used)) = read_nvidia_vram() {
                return (Some(total), Some(used), Some(total.saturating_sub(used)));
            }
        }
    }
    (None, None, None)
}

#[cfg(target_os = "linux")]
fn read_nvidia_vram() -> Option<(u64, u64)> {
    let exe = crate::util::which("nvidia-smi")?;
    let mut child = crate::hostenv::command(&exe)
        .args(["--query-gpu=memory.total,memory.used", "--format=csv,noheader,nounits"])
        .stdin(std::process::Stdio::null())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::null())
        .spawn()
        .ok()?;
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(2);
    loop {
        if child.try_wait().ok()?.is_some() {
            break;
        }
        if std::time::Instant::now() > deadline {
            let _ = child.kill();
            let _ = child.wait();
            return None;
        }
        std::thread::sleep(std::time::Duration::from_millis(25));
    }
    let mut out = String::new();
    std::io::Read::read_to_string(&mut child.stdout.take()?, &mut out).ok()?;
    parse_nvidia_smi_vram(&out)
}

/// Parses `nvidia-smi --query-gpu=memory.total,memory.used --format=csv,noheader,nounits` (MiB -> bytes),
/// picking the GPU with the largest total VRAM.
#[cfg(any(target_os = "linux", test))]
pub(crate) fn parse_nvidia_smi_vram(text: &str) -> Option<(u64, u64)> {
    let mut best: Option<(u64, u64)> = None;
    for line in text.lines() {
        let mut parts = line.split(',').map(str::trim);
        let total = parts.next()?.parse::<u64>().ok().filter(|&n| n > 0)?.saturating_mul(1024 * 1024);
        let used = parts.next()?.parse::<u64>().ok()?.saturating_mul(1024 * 1024);
        if best.is_none_or(|(bt, _)| total > bt) {
            best = Some((total, used));
        }
    }
    best
}

#[cfg(windows)]
fn read_machine_windows(proton_or_wine: bool) -> MachineMemory {
    let (ram_free, ram_total, commit_free, commit_total) = win_memory_status(proton_or_wine);
    let windows_11 = !proton_or_wine && is_windows_11();
    let (video_total, video_held_by_others, video_free) = win_dxgi_vram();
    MachineMemory {
        ram_free,
        ram_total,
        swap_free: None,
        commit_free,
        commit_total,
        video_free,
        video_total,
        video_held_by_others,
        steam_deck: false,
        proton_or_wine,
        windows_11,
    }
}

#[cfg(windows)]
fn win_memory_status(wine: bool) -> (Option<u64>, Option<u64>, Option<u64>, Option<u64>) {
    #[repr(C)]
    struct MemoryStatusEx {
        dw_length: u32,
        dw_memory_load: u32,
        ull_total_phys: u64,
        ull_avail_phys: u64,
        ull_total_page_file: u64,
        ull_avail_page_file: u64,
        ull_total_virtual: u64,
        ull_avail_virtual: u64,
        ull_avail_extended_virtual: u64,
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GlobalMemoryStatusEx(buf: *mut MemoryStatusEx) -> i32;
    }
    let mut s: MemoryStatusEx = unsafe { std::mem::zeroed() };
    s.dw_length = std::mem::size_of::<MemoryStatusEx>() as u32;
    if unsafe { GlobalMemoryStatusEx(&mut s) } == 0 || s.ull_total_phys == 0 {
        return (None, None, None, None);
    }
    let ram_free = Some(s.ull_avail_phys);
    let ram_total = Some(s.ull_total_phys);
    let commit_free = if wine || s.ull_total_page_file == 0 { None } else { Some(s.ull_avail_page_file) };
    let commit_total = if wine || s.ull_total_page_file == 0 { None } else { Some(s.ull_total_page_file) };
    (ram_free, ram_total, commit_free, commit_total)
}

#[cfg(windows)]
fn is_windows_11() -> bool {
    use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ};
    let wide = |s: &str| s.encode_utf16().chain(std::iter::once(0)).collect::<Vec<u16>>();
    let k = wide(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
    let v = wide("CurrentBuildNumber");
    let mut buf = [0u16; 32];
    let mut len = (buf.len() * 2) as u32;
    let rc = unsafe {
        RegGetValueW(HKEY_LOCAL_MACHINE, k.as_ptr(), v.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), buf.as_mut_ptr() as *mut _, &mut len)
    };
    if rc != 0 {
        return false;
    }
    let n = (len as usize / 2).saturating_sub(1).min(buf.len());
    String::from_utf16_lossy(&buf[..n]).trim().parse::<u32>().is_ok_and(|b| b >= 22000)
}

/// Queries local dedicated GPU memory via `dxgi.dll`'s `CreateDXGIFactory1` + `IDXGIAdapter3::QueryVideoMemoryInfo`.
/// Loaded dynamically so the binary links without `dxgi.lib` and returns `(None, None, None)` cleanly if unavailable.
#[cfg(windows)]
fn win_dxgi_vram() -> (Option<u64>, Option<u64>, Option<u64>) {
    use std::ffi::c_void;

    #[repr(C)]
    struct Guid {
        data1: u32,
        data2: u16,
        data3: u16,
        data4: [u8; 8],
    }

    #[repr(C)]
    struct Luid {
        low_part: u32,
        high_part: i32,
    }

    #[repr(C)]
    struct DxgiAdapterDesc1 {
        description: [u16; 128],
        vendor_id: u32,
        device_id: u32,
        sub_sys_id: u32,
        revision: u32,
        dedicated_video_memory: usize,
        dedicated_system_memory: usize,
        shared_system_memory: usize,
        adapter_luid: Luid,
        flags: u32,
    }

    #[repr(C)]
    struct DxgiQueryVideoMemoryInfo {
        budget: u64,
        current_usage: u64,
        available_for_reservation: u64,
        current_reservation: u64,
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn LoadLibraryW(name: *const u16) -> *mut c_void;
        fn GetProcAddress(module: *mut c_void, name: *const u8) -> *const c_void;
        fn FreeLibrary(module: *mut c_void) -> i32;
    }

    // IID_IDXGIFactory1: {770aae78-f26f-4dba-a829-253c83d1b387}
    const IID_IDXGIFACTORY1: Guid = Guid { data1: 0x770aae78, data2: 0xf26f, data3: 0x4dba, data4: [0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87] };
    // IID_IDXGIAdapter3: {645967A4-1392-4310-A798-8053CE3E93FD}
    const IID_IDXGIADAPTER3: Guid = Guid { data1: 0x645967a4, data2: 0x1392, data3: 0x4310, data4: [0xa7, 0x98, 0x80, 0x53, 0xce, 0x3e, 0x93, 0xfd] };
    const DXGI_ADAPTER_FLAG_SOFTWARE: u32 = 2;
    const DXGI_MEMORY_SEGMENT_GROUP_LOCAL: u32 = 0;

    unsafe fn vtable_fn(obj: *mut c_void, index: usize) -> *const c_void {
        let vtbl = *(obj as *const *const *const c_void);
        *vtbl.add(index)
    }
    unsafe fn release(obj: *mut c_void) {
        if !obj.is_null() {
            let f: unsafe extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(vtable_fn(obj, 2));
            let _ = f(obj);
        }
    }

    let dll_name: Vec<u16> = "dxgi.dll\0".encode_utf16().collect();
    let module = unsafe { LoadLibraryW(dll_name.as_ptr()) };
    if module.is_null() {
        return (None, None, None);
    }
    let result = (|| -> (Option<u64>, Option<u64>, Option<u64>) {
        let proc = unsafe { GetProcAddress(module, b"CreateDXGIFactory1\0".as_ptr()) };
        if proc.is_null() {
            return (None, None, None);
        }
        let create_factory: unsafe extern "system" fn(*const Guid, *mut *mut c_void) -> i32 = unsafe { std::mem::transmute(proc) };
        let mut factory: *mut c_void = std::ptr::null_mut();
        if unsafe { create_factory(&IID_IDXGIFACTORY1, &mut factory) } < 0 || factory.is_null() {
            return (None, None, None);
        }
        // IDXGIFactory1::EnumAdapters1 is vtable slot 12 (IUnknown 0..2, IDXGIObject 3..6, IDXGIFactory 7..11, IDXGIFactory1 12)
        let enum_adapters1: unsafe extern "system" fn(*mut c_void, u32, *mut *mut c_void) -> i32 =
            unsafe { std::mem::transmute(vtable_fn(factory, 12)) };

        let mut best: Option<(u64, u64)> = None; // (dedicated_total, available budget)
        for i in 0..16u32 {
            let mut adapter: *mut c_void = std::ptr::null_mut();
            if unsafe { enum_adapters1(factory, i, &mut adapter) } < 0 || adapter.is_null() {
                break;
            }
            // IDXGIAdapter1::GetDesc1 is vtable slot 10 (IUnknown 0..2, IDXGIObject 3..6, IDXGIAdapter 7..9, IDXGIAdapter1 10)
            let get_desc1: unsafe extern "system" fn(*mut c_void, *mut DxgiAdapterDesc1) -> i32 =
                unsafe { std::mem::transmute(vtable_fn(adapter, 10)) };
            let mut desc: DxgiAdapterDesc1 = unsafe { std::mem::zeroed() };
            if unsafe { get_desc1(adapter, &mut desc) } >= 0
                && (desc.flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0
                && desc.dedicated_video_memory > 0
            {
                let qi: unsafe extern "system" fn(*mut c_void, *const Guid, *mut *mut c_void) -> i32 =
                    unsafe { std::mem::transmute(vtable_fn(adapter, 0)) };
                let mut adapter3: *mut c_void = std::ptr::null_mut();
                if unsafe { qi(adapter, &IID_IDXGIADAPTER3, &mut adapter3) } >= 0 && !adapter3.is_null() {
                    // IDXGIAdapter3::QueryVideoMemoryInfo is vtable slot 14
                    // (IUnknown 0..2, IDXGIObject 3..6, IDXGIAdapter 7..9, IDXGIAdapter1 10, IDXGIAdapter2 11, IDXGIAdapter3 12..14)
                    let query_mem: unsafe extern "system" fn(*mut c_void, u32, u32, *mut DxgiQueryVideoMemoryInfo) -> i32 =
                        unsafe { std::mem::transmute(vtable_fn(adapter3, 14)) };
                    let mut info: DxgiQueryVideoMemoryInfo = unsafe { std::mem::zeroed() };
                    if unsafe { query_mem(adapter3, 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut info) } >= 0 && info.budget > 0 {
                        let total = desc.dedicated_video_memory as u64;
                        let free = info.budget.saturating_sub(info.current_usage);
                        // The budget belongs to this process. DXGI does not tell us what other programs hold.
                        if best.is_none_or(|(bt, _)| total > bt) {
                            best = Some((total, free));
                        }
                    }
                    unsafe { release(adapter3) };
                }
            }
            unsafe { release(adapter) };
        }
        unsafe { release(factory) };
        match best {
            Some((total, free)) => (Some(total), None, Some(free)),
            None => (None, None, None),
        }
    })();
    unsafe { FreeLibrary(module) };
    result
}

// ---------------------------------------------------------------- per-mod memory estimation

/// Estimated memory use for one enabled mod in a profile.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModMemoryEntry {
    pub id: String,
    pub name: String,
    pub kind: String,
    /// Estimated RAM this mod adds during play (bytes).
    pub ram_bytes: u64,
    /// Estimated graphics memory this mod's effect textures add to the game's effect pool (bytes).
    pub video_bytes: u64,
    /// True when the mod has cookable content not yet cooked, so RAM was estimated from its package/source size.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub uncooked_estimate: bool,
}

/// Complete profile memory estimate (always available for the profile page).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfileMemoryEstimate {
    pub profile_id: Option<String>,
    pub profile_name: Option<String>,
    /// Total RAM Kiln and all enabled mods add on top of the game (bytes) = `kiln_base_bytes + sum(mods.ram_bytes)`.
    pub total_ram_bytes: u64,
    /// Kiln runtime + .NET base RAM (bytes).
    pub kiln_base_bytes: u64,
    /// Total graphics memory Kiln adds to the effect texture pool for these mods (bytes).
    pub effect_video_added_bytes: u64,
    /// Total raw effect texture bytes across mods (before pool cap/reserve).
    pub effect_texture_bytes: u64,
    /// Number of unique mod effect textures counted.
    pub effect_texture_count: u32,
    /// Per-mod breakdown, sorted largest RAM first (then by name).
    pub mods: Vec<ModMemoryEntry>,
    /// SHA-256 fingerprint of enabled mods and hold policy, used to detect mod-list changes.
    pub mod_set_hash: String,
    /// True when Windows 11 disk container is expected to keep cooked blobs out of RAM.
    pub disk_container: bool,
}

/// Computes the exact BC7 mip-chain size of a single PNG texture (matches `kvx::texpool::texture_bytes` in
/// `native/services/vfx/texture_pool.h`).
pub fn vfx_texture_bytes(width: u32, height: u32, skip: u32) -> u64 {
    if width == 0 || height == 0 {
        return 0;
    }
    let mut levels = 1u32;
    let (mut w, mut h) = (width, height);
    while w > 1 || h > 1 {
        w = (w / 2).max(1);
        h = (h / 2).max(1);
        levels += 1;
    }
    let left_out = skip.min(levels.saturating_sub(1));
    let mut total = 0u64;
    for level in left_out..levels {
        let lw = if level < 32 { (width >> level).max(1) } else { 1 };
        let lh = if level < 32 { (height >> level).max(1) } else { 1 };
        let bw = u64::from(lw.div_ceil(4));
        let bh = u64::from(lh.div_ceil(4));
        total = total.saturating_add(bw.saturating_mul(bh).saturating_mul(16));
    }
    let min_one = total.max(1);
    min_one.div_ceil(VFX_PAGE).saturating_mul(VFX_PAGE)
}

/// Reads `(width, height)` from a PNG's 24-byte header + IHDR chunk without decoding pixels.
pub fn png_dimensions(bytes: &[u8]) -> Option<(u32, u32)> {
    const SIG: [u8; 8] = [137, 80, 78, 71, 13, 10, 26, 10];
    if bytes.len() < 24 || bytes[..8] != SIG || &bytes[12..16] != b"IHDR" {
        return None;
    }
    let w = u32::from_be_bytes([bytes[16], bytes[17], bytes[18], bytes[19]]);
    let h = u32::from_be_bytes([bytes[20], bytes[21], bytes[22], bytes[23]]);
    (w > 0 && h > 0).then_some((w, h))
}

fn png_dimensions_file(path: &Path) -> Option<(u32, u32)> {
    use std::io::Read;
    let mut f = std::fs::File::open(path).ok()?;
    let mut buf = [0u8; 24];
    f.read_exact(&mut buf).ok()?;
    png_dimensions(&buf)
}

/// How much VRAM Kiln adds to the game's effect texture pool for these mod textures (mirrors `kvx::texpool::plan`).
pub fn effect_pool_added_bytes(vram_total: Option<u64>, mod_texture_bytes: u64, texture_count: u32) -> u64 {
    if texture_count == 0 {
        return 0;
    }
    let skip: u32 = match vram_total {
        Some(v) if v < VFX_SMALL_CARD_CUTOFF => 1,
        _ => 0,
    };
    let game_pool = if skip > 0 { VFX_GAME_POOL_SMALL } else { VFX_GAME_POOL_NORMAL };
    let at_size = |full: u64| full >> (2 * skip.min(3));
    let wanted = mod_texture_bytes
        .saturating_add(u64::from(texture_count).saturating_mul(VFX_DRIVER_ROOM))
        .saturating_add(at_size(VFX_RESERVE))
        .max(at_size(VFX_MOD_ROOM + VFX_RESERVE));
    let most_added = match vram_total {
        Some(v) if v > 0 => v / if skip > 0 { 32 } else { 16 },
        _ => (if skip > 0 { 32 } else { 256 }) * VFX_MIB,
    };
    let want_rounded = wanted.div_ceil(VFX_MIB).saturating_mul(VFX_MIB);
    let added = want_rounded.min((most_added / VFX_MIB) * VFX_MIB);
    let pool = game_pool.saturating_add(added).min(VFX_POOL_MAX).max(game_pool);
    pool.saturating_sub(game_pool)
}

/// Scans one Kiln mod directory (loose folder or unpacked `.kiln-content/<sha>`) for `assets/assets.json` sizes and VFX
/// effect textures.
#[derive(Debug, Default)]
struct ModFileScan {
    blobs_bytes: u64,
    resources_bytes: u64,
    icons_bytes: u64,
    effect_bytes: u64,
    effect_count: u32,
    has_cook_source: bool,
    has_cooked_output: bool,
}

fn safe_join(base: &Path, rel: &str) -> Option<PathBuf> {
    if rel.is_empty() || rel.starts_with('/') || rel.starts_with('\\') || rel.contains(':') {
        return None;
    }
    let mut out = base.to_path_buf();
    for part in rel.split(['/', '\\']) {
        if part.is_empty() || part == "." {
            continue;
        }
        if part == ".." {
            return None;
        }
        out.push(part);
    }
    Some(out)
}

fn is_client_only_resource_type(ty: &str) -> bool {
    matches!(
        ty,
        "keen::RenderModelResource"
            | "keen::RenderMaterialResource"
            | "keen::RenderTextureResource"
            | "keen::UiTextureResource"
            | "keen::SoundResource"
            | "keen::SoundCueResource"
            | "keen::VfxResource"
    )
}

fn scan_assets_json_in_dir(mod_dir: &Path, text: &str, client: bool, out: &mut ModFileScan) {
    let Ok(doc) = serde_json::from_str::<serde_json::Value>(text) else { return };
    let Some(entries) = doc.get("entries").and_then(|v| v.as_array()) else { return };
    let assets_base = mod_dir.join("assets");
    let mut seen_blobs = HashSet::<PathBuf>::new();
    let mut seen_res = HashSet::<PathBuf>::new();
    let mut seen_icons = HashSet::<PathBuf>::new();

    for e in entries {
        let Some(obj) = e.as_object() else { continue };
        let kind = obj.get("kind").and_then(|v| v.as_str()).unwrap_or("");
        if !client && obj.get("side").and_then(|v| v.as_str()) == Some("client") {
            continue;
        }
        let file = obj.get("file").and_then(|v| v.as_str()).unwrap_or("");
        let resolve = |f: &str| -> Option<(PathBuf, u64)> {
            let p = safe_join(&assets_base, f).or_else(|| safe_join(mod_dir, f))?;
            let meta = std::fs::metadata(&p).ok()?;
            meta.is_file().then_some((p, meta.len()))
        };
        match kind {
            "blob" => {
                if let Some((p, len)) = resolve(file) {
                    if file.starts_with("cooked/") || file.starts_with("cooked\\") {
                        out.has_cooked_output = true;
                    }
                    if seen_blobs.insert(p) {
                        out.blobs_bytes = out.blobs_bytes.saturating_add(len);
                    }
                }
            }
            "resource" => {
                let ty = obj.get("type").and_then(|v| v.as_str()).unwrap_or("");
                if !client && is_client_only_resource_type(ty) {
                    continue;
                }
                if let Some((p, len)) = resolve(file) {
                    if file.starts_with("cooked/") || file.starts_with("cooked\\") {
                        out.has_cooked_output = true;
                    }
                    if seen_res.insert(p) {
                        out.resources_bytes = out.resources_bytes.saturating_add(len);
                    }
                }
                if let Some(patches) = obj.get("patch").and_then(|v| v.as_array()) {
                    for patch in patches {
                        if let Some(bf) = patch.get("blob").and_then(|v| v.as_str()) {
                            if let Some((p, len)) = resolve(bf) {
                                if bf.starts_with("cooked/") || bf.starts_with("cooked\\") {
                                    out.has_cooked_output = true;
                                }
                                if seen_blobs.insert(p) {
                                    out.blobs_bytes = out.blobs_bytes.saturating_add(len);
                                }
                            }
                        }
                    }
                }
            }
            "icon" | "texture" if client => {
                if let Some((p, len)) = resolve(file) {
                    if seen_icons.insert(p) {
                        // Cap per-icon decoded share conservatively; raw PNG size is a lower bound, RGBA decoded ~4x.
                        out.icons_bytes = out.icons_bytes.saturating_add(len);
                    }
                }
            }
            _ => {}
        }
    }
}

fn collect_vfx_texture_paths(doc: &serde_json::Value, out: &mut BTreeSet<String>) {
    let Some(vfx) = doc.get("vfx").and_then(|v| v.as_object()) else { return };
    for block in vfx.values() {
        let Some(particles) = block.get("particles").and_then(|v| v.as_array()) else { continue };
        for p in particles {
            for key in ["texture", "fallbackTexture"] {
                if let Some(s) = p.get(key).and_then(|v| v.as_str()).filter(|s| !s.is_empty()) {
                    out.insert(s.to_string());
                }
            }
        }
    }
}

fn scan_blocks_vfx_in_dir(mod_dir: &Path, skip: u32, out: &mut ModFileScan) {
    let mut textures = BTreeSet::<String>::new();
    for sub in ["blocks", "blocks/generated"] {
        let dir = mod_dir.join(sub);
        let Ok(rd) = std::fs::read_dir(&dir) else { continue };
        for entry in rd.flatten() {
            let p = entry.path();
            if p.extension().is_some_and(|e| e.eq_ignore_ascii_case("json")) && p.is_file() {
                out.has_cook_source = true;
                if let Ok(text) = std::fs::read_to_string(&p) {
                    if let Ok(doc) = serde_json::from_str::<serde_json::Value>(&text) {
                        collect_vfx_texture_paths(&doc, &mut textures);
                    }
                }
            }
        }
    }
    for rel in textures {
        if let Some(path) = safe_join(mod_dir, &rel) {
            if let Some((w, h)) = png_dimensions_file(&path) {
                out.effect_bytes = out.effect_bytes.saturating_add(vfx_texture_bytes(w, h, skip));
                out.effect_count = out.effect_count.saturating_add(1);
            }
        }
    }
}

fn scan_mod_dir(dir: &Path, client: bool, skip: u32) -> ModFileScan {
    let mut scan = ModFileScan::default();
    if dir.join("assets").join("cook.json").is_file() || dir.join("cook.json").is_file() {
        scan.has_cook_source = true;
    }
    let assets_json = dir.join("assets").join("assets.json");
    if let Ok(text) = std::fs::read_to_string(&assets_json) {
        scan_assets_json_in_dir(dir, &text, client, &mut scan);
    }
    // Also check assets/cooked/assets.json if present.
    let cooked_assets_json = dir.join("assets").join("cooked").join("assets.json");
    if let Ok(text) = std::fs::read_to_string(&cooked_assets_json) {
        scan_assets_json_in_dir(&dir.join("assets").join("cooked"), &text, client, &mut scan);
    }
    if client {
        scan_blocks_vfx_in_dir(dir, skip, &mut scan);
    }
    scan
}

#[cfg(feature = "zip")]
fn scan_kiln_package_zip(pkg_path: &Path, client: bool, skip: u32) -> ModFileScan {
    use std::io::Read;
    let mut scan = ModFileScan::default();
    let Ok(file) = std::fs::File::open(pkg_path) else { return scan };
    let Ok(mut zip) = zip::ZipArchive::new(file) else { return scan };
    let mut sizes = BTreeMap::<String, u64>::new();
    let mut assets_json_text: Option<String> = None;
    let mut vfx_textures = BTreeSet::<String>::new();

    for i in 0..zip.len() {
        let Ok(mut entry) = zip.by_index(i) else { continue };
        let Ok(raw_name) = entry.name() else { continue };
        let name = raw_name.replace('\\', "/");
        if entry.is_dir() {
            continue;
        }
        sizes.insert(name.clone(), entry.size());
        if name == "assets/cook.json" || name == "cook.json" {
            scan.has_cook_source = true;
        } else if name == "assets/assets.json" && entry.size() <= 16 << 20 {
            let mut s = String::new();
            if entry.read_to_string(&mut s).is_ok() {
                assets_json_text = Some(s);
            }
        } else if client
            && (name.starts_with("blocks/") && name.ends_with(".json"))
            && entry.size() <= 4 << 20
        {
            scan.has_cook_source = true;
            let mut s = String::new();
            if entry.read_to_string(&mut s).is_ok() {
                if let Ok(doc) = serde_json::from_str::<serde_json::Value>(&s) {
                    collect_vfx_texture_paths(&doc, &mut vfx_textures);
                }
            }
        }
    }

    if let Some(text) = assets_json_text {
        if let Ok(doc) = serde_json::from_str::<serde_json::Value>(&text) {
            if let Some(entries) = doc.get("entries").and_then(|v| v.as_array()) {
                let mut seen_blobs = HashSet::<String>::new();
                let mut seen_res = HashSet::<String>::new();
                let mut seen_icons = HashSet::<String>::new();
                let resolve = |f: &str| -> Option<(String, u64)> {
                    let norm = f.replace('\\', "/");
                    let a = format!("assets/{norm}");
                    if let Some(&sz) = sizes.get(&a) {
                        return Some((a, sz));
                    }
                    sizes.get(&norm).map(|&sz| (norm, sz))
                };
                for e in entries {
                    let Some(obj) = e.as_object() else { continue };
                    let kind = obj.get("kind").and_then(|v| v.as_str()).unwrap_or("");
                    if !client && obj.get("side").and_then(|v| v.as_str()) == Some("client") {
                        continue;
                    }
                    let file = obj.get("file").and_then(|v| v.as_str()).unwrap_or("");
                    match kind {
                        "blob" => {
                            if let Some((k, sz)) = resolve(file) {
                                if k.starts_with("assets/cooked/") {
                                    scan.has_cooked_output = true;
                                }
                                if seen_blobs.insert(k) {
                                    scan.blobs_bytes = scan.blobs_bytes.saturating_add(sz);
                                }
                            }
                        }
                        "resource" => {
                            let ty = obj.get("type").and_then(|v| v.as_str()).unwrap_or("");
                            if !client && is_client_only_resource_type(ty) {
                                continue;
                            }
                            if let Some((k, sz)) = resolve(file) {
                                if k.starts_with("assets/cooked/") {
                                    scan.has_cooked_output = true;
                                }
                                if seen_res.insert(k) {
                                    scan.resources_bytes = scan.resources_bytes.saturating_add(sz);
                                }
                            }
                            if let Some(patches) = obj.get("patch").and_then(|v| v.as_array()) {
                                for patch in patches {
                                    if let Some(bf) = patch.get("blob").and_then(|v| v.as_str()) {
                                        if let Some((k, sz)) = resolve(bf) {
                                            if k.starts_with("assets/cooked/") {
                                                scan.has_cooked_output = true;
                                            }
                                            if seen_blobs.insert(k) {
                                                scan.blobs_bytes = scan.blobs_bytes.saturating_add(sz);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        "icon" | "texture" if client => {
                            if let Some((k, sz)) = resolve(file) {
                                if seen_icons.insert(k) {
                                    scan.icons_bytes = scan.icons_bytes.saturating_add(sz);
                                }
                            }
                        }
                        _ => {}
                    }
                }
            }
        }
    }

    if client {
        for rel in vfx_textures {
            let norm = rel.replace('\\', "/");
            if let Ok(mut entry) = zip.by_name(&norm) {
                let mut hdr = [0u8; 24];
                if entry.read_exact(&mut hdr).is_ok() {
                    if let Some((w, h)) = png_dimensions(&hdr) {
                        scan.effect_bytes = scan.effect_bytes.saturating_add(vfx_texture_bytes(w, h, skip));
                        scan.effect_count = scan.effect_count.saturating_add(1);
                    }
                }
            }
        }
    }
    scan
}

fn mod_display_name(dirs: &DataDirs, lref: &LibraryRef, folder: Option<&Path>) -> String {
    if let Ok(rec) = crate::library::record(dirs, lref) {
        if let Some(name) = rec.name.filter(|s| !s.trim().is_empty()) {
            return name;
        }
    }
    if lref.kind == ModKind::Kiln {
        if let Some(dir) = folder {
            if let Ok(m) = crate::manifest::read_kiln(dir) {
                if !m.name.trim().is_empty() {
                    return m.name;
                }
            }
            if let Ok(text) = std::fs::read_to_string(dir.join(crate::manifest::KILN_MANIFEST)) {
                if let Ok(v) = serde_json::from_str::<serde_json::Value>(&text) {
                    if let Some(name) = v.get("name").and_then(|n| n.as_str()).filter(|s| !s.trim().is_empty()) {
                        return name.to_string();
                    }
                }
            }
        }
    }
    lref.id.clone()
}

/// Finds the unpacked `.kiln-content/<sha256>` folder for a packaged Kiln mod inside the game's data folder, if present.
fn unpacked_content_dir(game_data: &Path, mod_id: &str, pkg_path: &Path) -> Option<PathBuf> {
    let base = game_data.join(mod_id).join(crate::mod_package::CONTENT);
    if !base.is_dir() {
        return None;
    }
    // A refresh must not re-read a large, unchanged package. Always require its exact cache directory.
    let exact = base.join(crate::filecache::sha256(pkg_path).ok()?);
    exact.is_dir().then_some(exact)
}

fn kiln_mod_estimate(
    dirs: &DataDirs,
    game_data: Option<&Path>,
    m: &ProfileMod,
    policy: HoldPolicy,
    skip: u32,
) -> (ModMemoryEntry, u32) {
    let lref = LibraryRef { kind: ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let Ok(folder) = crate::library::path_of(dirs, &lref) else {
        return (
            ModMemoryEntry {
                id: m.id.clone(),
                name: m.id.clone(),
                kind: ModKind::Kiln.as_str().into(),
                ram_bytes: policy.per_mod_bytes,
                video_bytes: 0,
                uncooked_estimate: false,
            },
            0,
        );
    };
    let name = mod_display_name(dirs, &lref, Some(&folder));
    let pkg_name = crate::mod_package::filename(&m.id);
    let pkg_path = folder.join(&pkg_name);
    let is_pkg = pkg_path.is_file();
    let pkg_size = if is_pkg { std::fs::metadata(&pkg_path).map(|md| md.len()).unwrap_or(0) } else { 0 };

    let scan = if is_pkg {
        if let Some(unpacked) = game_data.and_then(|d| unpacked_content_dir(d, &m.id, &pkg_path)) {
            scan_mod_dir(&unpacked, policy.client, skip)
        } else {
            #[cfg(feature = "zip")]
            {
                scan_kiln_package_zip(&pkg_path, policy.client, skip)
            }
            #[cfg(not(feature = "zip"))]
            {
                ModFileScan::default()
            }
        }
    } else if folder.is_dir() {
        scan_mod_dir(&folder, policy.client, skip)
    } else {
        ModFileScan::default()
    };

    let mut ram = policy.per_mod_bytes;
    let mut uncooked_estimate = false;
    if policy.packages_in_ram {
        ram = ram.saturating_add(pkg_size);
    }
    if scan.blobs_bytes > 0 || scan.resources_bytes > 0 || scan.has_cooked_output {
        if policy.blobs_in_ram {
            ram = ram.saturating_add(scan.blobs_bytes);
        }
        if policy.resources_in_ram {
            ram = ram.saturating_add(scan.resources_bytes);
        }
    } else if scan.has_cook_source && pkg_size > 0 {
        // Before the first cook: in 33.3x FD used 2.1x package size (1.0x package + 1.1x cooked).
        // In 1.0 packages leave RAM after unpack, so only the cooked share remains (1.1x on memory queue;
        // ~0.15x small resources on Windows 11 disk container).
        uncooked_estimate = true;
        let est = if policy.blobs_in_ram {
            pkg_size.saturating_mul(11) / 10
        } else {
            pkg_size.saturating_mul(15) / 100
        };
        ram = ram.saturating_add(est);
    }
    if policy.client {
        ram = ram.saturating_add(scan.icons_bytes);
    }
    if policy.effects_in_ram {
        ram = ram.saturating_add(scan.effect_bytes);
    }

    (
        ModMemoryEntry {
            id: m.id.clone(),
            name,
            kind: ModKind::Kiln.as_str().into(),
            ram_bytes: ram,
            video_bytes: if policy.client { scan.effect_bytes } else { 0 },
            uncooked_estimate,
        },
        if policy.client { scan.effect_count } else { 0 },
    )
}

/// Estimates how much memory Kiln and the enabled mods of `profile` add on top of the game.
pub fn estimate_profile(
    dirs: &DataDirs,
    profile: Option<&Profile>,
    game_dir: Option<&Path>,
    policy: HoldPolicy,
    vram_total: Option<u64>,
) -> ProfileMemoryEstimate {
    let skip: u32 = match vram_total {
        Some(v) if v < VFX_SMALL_CARD_CUTOFF => 1,
        _ => 0,
    };
    let game_data = match (profile, game_dir) {
        (Some(p), _) if p.data_dir == crate::profile::DataDirMode::Profile => Some(dirs.profile(&p.id).join("data")),
        (_, Some(g)) => Some(g.join("kiln").join("data")),
        _ => None,
    };

    let mut mods = Vec::new();
    let mut hash_entries = Vec::<String>::new();
    let mut effect_texture_bytes = 0u64;
    let mut effect_texture_count = 0u32;

    if let Some(prof) = profile {
        for &kind in &ModKind::ALL {
            for m in prof.mods.list(kind) {
                if !m.enabled {
                    continue;
                }
                hash_entries.push(format!("{}:{}:{}:{}", kind.as_str(), m.id, m.version, m.hash));
                if kind == ModKind::Kiln {
                    let (entry, tex_count) = kiln_mod_estimate(dirs, game_data.as_deref(), m, policy, skip);
                    effect_texture_bytes = effect_texture_bytes.saturating_add(entry.video_bytes);
                    effect_texture_count = effect_texture_count.saturating_add(tex_count);
                    mods.push(entry);
                } else {
                    let lref = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
                    let name = mod_display_name(dirs, &lref, None);
                    mods.push(ModMemoryEntry {
                        id: m.id.clone(),
                        name,
                        kind: kind.as_str().into(),
                        ram_bytes: policy.per_mod_bytes,
                        video_bytes: 0,
                        uncooked_estimate: false,
                    });
                }
            }
        }
    }

    mods.sort_by(|a, b| b.ram_bytes.cmp(&a.ram_bytes).then_with(|| a.name.cmp(&b.name)).then_with(|| a.id.cmp(&b.id)));
    hash_entries.sort();

    let mut hasher = Sha256::new();
    hasher.update(if policy.blobs_in_ram { b"blobs:ram;".as_slice() } else { b"blobs:disk;".as_slice() });
    hasher.update(if policy.client { b"side:client;".as_slice() } else { b"side:server;".as_slice() });
    for item in &hash_entries {
        hasher.update(item.as_bytes());
        hasher.update(b"\n");
    }
    let mod_set_hash = crate::hash::hex(&hasher.finalize());

    let mods_sum: u64 = mods.iter().map(|m| m.ram_bytes).fold(0u64, u64::saturating_add);
    let total_ram_bytes = policy.base_kiln_bytes.saturating_add(mods_sum);
    let effect_video_added_bytes = if policy.client {
        effect_pool_added_bytes(vram_total, effect_texture_bytes, effect_texture_count)
    } else {
        0
    };

    ProfileMemoryEstimate {
        profile_id: profile.map(|p| p.id.clone()),
        profile_name: profile.map(|p| p.name.clone()),
        total_ram_bytes,
        kiln_base_bytes: policy.base_kiln_bytes,
        effect_video_added_bytes,
        effect_texture_bytes,
        effect_texture_count,
        mods,
        mod_set_hash,
        disk_container: !policy.blobs_in_ram && policy.client,
    }
}

// ---------------------------------------------------------------- last session normality & notice state

/// What the latest boot in `kiln.log`, `boot.json` and the crash folder say about whether the last session ended normally.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct LastSessionHealth {
    /// True if `kiln.log`'s latest boot had a "nearly full", OOM, or model-room warning.
    pub had_memory_trouble: bool,
    /// True if a crash report exists for or after `memory.json`'s start time.
    pub had_crash: bool,
    /// True if the last session's loaded mod set matches the current profile's enabled mods.
    pub same_mods: bool,
    /// True if `memory.json`'s session started in the latest boot or later (`boot.json`'s `bootStarted`): only then are its
    /// peaks the last start's.
    pub latest_boot: bool,
}

/// Checks `kiln.log`'s latest boot for memory trouble lines (read-only).
pub fn log_had_memory_trouble(text: &str) -> bool {
    let mut trouble = false;
    for line in text.lines() {
        if let Some(parsed) = crate::logs::parse_line(line) {
            let body = parsed.message.trim();
            if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
                trouble = false;
                continue;
            }
            if body.contains("memory: the machine's memory is nearly full")
                || body.contains("OutOfMemoryException")
                || body.contains("out-of-memory error reached Kiln")
                || body.starts_with("model memory: no room for ")
            {
                trouble = true;
            }
        }
    }
    trouble
}

/// Checks whether the last session's `<game>/kiln/state/mods.json` had the same enabled Kiln mods as `profile`.
fn last_session_same_mods(game_dir: &Path, profile: Option<&Profile>) -> bool {
    let Some(prof) = profile else { return false };
    let Ok(Some(boot)) = crate::state::read_boot(game_dir) else { return false };
    if boot.profile.id.as_deref() != Some(prof.id.as_str()) {
        return false;
    }
    let Ok(Some(mods_json)) = crate::state::read_mods(game_dir) else { return false };
    let ran: BTreeSet<(String, String)> = mods_json
        .mods
        .iter()
        .filter(|m| matches!(m.state, crate::state::ManagedState::Loaded))
        .map(|m| (m.id.clone(), m.version.clone().unwrap_or_default()))
        .collect();
    let want: BTreeSet<(String, String)> = prof
        .mods
        .kiln
        .iter()
        .filter(|m| m.enabled)
        .map(|m| (m.id.clone(), m.version.clone()))
        .collect();
    ran == want
}

/// Whether `memory.json`'s session started in the latest boot or later (`boot.json`'s `bootStarted`, to the millisecond;
/// .NET writes `started` to the tick). A start that only saw the menu, or ended while its world loaded, keeps an earlier
/// start's bigger record (Kiln.Host's MemoryAccount), so that record says nothing about how the latest start went.
/// Without either time it cannot tell, and says no.
fn last_session_in_latest_boot(game_dir: &Path, started: Option<&str>) -> bool {
    let Some(started) = started.and_then(rfc3339_ms) else { return false };
    let Ok(Some(boot)) = crate::state::read_boot(game_dir) else { return false };
    boot.boot_started.as_deref().and_then(rfc3339_ms).is_some_and(|boot_started| started >= boot_started)
}

/// An RFC 3339 time in milliseconds since 1970, digits past the millisecond cut off.
fn rfc3339_ms(text: &str) -> Option<i64> {
    let seconds = crate::util::parse_rfc3339(text)?;
    let fraction = text.get(19..).and_then(|t| t.strip_prefix('.')).unwrap_or("");
    let digits: String = fraction.chars().take_while(char::is_ascii_digit).take(3).collect();
    let ms = if digits.is_empty() { 0 } else { format!("{digits:0<3}").parse::<i64>().ok()? };
    Some(seconds * 1000 + ms)
}

fn last_session_had_crash(game_dir: &Path, started: Option<&str>) -> bool {
    let Some(start) = started.and_then(crate::util::parse_rfc3339) else { return false };
    let crash_dir = game_dir.join("kiln").join("crash-reports");
    let Ok(rd) = std::fs::read_dir(crash_dir) else { return false };
    // Reports have the crash time, not the timestamp of MemoryAccount's first sample.
    // Reading their contents (including dumps) on every Play can be very expensive.
    rd.flatten().any(|entry| {
        let name = entry.file_name();
        let name = name.to_string_lossy();
        name.starts_with("crash-") && name.ends_with(".txt")
            && entry.metadata().is_ok_and(|m| m.is_file()
                && m.modified().is_ok_and(|time| crate::util::unix(time) >= start))
    })
}

/// Reads the last session's normality from `<game>/kiln/`.
pub fn read_last_session_health(
    game_dir: &Path,
    profile: Option<&Profile>,
    session: Option<&SessionMemoryFile>,
) -> LastSessionHealth {
    let log_path = game_dir.join("kiln").join("logs").join("kiln.log");
    let had_memory_trouble = if log_path.is_file() {
        crate::logs::read_path(&log_path, None, Some(crate::report::KILN_LOG_MAX))
            .map(|r| log_had_memory_trouble(&r.text))
            .unwrap_or(false)
    } else {
        false
    };
    let started = session.and_then(|s| s.started.as_deref());
    let had_crash = last_session_had_crash(game_dir, started);
    let same_mods = last_session_same_mods(game_dir, profile);
    let latest_boot = last_session_in_latest_boot(game_dir, started);
    LastSessionHealth { had_memory_trouble, had_crash, same_mods, latest_boot }
}

/// Persisted per-game acknowledgement state (`<data>/state/memory-notice.json`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NoticeAckFile {
    #[serde(default = "default_ack_format")]
    pub format: u32,
    #[serde(default)]
    pub games: BTreeMap<String, GameNoticeAck>,
}

fn default_ack_format() -> u32 { 1 }

impl Default for NoticeAckFile {
    fn default() -> Self {
        Self { format: 1, games: BTreeMap::new() }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GameNoticeAck {
    pub mod_set_hash: String,
    pub shown_gap_bytes: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub shown_at: Option<String>,
}

fn ack_file_path(dirs: &DataDirs) -> PathBuf {
    dirs.root.join("state").join("memory-notice.json")
}

pub fn read_ack(dirs: &DataDirs, game_id: &str) -> Option<GameNoticeAck> {
    let file: NoticeAckFile = crate::util::read_json(&ack_file_path(dirs)).ok()??;
    if file.format > 1 {
        return None;
    }
    file.games.get(game_id).cloned()
}

pub fn save_ack(dirs: &DataDirs, game_id: &str, mod_set_hash: String, shown_gap_bytes: u64) -> Result<()> {
    let path = ack_file_path(dirs);
    let mut file: NoticeAckFile = crate::util::read_json(&path)?.unwrap_or_default();
    if file.format > 1 {
        return Ok(());
    }
    file.format = 1;
    file.games.insert(
        game_id.to_string(),
        GameNoticeAck { mod_set_hash, shown_gap_bytes, shown_at: Some(crate::util::now_rfc3339()) },
    );
    crate::util::write_json_atomic(&path, &file)
}

// ---------------------------------------------------------------- evaluation result

/// Comparison of one memory pool (RAM, Windows commit limit, or video memory).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PoolCheck {
    /// Available before the game starts (bytes).
    pub free_bytes: u64,
    /// Estimated total need (game's own peak + mods' need, bytes).
    pub need_bytes: u64,
    /// `need_bytes.saturating_sub(free_bytes)` (bytes).
    pub short_bytes: u64,
    /// True when `short_bytes >= SHORT_THRESHOLD_BYTES` (1 GiB).
    pub is_short: bool,
    /// Graphics memory currently held by other programs (bytes, video pool only).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub held_by_others_bytes: Option<u64>,
}

/// Complete answer of `memory_notice_get` for the Profile page and before-Play note.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MemoryNotice {
    /// Always present: what Kiln and the profile's enabled mods add on top of the game, with per-mod breakdown.
    pub profile: ProfileMemoryEstimate,
    /// True when a previous session peak (`kiln/state/memory.json`) was found for this install.
    /// When false, `ram`, `commit`, and `video` are `None` (no comparison, no guess).
    pub has_record: bool,
    /// RAM comparison (on Proton/Linux: free RAM + free swap; on Steam Deck: unified RAM + video pool).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ram: Option<PoolCheck>,
    /// True when `ram.free_bytes` includes free swap (Linux/Proton).
    pub ram_includes_swap: bool,
    /// True on Steam Deck (RAM and video memory share one pool).
    pub unified_pool: bool,
    /// Windows commit limit comparison (native Windows only; always `None` on Proton/Linux/macOS/servers).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub commit: Option<PoolCheck>,
    /// Video memory comparison (desktop client only; `None` on Steam Deck, servers, or when unreadable).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub video: Option<PoolCheck>,
    /// Largest shortage across active pools (bytes).
    pub max_short_bytes: u64,
    /// True when the passive before-Play note beside Play should be shown right now.
    pub show_note: bool,
    /// True ONLY when Windows commit limit is short by >= 1 GiB and not suppressed: Play asks to confirm (never refuses).
    pub confirm_commit: bool,
    /// Why a >= 1 GiB shortage is quiet right now, if any (`"disabled"`, `"shown"`, `"last_session_ok"`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub quiet_reason: Option<String>,
}

/// Pure decision function: combines profile estimate, live machine memory, previous session peaks, session health,
/// ack state, and the user's "memory notices" switch into [`MemoryNotice`].
pub fn evaluate(
    side: GameKind,
    profile: ProfileMemoryEstimate,
    machine: &MachineMemory,
    previous: Option<&SessionMemoryFile>,
    health: &LastSessionHealth,
    ack: Option<&GameNoticeAck>,
    notices_enabled: bool,
) -> MemoryNotice {
    let peaks = previous.map(|p| p.peaks.sanitized()).filter(|p| p.any());
    let has_record = peaks.is_some();

    let (mut ram, mut commit, mut video) = (None, None, None);
    let ram_includes_swap = machine.proton_or_wine && machine.swap_free.is_some();
    let unified_pool = machine.steam_deck && side == GameKind::Client;

    if let Some(peaks) = peaks {
        let prev_kiln = peaks.kiln_and_dotnet();
        let mods_ram = profile.total_ram_bytes;

        // 1. RAM (or RAM + swap on Proton/Linux; or unified RAM + video on Steam Deck)
        let avail = if machine.proton_or_wine {
            machine.ram_free.zip(machine.swap_free).map(|(ram, swap)| ram.saturating_add(swap))
        } else {
            machine.ram_free
        };
        let video_need = peaks.video.or_else(|| peaks.game_video.map(|v| v.saturating_add(profile.effect_video_added_bytes)));
        let shared_video = if unified_pool { video_need } else { Some(0) };
        let baseline = |peak: Option<u64>| peak?.checked_sub(prev_kiln?);
        if let (Some(game), Some(free), Some(shared)) = (baseline(peaks.process), avail, shared_video) {
            let need = game.saturating_add(mods_ram).saturating_add(shared);
            let short = need.saturating_sub(free);
            ram = Some(PoolCheck {
                free_bytes: free,
                need_bytes: need,
                short_bytes: short,
                is_short: short >= SHORT_THRESHOLD_BYTES,
                held_by_others_bytes: None,
            });
        }

        // 2. Windows commit limit (native Windows client only; never Proton/Wine/Linux/server)
        if side == GameKind::Client && !machine.proton_or_wine {
            if let (Some(game_own_commit), Some(commit_free)) = (baseline(peaks.commit), machine.commit_free) {
                let need = game_own_commit.saturating_add(mods_ram).saturating_add(COMMIT_HEADROOM_BYTES);
                let short = need.saturating_sub(commit_free);
                commit = Some(PoolCheck {
                    free_bytes: commit_free,
                    need_bytes: need,
                    short_bytes: short,
                    is_short: short >= SHORT_THRESHOLD_BYTES,
                    held_by_others_bytes: None,
                });
            }
        }

        // 3. Video memory (non-Deck desktop client only)
        if side == GameKind::Client && !unified_pool {
            if let (Some(need), Some(video_free)) = (video_need, machine.video_free) {
                let short = need.saturating_sub(video_free);
                video = Some(PoolCheck {
                    free_bytes: video_free,
                    need_bytes: need,
                    short_bytes: short,
                    is_short: short >= SHORT_THRESHOLD_BYTES,
                    held_by_others_bytes: machine.video_held_by_others,
                });
            }
        }
    }

    let ram_short = ram.as_ref().filter(|p| p.is_short).map_or(0, |p| p.short_bytes);
    let commit_short = commit.as_ref().filter(|p| p.is_short).map_or(0, |p| p.short_bytes);
    let video_short = video.as_ref().filter(|p| p.is_short).map_or(0, |p| p.short_bytes);
    let max_short_bytes = ram_short.max(commit_short).max(video_short);
    let any_short = max_short_bytes >= SHORT_THRESHOLD_BYTES;

    let mut quiet_reason = None;
    let mut show_note = any_short;
    let mut confirm_commit = commit_short >= SHORT_THRESHOLD_BYTES;

    if any_short {
        if !notices_enabled {
            show_note = false;
            confirm_commit = false;
            quiet_reason = Some("disabled".into());
        } else if let Some(prev_ack) = ack {
            if prev_ack.mod_set_hash == profile.mod_set_hash
                && max_short_bytes < prev_ack.shown_gap_bytes.saturating_add(GAP_GROWTH_BYTES)
            {
                show_note = false;
                confirm_commit = false;
                quiet_reason = Some("shown".into());
            }
        }
        // If the last session with the exact same mods ended normally without memory trouble, and the record is that
        // session's own (it started in the latest boot: a start that never filled a world keeps an earlier record), keep
        // quiet unless a previously acknowledged shortage grew by 1 GiB (or there is a new commit-crash danger? No: the
        // design says "The last session with the same mods ended normally without the 'nearly full' line: quiet", except
        // if an ack existed and the gap grew by >= 1 GB over what was shown, i.e. more other programs are now open).
        if show_note && health.same_mods && health.latest_boot && !health.had_memory_trouble && !health.had_crash {
            let grew_since_ack = ack.is_some_and(|a| {
                a.mod_set_hash == profile.mod_set_hash
                    && max_short_bytes >= a.shown_gap_bytes.saturating_add(GAP_GROWTH_BYTES)
            });
            if !grew_since_ack {
                show_note = false;
                confirm_commit = false;
                quiet_reason = Some("last_session_ok".into());
            }
        }
    }

    MemoryNotice {
        profile,
        has_record,
        ram,
        ram_includes_swap,
        unified_pool,
        commit,
        video,
        max_short_bytes,
        show_note,
        confirm_commit,
        quiet_reason,
    }
}

/// End-to-end launcher helper: reads profile, machine memory, previous session peaks, health, and ack state.
pub fn compute_for_game(
    dirs: &DataDirs,
    install: &GameInstall,
    profile_id: Option<&str>,
    notices_enabled: bool,
) -> Result<MemoryNotice> {
    let resolved_id = match profile_id {
        Some(id) if !id.is_empty() => Some(id.to_string()),
        _ => crate::profile::active(dirs, install)?.map(|a| a.profile_id),
    };
    let profile = resolved_id.as_deref().map(|id| crate::profile::get(dirs, id)).transpose()?;
    let machine = MachineMemory::read(install.platform);
    let disk_container = disk_container_expected(install, machine.windows_11);
    let policy = HoldPolicy::for_kiln_v1(install.kind, disk_container);
    let estimate = estimate_profile(dirs, profile.as_ref(), Some(&install.path), policy, machine.video_total);
    let previous = read_session_memory(&install.path, install.kind);
    let health = read_last_session_health(&install.path, profile.as_ref(), previous.as_ref());
    let ack = read_ack(dirs, &install.id);
    Ok(evaluate(install.kind, estimate, &machine, previous.as_ref(), &health, ack.as_ref(), notices_enabled))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile::{Profile, ProfileMods};

    const MIB: u64 = 1 << 20;
    const GIB: u64 = 1 << 30;

    fn sample_profile_estimate(mods_ram: u64) -> ProfileMemoryEstimate {
        ProfileMemoryEstimate {
            profile_id: Some("p1".into()),
            profile_name: Some("My mods".into()),
            total_ram_bytes: BASE_KILN_CLIENT_BYTES + mods_ram,
            kiln_base_bytes: BASE_KILN_CLIENT_BYTES,
            effect_video_added_bytes: 64 * MIB,
            effect_texture_bytes: 48 * MIB,
            effect_texture_count: 10,
            mods: vec![ModMemoryEntry {
                id: "big-mod".into(),
                name: "Big Mod".into(),
                kind: "kiln".into(),
                ram_bytes: mods_ram,
                video_bytes: 48 * MIB,
                uncooked_estimate: false,
            }],
            mod_set_hash: "abc123".into(),
            disk_container: false,
        }
    }

    fn sample_session() -> SessionMemoryFile {
        // Previous run: 10 GB process (9 GB game + 1 GB Kiln/dotnet), 11 GB commit, 7.5 GB video
        SessionMemoryFile {
            format: 1,
            side: Some("client".into()),
            started: Some("2026-12-25T10:00:00Z".into()),
            updated: Some("2026-12-25T10:30:00Z".into()),
            peaks: SessionPeaks {
                process: Some(10 * GIB),
                commit: Some(11 * GIB),
                dotnet: Some(200 * MIB),
                kiln: Some(824 * MIB),
                video: Some(7 * GIB + 512 * MIB),
                game_video: Some(6 * GIB + 512 * MIB),
            },
            ram_total: Some(32 * GIB),
            video_budget: Some(12 * GIB),
        }
    }

    #[test]
    fn no_record_yet_shows_only_mods_no_comparison_no_guess() {
        let machine = MachineMemory {
            ram_free: Some(4 * GIB),
            ram_total: Some(16 * GIB),
            commit_free: Some(4 * GIB),
            video_free: Some(2 * GIB),
            video_total: Some(8 * GIB),
            ..Default::default()
        };
        let n = evaluate(GameKind::Client, sample_profile_estimate(1 * GIB), &machine, None, &LastSessionHealth::default(), None, true);
        assert!(!n.has_record);
        assert!(n.ram.is_none() && n.commit.is_none() && n.video.is_none());
        assert!(!n.show_note && !n.confirm_commit);
        assert_eq!(n.profile.total_ram_bytes, BASE_KILN_CLIENT_BYTES + GIB);
    }

    #[test]
    fn unreadable_values_say_nothing_instead_of_guessing() {
        let machine = MachineMemory::default();
        let n = evaluate(
            GameKind::Client,
            sample_profile_estimate(2 * GIB),
            &machine,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(n.has_record);
        assert!(n.ram.is_none() && n.commit.is_none() && n.video.is_none());
        assert!(!n.show_note && !n.confirm_commit);
    }

    #[test]
    fn refreshing_the_note_does_not_read_the_whole_package_again() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "mem-package").unwrap();
        let package = tmp.path().join("example.kiln");
        let cache = tmp.path().join("example").join(crate::mod_package::CONTENT).join(crate::hash::sha256_hex(b"first"));
        std::fs::create_dir_all(&cache).unwrap();
        std::fs::write(&package, b"first").unwrap();
        let look = || unpacked_content_dir(tmp.path(), "example", &package);
        assert_eq!(look(), Some(cache.clone()));
        let (found, counts) = crate::mod_package::fast_read::counters::measure(look);
        assert_eq!(found, Some(cache));
        if crate::filecache::FileKey::of(&package).is_some() {
            assert_eq!(counts.file_hashes, 0);
        }
        std::fs::write(&package, b"second").unwrap();
        assert_eq!(look(), None);
    }

    #[test]
    fn missing_commit_peak_is_not_a_reason_to_confirm() {
        let mut previous = sample_session();
        previous.peaks.commit = None;
        let machine = MachineMemory { commit_free: Some(GIB), ..Default::default() };
        let notice = evaluate(GameKind::Client, sample_profile_estimate(GIB), &machine,
            Some(&previous), &LastSessionHealth::default(), None, true);
        assert!(notice.commit.is_none() && !notice.confirm_commit && !notice.show_note);
    }

    #[test]
    fn missing_swap_or_shared_video_is_not_zero() {
        let mut previous = sample_session();
        previous.peaks.video = None;
        previous.peaks.game_video = None;
        for (steam_deck, swap_free) in [(false, None), (true, Some(0))] {
            let machine = MachineMemory { ram_free: Some(GIB), proton_or_wine: true, steam_deck, swap_free, ..Default::default() };
            let notice = evaluate(GameKind::Client, sample_profile_estimate(GIB), &machine,
                Some(&previous), &LastSessionHealth::default(), None, true);
            assert!(notice.ram.is_none() && !notice.show_note, "steam_deck={steam_deck}");
        }
    }

    #[test]
    fn unknown_previous_mod_share_is_not_added_twice() {
        let mut previous = sample_session();
        previous.peaks.kiln = None;
        let machine = MachineMemory { ram_free: Some(GIB), commit_free: Some(GIB), ..Default::default() };
        let notice = evaluate(GameKind::Client, sample_profile_estimate(GIB), &machine,
            Some(&previous), &LastSessionHealth::default(), None, true);
        assert!(notice.ram.is_none() && notice.commit.is_none());
        assert_eq!(parse_session_memory(r#"{"format":1,"peaks":{"kiln":0}}"#, GameKind::Client).unwrap().peaks.kiln, Some(0));
    }

    #[test]
    fn disk_policy_reads_inline_comments() {
        assert_eq!(parse_ioring_mode("{\"assets\": { \"ioRing\": \"off\" // use RAM\n}}").as_deref(), Some("off"));
    }

    #[test]
    fn later_crash_does_not_have_to_quote_exact_session_start() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "mem-crash").unwrap();
        let crashes = tmp.path().join("kiln/crash-reports");
        std::fs::create_dir_all(&crashes).unwrap();
        std::fs::write(crashes.join("crash-2025.txt"), "crash report").unwrap();
        assert!(last_session_had_crash(tmp.path(), Some("2025-01-01T00:00:00.1234567Z")));
        assert!(!last_session_had_crash(tmp.path(), Some("2099-01-01T00:00:00Z")));
    }

    #[test]
    fn under_1_gb_short_stays_quiet_in_launcher() {
        // Need RAM = 9 GB + 450 MiB + 574 MiB = 10 GB; free 9.4 GB -> 0.6 GB short (< 1 GB)
        let machine = MachineMemory {
            ram_free: Some(9 * GIB + 410 * MIB),
            ram_total: Some(16 * GIB),
            commit_free: Some(20 * GIB),
            video_free: Some(7 * GIB), // 0.5 GB short (< 1 GB)
            video_total: Some(8 * GIB),
            ..Default::default()
        };
        let n = evaluate(
            GameKind::Client,
            sample_profile_estimate(574 * MIB),
            &machine,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(!n.show_note && !n.confirm_commit);
        assert!(n.ram.as_ref().unwrap().short_bytes > 0 && !n.ram.as_ref().unwrap().is_short);
        assert!(n.video.as_ref().unwrap().short_bytes > 0 && !n.video.as_ref().unwrap().is_short);
    }

    #[test]
    fn only_short_windows_commit_asks_to_confirm() {
        // RAM short by 2 GB, commit plenty -> passive note only, NO confirm
        let ram_only = MachineMemory {
            ram_free: Some(8 * GIB),
            ram_total: Some(16 * GIB),
            commit_free: Some(24 * GIB),
            video_free: Some(10 * GIB),
            video_total: Some(12 * GIB),
            ..Default::default()
        };
        let n1 = evaluate(
            GameKind::Client,
            sample_profile_estimate(574 * MIB), // total mods+kiln = 1 GB -> need 10 GB RAM
            &ram_only,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(n1.show_note);
        assert!(!n1.confirm_commit);
        assert!(n1.ram.as_ref().unwrap().is_short);
        assert!(!n1.commit.as_ref().unwrap().is_short);

        // Commit short by 2.5 GB -> note AND confirm_commit
        let commit_short = MachineMemory { commit_free: Some(9 * GIB), ..ram_only };
        let n2 = evaluate(
            GameKind::Client,
            sample_profile_estimate(574 * MIB), // commit need = (11-1)+1+0.5 = 11.5 GB; free 9 GB -> 2.5 GB short
            &commit_short,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(n2.show_note);
        assert!(n2.confirm_commit);
        assert!(n2.commit.as_ref().unwrap().is_short);
    }

    #[test]
    fn proton_uses_ram_plus_swap_and_has_no_commit_check() {
        let machine = MachineMemory {
            ram_free: Some(6 * GIB),
            ram_total: Some(16 * GIB),
            swap_free: Some(8 * GIB), // total 14 GB -> fits 10 GB need
            commit_free: Some(4 * GIB), // ignored on Proton!
            video_free: Some(10 * GIB),
            video_total: Some(12 * GIB),
            proton_or_wine: true,
            ..Default::default()
        };
        let n = evaluate(
            GameKind::Client,
            sample_profile_estimate(574 * MIB),
            &machine,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(n.ram_includes_swap);
        assert!(n.commit.is_none());
        assert!(!n.confirm_commit);
        assert!(!n.show_note);
        assert_eq!(n.ram.as_ref().unwrap().free_bytes, 14 * GIB);
    }

    #[test]
    fn steam_deck_combines_ram_and_video_into_one_pool() {
        let machine = MachineMemory {
            ram_free: Some(9 * GIB),
            ram_total: Some(15 * GIB),
            swap_free: Some(4 * GIB), // 13 GB total shared free
            proton_or_wine: true,
            steam_deck: true,
            ..Default::default()
        };
        // Game RAM 9 GB + mods 1 GB + video 7.5 GB = 17.5 GB unified need; free 13 GB -> 4.5 GB short
        let n = evaluate(
            GameKind::Client,
            sample_profile_estimate(574 * MIB),
            &machine,
            Some(&sample_session()),
            &LastSessionHealth::default(),
            None,
            true,
        );
        assert!(n.unified_pool);
        assert!(n.video.is_none());
        assert!(n.commit.is_none());
        assert!(n.show_note);
        assert!(!n.confirm_commit);
        assert_eq!(n.ram.as_ref().unwrap().need_bytes, 17 * GIB + 512 * MIB);
    }

    #[test]
    fn shown_once_until_mod_list_changes_or_gap_grows_by_1_gb_and_switch_mutes() {
        let machine = MachineMemory {
            ram_free: Some(8 * GIB),
            ram_total: Some(16 * GIB),
            commit_free: Some(9 * GIB), // 2.5 GB short
            ..Default::default()
        };
        let est = sample_profile_estimate(574 * MIB);
        let ack = GameNoticeAck { mod_set_hash: est.mod_set_hash.clone(), shown_gap_bytes: 2 * GIB + 512 * MIB, shown_at: None };

        // Same mods, same gap -> quiet
        let q1 = evaluate(GameKind::Client, est.clone(), &machine, Some(&sample_session()), &LastSessionHealth::default(), Some(&ack), true);
        assert!(!q1.show_note && !q1.confirm_commit);
        assert_eq!(q1.quiet_reason.as_deref(), Some("shown"));

        // Same mods, gap grew by 0.5 GB (< 1 GB) -> still quiet
        let slightly_worse = MachineMemory { commit_free: Some(8 * GIB + 512 * MIB), ..machine.clone() };
        let q2 = evaluate(GameKind::Client, est.clone(), &slightly_worse, Some(&sample_session()), &LastSessionHealth::default(), Some(&ack), true);
        assert!(!q2.show_note);

        // Same mods, gap grew by >= 1 GB -> speaks again!
        let much_worse = MachineMemory { commit_free: Some(8 * GIB), ..machine.clone() };
        let s1 = evaluate(GameKind::Client, est.clone(), &much_worse, Some(&sample_session()), &LastSessionHealth::default(), Some(&ack), true);
        assert!(s1.show_note && s1.confirm_commit);

        // Different mod list -> speaks again!
        let mut changed = est.clone();
        changed.mod_set_hash = "different-hash".into();
        let s2 = evaluate(GameKind::Client, changed, &machine, Some(&sample_session()), &LastSessionHealth::default(), Some(&ack), true);
        assert!(s2.show_note && s2.confirm_commit);

        // "Don't show again" switch off -> always quiet
        let off = evaluate(GameKind::Client, est, &much_worse, Some(&sample_session()), &LastSessionHealth::default(), None, false);
        assert!(!off.show_note && !off.confirm_commit);
        assert_eq!(off.quiet_reason.as_deref(), Some("disabled"));
    }

    #[test]
    fn normal_last_session_with_same_mods_stays_quiet() {
        let machine = MachineMemory { ram_free: Some(8 * GIB), ram_total: Some(16 * GIB), commit_free: Some(20 * GIB), ..Default::default() };
        let health = LastSessionHealth { same_mods: true, had_memory_trouble: false, had_crash: false, latest_boot: true };
        let n = evaluate(GameKind::Client, sample_profile_estimate(574 * MIB), &machine, Some(&sample_session()), &health, None, true);
        assert!(!n.show_note && !n.confirm_commit);
        assert_eq!(n.quiet_reason.as_deref(), Some("last_session_ok"));

        // If the last session HAD "nearly full", it speaks!
        let troubled = LastSessionHealth { had_memory_trouble: true, ..health };
        let n2 = evaluate(GameKind::Client, sample_profile_estimate(574 * MIB), &machine, Some(&sample_session()), &troubled, None, true);
        assert!(n2.show_note);
    }

    /// A start that only saw the menu, or ended while its world loaded, keeps an earlier start's bigger record (Kiln.Host's
    /// MemoryAccount), so that record says nothing about how the latest start went: it may have run out of memory.
    #[test]
    fn last_session_ok_counts_only_for_a_record_of_the_latest_boot() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "mem-latest-boot").unwrap();
        let state = tmp.path().join("kiln/state");
        std::fs::create_dir_all(&state).unwrap();
        let boot = |boot_started: Option<&str>| {
            let mut json = serde_json::json!({"format": 1, "kiln": "1.0.0", "pid": 412, "written": "2026-12-27T12:00:02Z",
                "side": "client", "hooks": true, "profile": {"mode": "active", "id": "p1"}});
            if let Some(at) = boot_started {
                json["bootStarted"] = at.into();
            }
            std::fs::write(state.join("boot.json"), json.to_string()).unwrap();
        };
        std::fs::write(
            state.join("mods.json"),
            r#"{"format":1,"pid":412,"written":"2026-12-27T12:00:02Z","generation":1,
                "mods":[{"id":"big-mod","version":"1.0.0","state":"loaded"}]}"#,
        )
        .unwrap();
        let prof = Profile {
            format: 1,
            id: "p1".into(),
            name: "My mods".into(),
            created: String::new(),
            updated: String::new(),
            generation: 1,
            notes: String::new(),
            dropins: Vec::new(),
            dropins_engines: false,
            data_dir: crate::profile::DataDirMode::Shared,
            isolated_saves: false,
            server: None,
            late: Vec::new(),
            mod_sets: Vec::new(),
            companion_opt_outs: Vec::new(),
            mods: ProfileMods {
                kiln: vec![ProfileMod { id: "big-mod".into(), version: "1.0.0".into(), hash: String::new(), enabled: true }],
                ..Default::default()
            },
        };
        let machine =
            MachineMemory { ram_free: Some(8 * GIB), ram_total: Some(16 * GIB), commit_free: Some(20 * GIB), ..Default::default() };
        let notice = |started: &str| {
            let session = SessionMemoryFile { started: Some(started.into()), ..sample_session() };
            let health = read_last_session_health(tmp.path(), Some(&prof), Some(&session));
            evaluate(GameKind::Client, sample_profile_estimate(574 * MIB), &machine, Some(&session), &health, None, true)
        };

        // boot.json is to the millisecond; .NET writes memory.json's start to the tick
        boot(Some("2026-12-27T12:00:00.250Z"));
        for before in ["2026-12-27T11:30:00.0000000Z", "2026-12-27T12:00:00.2499999Z"] {
            let n = notice(before);
            assert!(n.show_note, "a record from before the latest boot ({before}) is an earlier start's");
            assert_eq!(n.quiet_reason, None);
        }
        for latest in ["2026-12-27T12:00:00.2500000Z", "2026-12-27T12:00:01.1234567Z"] {
            let n = notice(latest);
            assert!(!n.show_note, "the latest boot's own record ({latest})");
            assert_eq!(n.quiet_reason.as_deref(), Some("last_session_ok"));
        }

        // A boot.json without its start, or a record without one, cannot show the record is the latest start's
        boot(None);
        assert!(notice("2026-12-27T12:00:01.1234567Z").show_note);
        boot(Some("2026-12-27T12:00:00.250Z"));
        let session = SessionMemoryFile { started: None, ..sample_session() };
        let health = read_last_session_health(tmp.path(), Some(&prof), Some(&session));
        let n = evaluate(GameKind::Client, sample_profile_estimate(574 * MIB), &machine, Some(&session), &health, None, true);
        assert!(n.show_note);
    }

    #[test]
    fn hold_policy_reflects_kiln_1_0_packages_and_windows_11_disk_container() {
        let windows_11 = HoldPolicy::for_kiln_v1(GameKind::Client, true);
        assert!(!windows_11.packages_in_ram);
        assert!(!windows_11.blobs_in_ram);
        assert!(windows_11.resources_in_ram);
        assert!(!windows_11.effects_in_ram);

        let memory_queue = HoldPolicy::for_kiln_v1(GameKind::Client, false);
        assert!(!memory_queue.packages_in_ram);
        assert!(memory_queue.blobs_in_ram);
        assert!(memory_queue.resources_in_ram);
        assert!(memory_queue.effects_in_ram);

        let server = HoldPolicy::for_kiln_v1(GameKind::Server, true);
        assert!(!server.packages_in_ram);
        assert!(server.blobs_in_ram);
        assert!(!server.effects_in_ram);
    }

    #[test]
    fn estimate_sums_mod_files_and_follows_disk_container_policy() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "mem-est").unwrap();
        let dirs = DataDirs::at(tmp.path().join("data"));
        let hash = "kdh1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        let mod_dir = dirs.library_entry(ModKind::Kiln, "big-mod", "1.0.0", hash).unwrap();
        std::fs::create_dir_all(mod_dir.join("assets/cooked")).unwrap();
        std::fs::create_dir_all(mod_dir.join("blocks")).unwrap();
        std::fs::write(
            mod_dir.join("kiln.mod.json"),
            r#"{"format":1,"id":"big-mod","name":"Big Mod","version":"1.0.0","apiVersion":"0.2","side":"both"}"#,
        )
        .unwrap();
        // 10 MiB blob + 1 MiB resource, with the same blob referenced twice (must count once!)
        std::fs::write(mod_dir.join("assets/cooked/mesh.blob"), vec![0u8; (10 * MIB) as usize]).unwrap();
        std::fs::write(mod_dir.join("assets/cooked/model.res"), vec![0u8; (1 * MIB) as usize]).unwrap();
        std::fs::write(
            mod_dir.join("assets/assets.json"),
            r#"{"entries":[
                {"kind":"blob","file":"cooked/mesh.blob"},
                {"kind":"resource","file":"cooked/model.res","type":"keen::RenderModelResource","patch":[{"offset":0,"blob":"cooked/mesh.blob"}]}
            ]}"#,
        )
        .unwrap();
        // Minimal 24-byte PNG header for a 1024x1024 VFX texture
        let mut png = vec![137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, b'I', b'H', b'D', b'R'];
        png.extend_from_slice(&1024u32.to_be_bytes());
        png.extend_from_slice(&1024u32.to_be_bytes());
        std::fs::write(mod_dir.join("assets/spark.png"), png).unwrap();
        std::fs::write(
            mod_dir.join("blocks/fx.json"),
            r#"{"vfx":{"spark":{"particles":[{"texture":"assets/spark.png"}]}}}"#,
        )
        .unwrap();

        let prof = Profile {
            format: 1,
            id: "p1".into(),
            name: "My mods".into(),
            created: String::new(),
            updated: String::new(),
            generation: 1,
            notes: String::new(),
            dropins: Vec::new(),
            dropins_engines: false,
            data_dir: crate::profile::DataDirMode::Shared,
            isolated_saves: false,
            server: None,
            late: Vec::new(),
            mod_sets: Vec::new(),
            companion_opt_outs: Vec::new(),
            mods: ProfileMods {
                kiln: vec![ProfileMod { id: "big-mod".into(), version: "1.0.0".into(), hash: hash.into(), enabled: true }],
                ..Default::default()
            },
        };

        let expected_vfx = vfx_texture_bytes(1024, 1024, 0);
        assert!(expected_vfx > MIB, "1024x1024 BC7 mip chain is ~1.375 MiB: {expected_vfx}");

        // Memory queue (Windows 10 / Proton): blobs + resources + effects stay in RAM
        let memq = estimate_profile(&dirs, Some(&prof), None, HoldPolicy::for_kiln_v1(GameKind::Client, false), Some(12 * GIB));
        assert_eq!(memq.mods.len(), 1);
        assert_eq!(memq.mods[0].name, "Big Mod");
        assert_eq!(memq.mods[0].ram_bytes, PER_MOD_BASE_BYTES + 10 * MIB + 1 * MIB + expected_vfx);
        assert_eq!(memq.mods[0].video_bytes, expected_vfx);
        assert_eq!(memq.effect_texture_count, 1);
        assert!(memq.effect_video_added_bytes >= 48 * MIB);

        // Windows 11 disk container: blobs and effect blobs leave RAM, only resources + per-mod base stay
        let disk = estimate_profile(&dirs, Some(&prof), None, HoldPolicy::for_kiln_v1(GameKind::Client, true), Some(12 * GIB));
        assert_eq!(disk.mods[0].ram_bytes, PER_MOD_BASE_BYTES + 1 * MIB);
        assert_eq!(disk.mods[0].video_bytes, expected_vfx);
        assert!(disk.disk_container);
        assert_ne!(memq.mod_set_hash, disk.mod_set_hash);
    }

    #[test]
    fn parsers_handle_meminfo_nvidia_smi_memory_json_and_kiln_log() {
        let mem = "MemTotal:       32768000 kB\nMemFree:         4000000 kB\nMemAvailable:   12000000 kB\nSwapFree:        4000000 kB\n";
        assert_eq!(parse_proc_meminfo(mem), (Some(12_000_000 * 1024), Some(32_768_000 * 1024), Some(4_000_000 * 1024)));
        assert_eq!(parse_nvidia_smi_vram("12288, 3072\n"), Some((12288 * MIB, 3072 * MIB)));
        assert_eq!(parse_nvidia_smi_vram("not a number"), None);

        let json = r#"{"format":1,"side":"client","peaks":{"process":1000,"commit":1200,"kiln":200,"video":500},"ramTotal":2000}"#;
        let parsed = parse_session_memory(json, GameKind::Client).unwrap();
        assert_eq!(parsed.peaks.process, Some(1000));
        assert_eq!(parsed.peaks.commit, Some(1200));
        assert!(parse_session_memory(json, GameKind::Server).is_none());

        let log = "[I 12:00:00.000] [kiln] Kiln 1.0.0 starting (pid 1)\n[W 12:05:00.000] [host] memory: the machine's memory is nearly full: ...\n";
        assert!(log_had_memory_trouble(log));
        let clean_next_boot = format!("{log}[I 13:00:00.000] [kiln] Kiln 1.0.0 starting (pid 2)\n[I 13:01:00.000] [host] memory use: .NET 100 MB\n");
        assert!(!log_had_memory_trouble(&clean_next_boot));
    }
}
