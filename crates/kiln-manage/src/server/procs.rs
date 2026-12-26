//! /proc: finding an instance's server process, UDP ports, signals. Linux only; elsewhere the lookups find nothing
//! (Windows servers: crate::proc).
//!
//! `wine ./enshrouded_server.exe` runs `start.exe`, which spawns the server as a separate process that is reparented
//! to the nearest subreaper (systemd). The server is found by its name and the `WINEPREFIX` in its environment; every
//! instance has its own prefix, so this never matches another server (the live server runs in a Proton prefix).
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

/// The kernel truncates the process name to 15 bytes.
pub const COMM: &str = "enshrouded_serv";

pub fn pids() -> Vec<u32> {
    fs::read_dir("/proc")
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| e.file_name().to_str()?.parse().ok())
        .collect()
}

/// Value of `key` in a NUL-separated environment block.
pub fn parse_environ<'a>(data: &'a [u8], key: &str) -> Option<&'a [u8]> {
    data.split(|&b| b == 0).find_map(|kv| kv.strip_prefix(key.as_bytes())?.strip_prefix(b"="))
}

fn canon(p: &Path) -> PathBuf {
    p.canonicalize().unwrap_or_else(|_| crate::util::clean(p))
}

#[cfg(unix)]
fn os_path(v: &[u8]) -> PathBuf {
    use std::os::unix::ffi::OsStrExt;
    PathBuf::from(std::ffi::OsStr::from_bytes(v))
}

#[cfg(not(unix))]
fn os_path(v: &[u8]) -> PathBuf {
    PathBuf::from(String::from_utf8_lossy(v).into_owned())
}

pub use crate::proc::parse_stat_state;

/// Running (not a zombie).
pub fn alive(pid: u32) -> bool {
    crate::proc::alive(pid)
}

fn is_server(pid: u32) -> bool {
    let comm = fs::read_to_string(format!("/proc/{pid}/comm")).unwrap_or_default();
    if comm.trim_end() == COMM {
        return true;
    }
    let cmd = fs::read(format!("/proc/{pid}/cmdline")).unwrap_or_default();
    let argv0 = cmd.split(|&b| b == 0).next().unwrap_or_default();
    String::from_utf8_lossy(argv0).to_ascii_lowercase().ends_with("enshrouded_server.exe")
}

/// Started for the prefix `want` ([`canon`]).
fn in_prefix(pid: u32, want: &Path) -> bool {
    let Ok(env) = fs::read(format!("/proc/{pid}/environ")) else { return false };
    parse_environ(&env, "WINEPREFIX").map(os_path).is_some_and(|p| canon(&p) == want && same_folder(pid, &p, want))
}

/// Whether `path` is the folder `ours` for `pid` too: a container's program can name the same path and mean its own.
#[cfg(target_os = "linux")]
fn same_folder(pid: u32, path: &Path, ours: &Path) -> bool {
    use std::os::unix::fs::MetadataExt;
    let id = |p: &Path| fs::metadata(p).ok().map(|m| (m.dev(), m.ino()));
    match (id(&Path::new(&format!("/proc/{pid}/root")).join(path.strip_prefix("/").unwrap_or(path))), id(ours)) {
        (Some(theirs), Some(ours)) => theirs == ours,
        _ => true,
    }
}

#[cfg(not(target_os = "linux"))]
fn same_folder(_pid: u32, _path: &Path, _ours: &Path) -> bool {
    true
}

/// The value of `key` in the environment a process was started with.
pub fn env_value(pid: u32, key: &str) -> Option<String> {
    parse_environ(&fs::read(format!("/proc/{pid}/environ")).ok()?, key).map(|v| String::from_utf8_lossy(v).into_owned())
}

/// The `wineserver` a Wine program of this user joins in `prefix`, found as Wine finds it: the holder of the lock in
/// `/tmp/.wine-<uid>/server-<device>-<inode>`. So it is never another prefix's (whatever the paths look like), another
/// user's or, with a /tmp of its own, a container's.
#[cfg(target_os = "linux")]
pub fn wineserver(prefix: &Path) -> Option<u32> {
    use std::os::fd::AsRawFd;
    use std::os::unix::fs::MetadataExt;
    let md = fs::metadata(prefix).ok()?;
    // SAFETY: plain syscall.
    let uid = unsafe { libc::getuid() };
    lock_holder(fs::File::open(format!("/tmp/.wine-{uid}/server-{:x}-{:x}/lock", md.dev(), md.ino())).ok()?.as_raw_fd())
}

#[cfg(not(target_os = "linux"))]
pub fn wineserver(_prefix: &Path) -> Option<u32> {
    None
}

/// Who holds the first byte of a file (Wine's lock).
#[cfg(target_os = "linux")]
fn lock_holder(fd: std::os::fd::RawFd) -> Option<u32> {
    // SAFETY: an all-zero flock is valid, and F_GETLK only fills it in.
    let (r, lock) = unsafe {
        let mut l: libc::flock = std::mem::zeroed();
        l.l_type = libc::F_WRLCK as libc::c_short;
        l.l_whence = libc::SEEK_SET as libc::c_short;
        l.l_len = 1;
        (libc::fcntl(fd, libc::F_GETLK, &mut l), l)
    };
    (r == 0 && lock.l_type != libc::F_UNLCK as libc::c_short).then(|| u32::try_from(lock.l_pid).ok().filter(|p| *p != 0)).flatten()
}

/// Wine's own programs, which end with the last program a user started.
const WINE_OWN: [&str; 11] = [
    "wineserver", "services.exe", "winedevice.exe", "plugplay.exe", "svchost.exe", "explorer.exe", "rpcss.exe", "tabtip.exe",
    "conhost.exe", "lsass.exe", "start.exe",
];

/// The programs that keep the wineserver of `prefix` alive: `name (pid n)`, Wine's own left out.
pub fn programs_in(prefix: &Path) -> Vec<String> {
    let want = canon(prefix);
    let mut v: Vec<(u32, String)> = pids()
        .into_iter()
        .filter(|&p| in_prefix(p, &want) && alive(p))
        .filter_map(|p| Some((p, fs::read_to_string(format!("/proc/{p}/comm")).ok()?.trim_end().to_string())))
        .filter(|(_, c)| !WINE_OWN.contains(&c.as_str()))
        .collect();
    v.sort();
    v.into_iter().map(|(p, c)| format!("{c} (pid {p})")).collect()
}

/// Ends what a run leaves in `prefix` when its server is gone and Wine's own server process has died too: Wine's helpers
/// wait for it for ever then. Only this run's (`KILN_RUN_ID`, which every program of a run inherits), only Wine's own
/// programs, only without a wineserver, and only those still there after two seconds. Returns what was ended.
pub fn end_wine_leftovers(prefix: &Path, run_id: &str) -> Vec<String> {
    let want = canon(prefix);
    let left = || -> Vec<(u32, String)> {
        let v: Vec<(u32, String)> = pids()
            .into_iter()
            .filter(|&p| env_value(p, "KILN_RUN_ID").as_deref() == Some(run_id) && in_prefix(p, &want) && alive(p))
            .filter_map(|p| Some((p, fs::read_to_string(format!("/proc/{p}/comm")).ok()?.trim_end().to_string())))
            .filter(|(_, c)| WINE_OWN.contains(&c.as_str()))
            .collect();
        // (by name too: one with a /tmp of its own isn't found by its lock)
        if wineserver(prefix).is_some() || v.iter().any(|(_, c)| c == "wineserver") { Vec::new() } else { v }
    };
    let first = left();
    if first.is_empty() {
        return Vec::new();
    }
    std::thread::sleep(Duration::from_secs(2));
    left().into_iter().filter(|x| first.contains(x) && signal(x.0, 9).is_ok()).map(|(p, c)| format!("{c} (pid {p})")).collect()
}

/// Server processes running in `prefix`.
pub fn find_servers(prefix: &Path) -> Vec<u32> {
    let want = canon(prefix);
    let mut v: Vec<u32> = pids()
        .into_iter()
        .filter(|&p| is_server(p))
        .filter(|&p| in_prefix(p, &want))
        .filter(|&p| alive(p))
        .collect();
    v.sort();
    v
}

pub fn find_server(prefix: &Path) -> Option<u32> {
    find_servers(prefix).into_iter().next()
}

/// Server processes whose working folder is `dir`, whatever their prefix (another instance or a manual start).
pub fn servers_in_dir(dir: &Path) -> Vec<u32> {
    let want = canon(dir);
    pids()
        .into_iter()
        .filter(|&p| is_server(p) && alive(p))
        .filter(|&p| fs::read_link(format!("/proc/{p}/cwd")).is_ok_and(|c| c == want))
        .collect()
}

#[cfg(unix)]
pub fn signal(pid: u32, sig: i32) -> std::io::Result<()> {
    // SAFETY: plain syscall.
    if unsafe { libc::kill(pid as libc::pid_t, sig) } == 0 { Ok(()) } else { Err(std::io::Error::last_os_error()) }
}

#[cfg(not(unix))]
pub fn signal(_pid: u32, _sig: i32) -> std::io::Result<()> {
    Err(std::io::Error::new(std::io::ErrorKind::Unsupported, "signals are a Unix feature"))
}

/// Polls until `pid` is gone; false on timeout.
pub fn wait_gone(pid: u32, timeout: Duration) -> bool {
    let t0 = Instant::now();
    while alive(pid) {
        if t0.elapsed() >= timeout {
            return false;
        }
        std::thread::sleep(Duration::from_millis(250));
    }
    true
}

/// Socket inodes bound to local UDP `port` in a /proc/net/udp{,6} table.
pub fn parse_udp_table(text: &str, port: u16) -> Vec<u64> {
    text.lines()
        .skip(1)
        .filter_map(|l| {
            let f: Vec<&str> = l.split_whitespace().collect();
            let (_, p) = f.get(1)?.rsplit_once(':')?;
            (u16::from_str_radix(p, 16).ok()? == port).then_some(())?;
            f.get(9)?.parse().ok()
        })
        .collect()
}

pub fn udp_inodes(port: u16) -> Vec<u64> {
    ["/proc/net/udp", "/proc/net/udp6"]
        .iter()
        .filter_map(|t| fs::read_to_string(t).ok())
        .flat_map(|t| parse_udp_table(&t, port))
        .collect()
}

/// Own process holding a socket inode: (pid, name).
pub fn socket_owner(inode: u64) -> Option<(u32, String)> {
    let want = format!("socket:[{inode}]");
    for pid in pids() {
        let Ok(rd) = fs::read_dir(format!("/proc/{pid}/fd")) else { continue };
        for fd in rd.flatten() {
            if fs::read_link(fd.path()).is_ok_and(|l| l.as_os_str() == want.as_str()) {
                let comm = fs::read_to_string(format!("/proc/{pid}/comm")).unwrap_or_default();
                return Some((pid, comm.trim_end().to_string()));
            }
        }
    }
    None
}

/// How many bytes a process has written to disks so far, files it deleted too (`/proc/<pid>/io`). None when the system
/// doesn't say.
pub fn written(pid: u32) -> Option<u64> {
    fs::read_to_string(format!("/proc/{pid}/io")).ok()?.lines().find_map(|l| l.strip_prefix("write_bytes: ")?.trim().parse().ok())
}

/// Whether the process has /dev/ntsync open (Wine uses it for sync objects).
pub fn uses_ntsync(pid: u32) -> bool {
    fs::read_dir(format!("/proc/{pid}/fd"))
        .into_iter()
        .flatten()
        .flatten()
        .any(|fd| fs::read_link(fd.path()).is_ok_and(|l| l == Path::new("/dev/ntsync")))
}

/// Whether a program or a `wineserver` has the shared memory of Wine's fsync (`/dev/shm/wine-<prefix>-fsync`) mapped or
/// open.
pub fn uses_fsync(pid: u32) -> bool {
    fs::read_to_string(format!("/proc/{pid}/maps")).is_ok_and(|m| m.lines().any(names_fsync))
        || fs::read_dir(format!("/proc/{pid}/fd"))
            .into_iter()
            .flatten()
            .flatten()
            .any(|fd| fs::read_link(fd.path()).is_ok_and(|l| names_fsync(&l.to_string_lossy())))
}

/// A line of `maps`, or what an open file's link says.
fn names_fsync(line: &str) -> bool {
    let path = line.split_once('/').map(|(_, p)| p.strip_suffix(" (deleted)").unwrap_or(p));
    path.and_then(|p| p.rsplit('/').next()).is_some_and(|n| n.starts_with("wine-") && n.ends_with("-fsync"))
}

/// Seconds since the process started.
#[cfg(unix)]
pub fn uptime(pid: u32) -> Option<Duration> {
    let stat = fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
    let fields: Vec<&str> = stat.rsplit_once(')')?.1.split_whitespace().collect();
    let start: f64 = fields.get(19)?.parse().ok()?; // field 22 (starttime), counted from field 3 (state)
    let up: f64 = fs::read_to_string("/proc/uptime").ok()?.split_whitespace().next()?.parse().ok()?;
    // SAFETY: plain libc query.
    let hz = unsafe { libc::sysconf(libc::_SC_CLK_TCK) } as f64;
    (hz > 0.0).then(|| Duration::from_secs_f64((up - start / hz).max(0.0)))
}

#[cfg(not(unix))]
pub fn uptime(_pid: u32) -> Option<Duration> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fsync_is_seen_in_the_maps_and_the_open_files() {
        assert!(names_fsync("7f0a1000-7f0a2000 rw-s 00000000 00:1b 12 /dev/shm/wine-9a2f01-fsync"));
        assert!(names_fsync("7f0a1000-7f0a2000 rw-s 00000000 00:1b 12 /dev/shm/wine-9a2f01-fsync (deleted)"));
        assert!(names_fsync("/dev/shm/wine-9a2f01-fsync"));
        assert!(!names_fsync("7f0a1000-7f0a2000 rw-s 00000000 00:1b 12 /dev/shm/wine-9a2f01-esync"));
        assert!(!names_fsync("7f0a1000-7f0a2000 r-xp 00000000 08:01 12 /opt/wine/lib/ntdll.so"));
        assert!(!names_fsync("7f0a1000-7f0a2000 rw-p 00000000 00:00 0"));
        assert!(!names_fsync("socket:[12]"));
    }
}
