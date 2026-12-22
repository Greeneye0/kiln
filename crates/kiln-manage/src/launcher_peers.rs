//! (0.2.0-dev.32.7) Other Kiln Launchers on the same data folder: which processes hold its lock ([`crate::data_folder::LOCK`]),
//! which build each one is, and a small request channel so a new launcher can ask the one that runs to come forward or
//! to close.
//!
//! - **Presence** ([`announce`]): every launcher from 0.2.0-dev.32.7 on writes `<pid>.json` ([`Presence`]: its pid and
//!   version) into its peers folder ([`peers_dir`]) and holds `<pid>.alive` locked exclusively for as long as it runs. A
//!   presence whose `.alive` file can be locked belongs to a launcher that ended: it is ignored and removed. The peers
//!   folder is outside the data folder (the runtime folder: `$XDG_RUNTIME_DIR`, else the temp folder), one per data
//!   folder (named by a hash of its path), so nothing is written into the data folder before its gates open.
//! - **Requests** ([`send`], [`take`], [`answer`], [`answered`]): `<pid>.request` says "show" or "quit"; the launcher it
//!   names reads it (about twice a second), acts on it and writes `<pid>.answer`. A launcher older than 0.2.0-dev.32.7
//!   has no presence and never answers. "Show" may come with `<pid>.activation` ([`send_token`]): the token the desktop
//!   gave the start that asks, without which a desktop may keep the other launcher's window behind.
//! - **In the tray** ([`mark_tray`], 0.2.0-dev.32.9): `<pid>.tray` while the launcher runs with its window hidden in the
//!   tray (closed with "Keep running in the tray when closed" on). A new start then brings it forward by itself instead
//!   of asking ([`Holder::tray`]): to the player it is the launcher coming back, not a second one.
//! - **Lock holders** ([`lock_holders`], Linux): the processes the kernel lists in `/proc/locks` for the inode of the data
//!   folder's lock file ([`LockId`]: the very file this launcher holds locked, never what its path names now), each
//!   confirmed by one of its open files being that file (`/proc/<pid>/fd`). Only such a process, of this user, whose
//!   program is the Kiln Launcher ([`is_kiln_launcher`]), may be ended ([`terminate`]: SIGTERM, the platform's ordinary
//!   way, sent through a pidfd opened before the checks, so a pid that is reused after them is never signalled).
//!   Processes are never looked up by name.
//! - **Trust**: the peers folder and the two folders above it must be this user's and writable by no one else
//!   ([`trusted`]); its files are read without following links, never a pipe or a device, at most 4 KiB; a request older
//!   than [`REQUEST_TTL`] is dropped unread.
//! - **Holders** ([`holders`]): what the "Kiln Launcher is already running" screen shows: on Linux the verified lock
//!   holders that are Kiln Launchers, with the version from their presence when they have one; elsewhere the launchers
//!   with a live presence (they answer requests; none can be ended from here).

use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// The presence format.
pub const FORMAT: u32 = 1;

/// A request older than this is stale (its sender stopped waiting long ago) and is never acted on.
pub const REQUEST_TTL: std::time::Duration = std::time::Duration::from_secs(10);

/// The most a file of the peers folder may hold.
const MAX_FILE: u64 = 4096;

/// The data folder's lock file as the system knows it (Unix: device and inode), taken from the lock this process holds
/// ([`crate::data_folder::DataLock::id`]): "this data folder's lock" is the very file this launcher locked, whatever its
/// path names now (a link, another file put in its place).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LockId {
    pub dev: u64,
    pub ino: u64,
}

impl LockId {
    /// The id of the open file `file` (None: not a regular file, or no such id on this system).
    pub fn of(file: &std::fs::File) -> Option<LockId> {
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            file.metadata().ok().filter(|m| m.is_file()).map(|m| LockId { dev: m.dev(), ino: m.ino() })
        }
        #[cfg(not(unix))]
        {
            let _ = file;
            None
        }
    }
}

/// `<pid>.json`: a running launcher of this data folder.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Presence {
    pub format: u32,
    pub pid: u32,
    pub version: String,
    /// RFC 3339.
    pub started: String,
}

/// What one launcher asks another.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Request {
    /// Bring the window forward.
    Show,
    /// Close the way the window's own close does (the page may still ask about unsaved work).
    Quit,
}

/// Another launcher that holds the data folder, as the start's screen shows it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Holder {
    pub pid: u32,
    /// Its version, when it says it (a launcher from 0.2.0-dev.32.7 on).
    pub version: Option<String>,
    /// It reads requests ([`Request`]): it has a live presence.
    pub answers: bool,
    /// The OS confirms it holds the data folder's lock and runs the Kiln Launcher's program: it may be ended
    /// ([`terminate`]) after the player confirms.
    pub can_end: bool,
    /// (0.2.0-dev.32.9) It answers and runs with its window hidden in the tray ([`mark_tray`]): a new start brings it
    /// forward by itself. Absent from older launchers: false.
    #[serde(default)]
    pub tray: bool,
}

/// The base folder for peers folders: `$XDG_RUNTIME_DIR` (Linux, private to the user), else the temp folder (on Linux
/// and other Unix systems a folder of the user's own: `kiln-launcher-<uid>`, mode 0700).
pub fn default_base() -> PathBuf {
    #[cfg(unix)]
    {
        if let Some(d) = std::env::var_os("XDG_RUNTIME_DIR").filter(|d| !d.is_empty()) {
            return PathBuf::from(d);
        }
        // SAFETY: getuid cannot fail.
        let uid = unsafe { libc::getuid() };
        std::env::temp_dir().join(format!("kiln-launcher-{uid}"))
    }
    #[cfg(not(unix))]
    {
        std::env::temp_dir()
    }
}

/// The peers folder of the data folder `root` under `base`: `<base>/kiln-launcher/<16 hex of the root's path>`.
pub fn peers_dir(base: &Path, root: &Path) -> PathBuf {
    let root = std::fs::canonicalize(root).unwrap_or_else(|_| root.to_path_buf());
    let hash = crate::hash::sha256_hex(root.to_string_lossy().as_bytes());
    base.join("kiln-launcher").join(&hash[..16])
}

fn io_at(p: &Path, what: &str) -> impl FnOnce(std::io::Error) -> Error {
    crate::util::io_at(p, what)
}

/// Unix: `p` is a folder (not a link) of this user that no one else may write into.
#[cfg(unix)]
fn own_private_dir(p: &Path) -> bool {
    use std::os::unix::fs::MetadataExt;
    // SAFETY: getuid cannot fail.
    let me = unsafe { libc::getuid() };
    std::fs::symlink_metadata(p).is_ok_and(|m| m.is_dir() && m.uid() == me && m.mode() & 0o022 == 0)
}

/// The peers folder `dir` (`<base>/kiln-launcher/<hash>`, [`peers_dir`]) can be trusted: on Unix it and the two folders
/// above it are folders of this user that no other user may write into, so no one else can put, swap or remove a file
/// in it (a base in a shared temp folder that another user made first is refused); elsewhere it is a folder, not a link.
pub fn trusted(dir: &Path) -> bool {
    #[cfg(unix)]
    {
        let mut p = Some(dir);
        for _ in 0..3 {
            let Some(d) = p else { return false };
            if !own_private_dir(d) {
                return false;
            }
            p = d.parent();
        }
        true
    }
    #[cfg(not(unix))]
    {
        std::fs::symlink_metadata(dir).is_ok_and(|m| m.is_dir() && !m.file_type().is_symlink())
    }
}

/// Makes `dir` (and its parents, mode 0700) and refuses one that cannot be [`trusted`].
fn ensure_dir(dir: &Path) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        std::fs::DirBuilder::new().recursive(true).mode(0o700).create(dir).map_err(io_at(dir, "creating"))?;
    }
    #[cfg(not(unix))]
    std::fs::create_dir_all(dir).map_err(io_at(dir, "creating"))?;
    if !trusted(dir) {
        return Err(Error::new(ErrorCode::Refused, format!("{}: not a private folder of this user", dir.display())));
    }
    Ok(())
}

/// Opens a file of the peers folder without following a link (and, on Unix, without waiting on a pipe).
fn open_plain(p: &Path, write: bool, create: bool) -> std::io::Result<std::fs::File> {
    let mut o = std::fs::OpenOptions::new();
    o.read(true).write(write).create(create).truncate(false);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        o.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK).mode(0o600);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // FILE_FLAG_OPEN_REPARSE_POINT: a link is opened as itself, and then refused as no regular file
        o.custom_flags(0x0020_0000);
    }
    let f = o.open(p)?;
    if !f.metadata()?.is_file() {
        return Err(std::io::Error::other("not a regular file"));
    }
    Ok(f)
}

/// The contents of the small file `p` of the peers folder and when it was written: a regular file of at most 4 KiB.
fn read_small(p: &Path) -> Option<(Vec<u8>, Option<std::time::SystemTime>)> {
    use std::io::Read;
    let f = open_plain(p, false, false).ok()?;
    let m = f.metadata().ok()?;
    if m.len() > MAX_FILE {
        return None;
    }
    let mut out = Vec::new();
    f.take(MAX_FILE + 1).read_to_end(&mut out).ok()?;
    (out.len() as u64 <= MAX_FILE).then_some((out, m.modified().ok()))
}

/// The open file `f` is still the one the path `p` names (Unix; elsewhere assumed).
fn same_file(f: &std::fs::File, p: &Path) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        match (f.metadata(), std::fs::symlink_metadata(p)) {
            (Ok(a), Ok(b)) => a.dev() == b.dev() && a.ino() == b.ino(),
            _ => false,
        }
    }
    #[cfg(not(unix))]
    {
        let _ = (f, p);
        true
    }
}

fn remove_presence(dir: &Path, pid: u32) {
    for ext in ["json", "request", "answer", "activation", "tray", "alive"] {
        let _ = std::fs::remove_file(dir.join(format!("{pid}.{ext}")));
    }
}

/// This process's presence: kept for as long as the launcher runs; the files go when it is dropped.
#[derive(Debug)]
pub struct Announced {
    alive: std::fs::File,
    dir: PathBuf,
    pid: u32,
}

impl Announced {
    pub fn dir(&self) -> &Path {
        &self.dir
    }
    pub fn pid(&self) -> u32 {
        self.pid
    }
}

impl Drop for Announced {
    fn drop(&mut self) {
        let _ = self.alive.unlock();
        remove_presence(&self.dir, self.pid);
    }
}

/// Announces this process (`pid`, `version`) in `dir`.
pub fn announce(dir: &Path, pid: u32, version: &str) -> Result<Announced> {
    ensure_dir(dir)?;
    let alive_path = dir.join(format!("{pid}.alive"));
    let mut tries = 0;
    let alive = loop {
        tries += 1;
        let f = open_plain(&alive_path, true, true).map_err(io_at(&alive_path, "opening"))?;
        match f.try_lock() {
            // the file it locked must still be the one of that name: another launcher removes the files of one that
            // ended (with this pid) while it holds the lock, and a file removed meanwhile is no presence
            Ok(()) if same_file(&f, &alive_path) => break f,
            Ok(()) => { let _ = f.unlock(); }
            // held: another launcher cleans up after one that had this pid (a moment), or this pid announced already
            Err(std::fs::TryLockError::WouldBlock) => {}
            Err(std::fs::TryLockError::Error(e)) => return Err(io_at(&alive_path, "locking")(e)),
        }
        if tries >= 8 {
            return Err(Error::new(ErrorCode::Busy, format!("{}: held by another process", alive_path.display())));
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    };
    // what one that had this pid left (a crash): its requests, and its tray mark (a new launcher's window is shown)
    for ext in ["request", "answer", "activation", "tray"] {
        let _ = std::fs::remove_file(dir.join(format!("{pid}.{ext}")));
    }
    let presence = Presence { format: FORMAT, pid, version: version.into(), started: crate::util::now_rfc3339() };
    let bytes = serde_json::to_vec_pretty(&presence).map_err(|e| Error::new(ErrorCode::Internal, e.to_string()))?;
    crate::util::write_atomic_exclusive(&dir.join(format!("{pid}.json")), &bytes)?;
    Ok(Announced { alive, dir: dir.to_path_buf(), pid })
}

/// Whether the launcher `pid` of `dir` runs: its `.alive` file is locked. A presence left by one that ended is removed,
/// while this process holds its lock (a launcher that gets this pid meanwhile tries again, [`announce`]).
pub fn alive(dir: &Path, pid: u32) -> bool {
    let p = dir.join(format!("{pid}.alive"));
    let Ok(f) = open_plain(&p, true, false) else { return false };
    match f.try_lock_shared() {
        Err(std::fs::TryLockError::WouldBlock) => true,
        Err(std::fs::TryLockError::Error(_)) => false,
        Ok(()) => {
            let _ = f.unlock();
            // exclusively for the clean-up: held by anyone (another checker, a new launcher with this pid), it is left
            if f.try_lock().is_ok() {
                if same_file(&f, &p) {
                    remove_presence(dir, pid);
                }
                let _ = f.unlock();
            }
            false
        }
    }
}

/// Of the starts that found another launcher, the one whose window says so: Some while `dir` has no other such window
/// (keep the file for as long as the window says it), None while another start holds it.
pub fn only_window(dir: &Path) -> Result<Option<std::fs::File>> {
    ensure_dir(dir)?;
    let p = dir.join("window.lock");
    let f = open_plain(&p, true, true).map_err(io_at(&p, "opening"))?;
    match f.try_lock() {
        Ok(()) => Ok(Some(f)),
        Err(std::fs::TryLockError::WouldBlock) => Ok(None),
        Err(std::fs::TryLockError::Error(e)) => Err(io_at(&p, "locking")(e)),
    }
}

/// A version as a launcher writes it (`0.2.0-dev.32.7`): short, letters, digits and `.+-` only (it is shown).
fn plain_version(v: &str) -> bool {
    !v.is_empty() && v.len() <= 64 && v.bytes().all(|b| b.is_ascii_alphanumeric() || b".+-".contains(&b))
}

/// The presence of `pid`, if it runs (and the folder can be [`trusted`]).
pub fn presence(dir: &Path, pid: u32) -> Option<Presence> {
    if !trusted(dir) || !alive(dir, pid) {
        return None;
    }
    let (bytes, _) = read_small(&dir.join(format!("{pid}.json")))?;
    serde_json::from_slice::<Presence>(&bytes).ok().filter(|p| p.format == FORMAT && p.pid == pid && plain_version(&p.version))
}

/// Every running launcher with a presence in `dir`, by pid.
pub fn present(dir: &Path) -> Vec<Presence> {
    if !trusted(dir) {
        return Vec::new();
    }
    let mut out: Vec<Presence> = std::fs::read_dir(dir).into_iter().flatten().flatten()
        .filter_map(|e| e.file_name().to_str().and_then(|n| n.strip_suffix(".json")).and_then(|n| n.parse::<u32>().ok()))
        .filter_map(|pid| presence(dir, pid))
        .collect();
    out.sort_by_key(|p| p.pid);
    out
}

/// Asks the launcher `pid` of `dir` for `req` (an earlier answer goes first). Two launchers may ask at once: each
/// writes its own temporary file.
pub fn send(dir: &Path, pid: u32, req: Request) -> Result<()> {
    ensure_dir(dir)?;
    let _ = std::fs::remove_file(dir.join(format!("{pid}.answer")));
    let bytes = serde_json::to_vec(&req).map_err(|e| Error::new(ErrorCode::Internal, e.to_string()))?;
    crate::util::write_atomic_exclusive(&dir.join(format!("{pid}.request")), &bytes)
}

/// The desktop's activation token for the next [`Request::Show`], written before that request. Best effort: the window
/// comes forward without one too, where the desktop lets it.
pub fn send_token(dir: &Path, pid: u32, token: &str) {
    if plain_token(token) && ensure_dir(dir).is_ok() {
        let _ = crate::util::write_atomic_exclusive(&dir.join(format!("{pid}.activation")), token.as_bytes());
    }
}

/// The token that came with a request, taken: it works once.
pub fn take_token(dir: &Path, pid: u32) -> Option<String> {
    let p = dir.join(format!("{pid}.activation"));
    let read = read_small(&p);
    let _ = std::fs::remove_file(&p);
    String::from_utf8(read?.0).ok().filter(|t| plain_token(t))
}

/// A token as desktops write them (X11's holds the program's name): one short line.
fn plain_token(t: &str) -> bool {
    !t.is_empty() && t.len() <= 1024 && !t.chars().any(char::is_control)
}

/// The sender stopped waiting for an answer: its request goes, so the launcher it named does not act on it later (a
/// launcher that was stuck and wakes up, after this one quit).
pub fn withdraw(dir: &Path, pid: u32) {
    let _ = std::fs::remove_file(dir.join(format!("{pid}.request")));
}

/// The request waiting for this launcher (`pid`), taken: it is removed. One older than [`REQUEST_TTL`], or anything
/// but a small regular file, is removed unread.
pub fn take(dir: &Path, pid: u32) -> Option<Request> {
    let p = dir.join(format!("{pid}.request"));
    std::fs::symlink_metadata(&p).ok()?;
    let read = read_small(&p);
    let _ = std::fs::remove_file(&p);
    let (bytes, written) = read?;
    // a time in the future (the clock went back) counts as fresh
    let fresh = written.is_some_and(|t| t.elapsed().map_or(true, |age| age <= REQUEST_TTL));
    if !fresh {
        return None;
    }
    serde_json::from_slice(&bytes).ok()
}

/// This launcher (`pid`) took `req` and acted on it.
pub fn answer(dir: &Path, pid: u32, req: Request) -> Result<()> {
    let bytes = serde_json::to_vec(&req).map_err(|e| Error::new(ErrorCode::Internal, e.to_string()))?;
    crate::util::write_atomic_exclusive(&dir.join(format!("{pid}.answer")), &bytes)
}

/// The answer of the launcher `pid`, if it gave one.
pub fn answered(dir: &Path, pid: u32) -> Option<Request> {
    serde_json::from_slice(&read_small(&dir.join(format!("{pid}.answer")))?.0).ok()
}

/// (0.2.0-dev.32.9) This launcher (`pid`) runs with its window hidden in the tray (`on`), or shows it again: `<pid>.tray`
/// is there or gone. Best effort: a launcher that cannot write it is asked as before.
pub fn mark_tray(dir: &Path, pid: u32, on: bool) -> Result<()> {
    let p = dir.join(format!("{pid}.tray"));
    if !on {
        return match std::fs::remove_file(&p) {
            Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(io_at(&p, "removing")(e)),
            _ => Ok(()),
        };
    }
    ensure_dir(dir)?;
    if in_tray(dir, pid) {
        return Ok(());
    }
    crate::util::write_atomic_exclusive(&p, b"tray")
}

/// Whether the launcher `pid` marked itself as in the tray ([`mark_tray`]): a small regular file, never a link.
fn in_tray(dir: &Path, pid: u32) -> bool {
    read_small(&dir.join(format!("{pid}.tray"))).is_some()
}

/// The pids `/proc/locks` lists for the FLOCK locks on inode `ino` (granted locks only; a waiter's "->" line is skipped).
/// The device column is not compared: on btrfs it is the file system's, not the subvolume's `st_dev`.
pub fn parse_proc_locks(text: &str, ino: u64) -> Vec<u32> {
    let mut out = Vec::new();
    for line in text.lines() {
        let mut f = line.split_whitespace();
        let Some(_) = f.next() else { continue };
        let Some(kind) = f.next() else { continue };
        if kind != "FLOCK" {
            continue;
        }
        let (Some(_), Some(_), Some(pid), Some(dev_ino)) = (f.next(), f.next(), f.next(), f.next()) else { continue };
        let Some(i) = dev_ino.rsplit(':').next().and_then(|i| i.parse::<u64>().ok()) else { continue };
        if i != ino {
            continue;
        }
        if let Ok(pid) = pid.parse::<u32>()
            && pid > 0
            && !out.contains(&pid)
        {
            out.push(pid);
        }
    }
    out
}

/// The processes (other than this one) that hold `lock` (the data folder's lock file, the very one this process
/// locked), confirmed through the kernel: `/proc/locks` names them and one of each one's open files is that file. Empty
/// where that cannot be known (not Linux).
pub fn lock_holders(lock: LockId) -> Vec<u32> {
    #[cfg(target_os = "linux")]
    {
        let Ok(text) = std::fs::read_to_string("/proc/locks") else { return Vec::new() };
        let me = std::process::id();
        parse_proc_locks(&text, lock.ino).into_iter().filter(|&pid| pid != me && holds_open(pid, lock)).collect()
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = lock;
        Vec::new()
    }
}

/// Linux: one of `pid`'s open files is the file `lock`.
#[cfg(target_os = "linux")]
fn holds_open(pid: u32, lock: LockId) -> bool {
    use std::os::unix::fs::MetadataExt;
    let Ok(fds) = std::fs::read_dir(format!("/proc/{pid}/fd")) else { return false };
    fds.flatten().any(|fd| std::fs::metadata(fd.path()).is_ok_and(|m| m.is_file() && m.dev() == lock.dev && m.ino() == lock.ino))
}

/// Linux: `pid` runs as this user (`/proc/<pid>` is owned by the process's user). False elsewhere.
pub fn same_user(pid: u32) -> bool {
    #[cfg(target_os = "linux")]
    {
        use std::os::unix::fs::MetadataExt;
        // SAFETY: getuid cannot fail.
        let me = unsafe { libc::getuid() };
        std::fs::metadata(format!("/proc/{pid}")).is_ok_and(|m| m.uid() == me)
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = pid;
        false
    }
}

/// The program file names of the Kiln Launcher (tauri.conf.json `mainBinaryName`; Windows adds `.exe`).
pub fn is_launcher_program(name: &str) -> bool {
    let name = name.strip_suffix(" (deleted)").unwrap_or(name);
    name == "kiln-launcher" || name.eq_ignore_ascii_case("kiln-launcher.exe")
}

/// Linux: `pid` runs the Kiln Launcher's program (`/proc/<pid>/exe`). False elsewhere.
pub fn is_kiln_launcher(pid: u32) -> bool {
    #[cfg(target_os = "linux")]
    {
        std::fs::read_link(format!("/proc/{pid}/exe")).ok()
            .and_then(|p| p.file_name().map(|n| n.to_string_lossy().to_string()))
            .is_some_and(|n| is_launcher_program(&n))
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = pid;
        false
    }
}

/// The launchers that hold the data folder (`lock`: the lock file this process holds; None: it holds none, so none can
/// be confirmed), other than this process, as the start's screen shows them (see the module docs). `peers`: the peers
/// folder.
pub fn holders(lock: Option<LockId>, peers: &Path) -> Vec<Holder> {
    let me = std::process::id();
    if cfg!(target_os = "linux") {
        let Some(lock) = lock else { return Vec::new() };
        return lock_holders(lock).into_iter().filter(|&pid| same_user(pid) && is_kiln_launcher(pid)).map(|pid| {
            let p = presence(peers, pid);
            Holder { pid, version: p.as_ref().map(|p| p.version.clone()), answers: p.is_some(), can_end: true, tray: p.is_some() && in_tray(peers, pid) }
        }).collect();
    }
    present(peers).into_iter().filter(|p| p.pid != me)
        .map(|p| Holder { tray: in_tray(peers, p.pid), pid: p.pid, version: Some(p.version), answers: true, can_end: false }).collect()
}

/// Whether `pid` still holds the data folder (Linux: the kernel's lock list; elsewhere: its presence is alive).
pub fn still_holds(lock: Option<LockId>, peers: &Path, pid: u32) -> bool {
    if cfg!(target_os = "linux") { lock.is_some_and(|l| lock_holders(l).contains(&pid)) } else { alive(peers, pid) }
}

/// Ends the launcher `pid` the platform's ordinary way (SIGTERM), only when the kernel confirms it holds `lock` (the
/// lock file this process holds), runs as this user and runs the Kiln Launcher's program. Linux only, and only with
/// pidfds (Linux 5.3 on): the process is pinned before those checks and the signal goes to the pinned process, so a pid
/// that ends and is given to another process after the checks is never signalled. Refused anywhere else.
pub fn terminate(lock: LockId, pid: u32) -> Result<()> {
    let refused = || Error::new(ErrorCode::Refused, format!("Process {pid} is not a Kiln Launcher that holds this data folder."));
    if pid == 0 || pid > i32::MAX as u32 || pid == std::process::id() {
        return Err(refused());
    }
    #[cfg(target_os = "linux")]
    {
        use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};
        // SAFETY: pidfd_open takes a pid and flags and returns a new file descriptor or -1.
        let fd = unsafe { libc::syscall(libc::SYS_pidfd_open, pid as libc::pid_t, 0 as libc::c_uint) };
        if fd < 0 {
            let e = std::io::Error::last_os_error();
            if e.raw_os_error() == Some(libc::ESRCH) {
                return Err(refused());
            }
            return Err(Error::new(ErrorCode::Unsupported, format!("Kiln cannot end another launcher on this system ({e}). Close it yourself.")));
        }
        // SAFETY: fd is a new descriptor that nothing else owns.
        let fd = unsafe { OwnedFd::from_raw_fd(fd as std::os::fd::RawFd) };
        // checked after the pin: if the pinned process still runs when signalled, these saw that very process
        if !lock_holders(lock).contains(&pid) || !same_user(pid) || !is_kiln_launcher(pid) {
            return Err(refused());
        }
        // SAFETY: pidfd_send_signal on a pidfd owned above, a plain SIGTERM without siginfo.
        let r = unsafe {
            libc::syscall(libc::SYS_pidfd_send_signal, fd.as_raw_fd(), libc::SIGTERM, std::ptr::null::<libc::siginfo_t>(), 0 as libc::c_uint)
        };
        if r == 0 {
            return Ok(());
        }
        let e = std::io::Error::last_os_error();
        if e.raw_os_error() == Some(libc::ESRCH) {
            // the pinned process ended meanwhile: nothing was signalled
            return Err(Error::new(ErrorCode::NotFound, "That launcher no longer holds the data folder."));
        }
        Err(Error::new(ErrorCode::Io, format!("Could not end process {pid}: {e}")))
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = (lock, refused);
        Err(Error::new(ErrorCode::Refused, "Ending another launcher is not supported here."))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); }
    }
    fn tmp(tag: &str) -> Tmp {
        let p = std::env::temp_dir().join(format!("kiln-peers-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p).unwrap();
        Tmp(p)
    }
    /// A peers folder as [`peers_dir`] names it (`<base>/kiln-launcher/<hash>`), made private as [`ensure_dir`] makes it.
    fn peers(t: &Tmp) -> PathBuf {
        let d = t.0.join("run").join("kiln-launcher").join("0123456789abcdef");
        #[cfg(unix)]
        {
            use std::os::unix::fs::DirBuilderExt;
            std::fs::DirBuilder::new().recursive(true).mode(0o700).create(&d).unwrap();
        }
        #[cfg(not(unix))]
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn proc_locks_lines_name_the_holders_of_one_inode() {
        let text = "\
1: POSIX  ADVISORY  WRITE 900 00:1f:777 0 EOF
2: FLOCK  ADVISORY  READ  4242 00:2a:5551212 0 EOF
2: -> FLOCK  ADVISORY  WRITE 5151 00:2a:5551212 0 EOF
3: FLOCK  ADVISORY  READ  4343 fd:01:5551212 0 EOF
4: FLOCK  ADVISORY  WRITE 6000 00:2a:12 0 EOF
5: FLOCK  ADVISORY  READ  4242 00:2a:5551212 0 EOF
6: OFDLCK ADVISORY  READ  -1 00:2a:5551212 0 EOF
garbage
";
        assert_eq!(parse_proc_locks(text, 5551212), [4242, 4343], "granted FLOCKs on the inode, once each, any device");
        assert!(parse_proc_locks(text, 1).is_empty());
        assert!(parse_proc_locks("", 5551212).is_empty());
    }

    #[test]
    fn only_the_launchers_program_names_count() {
        for ok in ["kiln-launcher", "kiln-launcher (deleted)", "kiln-launcher.exe", "Kiln-Launcher.EXE"] {
            assert!(is_launcher_program(ok), "{ok}");
        }
        for no in ["kiln", "kilnctl", "kiln-launcher-old", "bash", "Kiln Launcher", ""] {
            assert!(!is_launcher_program(no), "{no}");
        }
    }

    #[test]
    fn a_presence_lives_while_its_launcher_holds_it_and_goes_with_it() {
        let t = tmp("presence");
        let dir = peers(&t);
        let a = announce(&dir, 4242, "0.2.0-dev.32.7").unwrap();
        assert!(alive(&dir, 4242));
        let p = presence(&dir, 4242).unwrap();
        assert_eq!((p.pid, p.version.as_str()), (4242, "0.2.0-dev.32.7"));
        assert_eq!(present(&dir).len(), 1);
        assert!(announce(&dir, 4242, "x").is_err(), "one presence per pid");
        drop(a);
        assert!(!alive(&dir, 4242));
        assert!(present(&dir).is_empty());
        assert!(!dir.join("4242.json").exists());
    }

    #[test]
    fn a_presence_left_by_a_launcher_that_ended_is_ignored_and_removed() {
        let t = tmp("stale");
        let dir = peers(&t);
        std::fs::write(dir.join("77.json"), r#"{"format":1,"pid":77,"version":"0.2.0-dev.32.7","started":"x"}"#).unwrap();
        std::fs::write(dir.join("77.alive"), "").unwrap();
        std::fs::write(dir.join("78.json"), r#"{"format":1,"pid":78,"version":"0.2.0-dev.32.7","started":"x"}"#).unwrap();
        assert!(presence(&dir, 77).is_none());
        assert!(present(&dir).is_empty());
        assert!(!dir.join("77.json").exists(), "the unlocked presence is cleaned up");
    }

    #[test]
    fn a_launcher_in_the_tray_says_so_until_it_shows_its_window_or_ends() {
        let t = tmp("tray");
        let dir = peers(&t);
        let a = announce(&dir, 321, "0.2.0-dev.32.9").unwrap();
        assert!(!in_tray(&dir, 321));
        mark_tray(&dir, 321, true).unwrap();
        mark_tray(&dir, 321, true).unwrap();
        assert!(in_tray(&dir, 321), "hidden in the tray (twice is once)");
        mark_tray(&dir, 321, false).unwrap();
        mark_tray(&dir, 321, false).unwrap();
        assert!(!in_tray(&dir, 321), "its window is shown again");
        mark_tray(&dir, 321, true).unwrap();
        drop(a);
        assert!(!dir.join("321.tray").exists(), "the mark goes with the presence");
        // (review) a launcher that ended without its clean-up (a crash) left its mark: a new one with that pid is not in
        // the tray
        std::fs::write(dir.join("321.tray"), "tray").unwrap();
        let b = announce(&dir, 321, "0.2.0-dev.32.9").unwrap();
        assert!(!in_tray(&dir, 321), "a crashed launcher's mark is not the new one's");
        drop(b);
        // a link is no mark
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(dir.join("elsewhere"), dir.join("5.tray")).unwrap();
            std::fs::write(dir.join("elsewhere"), "tray").unwrap();
            assert!(!in_tray(&dir, 5));
        }
    }

    #[test]
    fn an_older_holder_without_the_tray_field_reads_as_not_in_the_tray() {
        let h: Holder = serde_json::from_str(r#"{"pid":7,"version":"0.2.0-dev.32.7","answers":true,"canEnd":false}"#).unwrap();
        assert!(!h.tray);
    }

    #[test]
    fn a_request_is_taken_once_and_answered() {
        let t = tmp("request");
        let dir = peers(&t);
        let a = announce(&dir, 99, "v").unwrap();
        assert!(take(&dir, 99).is_none());
        send(&dir, 99, Request::Show).unwrap();
        assert_eq!(take(&dir, 99), Some(Request::Show));
        assert!(take(&dir, 99).is_none(), "once");
        assert!(answered(&dir, 99).is_none());
        answer(&dir, 99, Request::Show).unwrap();
        assert_eq!(answered(&dir, 99), Some(Request::Show));
        send(&dir, 99, Request::Quit).unwrap();
        assert!(answered(&dir, 99).is_none(), "a new request clears the old answer");
        assert_eq!(take(&dir, 99), Some(Request::Quit));
        drop(a);
        assert!(!dir.join("99.request").exists() && !dir.join("99.answer").exists());
    }

    #[test]
    fn each_data_folder_has_its_own_peers_folder() {
        let t = tmp("dirs");
        let (a, b) = (t.0.join("a"), t.0.join("b"));
        std::fs::create_dir_all(&a).unwrap();
        std::fs::create_dir_all(&b).unwrap();
        let base = t.0.join("run");
        assert_ne!(peers_dir(&base, &a), peers_dir(&base, &b));
        assert_eq!(peers_dir(&base, &a), peers_dir(&base, &a.join(".")));
        assert!(peers_dir(&base, &a).starts_with(base.join("kiln-launcher")));
    }

    #[test]
    fn a_request_nobody_waits_for_any_more_is_never_acted_on() {
        let t = tmp("stale-request");
        let dir = peers(&t);
        send(&dir, 5, Request::Quit).unwrap();
        withdraw(&dir, 5);
        assert!(take(&dir, 5).is_none(), "withdrawn");
        send(&dir, 5, Request::Quit).unwrap();
        let old = std::time::SystemTime::now() - REQUEST_TTL - std::time::Duration::from_secs(5);
        std::fs::File::options().write(true).open(dir.join("5.request")).unwrap().set_modified(old).unwrap();
        assert!(take(&dir, 5).is_none(), "too old");
        assert!(!dir.join("5.request").exists(), "and gone");
        send(&dir, 5, Request::Show).unwrap();
        assert_eq!(take(&dir, 5), Some(Request::Show), "a fresh one is taken");
    }

    #[test]
    fn one_start_at_a_time_has_the_window_that_says_so() {
        let t = tmp("only-window");
        let dir = peers(&t);
        let first = only_window(&dir).unwrap();
        assert!(first.is_some() && only_window(&dir).unwrap().is_none());
        assert!(present(&dir).is_empty(), "its lock is no launcher");
        drop(first);
        assert!(only_window(&dir).unwrap().is_some());
    }

    #[test]
    fn a_show_request_brings_the_desktops_token_once() {
        let t = tmp("token");
        let dir = peers(&t);
        assert!(take_token(&dir, 5).is_none());
        send_token(&dir, 5, "kitty-1234-host-kiln launcher-2_TIME5678");
        send(&dir, 5, Request::Show).unwrap();
        assert_eq!(take(&dir, 5), Some(Request::Show));
        assert_eq!(take_token(&dir, 5).as_deref(), Some("kitty-1234-host-kiln launcher-2_TIME5678"));
        assert!(take_token(&dir, 5).is_none(), "once");
        for bad in ["", "a\nb", "a\0b", &"x".repeat(1025)] {
            send_token(&dir, 5, bad);
            assert!(!dir.join("5.activation").exists());
            std::fs::write(dir.join("5.activation"), bad).unwrap();
            assert!(take_token(&dir, 5).is_none(), "{bad:?}");
        }
        // one left by a launcher that had this pid is not the next one's
        send_token(&dir, 5, "old");
        let a = announce(&dir, 5, "0.2.0-dev.32.7").unwrap();
        assert!(take_token(&dir, 5).is_none());
        drop(a);
    }

    #[cfg(unix)]
    #[test]
    fn hostile_files_in_the_peers_folder_are_never_followed_or_waited_on() {
        let t = tmp("hostile");
        let dir = peers(&t);
        let target = t.0.join("target");
        std::fs::write(&target, r#""quit""#).unwrap();
        // a link: removed unread, its target untouched
        std::os::unix::fs::symlink(&target, dir.join("6.request")).unwrap();
        assert!(take(&dir, 6).is_none());
        assert!(!dir.join("6.request").exists() && target.exists());
        std::os::unix::fs::symlink(&target, dir.join("6.answer")).unwrap();
        assert!(answered(&dir, 6).is_none());
        // a pipe: never waited on
        let fifo = std::ffi::CString::new(dir.join("7.request").to_str().unwrap()).unwrap();
        // SAFETY: mkfifo on a NUL-terminated path.
        assert_eq!(unsafe { libc::mkfifo(fifo.as_ptr(), 0o600) }, 0);
        assert!(take(&dir, 7).is_none());
        // too big
        std::fs::write(dir.join("8.request"), vec![b' '; 8192]).unwrap();
        assert!(take(&dir, 8).is_none());
        // a presence with a version that is no version is not shown
        let a = announce(&dir, 9, "0.2.0-dev.32.7").unwrap();
        std::fs::write(dir.join("9.json"), r#"{"format":1,"pid":9,"version":"<b>x</b> /home/someone","started":"x"}"#).unwrap();
        assert!(presence(&dir, 9).is_none());
        drop(a);
    }

    #[cfg(unix)]
    #[test]
    fn a_peers_folder_others_can_write_into_is_not_used() {
        use std::os::unix::fs::PermissionsExt;
        let t = tmp("untrusted");
        let dir = peers(&t);
        let a = announce(&dir, 10, "0.2.0-dev.32.7").unwrap();
        assert!(trusted(&dir) && present(&dir).len() == 1);
        // the base (a shared temp folder another user made first, say) lets others in
        std::fs::set_permissions(t.0.join("run"), std::fs::Permissions::from_mode(0o777)).unwrap();
        assert!(!trusted(&dir));
        assert!(present(&dir).is_empty() && presence(&dir, 10).is_none());
        assert_eq!(send(&dir, 10, Request::Quit).unwrap_err().code, ErrorCode::Refused);
        assert!(announce(&dir, 11, "v").is_err());
        std::fs::set_permissions(t.0.join("run"), std::fs::Permissions::from_mode(0o700)).unwrap();
        // the folder itself a link
        let real = t.0.join("real");
        std::fs::create_dir(&real).unwrap();
        std::fs::set_permissions(&real, std::fs::Permissions::from_mode(0o700)).unwrap();
        let link = dir.parent().unwrap().join("fedcba9876543210");
        std::os::unix::fs::symlink(&real, &link).unwrap();
        assert!(!trusted(&link));
        assert!(announce(&link, 12, "v").is_err());
        drop(a);
    }

    /// The child holds the lock shared (another launcher); the parent finds it through the kernel, never by name.
    #[cfg(target_os = "linux")]
    #[test]
    #[ignore = "child process fixture, invoked by the lock-holder test"]
    fn lock_peer_fixture() {
        let root = PathBuf::from(std::env::var_os("KILN_TEST_PEER_ROOT").unwrap());
        let _lock = crate::data_folder::DataLock::shared(&root).unwrap().unwrap();
        std::fs::write(root.join("peer-ready"), std::process::id().to_string()).unwrap();
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
        while !root.join("peer-done").exists() {
            assert!(std::time::Instant::now() < deadline, "parent did not release the peer");
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn the_kernel_names_the_other_holder_of_the_data_folder_lock() {
        let t = tmp("holders");
        let root = t.0.join("data");
        std::fs::create_dir_all(&root).unwrap();
        let own = crate::data_folder::DataLock::shared(&root).unwrap().unwrap();
        let lock = own.id().unwrap();
        assert!(lock_holders(lock).is_empty(), "this process is never its own peer");
        let mut child = std::process::Command::new(std::env::current_exe().unwrap())
            .args(["--exact", "launcher_peers::tests::lock_peer_fixture", "--ignored"])
            .env("KILN_TEST_PEER_ROOT", &root).spawn().unwrap();
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
        while !root.join("peer-ready").exists() {
            assert!(std::time::Instant::now() < deadline, "peer never took its lock");
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        std::thread::sleep(std::time::Duration::from_millis(50));
        let pid: u32 = std::fs::read_to_string(root.join("peer-ready")).unwrap().trim().parse().unwrap();
        let found = lock_holders(lock);
        assert!(same_user(pid));
        // the test binary is no Kiln Launcher: listed as a holder, never offered to be ended
        let ended = terminate(lock, pid);
        let peers = t.0.join("peers");
        let shown = holders(Some(lock), &peers);
        // another file with the same path's name is not this data folder's lock
        let other = LockId::of(&std::fs::File::create(t.0.join("other.lock")).unwrap()).unwrap();
        let other_holders = lock_holders(other);
        std::fs::write(root.join("peer-done"), "done").unwrap();
        assert!(child.wait().unwrap().success());
        assert_eq!(found, [pid]);
        assert!(other_holders.is_empty(), "the holders of another file are no holders of this lock");
        assert!(!is_kiln_launcher(pid));
        assert!(shown.is_empty(), "a holder that is not the Kiln Launcher's program is not shown as one");
        assert_eq!(ended.unwrap_err().code, ErrorCode::Refused);
        assert!(lock_holders(lock).is_empty(), "the peer's lock went with it");
        for pid in [std::process::id(), 0, u32::MAX, pid] {
            assert_eq!(terminate(lock, pid).unwrap_err().code, ErrorCode::Refused, "{pid}");
        }
        drop(own);
    }
}
