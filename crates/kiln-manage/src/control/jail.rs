//! The file areas' jail (control-port.md section 6): one function for every area. A client names an area and a
//! relative path; [`check_rel`] applies the path rules, and [`Jail`] opens it one component at a time without
//! following links (`openat2` with `RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS`, else `O_NOFOLLOW` per component), so a
//! link swapped in between the check and the open is refused too. Writes go to a temporary file in the target folder,
//! are flushed, then renamed; the [`DiskGuard`] refuses a write that would leave less than 2 GiB plus the world's save
//! folder free on that volume. There are no other size limits (owner: no Kiln-side limits).

use crate::{Error, ErrorCode, Result};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::Arc;

/// Free space a write must leave, on top of the world's save folder.
pub const RESERVE_BYTES: u64 = 2 * 1024 * 1024 * 1024;
/// The longest relative path, and one component.
pub const MAX_PATH_BYTES: usize = 4096;
pub const MAX_COMPONENT_BYTES: usize = 255;
/// Temporary files start with a dot: the Docker image's syncs skip dot names.
pub const TMP_PREFIX: &str = ".kiln-tmp-";

/// Windows device names (the game reads these folders under Wine): refused as a whole name or before an extension.
const DEVICES: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6",
    "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7",
    "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
];

fn refuse(why: impl Into<String>) -> Error {
    Error::new(ErrorCode::InvalidArgument, why.into()).with_detail(serde_json::json!({"reason": "bad_path"}))
}

/// The path rules: relative, `/`-separated; no `..`, `.` or empty part, no absolute path, no `\`, NUL, `:` or other
/// characters Windows refuses, no control characters, no trailing dot or space; no Windows device names (`CON`,
/// `NUL.txt`, `COM1` ...) and no 8.3 short names (`MODS~1`). Answers the components.
pub fn check_rel(path: &str) -> Result<Vec<&str>> {
    if path.is_empty() {
        return Err(refuse("an empty path"));
    }
    if path.len() > MAX_PATH_BYTES {
        return Err(refuse("the path is too long"));
    }
    if path.starts_with('/') {
        return Err(refuse("an absolute path"));
    }
    let mut parts = Vec::new();
    for part in path.split('/') {
        check_component(part)?;
        parts.push(part);
    }
    Ok(parts)
}

/// One path component's rules (see [`check_rel`]).
pub fn check_component(part: &str) -> Result<()> {
    if part.is_empty() {
        return Err(refuse("an empty path part (// or a trailing /)"));
    }
    if part == "." || part == ".." {
        return Err(refuse("a . or .. path part"));
    }
    if part.len() > MAX_COMPONENT_BYTES {
        return Err(refuse("a path part is too long"));
    }
    if let Some(c) = part.chars().find(|c| matches!(c, '\\' | ':' | '\0' | '<' | '>' | '"' | '|' | '?' | '*') || c.is_control()) {
        return Err(refuse(format!("the character {c:?} is not allowed in a path")));
    }
    if part.ends_with('.') || part.ends_with(' ') {
        return Err(refuse("a path part ends with a dot or a space"));
    }
    let stem = part.split('.').next().unwrap_or(part).trim_end_matches(' ').to_uppercase();
    if DEVICES.contains(&stem.as_str()) {
        return Err(refuse(format!("{part:?} is a Windows device name")));
    }
    let b = part.as_bytes();
    if b.windows(2).any(|w| w[0] == b'~' && w[1].is_ascii_digit()) {
        return Err(refuse(format!("{part:?} looks like an 8.3 short name")));
    }
    Ok(())
}

/// Free bytes on the volume of an open folder.
pub type StatFn = dyn Fn(&std::fs::File) -> std::io::Result<u64> + Send + Sync;

/// The disk guard: a write of `n` bytes needs `n + 2 GiB + the save folder` free on the target's volume.
#[derive(Clone)]
pub struct DiskGuard {
    /// Bytes to keep free beyond the write: 2 GiB plus the world's save folder.
    pub reserve: u64,
    stat: Arc<StatFn>,
}

impl std::fmt::Debug for DiskGuard {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("DiskGuard").field("reserve", &self.reserve).finish()
    }
}

impl DiskGuard {
    /// The real guard: `statvfs` of the target folder (blocks free to unprivileged users).
    pub fn new(save_folder_bytes: u64) -> DiskGuard {
        DiskGuard { reserve: RESERVE_BYTES.saturating_add(save_folder_bytes), stat: Arc::new(free_bytes) }
    }

    /// A guard with an injected `statvfs` (tests).
    pub fn with_stat(reserve: u64, stat: Arc<StatFn>) -> DiskGuard {
        DiskGuard { reserve, stat }
    }

    /// `Ok` when `incoming` bytes fit; else `disk_full` with `{need, free}`.
    pub fn check(&self, dir: &std::fs::File, incoming: u64) -> Result<()> {
        let free = (self.stat)(dir).map_err(|e| Error::new(ErrorCode::Io, format!("reading the free space: {e}")))?;
        let need = incoming.saturating_add(self.reserve);
        if free < need {
            return Err(disk_full(need, free));
        }
        Ok(())
    }
}

/// The `disk_full` refusal (HTTP 507), with what is needed and what is free.
pub fn disk_full(need: u64, free: u64) -> Error {
    Error::new(ErrorCode::Refused, format!("not enough free disk space: {need} bytes needed, {free} free"))
        .with_detail(serde_json::json!({"reason": "disk_full", "need": need, "free": free}))
}

/// `Some((need, free))` when `e` is the guard's refusal.
pub fn as_disk_full(e: &Error) -> Option<(u64, u64)> {
    let d = e.detail.as_ref()?;
    (d.get("reason")?.as_str()? == "disk_full").then(|| (d["need"].as_u64().unwrap_or(0), d["free"].as_u64().unwrap_or(0)))
}

#[cfg(unix)]
fn free_bytes(dir: &std::fs::File) -> std::io::Result<u64> {
    use std::os::fd::AsRawFd;
    // SAFETY: fstatvfs fills the struct; the fd is open for the call.
    let mut st: libc::statvfs = unsafe { std::mem::zeroed() };
    if unsafe { libc::fstatvfs(dir.as_raw_fd(), &mut st) } != 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok((st.f_bavail as u64).saturating_mul(st.f_frsize as u64))
}

#[cfg(not(unix))]
fn free_bytes(_dir: &std::fs::File) -> std::io::Result<u64> {
    // the Windows daemon is later (control-port.md section 9); nothing calls this there yet
    Ok(u64::MAX)
}

/// Opens a folder as a handle (for the disk guard's `statvfs`, and the jail). Windows needs
/// `FILE_FLAG_BACKUP_SEMANTICS` to open a folder at all.
pub fn open_dir_handle(path: &Path) -> std::io::Result<std::fs::File> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_FLAG_BACKUP_SEMANTICS: u32 = 0x0200_0000;
        std::fs::OpenOptions::new().read(true).custom_flags(FILE_FLAG_BACKUP_SEMANTICS).open(path)
    }
    #[cfg(not(windows))]
    {
        std::fs::File::open(path)
    }
}

/// The size of a folder's files, without following links (the save folder for the guard's reserve).
pub fn folder_bytes(root: &Path) -> u64 {
    let mut total = 0u64;
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(rd) = std::fs::read_dir(&dir) else { continue };
        for e in rd.flatten() {
            let Ok(md) = e.path().symlink_metadata() else { continue };
            if md.is_dir() {
                stack.push(e.path());
            } else if md.is_file() {
                total = total.saturating_add(md.len());
            }
        }
    }
    total
}

/// What a write did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Written {
    pub bytes: u64,
    pub sha256: String,
}

/// One area's root, opened once. Every open below it is relative to that folder and never follows a link.
pub struct Jail {
    root: PathBuf,
    /// What errors call the root (`logs/game`): clients see `<name>/<rel>`, never the host's path.
    name: String,
    dir: std::fs::File,
    /// Tests: skip `openat2` and walk per component.
    #[cfg(unix)]
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    force_walk: bool,
}

impl Jail {
    /// Opens the area's root (the host's own path: links up to it are the host's business).
    pub fn open(root: &Path) -> Result<Jail> {
        let dir = open_root(root).map_err(|e| io_err(&root.display().to_string(), e))?;
        Ok(Jail {
            root: root.to_path_buf(),
            name: String::new(),
            dir,
            #[cfg(unix)]
            force_walk: false,
        })
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    /// Names the area in errors (`logs/game`), instead of nothing: error messages carry `<name>/<rel>` and never the
    /// host's path.
    pub fn named(mut self, name: &str) -> Jail {
        self.name = name.to_string();
        self
    }

    /// Tests: the `O_NOFOLLOW` walk instead of `openat2`.
    #[cfg(all(test, unix))]
    pub(crate) fn walk_only(mut self) -> Jail {
        self.force_walk = true;
        self
    }

    /// Opens a regular file for reading. A link anywhere in the path, a folder or a device is refused.
    pub fn open_file(&self, rel: &str) -> Result<std::fs::File> {
        let parts = check_rel(rel)?;
        let f = self.open_parts(&parts, Open::ReadFile, &|_| {}).map_err(|e| self.io_err(rel, e))?;
        let md = f.metadata().map_err(|e| self.io_err(rel, e))?;
        if !md.is_file() {
            return Err(Error::new(ErrorCode::InvalidArgument, format!("{rel}: not a file")).with_detail(serde_json::json!({"reason": "not_a_file"})));
        }
        Ok(f)
    }

    /// Opens a folder below the root (`""`: the root itself).
    pub fn open_dir(&self, rel: &str) -> Result<std::fs::File> {
        if rel.is_empty() {
            return self.dir.try_clone().map_err(|e| self.io_err(rel, e));
        }
        let parts = check_rel(rel)?;
        self.open_parts(&parts, Open::Dir, &|_| {}).map_err(|e| self.io_err(rel, e))
    }

    #[cfg(all(test, unix))]
    pub(crate) fn open_file_hooked(&self, rel: &str, between: &dyn Fn(usize)) -> Result<std::fs::File> {
        let parts = check_rel(rel)?;
        self.open_parts(&parts, Open::ReadFile, between).map_err(|e| self.io_err(rel, e))
    }

    /// Writes `rel` from `src` (`size` bytes): the guard first, then a temporary file in the target folder (created
    /// exclusively, never through a link), flushed, renamed over the target. Missing folders are made when `mkdirs`.
    /// The temporary file is removed when anything fails; the target is then unchanged.
    pub fn write(&self, rel: &str, src: &mut dyn Read, size: u64, guard: &DiskGuard, mkdirs: bool) -> Result<Written> {
        let parts = check_rel(rel)?;
        // the jail's writes need the Unix walk (no link followed, no race): elsewhere nothing is touched, folders
        // included
        #[cfg(not(unix))]
        {
            let _ = (parts, src, size, guard, mkdirs);
            return Err(Error::new(ErrorCode::Unsupported, format!("{rel}: the control port's writes are Unix-only in 0.2.0-dev.33.2")));
        }
        #[cfg(unix)]
        self.write_parts(rel, &parts, src, size, guard, mkdirs)
    }

    #[cfg(unix)]
    fn write_parts(&self, rel: &str, parts: &[&str], src: &mut dyn Read, size: u64, guard: &DiskGuard, mkdirs: bool) -> Result<Written> {
        let (name, dirs) = parts.split_last().expect("check_rel answers at least one part");
        let dir = if dirs.is_empty() {
            self.dir.try_clone().map_err(|e| self.io_err(rel, e))?
        } else if mkdirs {
            self.make_dirs(dirs).map_err(|e| self.io_err(rel, e))?
        } else {
            self.open_parts(dirs, Open::Dir, &|_| {}).map_err(|e| self.io_err(rel, e))?
        };
        guard.check(&dir, size)?;
        write_in(&dir, name, src).map_err(|e| self.io_err(rel, e))
    }

    fn io_err(&self, rel: &str, e: std::io::Error) -> Error {
        if self.name.is_empty() { io_err(rel, e) } else { io_err(&format!("{}/{rel}", self.name), e) }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Open {
    ReadFile,
    Dir,
}

/// An I/O error as clients see it: `path` is the area's name and the relative path (never the host's path), and
/// the OS error is said in words.
fn io_err(path: &str, e: std::io::Error) -> Error {
    #[cfg(unix)]
    if matches!(e.raw_os_error(), Some(libc::ELOOP) | Some(libc::EXDEV)) {
        return Error::new(ErrorCode::Permission, format!("{path}: a link in the path is not followed"))
            .with_detail(serde_json::json!({"reason": "link"}));
    }
    match e.kind() {
        std::io::ErrorKind::NotFound => Error::not_found(format!("{path}: not found")),
        std::io::ErrorKind::PermissionDenied => Error::new(ErrorCode::Permission, format!("{path}: permission denied")),
        _ => {
            #[cfg(unix)]
            if e.raw_os_error() == Some(libc::ENOTDIR) {
                return Error::new(ErrorCode::Permission, format!("{path}: a path part is not a folder (or is a link)"))
                    .with_detail(serde_json::json!({"reason": "link"}));
            }
            #[cfg(unix)]
            if e.raw_os_error() == Some(libc::ENXIO) {
                return Error::new(ErrorCode::InvalidArgument, format!("{path}: not a file")).with_detail(serde_json::json!({"reason": "not_a_file"}));
            }
            Error::new(ErrorCode::Io, format!("{path}: {}", e.kind()))
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Unix: openat2, else O_NOFOLLOW per component

#[cfg(unix)]
fn open_root(root: &Path) -> std::io::Result<std::fs::File> {
    use std::os::unix::fs::OpenOptionsExt;
    std::fs::OpenOptions::new().read(true).custom_flags(libc::O_DIRECTORY | libc::O_CLOEXEC).open(root)
}

#[cfg(unix)]
fn cstr(s: &str) -> std::io::Result<std::ffi::CString> {
    std::ffi::CString::new(s).map_err(|_| std::io::Error::from_raw_os_error(libc::EINVAL))
}

#[cfg(unix)]
fn fd_file(fd: libc::c_int) -> std::io::Result<std::fs::File> {
    use std::os::fd::FromRawFd;
    if fd < 0 {
        return Err(std::io::Error::last_os_error());
    }
    // SAFETY: a fresh fd we own.
    Ok(unsafe { std::fs::File::from_raw_fd(fd) })
}

#[cfg(unix)]
fn openat(dir: &std::fs::File, name: &str, flags: libc::c_int, mode: libc::mode_t) -> std::io::Result<std::fs::File> {
    use std::os::fd::AsRawFd;
    let c = cstr(name)?;
    // SAFETY: valid fd and C string.
    fd_file(unsafe { libc::openat(dir.as_raw_fd(), c.as_ptr(), flags | libc::O_NOFOLLOW | libc::O_CLOEXEC, mode as libc::c_uint) })
}

#[cfg(target_os = "linux")]
fn openat2(dir: &std::fs::File, rel: &str, flags: libc::c_int) -> std::io::Result<std::fs::File> {
    use std::os::fd::AsRawFd;
    let c = cstr(rel)?;
    // SAFETY: open_how is plain data; zeroed then filled.
    let mut how: libc::open_how = unsafe { std::mem::zeroed() };
    how.flags = (flags | libc::O_NOFOLLOW | libc::O_CLOEXEC) as u64;
    how.resolve = libc::RESOLVE_BENEATH | libc::RESOLVE_NO_SYMLINKS | libc::RESOLVE_NO_MAGICLINKS;
    // SAFETY: the syscall reads `how` (size given) and the path.
    let fd = unsafe { libc::syscall(libc::SYS_openat2, dir.as_raw_fd(), c.as_ptr(), &how as *const libc::open_how, std::mem::size_of::<libc::open_how>()) };
    fd_file(fd as libc::c_int)
}

#[cfg(unix)]
impl Jail {
    fn open_parts(&self, parts: &[&str], kind: Open, between: &dyn Fn(usize)) -> std::io::Result<std::fs::File> {
        let flags = match kind {
            // O_NONBLOCK: a FIFO (or a device) in an area must not hang the open; regular files ignore it, and
            // `open_file` refuses anything else after the open
            Open::ReadFile => libc::O_RDONLY | libc::O_NONBLOCK,
            Open::Dir => libc::O_RDONLY | libc::O_DIRECTORY,
        };
        #[cfg(target_os = "linux")]
        if !self.force_walk {
            match openat2(&self.dir, &parts.join("/"), flags) {
                Ok(f) => return Ok(f),
                // no openat2 (old kernel), or a seccomp filter that refuses it (older container runtimes): walk
                Err(e) if matches!(e.raw_os_error(), Some(libc::ENOSYS) | Some(libc::EPERM)) => {}
                Err(e) => return Err(e),
            }
        }
        let mut cur = self.dir.try_clone()?;
        for (i, part) in parts.iter().enumerate() {
            let last = i + 1 == parts.len();
            let f = if last { flags } else { libc::O_RDONLY | libc::O_DIRECTORY };
            cur = openat(&cur, part, f, 0)?;
            if !last {
                between(i);
            }
        }
        Ok(cur)
    }

    /// Opens (making missing ones) each folder in turn, never through a link.
    fn make_dirs(&self, parts: &[&str]) -> std::io::Result<std::fs::File> {
        use std::os::fd::AsRawFd;
        let mut cur = self.dir.try_clone()?;
        for part in parts {
            let c = cstr(part)?;
            // SAFETY: valid fd and C string.
            let r = unsafe { libc::mkdirat(cur.as_raw_fd(), c.as_ptr(), 0o755) };
            if r != 0 {
                let e = std::io::Error::last_os_error();
                if e.raw_os_error() != Some(libc::EEXIST) {
                    return Err(e);
                }
            }
            cur = openat(&cur, part, libc::O_RDONLY | libc::O_DIRECTORY, 0)?;
        }
        Ok(cur)
    }
}

/// Writes `name` in `dir` through `.kiln-tmp-<hex>` (exclusive, no link followed), then renames it over `name`.
#[cfg(unix)]
fn write_in(dir: &std::fs::File, name: &str, src: &mut dyn Read) -> std::io::Result<Written> {
    use sha2::Digest;
    use std::io::Write;
    use std::os::fd::AsRawFd;
    let (tmp, mut f) = loop {
        let mut r = [0u8; 8];
        getrandom::fill(&mut r).map_err(|e| std::io::Error::other(e.to_string()))?;
        let tmp = format!("{TMP_PREFIX}{}", crate::hash::hex(&r));
        match openat(dir, &tmp, libc::O_WRONLY | libc::O_CREAT | libc::O_EXCL, 0o644) {
            Ok(f) => break (tmp, f),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(e),
        }
    };
    let ctmp = cstr(&tmp)?;
    let unlink = || {
        // SAFETY: valid fd and C string.
        unsafe { libc::unlinkat(dir.as_raw_fd(), ctmp.as_ptr(), 0) };
    };
    let written = (|| {
        let mut hasher = sha2::Sha256::new();
        let mut buf = vec![0u8; 256 * 1024];
        let mut bytes = 0u64;
        loop {
            let n = match src.read(&mut buf) {
                Ok(0) => break,
                Ok(n) => n,
                Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                Err(e) => return Err(e),
            };
            hasher.update(&buf[..n]);
            f.write_all(&buf[..n])?;
            bytes += n as u64;
        }
        f.sync_all()?;
        let cname = cstr(name)?;
        // SAFETY: valid fds and C strings. renameat replaces a link at `name` itself, never its target.
        if unsafe { libc::renameat(dir.as_raw_fd(), ctmp.as_ptr(), dir.as_raw_fd(), cname.as_ptr()) } != 0 {
            return Err(std::io::Error::last_os_error());
        }
        let _ = dir.sync_all();
        Ok(Written { bytes, sha256: crate::hash::hex(&hasher.finalize()) })
    })();
    if written.is_err() {
        unlink();
    }
    written
}

// ---------------------------------------------------------------------------------------------------------------
// Elsewhere (the Windows daemon is later, control-port.md section 9): the same rules with a link check per component,
// for reads only. Not free of races; nothing ships it yet. [`Jail::write`] refuses before touching anything.

#[cfg(not(unix))]
fn open_root(root: &Path) -> std::io::Result<std::fs::File> {
    if !root.is_dir() {
        return Err(std::io::Error::new(std::io::ErrorKind::NotFound, "not a folder"));
    }
    open_dir_handle(root)
}

#[cfg(not(unix))]
impl Jail {
    fn walk(&self, parts: &[&str]) -> std::io::Result<PathBuf> {
        let mut p = self.root.clone();
        for part in parts {
            p.push(part);
            if let Ok(md) = p.symlink_metadata() {
                if md.file_type().is_symlink() {
                    return Err(std::io::Error::new(std::io::ErrorKind::PermissionDenied, "a link in the path"));
                }
            }
        }
        Ok(p)
    }

    fn open_parts(&self, parts: &[&str], kind: Open, between: &dyn Fn(usize)) -> std::io::Result<std::fs::File> {
        let _ = between;
        let p = self.walk(parts)?;
        if kind == Open::Dir && !p.is_dir() {
            return Err(std::io::Error::new(std::io::ErrorKind::NotFound, "not a folder"));
        }
        if p.is_dir() { open_dir_handle(&p) } else { std::fs::File::open(p) }
    }
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use std::os::unix::fs::symlink;

    fn tmp(tag: &str) -> PathBuf {
        let mut r = [0u8; 4];
        getrandom::fill(&mut r).unwrap();
        let d = std::env::temp_dir().join(format!("km-jail-{tag}-{}-{}", std::process::id(), crate::hash::hex(&r)));
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    fn roomy() -> DiskGuard {
        DiskGuard::with_stat(0, Arc::new(|_: &std::fs::File| Ok(u64::MAX)))
    }

    #[test]
    fn path_rules_fuzz() {
        let bad = [
            "", "/", "/etc/passwd", "..", "../x", "a/../b", "a/..", "./a", "a/./b", "a//b", "a/", "a\\b", "..\\x",
            "a\0b", "C:", "c:/x", "a:b", "CON", "con", "Con.txt", "NUL.txt", "nul.tar.gz", "NUL ", "aux", "COM1",
            "com9.log", "LPT1", "lpt3.x", "CONIN$", "MODS~1", "mods~1", "PROGRA~2.TXT", "a/b~9/c", "trail.", "trail ",
            "a/b./c", "x<y", "x>y", "x|y", "x?y", "x*y", "x\"y", "tab\there", "nl\nx", "del\u{7f}",
        ];
        for p in bad {
            let e = check_rel(p).expect_err(p);
            assert_eq!(e.code, ErrorCode::InvalidArgument, "{p:?}");
        }
        let long = "a/".repeat(2100) + "b";
        assert!(check_rel(&long).is_err());
        assert!(check_rel(&"x".repeat(256)).is_err());
        let good = [
            "a", "a/b/c.txt", ".kiln-removed/x", "Mods/My Mod/mod.json", "console.log", "connect", "CONFIG.json",
            "nullable", "com10", "lpt", "tilde~x", "dé/ü.txt", "a.b.c",
        ];
        for p in good {
            assert!(check_rel(p).is_ok(), "{p:?}");
        }
        // a byte fuzz: nothing that passes may contain the forbidden pieces
        let mut seed = 0x1234_5678_9abc_def0u64;
        let alphabet: Vec<char> = "ab./\\:\0~1CONUL ".chars().collect();
        for _ in 0..20000 {
            let len = (seed % 12) as usize;
            let mut s = String::new();
            for _ in 0..len {
                seed ^= seed << 13;
                seed ^= seed >> 7;
                seed ^= seed << 17;
                s.push(alphabet[(seed % alphabet.len() as u64) as usize]);
            }
            if let Ok(parts) = check_rel(&s) {
                assert!(!s.starts_with('/') && !s.contains('\\') && !s.contains(':') && !s.contains('\0'), "{s:?}");
                for p in parts {
                    assert!(!p.is_empty() && p != "." && p != "..", "{s:?}");
                }
            }
        }
    }

    #[test]
    fn reads_and_links_at_each_component() {
        let d = tmp("links");
        let root = d.join("area");
        let outside = d.join("outside");
        std::fs::create_dir_all(root.join("a/b")).unwrap();
        std::fs::create_dir_all(&outside).unwrap();
        std::fs::write(root.join("a/b/f.txt"), b"inside").unwrap();
        std::fs::create_dir_all(outside.join("b")).unwrap();
        std::fs::write(outside.join("b/f.txt"), b"outside").unwrap();
        std::fs::write(outside.join("f.txt"), b"outside").unwrap();
        for walk in [false, true] {
            let mk = || if walk { Jail::open(&root).unwrap().walk_only() } else { Jail::open(&root).unwrap() };
            let j = mk();
            let mut s = String::new();
            j.open_file("a/b/f.txt").unwrap().read_to_string(&mut s).unwrap();
            assert_eq!(s, "inside");
            assert_eq!(j.open_file("a/b/none").unwrap_err().code, ErrorCode::NotFound);
            assert_eq!(j.open_file("a/b").unwrap_err().code, ErrorCode::InvalidArgument, "a folder is not a file");
            // a link as the first, middle and last component
            let l1 = root.join("l1");
            symlink(&outside, &l1).unwrap();
            let e = j.open_file("l1/b/f.txt").unwrap_err();
            assert_eq!(e.code, ErrorCode::Permission, "walk={walk}: {e:?}");
            std::fs::remove_file(&l1).unwrap();
            let l2 = root.join("a/l2");
            symlink(outside.join("b"), &l2).unwrap();
            assert_eq!(j.open_file("a/l2/f.txt").unwrap_err().code, ErrorCode::Permission, "walk={walk}");
            std::fs::remove_file(&l2).unwrap();
            let l3 = root.join("a/b/l3.txt");
            symlink(outside.join("f.txt"), &l3).unwrap();
            assert_eq!(j.open_file("a/b/l3.txt").unwrap_err().code, ErrorCode::Permission, "walk={walk}");
            // a link to a file inside the area is refused too: no links at all
            std::fs::remove_file(&l3).unwrap();
            symlink(root.join("a/b/f.txt"), &l3).unwrap();
            assert_eq!(j.open_file("a/b/l3.txt").unwrap_err().code, ErrorCode::Permission, "walk={walk}");
            std::fs::remove_file(&l3).unwrap();
        }
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn link_swapped_in_after_the_check() {
        let d = tmp("swap");
        let root = d.join("area");
        let outside = d.join("outside");
        std::fs::create_dir_all(root.join("a/b")).unwrap();
        std::fs::write(root.join("a/b/f.txt"), b"inside").unwrap();
        std::fs::create_dir_all(outside.join("b")).unwrap();
        std::fs::write(outside.join("b/f.txt"), b"outside").unwrap();
        // checked, then swapped, then opened: openat2 and the walk both refuse
        for walk in [false, true] {
            let j = if walk { Jail::open(&root).unwrap().walk_only() } else { Jail::open(&root).unwrap() };
            check_rel("a/b/f.txt").unwrap();
            std::fs::rename(root.join("a/b"), root.join("a/b.real")).unwrap();
            symlink(outside.join("b"), root.join("a/b")).unwrap();
            assert_eq!(j.open_file("a/b/f.txt").unwrap_err().code, ErrorCode::Permission, "walk={walk}");
            std::fs::remove_file(root.join("a/b")).unwrap();
            std::fs::rename(root.join("a/b.real"), root.join("a/b")).unwrap();
        }
        // swapped between two components of the walk itself: `a` is open, then `b` becomes a link
        let j = Jail::open(&root).unwrap().walk_only();
        let r = j.open_file_hooked("a/b/f.txt", &|i| {
            if i == 0 {
                std::fs::rename(root.join("a/b"), root.join("a/b.real")).unwrap();
                symlink(outside.join("b"), root.join("a/b")).unwrap();
            }
        });
        assert_eq!(r.unwrap_err().code, ErrorCode::Permission);
        let _ = std::fs::remove_dir_all(&d);
    }

    /// A FIFO in an area does not hang the open (it would block a runtime thread for good), and errors name the area
    /// and the relative path, never the host's path.
    #[test]
    fn fifos_do_not_hang_and_errors_name_no_host_path() {
        let d = tmp("fifo");
        let root = d.join("area");
        std::fs::create_dir_all(&root).unwrap();
        let c = std::ffi::CString::new(root.join("pipe.log").to_str().unwrap()).unwrap();
        // SAFETY: a valid path.
        assert_eq!(unsafe { libc::mkfifo(c.as_ptr(), 0o600) }, 0);
        for walk in [false, true] {
            let (tx, rx) = std::sync::mpsc::channel();
            let root2 = root.clone();
            std::thread::spawn(move || {
                let j = if walk { Jail::open(&root2).unwrap().walk_only() } else { Jail::open(&root2).unwrap() };
                let _ = tx.send(j.named("logs/game").open_file("pipe.log").map(|_| ()).map_err(|e| e.code));
            });
            let r = rx.recv_timeout(std::time::Duration::from_secs(5)).expect("the open of a FIFO came back");
            assert_eq!(r, Err(ErrorCode::InvalidArgument), "walk={walk}");
        }
        let j = Jail::open(&root).unwrap().named("logs/game");
        let e = j.open_file("none.log").unwrap_err();
        assert_eq!(e.message, "logs/game/none.log: not found");
        let root_s = root.display().to_string();
        for e in [e, j.open_file("pipe.log").unwrap_err(), Jail::open(&root).unwrap().open_file("x/y").unwrap_err()] {
            assert!(!e.message.contains(&root_s), "{}", e.message);
        }
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn writes_go_through_a_temporary_name() {
        let d = tmp("write");
        let root = d.join("area");
        std::fs::create_dir_all(&root).unwrap();
        let j = Jail::open(&root).unwrap();
        // the temporary file exists while the data streams in, under a dot name, and the target does not
        struct Spy<'a> {
            dir: &'a Path,
            left: usize,
            seen: std::cell::Cell<bool>,
        }
        impl Read for Spy<'_> {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                let names: Vec<String> = std::fs::read_dir(self.dir).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
                if names.iter().any(|n| n.starts_with(TMP_PREFIX)) && !names.iter().any(|n| n == "new.bin") {
                    self.seen.set(true);
                }
                let n = self.left.min(buf.len()).min(3);
                buf[..n].fill(b'x');
                self.left -= n;
                Ok(n)
            }
        }
        let mut spy = Spy { dir: &root.join("sub"), left: 10, seen: std::cell::Cell::new(false) };
        std::fs::create_dir_all(root.join("sub")).unwrap();
        let w = j.write("sub/new.bin", &mut spy, 10, &roomy(), false).unwrap();
        assert!(spy.seen.get(), "a temporary file came first");
        assert_eq!(w.bytes, 10);
        assert_eq!(w.sha256, crate::hash::sha256_hex(b"xxxxxxxxxx"));
        assert_eq!(std::fs::read(root.join("sub/new.bin")).unwrap(), b"xxxxxxxxxx");
        let left: Vec<_> = std::fs::read_dir(root.join("sub")).unwrap().map(|e| e.unwrap().file_name()).collect();
        assert_eq!(left.len(), 1, "no temporary file left: {left:?}");
        // missing folders are made only when asked, never through a link
        assert_eq!(j.write("deep/er/f", &mut &b"1"[..], 1, &roomy(), false).unwrap_err().code, ErrorCode::NotFound);
        j.write("deep/er/f", &mut &b"1"[..], 1, &roomy(), true).unwrap();
        let outside = d.join("outside");
        std::fs::create_dir_all(&outside).unwrap();
        symlink(&outside, root.join("ln")).unwrap();
        assert_eq!(j.write("ln/f", &mut &b"1"[..], 1, &roomy(), true).unwrap_err().code, ErrorCode::Permission);
        assert!(std::fs::read_dir(&outside).unwrap().next().is_none(), "nothing written outside");
        // a link at the target is replaced by the file, its target untouched
        std::fs::write(outside.join("victim"), b"keep").unwrap();
        symlink(outside.join("victim"), root.join("target")).unwrap();
        j.write("target", &mut &b"new"[..], 3, &roomy(), false).unwrap();
        assert_eq!(std::fs::read(outside.join("victim")).unwrap(), b"keep");
        assert_eq!(std::fs::read(root.join("target")).unwrap(), b"new");
        assert!(!root.join("target").symlink_metadata().unwrap().file_type().is_symlink());
        // a failing source leaves the old file and no temporary file
        struct Broken;
        impl Read for Broken {
            fn read(&mut self, _: &mut [u8]) -> std::io::Result<usize> {
                Err(std::io::Error::other("cut off"))
            }
        }
        assert!(j.write("target", &mut Broken, 5, &roomy(), false).is_err());
        assert_eq!(std::fs::read(root.join("target")).unwrap(), b"new");
        assert!(!std::fs::read_dir(&root).unwrap().any(|e| e.unwrap().file_name().to_string_lossy().starts_with(TMP_PREFIX)));
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn disk_guard_with_injected_statvfs() {
        let d = tmp("guard");
        let j = Jail::open(&d).unwrap();
        let guard = DiskGuard::with_stat(RESERVE_BYTES + 1000, Arc::new(|_: &std::fs::File| Ok(RESERVE_BYTES + 1500)));
        j.write("ok", &mut &b"x"[..], 500, &guard, false).unwrap();
        let e = j.write("too-big", &mut &b"x"[..], 501, &guard, false).unwrap_err();
        assert_eq!(as_disk_full(&e), Some((RESERVE_BYTES + 1501, RESERVE_BYTES + 1500)));
        assert!(!d.join("too-big").exists(), "nothing written");
        let failing = DiskGuard::with_stat(0, Arc::new(|_: &std::fs::File| Err(std::io::Error::other("no statvfs"))));
        assert_eq!(j.write("x", &mut &b"x"[..], 1, &failing, false).unwrap_err().code, ErrorCode::Io);
        // the real statvfs answers something for a real folder
        assert!(free_bytes(&std::fs::File::open(&d).unwrap()).unwrap() > 0);
        assert_eq!(DiskGuard::new(10).reserve, RESERVE_BYTES + 10);
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn folder_bytes_skips_links() {
        let d = tmp("bytes");
        std::fs::create_dir_all(d.join("w/x")).unwrap();
        std::fs::write(d.join("w/a"), [0u8; 10]).unwrap();
        std::fs::write(d.join("w/x/b"), [0u8; 5]).unwrap();
        symlink(d.join("w/a"), d.join("w/link")).unwrap();
        assert_eq!(folder_bytes(&d.join("w")), 15);
        let _ = std::fs::remove_dir_all(&d);
    }
}
