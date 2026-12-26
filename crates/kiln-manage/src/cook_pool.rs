// SPDX-License-Identifier: MIT
//! Cooking several mods side by side out of one common budget of cores and memory.
//!
//! Used by both the background cook ([`crate::cook_ahead`]) and Play ([`crate::cook::cook_due_after`]):
//! - Smallest mods start first (by source size, ties in plan order), so a small mod never waits behind a big one.
//! - Each running mod holds one shared place (`slot0..slotN`) in the same user temp directory as
//!   `tools/modelcook/cook/places.py`, so mod processes and Python helper processes draw from one budget.
//! - Play holds a shared `play` lock file beside the places: all threads but one, normal priority. Background runs at
//!   half the threads and lowered priority (at most two places when another game keeps the machine more than half busy).
//! - 8 GB machines and the Steam Deck cook one or two mods at a time in the background, and a second mod only starts
//!   when its estimated largest step fits in available memory above [`RESERVE_BYTES`].
//! - One mod (by id or folder) never cooks twice at once. Finished records are written under `cook`'s process lock and
//!   results are returned in the input plan's order.

use crate::cook::{self, CookJob, CookOptions, CookRun, ModCook};
use crate::cooktools::CookTools;
use crate::game::GameInstall;
use crate::give_way;
use crate::util::LockedFile;
use crate::{Error, ErrorCode, Result};
use std::cell::Cell;
use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::{File, OpenOptions, TryLockError};
use std::num::NonZeroUsize;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, RecvTimeoutError};
use std::time::{Duration, Instant};

/// Optional override for the shared places directory (matches `tools/modelcook/cook/places.py` `ENV_DIR`).
pub const ENV_PLACES: &str = "KILN_COOK_PLACES";

/// Free memory left untouched beside cooking processes (1.5 GiB, matching `pool.py` `RESERVE`).
pub const RESERVE_BYTES: u64 = 1536 * 1024 * 1024;
/// Minimum estimated memory footprint of one concurrent mod cook (700 MiB, matching `pool.py` `PER_HELPER`).
pub const PER_MOD_MIN_BYTES: u64 = 700 * 1024 * 1024;
/// Upper bound on estimated own-process footprint for one mod (2.5 GiB; helpers budget themselves separately).
const PER_MOD_MAX_BYTES: u64 = 2500 * 1024 * 1024;
/// Machines at or below this total RAM (8 GB class) cook one or two mods at a time in the background.
pub const SMALL_MACHINE_RAM: u64 = 9 * 1024 * 1024 * 1024;
/// Unified-memory handhelds (Steam Deck: 16 GB shared with GPU, <= 8 threads) cook one or two mods at a time.
pub const DECK_MACHINE_RAM: u64 = 16 * 1024 * 1024 * 1024;
/// Maximum places across cooks in the background when another game is running.
pub const OTHER_GAME_MAX: usize = 2;

const BUSY_LIMIT: f64 = 0.5;
const CPU_SAMPLE_EVERY: Duration = Duration::from_millis(500);
const WARMUP: Duration = Duration::from_secs(15);
const FIRST_WAIT_MAX: Duration = Duration::from_millis(250);
const SHARED_LOCK_TRIES: usize = 20;
const SHARED_LOCK_DELAY: Duration = Duration::from_millis(5);
const MAX_PEERS: usize = 64;

// -------------------------------------------------------------------------------------------- shared places ----

/// The shared places directory used by both Rust `cook_pool` and Python `places.py`.
pub fn places_dir() -> PathBuf {
    if let Some(dir) = std::env::var_os(ENV_PLACES).filter(|v| !v.is_empty()) {
        return PathBuf::from(dir);
    }
    #[cfg(unix)]
    let name = {
        // SAFETY: plain getuid(2).
        let uid = unsafe { libc::getuid() };
        format!("kiln-cook-slots{uid}")
    };
    #[cfg(not(unix))]
    let name = "kiln-cook-slots".to_string();
    std::env::temp_dir().join(name)
}

fn prepare_dir(dir: &Path) -> std::io::Result<bool> {
    std::fs::create_dir_all(dir)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::{MetadataExt, PermissionsExt};
        let meta = std::fs::symlink_metadata(dir)?;
        // SAFETY: plain getuid(2).
        if meta.file_type().is_symlink() || !meta.is_dir() || meta.uid() != unsafe { libc::getuid() } {
            return Ok(false);
        }
        let _ = std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700));
    }
    #[cfg(not(unix))]
    {
        let meta = std::fs::symlink_metadata(dir)?;
        if meta.file_type().is_symlink() || !meta.is_dir() {
            return Ok(false);
        }
    }
    Ok(true)
}

fn open_lock(path: &Path) -> std::io::Result<File> {
    let mut opts = OpenOptions::new();
    opts.create(true).truncate(false).read(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        opts.mode(0o600).custom_flags(libc::O_NOFOLLOW);
    }
    opts.open(path)
}

fn open_lock_existing(path: &Path) -> std::io::Result<File> {
    let mut opts = OpenOptions::new();
    opts.read(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        opts.custom_flags(libc::O_NOFOLLOW);
    }
    opts.open(path)
}

fn try_lock_shared_retry(f: &File) -> bool {
    for attempt in 0..SHARED_LOCK_TRIES {
        if attempt > 0 {
            std::thread::sleep(SHARED_LOCK_DELAY);
        }
        match f.try_lock_shared() {
            Ok(()) => return true,
            Err(TryLockError::WouldBlock) => {}
            Err(TryLockError::Error(_)) => return false,
        }
    }
    false
}

fn is_shared_held(path: &Path) -> bool {
    let Ok(f) = open_lock_existing(path) else { return false };
    for look in 0..4 {
        if look > 0 {
            std::thread::sleep(Duration::from_millis(5));
        }
        match f.try_lock() {
            Ok(()) => {
                let _ = f.unlock();
                return false;
            }
            Err(TryLockError::WouldBlock) => {}
            Err(TryLockError::Error(_)) => return false,
        }
    }
    true
}

/// Shared lock on `<places>/play`: while held, every cook (Rust and Python) uses Play's budget (`threads - 1`,
/// normal priority). Released on drop, and automatically by the OS if the process dies.
#[derive(Debug)]
#[must_use]
pub struct PlayHold {
    _file: Option<LockedFile>,
}

impl PlayHold {
    /// Acquires the shared `play` lock in the default places directory.
    pub fn acquire() -> PlayHold {
        Self::acquire_in(&places_dir())
    }

    /// Acquires the shared `play` lock in `dir`.
    pub fn acquire_in(dir: &Path) -> PlayHold {
        let held = (|| -> std::io::Result<Option<LockedFile>> {
            if !prepare_dir(dir)? {
                return Ok(None);
            }
            let f = open_lock(&dir.join("play"))?;
            if try_lock_shared_retry(&f) {
                Ok(Some(LockedFile(f)))
            } else {
                Ok(None)
            }
        })()
        .ok()
        .flatten();
        PlayHold { _file: held }
    }
}

/// True while Play holds the shared `play` lock in the default places directory.
pub fn is_play() -> bool {
    is_play_in(&places_dir())
}

/// True while Play holds the shared `play` lock in `dir`.
pub fn is_play_in(dir: &Path) -> bool {
    let Ok(m) = std::fs::symlink_metadata(dir) else { return false };
    if !m.is_dir() || m.file_type().is_symlink() {
        return false;
    }
    is_shared_held(&dir.join("play"))
}

/// Result of attempting to claim one shared place from `slot0..slot{cap}`.
enum PlaceTake {
    Taken(Place),
    Busy,
    Unavailable,
}

/// One exclusive place (`slot{index}`) in the shared places directory. Released on drop or process exit.
#[derive(Debug)]
pub struct Place {
    _file: LockedFile,
    index: usize,
}

impl Place {
    /// Tries to acquire one free place in `0..cap` inside `dir`, skipping slot indices already held in this process
    /// so POSIX/NFS per-process locks are never disturbed by re-opening an already locked file.
    fn try_take_in_skipping(dir: &Path, cap: usize, skip: &HashSet<usize>) -> PlaceTake {
        if !matches!(prepare_dir(dir), Ok(true)) {
            return PlaceTake::Unavailable;
        }
        let mut saw_busy = false;
        let mut saw_error = false;
        for i in 0..cap.max(1) {
            if skip.contains(&i) {
                saw_busy = true;
                continue;
            }
            let Ok(f) = open_lock(&dir.join(format!("slot{i}"))) else {
                saw_error = true;
                continue;
            };
            match f.try_lock() {
                Ok(()) => return PlaceTake::Taken(Place { _file: LockedFile(f), index: i }),
                Err(TryLockError::WouldBlock) => saw_busy = true,
                Err(TryLockError::Error(_)) => saw_error = true,
            }
        }
        if saw_busy { PlaceTake::Busy } else if saw_error { PlaceTake::Unavailable } else { PlaceTake::Busy }
    }

    /// Tries to acquire one free place in `0..cap` inside `dir`.
    pub fn try_take_in(dir: &Path, cap: usize) -> Option<Place> {
        match Self::try_take_in_skipping(dir, cap, &HashSet::new()) {
            PlaceTake::Taken(p) => Some(p),
            PlaceTake::Busy | PlaceTake::Unavailable => None,
        }
    }

    pub fn index(&self) -> usize {
        self.index
    }
}

/// Exclusive registration on `peer{i}` so Python `places.py` counts this active cook in its fair share.
struct PeerHold {
    _file: Option<LockedFile>,
    index: Option<usize>,
}

impl PeerHold {
    fn acquire_in_skipping(dir: &Path, limit: usize, skip: &HashSet<usize>) -> PeerHold {
        let held = (|| -> Option<(LockedFile, usize)> {
            if !prepare_dir(dir).ok()? {
                return None;
            }
            for i in 0..limit.max(MAX_PEERS) {
                if skip.contains(&i) {
                    continue;
                }
                let Ok(f) = open_lock(&dir.join(format!("peer{i}"))) else { continue };
                match f.try_lock() {
                    Ok(()) => return Some((LockedFile(f), i)),
                    Err(TryLockError::WouldBlock) => continue,
                    Err(TryLockError::Error(_)) => return None,
                }
            }
            None
        })();
        match held {
            Some((f, i)) => PeerHold { _file: Some(f), index: Some(i) },
            None => PeerHold { _file: None, index: None },
        }
    }
}

/// Shared lock on `wait`: signals running Python helpers holding extra places to give one back between pieces.
struct WaitHold {
    _file: Option<LockedFile>,
}

impl WaitHold {
    fn acquire_in(dir: &Path) -> WaitHold {
        let held = (|| -> Option<LockedFile> {
            if !prepare_dir(dir).ok()? {
                return None;
            }
            let f = open_lock(&dir.join("wait")).ok()?;
            try_lock_shared_retry(&f).then_some(LockedFile(f))
        })();
        WaitHold { _file: held }
    }
}

// ----------------------------------------------------------------------------------------------- host metrics ----

#[cfg(target_os = "linux")]
fn cgroup_paths(controller: &str) -> Vec<PathBuf> {
    let Ok(text) = std::fs::read_to_string("/proc/self/cgroup") else { return Vec::new() };
    let mut out = Vec::new();
    for line in text.lines() {
        let Some((_, rest)) = line.split_once(':') else { continue };
        let Some((names, path)) = rest.split_once(':') else { continue };
        if !names.is_empty() && !names.split(',').any(|n| n == controller) {
            continue;
        }
        let base = if names.is_empty() { PathBuf::from("/sys/fs/cgroup") } else { PathBuf::from("/sys/fs/cgroup").join(controller) };
        let rel = path.trim_start_matches('/');
        let mut cur = if rel.is_empty() { base.clone() } else { base.join(rel) };
        loop {
            out.push(cur.clone());
            if cur == base {
                break;
            }
            let Some(parent) = cur.parent() else { break };
            cur = parent.to_path_buf();
        }
    }
    out
}

#[cfg(target_os = "linux")]
fn cgroup_threads() -> Option<usize> {
    let mut min_t: Option<usize> = None;
    for g in cgroup_paths("cpu") {
        let quota_period = std::fs::read_to_string(g.join("cpu.max")).ok().and_then(|s| {
            let mut it = s.split_whitespace();
            let q: i64 = it.next()?.parse().ok()?;
            let p: i64 = it.next()?.parse().ok()?;
            Some((q, p))
        }).or_else(|| {
            let q: i64 = std::fs::read_to_string(g.join("cpu.cfs_quota_us")).ok()?.trim().parse().ok()?;
            let p: i64 = std::fs::read_to_string(g.join("cpu.cfs_period_us")).ok()?.trim().parse().ok()?;
            Some((q, p))
        });
        if let Some((q, p)) = quota_period
            && q > 0
            && p > 0
        {
            let t = ((q / p) as usize).max(1);
            min_t = Some(min_t.map_or(t, |m| m.min(t)));
        }
    }
    min_t
}

#[cfg(target_os = "linux")]
fn cgroup_memory() -> (Option<u64>, Option<u64>) {
    let (mut min_avail, mut min_limit): (Option<u64>, Option<u64>) = (None, None);
    for g in cgroup_paths("memory") {
        let limit = ["memory.max", "memory.high", "memory.limit_in_bytes"].iter()
            .filter_map(|f| std::fs::read_to_string(g.join(f)).ok()?.trim().parse::<u64>().ok())
            .min();
        let used = std::fs::read_to_string(g.join("memory.current")).ok()
            .or_else(|| std::fs::read_to_string(g.join("memory.usage_in_bytes")).ok())
            .and_then(|s| s.trim().parse::<u64>().ok());
        if let Some(lim) = limit {
            min_limit = Some(min_limit.map_or(lim, |m| m.min(lim)));
            if let Some(u) = used {
                let files: u64 = std::fs::read_to_string(g.join("memory.stat")).unwrap_or_default().lines()
                    .filter_map(|l| {
                        let (k, v) = l.split_once(' ')?;
                        matches!(k, "inactive_file" | "active_file").then(|| v.trim().parse::<u64>().ok()).flatten()
                    })
                    .sum();
                let avail = lim.saturating_sub(u.saturating_sub(files));
                min_avail = Some(min_avail.map_or(avail, |m| m.min(avail)));
            }
        }
    }
    (min_avail, min_limit)
}

/// Logical threads available to this process (respecting OS affinity and Linux cgroup quotas).
pub fn host_threads() -> usize {
    let base = std::thread::available_parallelism().map(NonZeroUsize::get).unwrap_or(1);
    #[cfg(target_os = "linux")]
    if let Some(cg) = cgroup_threads() {
        return base.min(cg).max(1);
    }
    base
}

#[cfg(windows)]
mod win_sys {
    use std::collections::HashMap;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Threading::{
        BELOW_NORMAL_PRIORITY_CLASS, GetPriorityClass, GetProcessTimes, IDLE_PRIORITY_CLASS, OpenProcess,
        PROCESS_QUERY_LIMITED_INFORMATION,
    };

    #[repr(C)]
    pub struct MemoryStatusEx {
        pub dw_length: u32,
        pub dw_memory_load: u32,
        pub ull_total_phys: u64,
        pub ull_avail_phys: u64,
        pub ull_total_page_file: u64,
        pub ull_avail_page_file: u64,
        pub ull_total_virtual: u64,
        pub ull_avail_virtual: u64,
        pub ull_avail_extended_virtual: u64,
    }

    pub fn ft_u64(ft: FILETIME) -> u64 {
        ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        pub fn GlobalMemoryStatusEx(buf: *mut MemoryStatusEx) -> i32;
        pub fn GetSystemTimes(idle: *mut FILETIME, kernel: *mut FILETIME, user: *mut FILETIME) -> i32;
        pub fn GetSystemTimeAsFileTime(ft: *mut FILETIME);
    }

    pub fn system_time_ft() -> u64 {
        let mut ft = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        // SAFETY: plain Win32 GetSystemTimeAsFileTime call.
        unsafe { GetSystemTimeAsFileTime(&mut ft) };
        ft_u64(ft)
    }

    /// Snapshot of `(pid, creation_filetime) -> kernel + user 100ns ticks` for every process at
    /// `BELOW_NORMAL_PRIORITY_CLASS` or `IDLE_PRIORITY_CLASS` (where background cooks and their helpers run).
    pub fn low_priority_cpu() -> HashMap<(u32, u64), u64> {
        let mut out = HashMap::new();
        // SAFETY: standard ToolHelp snapshot; snapshot and each process handle are closed on every path.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return out;
            }
            let mut entry: PROCESSENTRY32W = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
            let mut more = Process32FirstW(snap, &mut entry) != 0;
            while more {
                let pid = entry.th32ProcessID;
                if pid != 0 {
                    let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
                    if !h.is_null() {
                        let prio = GetPriorityClass(h);
                        if prio == BELOW_NORMAL_PRIORITY_CLASS || prio == IDLE_PRIORITY_CLASS {
                            let (mut cr, mut ex, mut kt, mut ut): (FILETIME, FILETIME, FILETIME, FILETIME) = std::mem::zeroed();
                            if GetProcessTimes(h, &mut cr, &mut ex, &mut kt, &mut ut) != 0 {
                                out.insert((pid, ft_u64(cr)), ft_u64(kt).saturating_add(ft_u64(ut)));
                            }
                        }
                        CloseHandle(h);
                    }
                }
                more = Process32NextW(snap, &mut entry) != 0;
            }
            CloseHandle(snap);
        }
        out
    }
}

#[cfg(target_os = "macos")]
mod mac_sys {
    #[repr(C)]
    #[derive(Default)]
    pub struct VmStatistics64 {
        pub free_count: u32,
        pub active_count: u32,
        pub inactive_count: u32,
        pub wire_count: u32,
        pub zero_fill_count: u64,
        pub reactivations: u64,
        pub pageins: u64,
        pub pageouts: u64,
        pub faults: u64,
        pub cow_faults: u64,
        pub lookups: u64,
        pub hits: u64,
        pub purges: u64,
        pub purgeable_count: u32,
        pub speculative_count: u32,
        pub decompressions: u64,
        pub compressions: u64,
        pub swapins: u64,
        pub swapouts: u64,
        pub compressor_page_count: u32,
        pub throttled_count: u32,
        pub external_page_count: u32,
        pub internal_page_count: u32,
        pub total_uncompressed_pages_in_compressor: u64,
    }

    pub const HOST_CPU_LOAD_INFO: i32 = 3;
    pub const HOST_VM_INFO64: i32 = 4;

    unsafe extern "C" {
        pub fn mach_host_self() -> u32;
        pub fn host_statistics(host: u32, flavor: i32, info: *mut u32, count: *mut u32) -> i32;
        pub fn host_statistics64(host: u32, flavor: i32, info: *mut VmStatistics64, count: *mut u32) -> i32;
    }
}

/// `(available_bytes, total_bytes)` on Linux (with cgroups), Windows, and macOS.
pub fn host_memory() -> (Option<u64>, Option<u64>) {
    #[cfg(target_os = "linux")]
    {
        let Ok(text) = std::fs::read_to_string("/proc/meminfo") else { return (None, None) };
        let (mut avail, mut total): (Option<u64>, Option<u64>) = (None, None);
        for line in text.lines() {
            if let Some(rest) = line.strip_prefix("MemAvailable:") {
                avail = rest.split_whitespace().next().and_then(|s| s.parse::<u64>().ok()).map(|kb| kb * 1024);
            } else if let Some(rest) = line.strip_prefix("MemTotal:") {
                total = rest.split_whitespace().next().and_then(|s| s.parse::<u64>().ok()).map(|kb| kb * 1024);
            }
        }
        let (cg_avail, cg_limit) = cgroup_memory();
        let avail = match (avail, cg_avail) {
            (Some(a), Some(c)) => Some(a.min(c)),
            (a, c) => a.or(c),
        };
        let total = match (total, cg_limit) {
            (Some(t), Some(c)) => Some(t.min(c)),
            (t, c) => t.or(c),
        };
        return (avail, total);
    }
    #[cfg(windows)]
    {
        let mut s: win_sys::MemoryStatusEx = unsafe { std::mem::zeroed() };
        s.dw_length = std::mem::size_of::<win_sys::MemoryStatusEx>() as u32;
        // SAFETY: properly sized MEMORYSTATUSEX passed to Win32 GlobalMemoryStatusEx.
        if unsafe { win_sys::GlobalMemoryStatusEx(&mut s) } == 0 {
            return (None, None);
        }
        return (Some(s.ull_avail_phys.min(s.ull_avail_page_file)), Some(s.ull_total_phys));
    }
    #[cfg(target_os = "macos")]
    {
        let mut total_val: u64 = 0;
        let mut size = std::mem::size_of::<u64>();
        let mut mib = [libc::CTL_HW, libc::HW_MEMSIZE];
        // SAFETY: standard sysctl query for 64-bit HW_MEMSIZE.
        let total = (unsafe {
            libc::sysctl(mib.as_mut_ptr(), 2, &mut total_val as *mut u64 as *mut libc::c_void, &mut size, std::ptr::null_mut(), 0)
        } == 0)
            .then_some(total_val);
        let mut info = mac_sys::VmStatistics64::default();
        let mut count = (std::mem::size_of::<mac_sys::VmStatistics64>() / std::mem::size_of::<u32>()) as u32;
        // SAFETY: standard Mach host_statistics64(HOST_VM_INFO64).
        let page = unsafe { libc::sysconf(libc::_SC_PAGESIZE) };
        let avail = if page > 0 && unsafe { mac_sys::host_statistics64(mac_sys::mach_host_self(), mac_sys::HOST_VM_INFO64, &mut info, &mut count) } == 0 {
            let pages = info.free_count as u64 + info.inactive_count as u64;
            Some(pages.saturating_mul(page as u64))
        } else {
            None
        };
        return (avail, total);
    }
    #[cfg(not(any(target_os = "linux", windows, target_os = "macos")))]
    {
        (None, None)
    }
}

/// True on a Steam Deck (LCD or OLED).
pub fn is_steam_deck() -> bool {
    #[cfg(target_os = "linux")]
    {
        if std::env::var_os("SteamDeck").is_some_and(|v| v == "1") {
            return true;
        }
        if let Ok(board) = std::fs::read_to_string("/sys/class/dmi/id/board_name") {
            let b = board.trim();
            if b.eq_ignore_ascii_case("Jupiter") || b.eq_ignore_ascii_case("Galileo") {
                return true;
            }
        }
    }
    false
}

/// Reads `(other_busy_ticks, total_ticks)` for external CPU load detection (excludes `nice` on Linux/macOS where
/// background cooks run).
fn read_cpu_sample() -> Option<(u64, u64)> {
    #[cfg(target_os = "linux")]
    {
        let text = std::fs::read_to_string("/proc/stat").ok()?;
        let line = text.lines().find(|l| l.starts_with("cpu "))?;
        let vals: Vec<u64> = line.split_whitespace().skip(1).filter_map(|s| s.parse().ok()).collect();
        if vals.len() < 4 {
            return None;
        }
        let (user, nice, system, idle) = (vals[0], vals[1], vals[2], vals[3]);
        let iowait = vals.get(4).copied().unwrap_or(0);
        let irq = vals.get(5).copied().unwrap_or(0);
        let softirq = vals.get(6).copied().unwrap_or(0);
        let steal = vals.get(7).copied().unwrap_or(0);
        let total = user + nice + system + idle + iowait + irq + softirq + steal;
        let other = user + system + irq + softirq + steal;
        return Some((other, total));
    }
    #[cfg(windows)]
    {
        use windows_sys::Win32::Foundation::FILETIME;
        let zero = || FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        let (mut idle, mut kernel, mut user) = (zero(), zero(), zero());
        // SAFETY: plain Win32 GetSystemTimes call.
        if unsafe { win_sys::GetSystemTimes(&mut idle, &mut kernel, &mut user) } == 0 {
            return None;
        }
        let total = win_sys::ft_u64(kernel).saturating_add(win_sys::ft_u64(user));
        let busy = total.saturating_sub(win_sys::ft_u64(idle));
        return Some((busy, total));
    }
    #[cfg(target_os = "macos")]
    {
        let mut ticks = [0u32; 4];
        let mut count = 4u32;
        // SAFETY: standard Mach host_statistics(HOST_CPU_LOAD_INFO).
        if unsafe { mac_sys::host_statistics(mac_sys::mach_host_self(), mac_sys::HOST_CPU_LOAD_INFO, ticks.as_mut_ptr(), &mut count) } == 0 {
            let (user, system, idle, nice) = (ticks[0] as u64, ticks[1] as u64, ticks[2] as u64, ticks[3] as u64);
            return Some((user + system, user + system + idle + nice));
        }
        return None;
    }
    #[cfg(not(any(target_os = "linux", windows, target_os = "macos")))]
    {
        None
    }
}

/// Delta CPU ticks spent by low-priority processes between two snapshots (used on Windows to exclude background
/// cooks and their helpers from `GetSystemTimes`, matching Linux's `nice` and macOS's `CPU_STATE_NICE`).
#[cfg(any(windows, test))]
fn delta_low_priority(prev: &HashMap<(u32, u64), u64>, prev_time: u64, cur: &HashMap<(u32, u64), u64>) -> u64 {
    cur.iter().map(|(&(pid, cr), &ticks)| {
        if let Some(&old) = prev.get(&(pid, cr)) {
            ticks.saturating_sub(old)
        } else if cr >= prev_time {
            ticks
        } else {
            0
        }
    }).fold(0u64, u64::saturating_add)
}

struct CpuMeter {
    prev: Option<(u64, u64)>,
    #[cfg(windows)]
    prev_low: HashMap<(u32, u64), u64>,
    #[cfg(windows)]
    prev_ft: u64,
    at: Instant,
    busy: bool,
}

impl CpuMeter {
    fn new() -> CpuMeter {
        CpuMeter {
            prev: read_cpu_sample(),
            #[cfg(windows)]
            prev_low: win_sys::low_priority_cpu(),
            #[cfg(windows)]
            prev_ft: win_sys::system_time_ft(),
            at: Instant::now(),
            busy: false,
        }
    }

    fn busy(&mut self) -> bool {
        if self.at.elapsed() < CPU_SAMPLE_EVERY {
            return self.busy;
        }
        self.at = Instant::now();
        let cur = read_cpu_sample();
        #[cfg(windows)]
        let (cur_low, cur_ft) = (win_sys::low_priority_cpu(), win_sys::system_time_ft());
        if let (Some((pb, pt)), Some((cb, ct))) = (self.prev, cur) {
            let dt = ct.saturating_sub(pt);
            if dt > 0 {
                #[allow(unused_mut)]
                let mut db = cb.saturating_sub(pb);
                #[cfg(windows)]
                {
                    let d_low = delta_low_priority(&self.prev_low, self.prev_ft, &cur_low);
                    db = db.saturating_sub(d_low);
                }
                self.busy = (db as f64 / dt as f64) > BUSY_LIMIT;
            }
        }
        if cur.is_some() {
            self.prev = cur;
        }
        #[cfg(windows)]
        {
            self.prev_low = cur_low;
            self.prev_ft = cur_ft;
        }
        self.busy
    }
}

// -------------------------------------------------------------------------------------------- budget & sizing ----

/// Machine resource budget used by [`run_with_budget`]. Use [`Budget::detect`] in production; tests construct custom
/// budgets to exercise 1/2/16 threads, 8 GB RAM, Steam Deck, tight memory, or busy-machine rules deterministically.
#[derive(Debug, Clone)]
pub struct Budget {
    pub threads: usize,
    /// Fixed free memory override (None: query host dynamically before each new mod).
    pub free_memory: Option<u64>,
    /// Total RAM of this machine (None: unknown).
    pub total_memory: Option<u64>,
    pub steam_deck: bool,
    /// Fixed override for "another game runs" (None: measure host CPU load).
    pub other_game_busy: Option<bool>,
    /// Shared places directory (None: [`places_dir`]).
    pub places_dir: Option<PathBuf>,
}

impl Budget {
    /// Detects this machine's threads, total RAM, and Steam Deck flag; samples free memory and CPU load live.
    pub fn detect() -> Budget {
        let (_, total) = host_memory();
        Budget {
            threads: host_threads(),
            free_memory: None,
            total_memory: total,
            steam_deck: is_steam_deck(),
            other_game_busy: None,
            places_dir: None,
        }
    }

    /// Total shared places allowed across all cooks for the current mode.
    pub fn places_cap(&self, play: bool, other_game_busy: bool) -> usize {
        let t = self.threads.max(1);
        if play {
            t.saturating_sub(1).max(1)
        } else {
            let half = (t / 2).max(1);
            if other_game_busy { half.min(OTHER_GAME_MAX) } else { half }
        }
    }

    /// Maximum mods cooked simultaneously in this pool. 8 GB machines and the Steam Deck cap background cooking at
    /// 1-2 mods and also bound Play so cooking does not push constrained or unified-memory hardware into swap.
    pub fn max_mods(&self, play: bool, other_game_busy: bool) -> usize {
        let cap = self.places_cap(play, other_game_busy);
        if play {
            if self.total_memory.is_some_and(|m| m <= SMALL_MACHINE_RAM) {
                return cap.min(3);
            }
            if self.steam_deck {
                return cap.min(4);
            }
            return cap;
        }
        if self.steam_deck
            || self.total_memory.is_some_and(|m| m <= SMALL_MACHINE_RAM)
            || (self.threads <= 8 && self.total_memory.is_some_and(|m| m <= DECK_MACHINE_RAM))
        {
            return cap.min(2);
        }
        cap
    }
}

/// `(source_bytes, estimated_peak_memory_bytes)` for one mod, reading metadata only (no file contents).
pub fn mod_size_and_memory(job: &CookJob) -> (u64, u64) {
    if let Some(pkg) = &job.package {
        let size = std::fs::metadata(pkg).map(|m| m.len()).unwrap_or(0);
        let peak = if size > 20 * 1024 * 1024 {
            (400 * 1024 * 1024 + size.saturating_mul(4)).clamp(PER_MOD_MIN_BYTES, PER_MOD_MAX_BYTES)
        } else {
            PER_MOD_MIN_BYTES
        };
        return (size, peak);
    }
    let (mut total, mut largest_glb) = (0u64, 0u64);
    walk_source_sizes(&job.folder, 0, &mut total, &mut largest_glb);
    let from_glb = if largest_glb > 0 {
        200 * 1024 * 1024 + largest_glb.saturating_mul(20)
    } else {
        0
    };
    let peak = from_glb.max(PER_MOD_MIN_BYTES).min(PER_MOD_MAX_BYTES);
    (total, peak)
}

fn walk_source_sizes(dir: &Path, depth: u32, total: &mut u64, largest_glb: &mut u64) {
    if depth >= 16 {
        return;
    }
    let Ok(rd) = std::fs::read_dir(dir) else { return };
    for entry in rd.flatten() {
        let name = entry.file_name();
        let name_str = name.to_string_lossy();
        if name_str.starts_with('.') {
            continue;
        }
        let path = entry.path();
        let Ok(ft) = entry.file_type() else { continue };
        if ft.is_dir() {
            // Skip cooked outputs so source size reflects only what has to be cooked.
            if name_str == "cooked" && dir.file_name().is_some_and(|n| n == "assets") {
                continue;
            }
            walk_source_sizes(&path, depth + 1, total, largest_glb);
        } else if ft.is_file() {
            let len = entry.metadata().map(|m| m.len()).unwrap_or(0);
            *total = total.saturating_add(len);
            if path.extension().and_then(|e| e.to_str()).is_some_and(|e| e.eq_ignore_ascii_case("glb") || e.eq_ignore_ascii_case("gltf")) {
                *largest_glb = (*largest_glb).max(len);
            }
        }
    }
}

/// Orders `jobs` smallest-first by source size, breaking ties by original plan index.
/// Returns `(plan_index, source_bytes, estimated_peak_memory_bytes)`.
pub fn order_smallest_first(jobs: &[CookJob]) -> Vec<(usize, u64, u64)> {
    let mut items: Vec<(usize, u64, u64)> = jobs.iter().enumerate()
        .map(|(i, j)| {
            let (sz, mem) = mod_size_and_memory(j);
            (i, sz, mem)
        })
        .collect();
    items.sort_by_key(|&(i, sz, _)| (sz, i));
    items
}

// -------------------------------------------------------------------------------------------- pool execution ----

/// Whether the pool runs for Play (full budget, normal priority) or in the background (gives way per place).
pub enum PoolMode<'a> {
    Play,
    Background {
        data_root: &'a Path,
        round_bg: &'a give_way::Background,
    },
}

/// Why a pool run ended.
#[derive(Debug, Clone, PartialEq)]
pub enum PoolStop {
    /// Every due mod finished (or was individually asked off).
    Done,
    /// Whole round stopped because someone asked for the data folder or the game.
    AskedAll,
    /// The game (or another client install) started while cooking.
    Running,
    /// Caller's `canceled()` returned true.
    Canceled,
    /// Fatal I/O error (lock files or `cooked.json` could not be written).
    Failed(Error),
}

/// Result of running a batch of due mods through the cook pool.
#[derive(Debug)]
pub struct PoolOutcome {
    /// Finished mods in the input `due` slice's (plan) order, each paired with the identity it was due with.
    pub mods: Vec<(ModCook, String)>,
    pub stop: PoolStop,
    /// At least one mod was asked off individually (its own folder was wanted, deleted, or used by another game)
    /// while other mods in the batch could keep running.
    pub any_mod_asked: bool,
    /// Indices into `due` of mods whose cook finished and was recorded.
    pub finished: Vec<usize>,
    /// Indices into `due` of mods whose record could not be written.
    pub record_failed: Vec<usize>,
}

enum WorkerResult {
    Cooked(ModCook),
    AskedMod,
    AskedAll,
    Canceled,
    RecordFailed(Error),
    Failed(Error),
}

enum WorkerMsg {
    Line(usize, String),
    Done(usize, WorkerResult),
}

struct RunningWorker {
    started_at: Instant,
    peak_mem: u64,
    mod_id: String,
    folder_key: PathBuf,
    slot_idx: Option<usize>,
    peer_idx: Option<usize>,
}

/// Ensures a panicking worker thread still notifies the coordinator so it never waits forever.
struct PanicNotify {
    idx: usize,
    tx: Option<mpsc::Sender<WorkerMsg>>,
}

impl PanicNotify {
    fn finish(mut self, res: WorkerResult) {
        if let Some(tx) = self.tx.take() {
            let _ = tx.send(WorkerMsg::Done(self.idx, res));
        }
    }
}

impl Drop for PanicNotify {
    fn drop(&mut self) {
        if let Some(tx) = self.tx.take() {
            let _ = tx.send(WorkerMsg::Done(self.idx, WorkerResult::Failed(Error::new(ErrorCode::Internal, "a cook worker panicked"))));
        }
    }
}

/// Progress event delivered on the caller's thread by [`run_with_budget`].
pub enum PoolEvent<'a> {
    Start { index: usize, total: usize, job: &'a CookJob },
    Line { index: usize, total: usize, job: &'a CookJob, line: &'a str },
    End { index: usize, job: &'a CookJob, cooked: Option<&'a ModCook> },
}

/// Cooks `due` mods side by side under `budget` and `mode`.
///
/// - Smallest mods start first; results in [`PoolOutcome::mods`] keep `due`'s (plan) order.
/// - `on_event` always runs on the caller's thread, with `index` (`0..due.len()`) equal to each mod's plan index
///   so lines carry each mod's plan number.
/// - `cook_fn(job, low_priority, on_line, halt)` runs one mod's tools on a worker thread.
#[allow(clippy::too_many_arguments)]
pub fn run_with_budget(
    install: &GameInstall,
    due: &[CookJob],
    mode: PoolMode<'_>,
    budget: &Budget,
    tools_version: Option<&str>,
    refuse: &(dyn Fn(&CookJob) -> Option<String> + Sync),
    cook_fn: &(dyn Fn(&CookJob, bool, &mut dyn FnMut(&str), &dyn Fn() -> bool) -> (bool, String) + Sync),
    game_runs: &(dyn Fn() -> Result<bool> + Sync),
    is_play_joined: &(dyn Fn() -> bool + Sync),
    still_due: &(dyn Fn(&CookJob) -> bool + Sync),
    on_event: &mut dyn FnMut(PoolEvent<'_>),
    canceled: &dyn Fn() -> bool,
) -> PoolOutcome {
    if due.is_empty() {
        return PoolOutcome { mods: Vec::new(), stop: PoolStop::Done, any_mod_asked: false, finished: Vec::new(), record_failed: Vec::new() };
    }
    let total = due.len();
    let build = cook::game_build(install);
    let installed = cook::installed_kiln(install);
    let pdir = budget.places_dir.clone().unwrap_or_else(places_dir);
    let gave_way = matches!(mode, PoolMode::Background { .. });
    let game_check_every = if gave_way { Duration::from_secs(1) } else { Duration::from_secs(2) };

    let mut pending: VecDeque<(usize, u64, u64)> = order_smallest_first(due).into();
    let mut running: HashMap<usize, RunningWorker> = HashMap::new();
    let mut active_ids: HashSet<String> = HashSet::new();
    let mut active_folders: HashSet<PathBuf> = HashSet::new();
    let mut held_slots: HashSet<usize> = HashSet::new();
    let mut held_peers: HashSet<usize> = HashSet::new();
    let mut outcomes: Vec<Option<ModCook>> = vec![None; total];
    let mut finished = Vec::new();
    let mut record_failed = Vec::new();
    let mut any_mod_asked = false;

    let stop_all = AtomicBool::new(false);
    let mut stop_reason: Option<PoolStop> = None;
    let mut wait_hold: Option<WaitHold> = None;
    let mut cpu_meter = CpuMeter::new();
    let mut last_game_check = Instant::now();

    let (tx, rx) = mpsc::channel::<WorkerMsg>();

    let data_root_opt = match &mode {
        PoolMode::Background { data_root, .. } => Some(*data_root),
        PoolMode::Play => None,
    };

    std::thread::scope(|scope| {
        while !pending.is_empty() || !running.is_empty() {
            // 1. Check round-wide stop conditions.
            if !stop_all.load(Ordering::Relaxed) {
                if canceled() {
                    stop_all.store(true, Ordering::SeqCst);
                    stop_reason = Some(PoolStop::Canceled);
                } else if let PoolMode::Background { round_bg, .. } = &mode
                    && round_bg.wanted()
                {
                    stop_all.store(true, Ordering::SeqCst);
                    stop_reason.get_or_insert(PoolStop::AskedAll);
                } else if last_game_check.elapsed() >= game_check_every {
                    last_game_check = Instant::now();
                    match game_runs() {
                        Ok(true) => {
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::Running);
                        }
                        Err(e) => {
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::Failed(e));
                        }
                        Ok(false) => {}
                    }
                }
            }

            // 2. If stopping, discard queued work and wait for running workers to restore and exit.
            if stop_all.load(Ordering::Relaxed) {
                pending.clear();
                wait_hold = None;
            } else if !pending.is_empty() {
                // 3. Launch as many queued mods as cores, memory, and shared places allow.
                let play = matches!(mode, PoolMode::Play) || is_play_joined() || is_play_in(&pdir);
                let other_busy = if play {
                    false
                } else {
                    budget.other_game_busy.unwrap_or_else(|| cpu_meter.busy())
                };
                let cap = budget.places_cap(play, other_busy);
                let max_mods = budget.max_mods(play, other_busy);

                while !pending.is_empty() && running.len() < max_mods {
                    // Pick the smallest queued mod whose id and folder are not already cooking (never twice at once).
                    let Some(pos) = pending.iter().position(|&(idx, _, _)| {
                        let job = &due[idx];
                        let fkey = normalized_folder(&job.folder);
                        !active_ids.contains(&job.id) && !active_folders.contains(&fkey)
                    }) else {
                        break;
                    };
                    let (plan_idx, _, peak_mem) = pending[pos];
                    let job = &due[plan_idx];

                    // A mod removed or disabled while waiting in the queue is skipped before starting.
                    if !still_due(job) {
                        pending.remove(pos);
                        continue;
                    }

                    // Memory check before starting a second (or subsequent) concurrent mod. The first mod always runs.
                    if !running.is_empty() {
                        let free = budget.free_memory.or_else(|| host_memory().0);
                        let unwarmed: u64 = running.values()
                            .filter(|w| w.started_at.elapsed() < WARMUP)
                            .map(|w| w.peak_mem)
                            .fold(0u64, u64::saturating_add);
                        let needed = RESERVE_BYTES.saturating_add(unwarmed).saturating_add(peak_mem);
                        if free.is_none_or(|f| f < needed) {
                            break;
                        }
                    }

                    // Acquire one shared place from `slot0..slot{cap}` so mod processes and helpers share one budget.
                    let mut place = match Place::try_take_in_skipping(&pdir, cap, &held_slots) {
                        PlaceTake::Taken(p) => Some(p),
                        PlaceTake::Unavailable => None,
                        PlaceTake::Busy => {
                            if running.is_empty() {
                                // First mod in this pool: ask peer helpers to yield briefly, then proceed so we never starve.
                                let _w = WaitHold::acquire_in(&pdir);
                                let until = Instant::now() + FIRST_WAIT_MAX;
                                let mut got = None;
                                while Instant::now() < until && !stop_all.load(Ordering::Relaxed) && !canceled() {
                                    std::thread::sleep(Duration::from_millis(25));
                                    match Place::try_take_in_skipping(&pdir, cap, &held_slots) {
                                        PlaceTake::Taken(p) => {
                                            got = Some(p);
                                            break;
                                        }
                                        PlaceTake::Unavailable => break,
                                        PlaceTake::Busy => {}
                                    }
                                }
                                if stop_all.load(Ordering::Relaxed) || canceled() {
                                    break;
                                }
                                got
                            } else {
                                // Running helpers hold the remaining places: raise `wait` so they yield between pieces.
                                if wait_hold.is_none() {
                                    wait_hold = Some(WaitHold::acquire_in(&pdir));
                                }
                                break;
                            }
                        }
                    };
                    let peer = PeerHold::acquire_in_skipping(&pdir, cap, &held_peers);

                    pending.remove(pos);
                    on_event(PoolEvent::Start { index: plan_idx, total, job });
                    if canceled() {
                        on_event(PoolEvent::End { index: plan_idx, job, cooked: None });
                        stop_all.store(true, Ordering::SeqCst);
                        stop_reason = Some(PoolStop::Canceled);
                        break;
                    }
                    let fkey = normalized_folder(&job.folder);
                    let slot_idx = place.as_ref().map(Place::index);
                    let peer_idx = peer.index;
                    if let Some(si) = slot_idx {
                        held_slots.insert(si);
                    }
                    if let Some(pi) = peer_idx {
                        held_peers.insert(pi);
                    }
                    active_ids.insert(job.id.clone());
                    active_folders.insert(fkey.clone());
                    running.insert(plan_idx, RunningWorker {
                        started_at: Instant::now(),
                        peak_mem,
                        mod_id: job.id.clone(),
                        folder_key: fkey,
                        slot_idx,
                        peer_idx,
                    });

                    let w_tx = tx.clone();
                    let w_low = !play;
                    let w_build = &build;
                    let w_installed = installed.as_ref();
                    let w_stop = &stop_all;

                    scope.spawn(move || {
                        let guard = PanicNotify { idx: plan_idx, tx: Some(w_tx.clone()) };
                        let _place = place.take();
                        let _peer = peer;

                        let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| -> WorkerResult {
                            // In background mode, each worker holds its own thread-local give_way::Background so that:
                            // - locks taken by this worker do not ask itself off;
                            // - asking for `data_root` or `install.path` stops every worker;
                            // - asking for `job.folder` stops only this worker.
                            let bg = if let Some(data_root) = data_root_opt {
                                let mut held = match give_way::background(&[data_root, &install.path]) {
                                    Ok(Some(h)) => h,
                                    Ok(None) => {
                                        w_stop.store(true, Ordering::SeqCst);
                                        return WorkerResult::AskedAll;
                                    }
                                    Err(e) => {
                                        w_stop.store(true, Ordering::SeqCst);
                                        return WorkerResult::Failed(e.into());
                                    }
                                };
                                match held.add(&job.folder) {
                                    Ok(true) => Some(held),
                                    Ok(false) => {
                                        return WorkerResult::AskedMod;
                                    }
                                    Err(e) => {
                                        w_stop.store(true, Ordering::SeqCst);
                                        return WorkerResult::Failed(e.into());
                                    }
                                }
                            } else {
                                None
                            };

                            let asked_all = Cell::new(false);
                            let asked_mod = Cell::new(false);
                            let shared_used = Cell::new(false);
                            let asked_at = Cell::new(None::<Instant>);
                            let shared_at = Cell::new(Instant::now());

                            let halt = || -> bool {
                                if w_stop.load(Ordering::Relaxed) {
                                    return true;
                                }
                                if let Some(bg) = &bg
                                    && !asked_all.get()
                                    && !asked_mod.get()
                                    && asked_at.get().is_none_or(|t| t.elapsed() >= Duration::from_millis(50))
                                {
                                    asked_at.set(Some(Instant::now()));
                                    if let Some(which) = bg.wanted_place() {
                                        if which == job.folder.as_path() {
                                            asked_mod.set(true);
                                        } else {
                                            asked_all.set(true);
                                            w_stop.store(true, Ordering::SeqCst);
                                        }
                                    }
                                }
                                if asked_all.get() || asked_mod.get() {
                                    return true;
                                }
                                if gave_way && !shared_used.get() && shared_at.get().elapsed() >= Duration::from_secs(1) {
                                    shared_at.set(Instant::now());
                                    if refuse(job).is_some() {
                                        shared_used.set(true);
                                    }
                                }
                                shared_used.get()
                            };

                            let res = cook::cook_one_mod(
                                install,
                                job,
                                w_build,
                                w_installed,
                                Ok(tools_version),
                                refuse,
                                &mut |j, line| cook_fn(j, w_low, line, &halt),
                                &mut |line| {
                                    let _ = w_tx.send(WorkerMsg::Line(plan_idx, line.to_owned()));
                                },
                                &halt,
                                gave_way,
                            );
                            match res {
                                Ok(mod_cook) => WorkerResult::Cooked(mod_cook),
                                Err(e) if e.code == ErrorCode::Canceled => {
                                    if gave_way {
                                        cook::clear_stub(job);
                                    }
                                    if asked_all.get() {
                                        WorkerResult::AskedAll
                                    } else if asked_mod.get() || (gave_way && (shared_used.get() || !job.there())) {
                                        WorkerResult::AskedMod
                                    } else {
                                        WorkerResult::Canceled
                                    }
                                }
                                Err(e) => {
                                    w_stop.store(true, Ordering::SeqCst);
                                    WorkerResult::RecordFailed(e)
                                }
                            }
                        }));
                        match outcome {
                            Ok(res) => guard.finish(res),
                            Err(_) => {
                                w_stop.store(true, Ordering::SeqCst);
                                guard.finish(WorkerResult::Failed(Error::new(ErrorCode::Internal, "a cook worker panicked")));
                            }
                        }
                    });
                }

                if pending.is_empty() {
                    wait_hold = None;
                }
            }

            if running.is_empty() && pending.is_empty() {
                break;
            }

            // 4. Wait for worker events (or wake every 50 ms to poll stops / freed places / memory).
            let mut handle = |msg: WorkerMsg| match msg {
                WorkerMsg::Line(idx, line) => on_event(PoolEvent::Line { index: idx, total, job: &due[idx], line: &line }),
                WorkerMsg::Done(idx, res) => {
                    if let Some(w) = running.remove(&idx) {
                        active_ids.remove(&w.mod_id);
                        active_folders.remove(&w.folder_key);
                        if let Some(si) = w.slot_idx {
                            held_slots.remove(&si);
                        }
                        if let Some(pi) = w.peer_idx {
                            held_peers.remove(&pi);
                        }
                    }
                    match res {
                        WorkerResult::Cooked(m) => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: Some(&m) });
                            outcomes[idx] = Some(m);
                            finished.push(idx);
                        }
                        WorkerResult::AskedMod => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: None });
                            any_mod_asked = true;
                        }
                        WorkerResult::AskedAll => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: None });
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::AskedAll);
                        }
                        WorkerResult::Canceled => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: None });
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::Canceled);
                        }
                        WorkerResult::RecordFailed(e) => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: None });
                            record_failed.push(idx);
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::Failed(e));
                        }
                        WorkerResult::Failed(e) => {
                            on_event(PoolEvent::End { index: idx, job: &due[idx], cooked: None });
                            stop_all.store(true, Ordering::SeqCst);
                            stop_reason.get_or_insert(PoolStop::Failed(e));
                        }
                    }
                }
            };

            match rx.recv_timeout(Duration::from_millis(50)) {
                Ok(msg) => {
                    handle(msg);
                    while let Ok(more) = rx.try_recv() {
                        handle(more);
                    }
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => break,
            }
        }
    });

    drop(wait_hold);
    let mods = outcomes.into_iter().enumerate()
        .filter_map(|(i, m)| m.map(|m| (m, due[i].identity.clone())))
        .collect();
    PoolOutcome {
        mods,
        stop: stop_reason.unwrap_or(PoolStop::Done),
        any_mod_asked,
        finished,
        record_failed,
    }
}

fn normalized_folder(path: &Path) -> PathBuf {
    let real = crate::util::lasting_path(path);
    if cfg!(windows) {
        PathBuf::from(real.to_string_lossy().to_lowercase())
    } else {
        real
    }
}

/// Play's cook ([`crate::cook::cook_due_after_events`]): holds the shared `play` lock file, cooks due mods side by side
/// smallest-first at normal priority, and returns `CookRun` in plan order.
#[allow(clippy::too_many_arguments)]
pub(crate) fn cook_play_events(
    dirs: &crate::paths::DataDirs,
    install: &GameInstall,
    jobs: &[CookJob],
    tools: &CookTools,
    opts: &CookOptions,
    on_event: &mut dyn FnMut(cook::CookProgress<'_>),
    stop: &dyn Fn() -> bool,
) -> Result<CookRun> {
    let due: Vec<CookJob> = jobs.iter().filter(|j| j.reason.is_some()).cloned().collect();
    if due.is_empty() {
        return Ok(CookRun::default());
    }
    let _play = PlayHold::acquire();
    let budget = Budget::detect();
    let version = tools.version();
    let mut active = 0usize;
    let mut done = 0usize;
    let mut failed = 0usize;
    let total = due.len();
    let outcome = run_with_budget(
        install,
        &due,
        PoolMode::Play,
        &budget,
        version.as_deref(),
        &|j| cook::used_elsewhere(dirs, install, &j.folder),
        &|j, low, line, halt| {
            let mut o = opts.clone();
            o.low_priority = low;
            cook::cook_job(dirs, install, tools, &o, j, line, halt)
        },
        &|| Ok(crate::proc::check_game(install)?.is_some()),
        &|| true,
        &|_| true,
        &mut |ev| match ev {
            PoolEvent::Start { index, total, job } => {
                active += 1;
                on_event(cook::CookProgress::Start { index, total, active, done, failed, job });
            }
            PoolEvent::Line { index, total, job, line } => {
                on_event(cook::CookProgress::Line { index, total, active, done, failed, job, line });
            }
            PoolEvent::End { index, job, cooked } => {
                active = active.saturating_sub(1);
                if let Some(m) = cooked {
                    done += 1;
                    if !m.ok {
                        failed += 1;
                    }
                    on_event(cook::CookProgress::End { index, total, active, done, failed, job, ok: m.ok });
                } else {
                    on_event(cook::CookProgress::End { index, total, active, done, failed, job, ok: false });
                }
            }
        },
        stop,
    );
    match outcome.stop {
        PoolStop::Done => Ok(CookRun { mods: outcome.mods.into_iter().map(|(m, _)| m).collect(), activation: None }),
        PoolStop::Running => Err(Error::new(ErrorCode::GameRunning, "The game was started while its mods were cooked: the cook was stopped.")),
        PoolStop::Canceled | PoolStop::AskedAll => Err(Error::new(ErrorCode::Canceled, "the cook was stopped")),
        PoolStop::Failed(e) => Err(e),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn budget_rules_match_background_play_other_game_8gb_and_deck() {
        let desktop = Budget { threads: 16, free_memory: Some(24 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: None, places_dir: None };
        assert_eq!(desktop.places_cap(false, false), 8);
        assert_eq!(desktop.places_cap(true, false), 15);
        assert_eq!(desktop.places_cap(true, true), 15);
        assert_eq!(desktop.places_cap(false, true), 2);
        assert_eq!(desktop.max_mods(false, false), 8);
        assert_eq!(desktop.max_mods(true, false), 15);

        let ram8 = Budget { threads: 8, free_memory: Some(4 << 30), total_memory: Some(8 << 30), steam_deck: false, other_game_busy: None, places_dir: None };
        assert_eq!(ram8.max_mods(false, false), 2, "8 GB machines cook 1-2 mods at a time in background");
        assert_eq!(ram8.places_cap(true, false), 7);

        let deck = Budget { threads: 8, free_memory: Some(8 << 30), total_memory: Some(15 << 30), steam_deck: true, other_game_busy: None, places_dir: None };
        assert_eq!(deck.max_mods(false, false), 2, "Steam Deck cooks 1-2 mods at a time in background");
        assert_eq!(deck.places_cap(false, false), 4);
        assert_eq!(deck.places_cap(true, false), 7);

        let one = Budget { threads: 1, free_memory: Some(8 << 30), total_memory: Some(16 << 30), steam_deck: false, other_game_busy: None, places_dir: None };
        assert_eq!((one.places_cap(false, false), one.places_cap(true, false)), (1, 1));
    }

    #[test]
    fn play_hold_and_places_work_in_isolated_dir() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-pool-locks").unwrap();
        assert!(!is_play_in(d.path()));
        {
            let _hold = PlayHold::acquire_in(d.path());
            assert!(is_play_in(d.path()));
        }
        assert!(!is_play_in(d.path()));

        let p0 = Place::try_take_in(d.path(), 2).unwrap();
        let p1 = Place::try_take_in(d.path(), 2).unwrap();
        assert_eq!((p0.index(), p1.index()), (0, 1));
        assert!(Place::try_take_in(d.path(), 2).is_none());
        drop(p0);
        let p0_again = Place::try_take_in(d.path(), 2).unwrap();
        assert_eq!(p0_again.index(), 0);
    }

    #[test]
    fn order_smallest_first_sorts_by_size_and_keeps_plan_ties() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-pool-order").unwrap();
        let mk = |id: &str, bytes: usize| {
            let dir = d.path().join(id);
            std::fs::create_dir_all(dir.join("assets/cooked")).unwrap();
            std::fs::write(dir.join("assets/src.bin"), vec![0u8; bytes]).unwrap();
            // Cooked files must not inflate source size.
            std::fs::write(dir.join("assets/cooked/huge.bin"), vec![0u8; 500_000]).unwrap();
            CookJob { id: id.into(), name: id.into(), folder: dir, package: None, identity: id.into(), kiln: None, reason: Some(cook::CookReason::NotCooked), last: None }
        };
        let jobs = vec![mk("big", 50_000), mk("small_a", 100), mk("mid", 5_000), mk("small_b", 100)];
        let order: Vec<&str> = order_smallest_first(&jobs).into_iter().map(|(i, _, _)| jobs[i].id.as_str()).collect();
        assert_eq!(order, ["small_a", "small_b", "mid", "big"]);
    }

    #[test]
    fn windows_low_priority_delta_excludes_background_cooks_without_negative_jumps() {
        let mut prev = HashMap::new();
        prev.insert((10, 1000), 500);
        prev.insert((20, 1000), 300); // exits before next sample
        let mut cur = HashMap::new();
        cur.insert((10, 1000), 900); // +400
        cur.insert((30, 2500), 250); // new process spawned after prev_time=2000 -> +250
        cur.insert((40, 1500), 999); // pre-existing process newly visible -> 0
        assert_eq!(delta_low_priority(&prev, 2000, &cur), 650);
    }
}
