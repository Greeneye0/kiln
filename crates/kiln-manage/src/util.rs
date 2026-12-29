//! Small helpers shared by kilnctl and the launcher (moved from runner/kilnctl/src/util.rs): paths, UTC time
//! formatting without a time crate, human-readable sizes, external commands, atomic writes.

use crate::{Error, ErrorCode, Result};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub fn home() -> PathBuf {
    let var = if cfg!(windows) { "USERPROFILE" } else { "HOME" };
    std::env::var_os(var).map(PathBuf::from).unwrap_or_else(|| PathBuf::from("/"))
}

/// Expands a leading `~` or `~/`.
pub fn expand(s: &str, home: &Path) -> PathBuf {
    if s == "~" {
        home.to_path_buf()
    } else if let Some(rest) = s.strip_prefix("~/") {
        home.join(rest)
    } else {
        PathBuf::from(s)
    }
}

/// Lexical clean-up: drops `.` components and trailing slashes (no symlink resolution).
pub fn clean(p: &Path) -> PathBuf {
    p.components().collect()
}

/// `<path><suffix>` (`/srv/x` + `.pfx` = `/srv/x.pfx`).
pub fn with_suffix(p: &Path, suffix: &str) -> PathBuf {
    let mut s = p.as_os_str().to_owned();
    s.push(suffix);
    PathBuf::from(s)
}

/// How many names a file has (hard links), from its open handle.
#[cfg(unix)]
pub(crate) fn link_count(_: &std::fs::File, m: &std::fs::Metadata) -> Option<u64> {
    use std::os::unix::fs::MetadataExt;
    Some(m.nlink())
}

#[cfg(windows)]
pub(crate) fn link_count(f: &std::fs::File, _: &std::fs::Metadata) -> Option<u64> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle};
    // SAFETY: a valid open handle and a zeroed out-struct of the right type.
    unsafe {
        let mut info: BY_HANDLE_FILE_INFORMATION = std::mem::zeroed();
        (GetFileInformationByHandle(f.as_raw_handle() as _, &mut info) != 0).then_some(u64::from(info.nNumberOfLinks))
    }
}

#[cfg(not(any(unix, windows)))]
pub(crate) fn link_count(_: &std::fs::File, _: &std::fs::Metadata) -> Option<u64> {
    None
}

fn xdg(var: &str, fallback: &str) -> PathBuf {
    match std::env::var_os(var) {
        Some(v) if Path::new(&v).is_absolute() => PathBuf::from(v),
        _ => home().join(fallback),
    }
}

/// `$XDG_CONFIG_HOME/kiln` (default `~/.config/kiln`); Windows `%APPDATA%\Kiln`.
pub fn config_dir() -> PathBuf {
    if cfg!(windows)
        && let Some(a) = std::env::var_os("APPDATA")
    {
        return PathBuf::from(a).join("Kiln");
    }
    xdg("XDG_CONFIG_HOME", ".config").join("kiln")
}

/// `$XDG_STATE_HOME/kiln` (default `~/.local/state/kiln`); Windows `%LOCALAPPDATA%\Kiln\state`.
pub fn state_dir() -> PathBuf {
    if cfg!(windows)
        && let Some(a) = std::env::var_os("LOCALAPPDATA")
    {
        return PathBuf::from(a).join("Kiln").join("state");
    }
    xdg("XDG_STATE_HOME", ".local/state").join("kiln")
}

/// Days since 1970-01-01 -> (year, month, day). Howard Hinnant's `civil_from_days`.
pub fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719_468;
    let era = (if z >= 0 { z } else { z - 146_096 }) / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = (if mp < 10 { mp + 3 } else { mp - 9 }) as u32;
    let y = yoe + era * 400 + i64::from(m <= 2);
    (y, m, d)
}

/// (year, month, day) -> days since 1970-01-01 (inverse of [`civil_from_days`]).
pub fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = (if y >= 0 { y } else { y - 399 }) / 400;
    let yoe = y - era * 400;
    let m = m as i64;
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) + 2) / 5 + d as i64 - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

/// Seconds since the epoch (negative before it).
pub fn unix(t: SystemTime) -> i64 {
    match t.duration_since(UNIX_EPOCH) {
        Ok(d) => d.as_secs() as i64,
        Err(e) => -(e.duration().as_secs() as i64),
    }
}

pub fn now_unix() -> i64 {
    unix(SystemTime::now())
}

/// (year, month, day, hour, minute, second) in UTC.
pub fn utc(t: SystemTime) -> (i64, u32, u32, u32, u32, u32) {
    utc_secs(unix(t))
}

pub fn utc_secs(secs: i64) -> (i64, u32, u32, u32, u32, u32) {
    let (days, rem) = (secs.div_euclid(86_400), secs.rem_euclid(86_400));
    let (y, mo, d) = civil_from_days(days);
    (y, mo, d, (rem / 3600) as u32, (rem / 60 % 60) as u32, (rem % 60) as u32)
}

/// `2026-11-03 22:10:01Z`
pub fn fmt_utc(t: SystemTime) -> String {
    let (y, mo, d, h, mi, s) = utc(t);
    format!("{y:04}-{mo:02}-{d:02} {h:02}:{mi:02}:{s:02}Z")
}

/// `20261103-221001Z` (kilnctl file names).
pub fn stamp(t: SystemTime) -> String {
    let (y, mo, d, h, mi, s) = utc(t);
    format!("{y:04}{mo:02}{d:02}-{h:02}{mi:02}{s:02}Z")
}

/// RFC 3339 UTC: `2026-11-04T12:00:00Z` (every launcher format).
pub fn rfc3339(secs: i64) -> String {
    let (y, mo, d, h, mi, s) = utc_secs(secs);
    format!("{y:04}-{mo:02}-{d:02}T{h:02}:{mi:02}:{s:02}Z")
}

pub fn now_rfc3339() -> String {
    rfc3339(now_unix())
}

/// `20261104T120000Z` (contracts.md folder names: backups/install-<ts>, save-backups/<ts>).
pub fn ts_compact(secs: i64) -> String {
    let (y, mo, d, h, mi, s) = utc_secs(secs);
    format!("{y:04}{mo:02}{d:02}T{h:02}{mi:02}{s:02}Z")
}

/// RFC 3339 with a zone (`Z`, `z`, `+01:00`; fractional seconds allowed) -> unix seconds.
pub fn parse_rfc3339(text: &str) -> Option<i64> {
    let b = text.as_bytes();
    if b.len() < 20 {
        return None;
    }
    let num = |r: std::ops::Range<usize>| -> Option<i64> {
        let s = text.get(r)?;
        (!s.is_empty() && s.bytes().all(|c| c.is_ascii_digit())).then(|| s.parse().ok()).flatten()
    };
    if b[4] != b'-' || b[7] != b'-' || !matches!(b[10], b'T' | b't' | b' ') || b[13] != b':' || b[16] != b':' {
        return None;
    }
    let (y, mo, d, h, mi, s) = (num(0..4)?, num(5..7)?, num(8..10)?, num(11..13)?, num(14..16)?, num(17..19)?);
    if !(1..=12).contains(&mo) || !(1..=31).contains(&d) || h > 23 || mi > 59 || s > 60 {
        return None;
    }
    let mut i = 19;
    if b.get(i) == Some(&b'.') {
        i += 1;
        let start = i;
        while b.get(i).is_some_and(u8::is_ascii_digit) {
            i += 1;
        }
        if i == start {
            return None;
        }
    }
    let offset = match b.get(i)? {
        b'Z' | b'z' if i + 1 == b.len() => 0,
        c @ (b'+' | b'-') if i + 6 == b.len() && b[i + 3] == b':' => {
            let (oh, om) = (num(i + 1..i + 3)?, num(i + 4..i + 6)?);
            if oh > 23 || om > 59 {
                return None;
            }
            let o = oh * 3600 + om * 60;
            if *c == b'+' { o } else { -o }
        }
        _ => return None,
    };
    let days = days_from_civil(y, mo as u32, d as u32);
    if civil_from_days(days) != (y, mo as u32, d as u32) {
        return None; // 2026-02-30
    }
    Some(days * 86_400 + h * 3600 + mi * 60 + s - offset)
}

pub fn human_duration(d: Duration) -> String {
    let s = d.as_secs();
    match s {
        0..60 => format!("{s}s"),
        60..3600 => format!("{}m{:02}s", s / 60, s % 60),
        3600..86_400 => format!("{}h{:02}m", s / 3600, s / 60 % 60),
        _ => format!("{}d{:02}h", s / 86_400, s / 3600 % 24),
    }
}

pub fn human_size(n: u64) -> String {
    const U: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    let mut v = n as f64;
    let mut i = 0;
    while v >= 1024.0 && i < U.len() - 1 {
        v /= 1024.0;
        i += 1;
    }
    if i == 0 { format!("{n} B") } else { format!("{v:.1} {}", U[i]) }
}

#[cfg(unix)]
pub fn is_executable(p: &Path) -> bool {
    use std::os::unix::fs::PermissionsExt;
    p.metadata().map(|m| m.is_file() && m.permissions().mode() & 0o111 != 0).unwrap_or(false)
}

#[cfg(not(unix))]
pub fn is_executable(p: &Path) -> bool {
    p.is_file()
}

/// The folders of a `PATH` value that a program may be taken from: the absolute ones. A relative entry (`.`, an empty
/// one, `bin`) names a folder under the current one, which is often a downloaded mod's or archive's folder: a program
/// there must never run in place of the system's.
pub fn path_dirs(path: &std::ffi::OsStr) -> impl Iterator<Item = PathBuf> + '_ {
    std::env::split_paths(path).filter(|d| d.is_absolute())
}

/// Looks a command up on `$PATH` (its absolute folders: [`path_dirs`]).
pub fn which(cmd: &str) -> Option<PathBuf> {
    let path = std::env::var_os("PATH")?;
    path_dirs(&path).map(|d| d.join(cmd)).find(|p| is_executable(p))
}

/// sha256 of a file (hash::sha256_file without the size).
pub fn sha256(path: &Path) -> Result<String> {
    crate::hash::sha256_file(path)
        .map(|(h, _)| h)
        .map_err(|e| Error::new(e.code, format!("sha256 {}: {}", path.display(), e.message)))
}

/// Runs a command with inherited stdio; fails on a non-zero exit.
pub fn run_status(cmd: &mut Command, what: &str) -> Result<()> {
    let st = cmd.status().map_err(|e| Error::new(ErrorCode::Io, format!("starting {what}: {e}")))?;
    if !st.success() {
        return Err(Error::new(ErrorCode::Io, format!("{what} failed ({st})")));
    }
    Ok(())
}

/// A file this process holds locked ([`std::fs::File::lock`] and its kin), unlocked explicitly when it is dropped.
///
/// Closing the file is not enough: a program another thread starts holds a copy of every descriptor from its fork
/// until its exec (close-on-exec closes them only then), and on Unix the lock belongs to the open file, so it outlives
/// this process's close for that moment. A lock taken again right after (the next move, the next quick operation)
/// would then be refused as if another launcher held it. Unlocking releases it for every copy at once.
#[doc(hidden)]
#[derive(Debug)]
pub struct LockedFile(pub std::fs::File);

impl Drop for LockedFile {
    fn drop(&mut self) {
        let _ = self.0.unlock();
    }
}

/// `p` as everybody finds it, whether it is there yet or not: the real path of the part that is there, the rest as
/// written. `canonicalize` alone answers differently once the folder was made (on Windows `\\?\C:\x` after `C:\x`,
/// anywhere below a link), and two who name a lock after it would miss each other.
pub(crate) fn lasting_path(p: &Path) -> PathBuf {
    let full = std::path::absolute(p).unwrap_or_else(|_| p.to_path_buf());
    for up in full.ancestors() {
        if let (Ok(real), Ok(rest)) = (std::fs::canonicalize(up), full.strip_prefix(up)) {
            return if rest.as_os_str().is_empty() { real } else { real.join(rest) };
        }
    }
    full
}

/// An io error with the path in its message (the code follows the io error kind).
pub fn io_at(path: &Path, what: &str) -> impl FnOnce(std::io::Error) -> Error {
    let p = path.display().to_string();
    let what = what.to_string();
    move |e| {
        let base = Error::from(e);
        Error::new(base.code, format!("{what} {p}: {}", base.message))
    }
}

/// Windows reparse tags that represent storage-layer backing of the file or folder itself (OneDrive/Cloud Files,
/// NTFS Data Deduplication, Windows Overlay Filter / CompactOS) rather than a link, referral, or special file.
/// Every other reparse tag (symlinks, junctions, WSL symlinks, DFS/NFS referrals, AppExecLinks, AF_UNIX sockets,
/// and unknown tags) is refused as a link.
#[cfg(any(windows, test))]
pub(crate) fn is_safe_storage_reparse_tag(tag: u32) -> bool {
    const IO_REPARSE_TAG_DEDUP: u32 = 0x8000_0013;
    const IO_REPARSE_TAG_WOF: u32 = 0x8000_0017;
    const IO_REPARSE_TAG_ONEDRIVE: u32 = 0x8000_0021;
    const IO_REPARSE_TAG_CLOUD: u32 = 0x9000_001A;
    const IO_REPARSE_TAG_CLOUD_MASK: u32 = 0x0000_F000;
    matches!(tag, IO_REPARSE_TAG_DEDUP | IO_REPARSE_TAG_WOF | IO_REPARSE_TAG_ONEDRIVE)
        || (tag & !IO_REPARSE_TAG_CLOUD_MASK) == IO_REPARSE_TAG_CLOUD
}

/// True if `path` (whose [`std::fs::symlink_metadata`] is `meta`) is a symlink, junction, mount point, or any
/// non-storage Windows reparse point (WSL symlink, DFS/NFS referral, AppExecLink, AF_UNIX socket, etc.).
/// Safe storage/cloud reparse points (OneDrive/Cloud Files, NTFS deduplication, WOF/CompactOS) return `false`.
pub(crate) fn is_link_path(path: &Path, meta: &std::fs::Metadata) -> bool {
    if meta.file_type().is_symlink() {
        return true;
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Foundation::INVALID_HANDLE_VALUE;
        use windows_sys::Win32::Storage::FileSystem::{FindClose, FindFirstFileW, WIN32_FIND_DATAW};
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
            return false;
        }
        let cleaned = clean(path);
        let Ok(mut wide) = win32_path(&cleaned) else {
            return true;
        };
        if wide.last() == Some(&0) {
            wide.pop();
        }
        while wide.last() == Some(&u16::from(b'\\')) {
            wide.pop();
        }
        if wide.is_empty() {
            return true;
        }
        wide.push(0);
        let mut fd = WIN32_FIND_DATAW::default();
        // SAFETY: `wide` is NUL-terminated UTF-16 and `fd` is valid writable storage for the call.
        let h = unsafe { FindFirstFileW(wide.as_ptr(), &mut fd) };
        if h == INVALID_HANDLE_VALUE {
            return true;
        }
        // SAFETY: `h` is a valid find handle returned by FindFirstFileW.
        unsafe { FindClose(h) };
        if fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT == 0 {
            return true;
        }
        !is_safe_storage_reparse_tag(fd.dwReserved0)
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        false
    }
}

/// Whether `p` itself is a link ([`is_link_path`]). A trailing slash would be followed, so it is dropped first. Nothing
/// there: no.
pub fn is_link(p: &Path) -> bool {
    let p = clean(p);
    p.symlink_metadata().is_ok_and(|m| is_link_path(&p, &m))
}

/// A directory reparse point that needs neither Developer Mode nor the symlink privilege.
#[cfg(all(test, windows))]
pub(crate) fn test_junction(link: &Path, target: &Path) {
    use std::os::windows::process::CommandExt;
    let plain = |p: &Path| crate::winpath::strip_verbatim(p.to_str().unwrap()).into_owned();
    let output = std::process::Command::new("cmd").args(["/D", "/V:OFF", "/C"])
        .raw_arg(r#"mklink /J "%KILN_TEST_JUNCTION%" "%KILN_TEST_JUNCTION_TARGET%""#)
        .env("KILN_TEST_JUNCTION", plain(link))
        .env("KILN_TEST_JUNCTION_TARGET", plain(target))
        .output().unwrap();
    assert!(output.status.success(), "mklink /J {link:?} -> {target:?}: {output:?}");
    assert!(crate::quick::import_is_link(&std::fs::symlink_metadata(link).unwrap()));
}

/// Replaces `path` atomically (contracts.md 1): `<name>.tmp` in the same folder, flushed, renamed over the target.
/// Writers of one file in this process take turns ([`same_file_turn`]): the temporary file has one name, and a second
/// writer's `File::create` truncated the first's while it wrote, so half a file could be renamed into place and the
/// first's rename then failed.
pub fn write_atomic(path: &Path, data: &[u8]) -> Result<()> {
    use std::io::Write;
    let dir = path.parent().ok_or_else(|| Error::invalid(format!("{}: no parent folder", path.display())))?;
    std::fs::create_dir_all(dir).map_err(io_at(dir, "creating"))?;
    let name = path.file_name().ok_or_else(|| Error::invalid(format!("{}: no file name", path.display())))?;
    let mut tmp_name = name.to_os_string();
    tmp_name.push(".tmp");
    let tmp = dir.join(tmp_name);
    let _turn = same_file_turn(path);
    {
        let mut f = std::fs::File::create(&tmp).map_err(io_at(&tmp, "writing"))?;
        f.write_all(data).map_err(io_at(&tmp, "writing"))?;
        f.sync_all().map_err(io_at(&tmp, "flushing"))?;
    }
    rename_replace(&tmp, path).inspect_err(|_| {
        let _ = std::fs::remove_file(&tmp);
    })
}

/// One of 64 locks, picked by the folded file name alone. Different spellings
/// of the parent (links, dot components or Windows separators) share a turn.
/// Only a single write is inside it, taking no other turn and calling no user code.
fn same_file_turn(path: &Path) -> std::sync::MutexGuard<'static, ()> {
    use std::hash::{Hash, Hasher};
    static TURNS: [std::sync::Mutex<()>; 64] = [const { std::sync::Mutex::new(()) }; 64];
    let mut h = std::collections::hash_map::DefaultHasher::new();
    path.file_name().unwrap_or_default().to_string_lossy().to_lowercase().hash(&mut h);
    TURNS[(h.finish() % 64) as usize].lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// [`write_atomic`] into a folder that is not Kiln's alone: a mod folder in the game (the player's own, or Kiln's copy
/// the mod and the player write into too), or a file two launchers may write. The temp file gets a name no file there
/// has (`.<name>.<16 hex>.kiln-tmp`) and is created exclusively, so no file of the player's (or a hard link to one) is
/// ever truncated through it, and a link of that name is never followed. It is removed when the write fails.
pub fn write_atomic_exclusive(path: &Path, data: &[u8]) -> Result<()> {
    write_atomic_reader_exclusive(path, data, None)
}

/// Streams a file through the same exclusively created temporary sibling as [`write_atomic_exclusive`].
#[doc(hidden)]
pub fn copy_atomic_exclusive(from: &Path, to: &Path) -> Result<()> {
    let file = std::fs::File::open(from).map_err(io_at(from, "opening"))?;
    let perms = file.metadata().map_err(io_at(from, "inspecting"))?.permissions();
    write_atomic_reader_exclusive(to, file, Some(perms))
}

pub(crate) fn write_atomic_reader_exclusive(path: &Path, mut source: impl std::io::Read, perms: Option<std::fs::Permissions>) -> Result<()> {
    let dir = path.parent().ok_or_else(|| Error::invalid(format!("{}: no parent folder", path.display())))?;
    std::fs::create_dir_all(dir).map_err(io_at(dir, "creating"))?;
    let name = path.file_name().ok_or_else(|| Error::invalid(format!("{}: no file name", path.display())))?.to_string_lossy().into_owned();
    for _ in 0..16 {
        let hex: String = random_bytes::<8>()?.iter().map(|b| format!("{b:02x}")).collect();
        let tmp = dir.join(format!(".{name}.{hex}.kiln-tmp"));
        let mut open = std::fs::OpenOptions::new();
        open.write(true).create_new(true);
        #[cfg(unix)]
        if perms.is_some() {
            use std::os::unix::fs::OpenOptionsExt;
            open.mode(0o600);
        }
        let mut f = match open.open(&tmp) {
            Ok(f) => f,
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(io_at(&tmp, "writing")(e)),
        };
        #[cfg(windows)]
        let copying_readonly = perms.as_ref().is_some_and(std::fs::Permissions::readonly);
        let written = (|| {
            std::io::copy(&mut source, &mut f).map_err(io_at(&tmp, "writing"))?;
            if let Some(perms) = perms { f.set_permissions(perms).map_err(io_at(&tmp, "setting permissions"))?; }
            f.sync_all().map_err(io_at(&tmp, "flushing"))
        })();
        // Windows opens files with delete sharing. Hold the actual open handle through the rename so
        // cleanup can clear a copied read-only bit on this file, even if its temporary path was swapped.
        #[cfg(windows)]
        let cleanup_file = if copying_readonly { Some(f) } else { drop(f); None };
        #[cfg(not(windows))]
        drop(f);
        return written.and_then(|_| rename_replace(&tmp, path)).inspect_err(|_| {
            #[cfg(windows)]
            if let Some(f) = cleanup_file {
                if let Ok(m) = f.metadata() {
                    let mut permissions = m.permissions();
                    permissions.set_readonly(false);
                    let _ = f.set_permissions(permissions);
                }
            }
            let _ = std::fs::remove_file(&tmp);
        });
    }
    Err(Error::new(ErrorCode::Io, format!("{}: no free temporary file name", dir.display())))
}

/// Renames `from` to `to` in one step that fails when `to` exists (Linux `renameat2(RENAME_NOREPLACE)`, macOS
/// `renamex_np(RENAME_EXCL)`); false when it exists. Windows uses MoveFileExW without replacement.
/// Unsupported systems return an error.
#[cfg(any(target_os = "linux", target_vendor = "apple"))]
pub(crate) fn rename_no_replace(from: &Path, to: &Path) -> std::io::Result<bool> {
    use std::os::unix::ffi::OsStrExt as _;
    let c =
        |p: &Path| std::ffi::CString::new(p.as_os_str().as_bytes()).map_err(std::io::Error::other);
    let (a, b) = (c(from)?, c(to)?);
    // SAFETY: both are NUL-terminated paths that live until the call returns.
    #[cfg(target_os = "linux")]
    let rc = unsafe {
        libc::renameat2(
            libc::AT_FDCWD,
            a.as_ptr(),
            libc::AT_FDCWD,
            b.as_ptr(),
            libc::RENAME_NOREPLACE,
        )
    };
    // SAFETY: as above.
    #[cfg(target_vendor = "apple")]
    let rc = unsafe { libc::renamex_np(a.as_ptr(), b.as_ptr(), libc::RENAME_EXCL) };
    if rc == 0 {
        return Ok(true);
    }
    let e = std::io::Error::last_os_error();
    if e.kind() == std::io::ErrorKind::AlreadyExists {
        Ok(false)
    } else {
        Err(e)
    }
}
#[cfg(not(any(windows, target_os = "linux", target_vendor = "apple")))]
pub(crate) fn rename_no_replace(_: &Path, _: &Path) -> std::io::Result<bool> {
    Err(std::io::Error::other(
        "no hard links here and no rename that refuses to replace a file",
    ))
}

#[cfg(windows)]
pub(crate) fn rename_no_replace(from: &Path, to: &Path) -> std::io::Result<bool> {
    use windows_sys::Win32::Storage::FileSystem::{MOVEFILE_WRITE_THROUGH, MoveFileExW};
    let wide = |p: &Path| crate::util::win32_path(p).map_err(|e| std::io::Error::other(e.message));
    let (src, dst) = (wide(from)?, wide(to)?);
    // SAFETY: both are NUL-terminated UTF-16 strings that live until the call returns.
    if unsafe { MoveFileExW(src.as_ptr(), dst.as_ptr(), MOVEFILE_WRITE_THROUGH) } == 0 {
        let e = std::io::Error::last_os_error();
        return if e.kind() == std::io::ErrorKind::AlreadyExists {
            Ok(false)
        } else {
            Err(e)
        };
    }
    Ok(true)
}

/// `rename(from, to)` replacing `to` (Windows: MoveFileEx semantics through std, which replaces).
pub fn rename_replace(from: &Path, to: &Path) -> Result<()> {
    std::fs::rename(from, to).map_err(io_at(to, "renaming to"))
}

/// [`rename_replace`] of a file that was just written: on Windows an antivirus may be reading it, which lets nobody
/// rename it for a moment, so it is tried again for up to five seconds. Elsewhere nobody's reading is in the way.
#[doc(hidden)]
pub fn rename_replace_new(from: &Path, to: &Path) -> Result<()> {
    #[cfg(windows)]
    {
        replace_durable_with_retry(from, to, Duration::from_secs(5))
    }
    #[cfg(not(windows))]
    {
        rename_replace(from, to)
    }
}

/// [`rename_no_replace`] with Windows antivirus retry (up to five seconds on access denied / sharing violation),
/// failing with [`ErrorCode::Conflict`] when `to` already exists.
pub(crate) fn rename_no_replace_new(from: &Path, to: &Path) -> Result<()> {
    #[cfg(windows)]
    {
        use std::time::Instant;
        use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, ERROR_SHARING_VIOLATION};
        let timeout = Duration::from_secs(5);
        let start = Instant::now();
        loop {
            match rename_no_replace(from, to) {
                Ok(true) => return Ok(()),
                Ok(false) => return Err(Error::new(ErrorCode::Conflict, format!("{} already exists", to.display()))),
                Err(e) => {
                    let remaining = timeout.saturating_sub(start.elapsed());
                    match e.raw_os_error().map(|code| code as u32) {
                        Some(ERROR_ACCESS_DENIED | ERROR_SHARING_VIOLATION) if !remaining.is_zero() => {
                            std::thread::sleep(remaining.min(Duration::from_millis(25)));
                        }
                        _ => return Err(io_at(to, "renaming to")(e)),
                    }
                }
            }
        }
    }
    #[cfg(not(windows))]
    {
        match rename_no_replace(from, to) {
            Ok(true) => Ok(()),
            Ok(false) => Err(Error::new(ErrorCode::Conflict, format!("{} already exists", to.display()))),
            #[cfg(unix)]
            Err(e) if matches!(e.raw_os_error(), Some(libc::ENOSYS | libc::EOPNOTSUPP | libc::EINVAL)) => {
                match std::fs::symlink_metadata(to) {
                    Err(me) if me.kind() == std::io::ErrorKind::NotFound => rename_replace(from, to),
                    Ok(_) => Err(Error::new(ErrorCode::Conflict, format!("{} already exists", to.display()))),
                    Err(me) => Err(io_at(to, "inspecting")(me)),
                }
            }
            Err(e) => Err(io_at(to, "renaming to")(e)),
        }
    }
}

/// [`write_atomic`] for a file whose new content must be on disk when this returns, a crash or power cut later
/// included (the publish journal: an intent written here is what keeps a request from being sent twice). The temp file
/// `<name>.tmp` is written and flushed (`fsync`; `FlushFileBuffers` on Windows), then it replaces `path` durably: on
/// Unix `rename` and an `fsync` of the folder, on Windows `MoveFileExW` with `MOVEFILE_REPLACE_EXISTING |
/// MOVEFILE_WRITE_THROUGH`. The folder must exist (a folder made here would need its own parent flushed). The temp
/// file is removed when the write fails. [`write_atomic`] and its callers are unchanged.
pub fn write_atomic_durable(path: &Path, data: &[u8]) -> Result<()> {
    use std::io::Write;
    let dir = path.parent().ok_or_else(|| Error::invalid(format!("{}: no parent folder", path.display())))?;
    let name = path.file_name().ok_or_else(|| Error::invalid(format!("{}: no file name", path.display())))?;
    let mut tmp_name = name.to_os_string();
    tmp_name.push(".tmp");
    let tmp = dir.join(tmp_name);
    let _turn = same_file_turn(path);
    let written = std::fs::File::create(&tmp).map_err(io_at(&tmp, "writing")).and_then(|mut f| {
        f.write_all(data).map_err(io_at(&tmp, "writing"))?;
        f.sync_all().map_err(io_at(&tmp, "flushing"))
    });
    written.and_then(|_| replace_durable(&tmp, path)).inspect_err(|_| {
        let _ = std::fs::remove_file(&tmp);
    })
}

/// Durable replacement using an unpredictable, exclusively created temporary file. On Windows a reader that has the file
/// open for a moment (another thread's read of the same record, an antivirus) makes the rename over it fail with access
/// denied. Worker threads try again for up to [`DURABLE_RETRY`]. A GUI thread returns the error immediately.
pub fn write_atomic_durable_exclusive(path: &Path, data: &[u8]) -> Result<()> {
    // Snapshot recovery can run while the launcher is setting up its
    // window. Keep its original one-attempt behavior on a GUI thread.
    #[cfg(windows)]
    // SAFETY: a zero argument only queries this thread, without converting it.
    if unsafe { windows_sys::Win32::UI::WindowsAndMessaging::IsGUIThread(0) } != 0 {
        return write_atomic_durable_exclusive_retry(path, data, Duration::ZERO);
    }
    write_atomic_durable_exclusive_retry(path, data, DURABLE_RETRY)
}

/// How long [`write_atomic_durable_exclusive`] waits for a reader of the file it replaces (Windows).
pub(crate) const DURABLE_RETRY: Duration = Duration::from_secs(2);

/// Durable replacement using an unpredictable, exclusively created temporary file, retrying transient
/// Windows rename contention (access denied / sharing violation) for up to `retry`.
pub(crate) fn write_atomic_durable_exclusive_retry(path: &Path, data: &[u8], retry: Duration) -> Result<()> {
    use std::io::Write;
    let dir = path.parent().ok_or_else(|| Error::invalid(format!("{}: no parent folder", path.display())))?;
    let name = path.file_name().ok_or_else(|| Error::invalid(format!("{}: no file name", path.display())))?;
    let mut tmp_name = name.to_os_string();
    tmp_name.push(format!(".{}.kiln-tmp", crate::hash::hex(&random_bytes::<16>()?)));
    let tmp = dir.join(tmp_name);
    let mut f = std::fs::OpenOptions::new().write(true).create_new(true).open(&tmp).map_err(io_at(&tmp, "writing"))?;
    let written = f.write_all(data).map_err(io_at(&tmp, "writing")).and_then(|_| f.sync_all().map_err(io_at(&tmp, "flushing")));
    drop(f);
    written
        .and_then(|_| {
            #[cfg(windows)]
            {
                replace_durable_with_retry(&tmp, path, retry)
            }
            #[cfg(not(windows))]
            {
                let _ = retry;
                replace_durable(&tmp, path)
            }
        })
        .inspect_err(|_| {
            let _ = std::fs::remove_file(&tmp);
        })
}

/// Reads a file's bytes; Ok(None) when missing. On Windows, retries transient sharing/access contention
/// for up to `retry` so brief AV scans or concurrent atomic replaces do not fail startup reads.
pub(crate) fn read_bytes_with_retry(path: &Path, retry: Duration) -> Result<Option<Vec<u8>>> {
    read_with_retry(path, retry, || std::fs::read(path))
}

pub(crate) fn read_with_retry(path: &Path, retry: Duration, read: impl Fn() -> std::io::Result<Vec<u8>>) -> Result<Option<Vec<u8>>> {
    #[cfg(windows)]
    {
        use std::time::Instant;
        use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, ERROR_SHARING_VIOLATION};
        let start = Instant::now();
        loop {
            match read() {
                Ok(bytes) => return Ok(Some(bytes)),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
                Err(e) => {
                    let remaining = retry.saturating_sub(start.elapsed());
                    match e.raw_os_error().map(|code| code as u32) {
                        Some(ERROR_ACCESS_DENIED | ERROR_SHARING_VIOLATION) if !remaining.is_zero() => {
                            std::thread::sleep(remaining.min(Duration::from_millis(5)));
                        }
                        _ => return Err(io_at(path, "reading")(e)),
                    }
                }
            }
        }
    }
    #[cfg(not(windows))]
    {
        let _ = retry;
        match read() {
            Ok(bytes) => Ok(Some(bytes)),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(io_at(path, "reading")(e)),
        }
    }
}

/// Unix: the rename is made durable by flushing the folder that holds both names.
#[cfg(unix)]
fn replace_durable(from: &Path, to: &Path) -> Result<()> {
    std::fs::rename(from, to).map_err(io_at(to, "renaming to"))?;
    let dir = to.parent().ok_or_else(|| Error::invalid(format!("{}: no parent folder", to.display())))?;
    std::fs::File::open(dir).and_then(|d| d.sync_all()).map_err(io_at(dir, "flushing"))
}

/// Absolute, extended Windows names for direct Win32 calls, including paths beyond MAX_PATH.
#[cfg(windows)]
pub(crate) fn win32_path(path: &Path) -> Result<Vec<u16>> {
    use std::os::windows::ffi::OsStrExt;
    let path = std::path::absolute(path).map_err(io_at(path, "resolving"))?;
    win32_path_units(path.as_os_str().encode_wide().collect())
}

#[cfg(any(windows, test))]
fn win32_path_units(mut path: Vec<u16>) -> Result<Vec<u16>> {
    if path.contains(&0) { return Err(Error::invalid("the path holds a NUL character")); }
    let slash = u16::from(b'\\');
    let extended: Vec<u16> = r"\\?\".encode_utf16().collect();
    if !path.starts_with(&extended) {
        for c in &mut path { if *c == u16::from(b'/') { *c = slash; } }
        let prefix = if path.len() >= 3 && path[1] == u16::from(b':') && path[2] == slash {
            extended
        } else if path.starts_with(&[slash, slash]) {
            path.drain(..2);
            r"\\?\UNC\".encode_utf16().collect()
        } else {
            return Err(Error::invalid("expected an absolute Windows path"));
        };
        path.splice(..0, prefix);
    }
    path.push(0);
    Ok(path)
}

/// Windows: the folder cannot be flushed like on Unix; the replace itself is written through before it returns.
#[cfg(windows)]
fn replace_durable(from: &Path, to: &Path) -> Result<()> {
    replace_durable_with_retry(from, to, std::time::Duration::ZERO)
}

/// Retry Windows rename contention without truncating, unlinking or copying the target.
#[cfg(windows)]
pub(crate) fn replace_durable_with_retry(from: &Path, to: &Path, timeout: std::time::Duration) -> Result<()> {
    use std::time::{Duration, Instant};
    use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, ERROR_SHARING_VIOLATION};
    use windows_sys::Win32::Storage::FileSystem::{MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH};
    let (src, dst) = (win32_path(from)?, win32_path(to)?);
    let start = Instant::now();
    loop {
        // SAFETY: both are NUL-terminated UTF-16 strings that live until the call returns.
        if unsafe { MoveFileExW(src.as_ptr(), dst.as_ptr(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) } != 0 {
            return Ok(());
        }
        let error = std::io::Error::last_os_error();
        let remaining = timeout.saturating_sub(start.elapsed());
        // Windows can report access denied while another rename or a reader briefly holds the destination.
        match error.raw_os_error().map(|code| code as u32) {
            Some(ERROR_ACCESS_DENIED | ERROR_SHARING_VIOLATION) if !remaining.is_zero() => {
                std::thread::sleep(remaining.min(Duration::from_millis(5)));
            }
            _ => return Err(io_at(to, "renaming to")(error)),
        }
    }
}

/// Elsewhere: the plain replace (no Kiln build targets such a system).
#[cfg(not(any(unix, windows)))]
fn replace_durable(from: &Path, to: &Path) -> Result<()> {
    rename_replace(from, to)
}

/// JSON (pretty, two spaces, trailing newline) written atomically.
pub fn write_json_atomic<T: serde::Serialize>(path: &Path, value: &T) -> Result<()> {
    let mut text = serde_json::to_string_pretty(value)?;
    text.push('\n');
    write_atomic(path, text.as_bytes())
}

/// Reads and parses a JSON file; Ok(None) when it does not exist.
pub fn read_json<T: serde::de::DeserializeOwned>(path: &Path) -> Result<Option<T>> {
    let text = match std::fs::read(path) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(io_at(path, "reading")(e)),
    };
    let text = text.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&text);
    serde_json::from_slice(text)
        .map(Some)
        .map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", path.display())))
}

/// N random bytes from the OS without the getrandom dependency: /dev/urandom, Windows BCryptGenRandom.
pub fn random_bytes<const N: usize>() -> Result<[u8; N]> {
    let mut b = [0u8; N];
    #[cfg(unix)]
    {
        use std::io::Read;
        std::fs::File::open("/dev/urandom")
            .and_then(|mut f| f.read_exact(&mut b))
            .map_err(|e| Error::new(ErrorCode::Io, format!("reading /dev/urandom: {e}")))?;
    }
    #[cfg(windows)]
    {
        // SAFETY: fills the buffer; BCRYPT_USE_SYSTEM_PREFERRED_RNG needs no algorithm handle.
        let st = unsafe {
            windows_sys::Win32::Security::Cryptography::BCryptGenRandom(
                std::ptr::null_mut(),
                b.as_mut_ptr(),
                N as u32,
                windows_sys::Win32::Security::Cryptography::BCRYPT_USE_SYSTEM_PREFERRED_RNG,
            )
        };
        if st != 0 {
            return Err(Error::new(ErrorCode::Io, format!("BCryptGenRandom failed ({st:#x})")));
        }
    }
    Ok(b)
}

/// A random version 4 UUID (`installId`).
pub fn uuid_v4() -> Result<String> {
    let mut b = random_bytes::<16>()?;
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    let h = crate::hash::hex(&b);
    Ok(format!("{}-{}-{}-{}-{}", &h[0..8], &h[8..12], &h[12..16], &h[16..20], &h[20..32]))
}

/// Gives the owner write access to `path` (a file or a folder; a link is left as it is, never followed) when it has
/// none: on Unix the owner's write bit, on Windows the read-only attribute cleared. No other permission changes.
/// `std::fs::copy` and a rename keep a file's permissions, so a mod folder from a read-only place (a disc, an archive
/// tool that marks files read-only, a file set read-only by hand) reached the Library and the game read-only, and a
/// mod's or the player's settings could not be saved there. A zip import's files are writable already. Ok(true) when
/// it changed something.
pub fn make_writable(path: &Path) -> std::io::Result<bool> {
    let meta = std::fs::symlink_metadata(path)?;
    if !(meta.is_file() || meta.is_dir()) { return Ok(false); }
    let mut perms = meta.permissions();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = perms.mode();
        if mode & 0o200 != 0 { return Ok(false); }
        perms.set_mode(mode | 0o200);
    }
    #[cfg(windows)]
    {
        if !perms.readonly() { return Ok(false); }
        // clears FILE_ATTRIBUTE_READONLY only; the file's other attributes and its ACL stay
        #[allow(clippy::permissions_set_readonly_false)]
        perms.set_readonly(false);
    }
    std::fs::set_permissions(path, perms)?;
    Ok(true)
}

/// [`make_writable`] for `root` and every file and folder in it (links are left alone, not followed). The number of
/// entries it changed.
pub fn make_tree_writable(root: &Path) -> std::io::Result<u32> {
    let mut n = u32::from(make_writable(root)?);
    if std::fs::symlink_metadata(root)?.is_dir() {
        for e in std::fs::read_dir(root)? {
            let e = e?;
            if e.file_type()?.is_symlink() { continue; }
            n += make_tree_writable(&e.path())?;
        }
    }
    Ok(n)
}

/// [`make_writable`] for what [`copy_tree`] copied from `from` into `to`: `to`, and each file and folder of `from` at the
/// same place in `to` (links are left alone, never followed). What else is in `to` (a mod's own output, a file the
/// player keeps read-only there on purpose) stays as it is. The number of entries it changed.
pub fn make_copy_writable(from: &Path, to: &Path) -> std::io::Result<u32> {
    let mut n = u32::from(make_writable(to)?);
    if std::fs::symlink_metadata(from)?.is_dir() {
        for e in std::fs::read_dir(from)? {
            let e = e?;
            if e.file_type()?.is_symlink() { continue; }
            let there = to.join(e.file_name());
            if std::fs::symlink_metadata(&there).is_ok_and(|m| !m.file_type().is_symlink()) {
                n += make_copy_writable(&e.path(), &there)?;
            }
        }
    }
    Ok(n)
}

/// Copies a folder tree (regular files and folders; symlinks are refused). Returns the number of files.
pub fn copy_tree(from: &Path, to: &Path) -> Result<u64> {
    std::fs::create_dir_all(to).map_err(io_at(to, "creating"))?;
    let mut n = 0;
    for e in std::fs::read_dir(from).map_err(io_at(from, "reading"))? {
        let e = e?;
        let ft = e.file_type()?;
        let dst = to.join(e.file_name());
        if ft.is_symlink() {
            return Err(Error::new(ErrorCode::Refused, format!("{}: symlinks are not copied", e.path().display())));
        } else if ft.is_dir() {
            n += copy_tree(&e.path(), &dst)?;
        } else {
            std::fs::copy(e.path(), &dst).map_err(io_at(&dst, "copying to"))?;
            n += 1;
        }
    }
    Ok(n)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn path_dirs_are_the_absolute_ones_only() {
        let abs = std::env::temp_dir();
        let joined = std::env::join_paths([PathBuf::from("."), PathBuf::from(""), PathBuf::from("bin"), abs.clone(), PathBuf::from("..")]).unwrap();
        assert_eq!(path_dirs(&joined).collect::<Vec<_>>(), [abs]);
    }

    #[test]
    fn windows_rename_paths_support_long_drive_and_unc_names() {
        for (root, expected) in [(r"C:\game\", r"\\?\C:\game\"), (r"\\server\share\game\", r"\\?\UNC\server\share\game\")] {
            let path = format!("{root}{}\\mod.dll", "subfolder\\".repeat(35));
            let wide = win32_path_units(path.encode_utf16().collect()).unwrap();
            assert_eq!(wide.last(), Some(&0));
            assert!(String::from_utf16(&wide[..wide.len()-1]).unwrap().starts_with(expected));
        }
        let extended = r"\\?\C:\game\mod.dll";
        let wide = win32_path_units(extended.encode_utf16().collect()).unwrap();
        assert_eq!(String::from_utf16(&wide[..wide.len()-1]).unwrap(), extended);
        assert!(win32_path_units(vec![u16::from(b'C'), 0]).is_err());
        let unusual = vec![67, 58, 92, 0xD800, 46, 100, 108, 108];
        let wide = win32_path_units(unusual.clone()).unwrap();
        assert_eq!(&wide[4..wide.len()-1], unusual, "Windows names must retain unpaired UTF-16 units too");
        assert!(win32_path_units("relative\\mod.dll".encode_utf16().collect()).is_err());
    }

    #[test]
    fn rfc3339_round_trip() {
        assert_eq!(rfc3339(1_762_257_600), "2025-11-04T12:00:00Z");
        assert_eq!(parse_rfc3339("2025-11-04T12:00:00Z"), Some(1_762_257_600));
        assert_eq!(parse_rfc3339("2026-11-04T13:00:00+01:00"), Some(1_793_793_600));
        assert_eq!(parse_rfc3339("2026-11-04T12:00:00.250z"), Some(1_793_793_600));
        assert_eq!(parse_rfc3339("2026-11-04T12:00:00"), None);
        assert_eq!(parse_rfc3339("2026-02-30T12:00:00Z"), None);
        assert_eq!(ts_compact(1_793_793_600), "20261104T120000Z");
        for d in [-1000, 0, 11_016, 20_760] {
            let (y, m, dd) = civil_from_days(d);
            assert_eq!(days_from_civil(y, m, dd), d);
        }
    }

    #[test]
    fn uuid_shape() {
        let u = uuid_v4().unwrap();
        assert_eq!(u.len(), 36);
        assert_eq!(&u[14..15], "4");
        assert_ne!(u, uuid_v4().unwrap());
    }

    #[test]
    fn durable_writes_replace_and_leave_no_temp_file() {
        let d = std::env::temp_dir().join(format!("km-util-durable-{}", uuid_v4().unwrap()));
        std::fs::create_dir_all(&d).unwrap();
        let f = d.join("journal.json");
        write_atomic_durable(&f, b"first\n").unwrap();
        assert_eq!(std::fs::read(&f).unwrap(), b"first\n");
        write_atomic_durable(&f, b"second, longer than the first\n").unwrap();
        assert_eq!(std::fs::read(&f).unwrap(), b"second, longer than the first\n");
        // a stale temp file from a crash is overwritten, not appended to
        std::fs::write(d.join("journal.json.tmp"), vec![b'x'; 4096]).unwrap();
        write_atomic_durable(&f, b"third\n").unwrap();
        assert_eq!(std::fs::read(&f).unwrap(), b"third\n");
        assert!(!d.join("journal.json.tmp").exists());
        let names: Vec<String> = std::fs::read_dir(&d).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
        assert_eq!(names, ["journal.json"]);
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn a_failed_durable_write_keeps_what_was_there_and_creates_no_folder() {
        let d = std::env::temp_dir().join(format!("km-util-durable-{}", uuid_v4().unwrap()));
        // no folder: an error, and nothing is created (write_atomic would create it)
        assert!(write_atomic_durable(&d.join("journal.json"), b"x").is_err());
        assert!(!d.exists());
        // the target cannot be replaced (a folder with something in it): the error leaves the target and no temp file
        std::fs::create_dir_all(d.join("journal.json")).unwrap();
        std::fs::write(d.join("journal.json").join("keep"), b"kept").unwrap();
        assert!(write_atomic_durable(&d.join("journal.json"), b"new").is_err());
        assert_eq!(std::fs::read(d.join("journal.json").join("keep")).unwrap(), b"kept");
        assert!(!d.join("journal.json.tmp").exists());
        let _ = std::fs::remove_dir_all(&d);
    }

    /// The folder is flushed after the rename: a folder that can be written and entered but not opened for reading
    /// lets the rename through and fails the flush, which must be reported (a write whose rename may not be on disk
    /// is not a durable write). Root can open any folder, so the check means nothing there.
    #[cfg(unix)]
    #[test]
    fn a_durable_write_flushes_the_folder_and_reports_when_it_cannot() {
        use std::os::unix::fs::PermissionsExt;
        if unsafe { libc::geteuid() } == 0 {
            return;
        }
        let d = std::env::temp_dir().join(format!("km-util-durable-{}", uuid_v4().unwrap()));
        std::fs::create_dir_all(&d).unwrap();
        let f = d.join("journal.json");
        write_atomic_durable(&f, b"before\n").unwrap();
        std::fs::set_permissions(&d, std::fs::Permissions::from_mode(0o300)).unwrap();
        let e = write_atomic_durable(&f, b"after\n");
        std::fs::set_permissions(&d, std::fs::Permissions::from_mode(0o700)).unwrap();
        let e = e.expect_err("the folder could not be flushed and that was not reported");
        assert!(e.message.starts_with("flushing"), "{}", e.message);
        // the rename itself happened; only its durability is not proven
        assert_eq!(std::fs::read(&f).unwrap(), b"after\n");
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn reparse_tag_allowlist_accepts_storage_tags_and_refuses_links() {
        // Safe storage/cloud backing tags: OneDrive/Cloud Files (all 16 variants), legacy OneDrive, Dedup, WOF.
        for n in 0..=0xFu32 {
            assert!(is_safe_storage_reparse_tag(0x9000_001A | (n << 12)));
        }
        assert!(is_safe_storage_reparse_tag(0x8000_0021)); // IO_REPARSE_TAG_ONEDRIVE
        assert!(is_safe_storage_reparse_tag(0x8000_0013)); // IO_REPARSE_TAG_DEDUP
        assert!(is_safe_storage_reparse_tag(0x8000_0017)); // IO_REPARSE_TAG_WOF

        // Links, referrals, container links, special files, and unknown tags must be refused.
        for tag in [
            0xA000_0003, // IO_REPARSE_TAG_MOUNT_POINT
            0xA000_000C, // IO_REPARSE_TAG_SYMLINK
            0xA000_001D, // IO_REPARSE_TAG_LX_SYMLINK (WSL symlink)
            0xA000_0018, // IO_REPARSE_TAG_WCI_LINK
            0xA000_0019, // IO_REPARSE_TAG_GLOBAL_REPARSE
            0x8000_000A, // IO_REPARSE_TAG_DFS
            0x8000_0012, // IO_REPARSE_TAG_DFSR
            0x8000_0014, // IO_REPARSE_TAG_NFS
            0x8000_001B, // IO_REPARSE_TAG_APPEXECLINK
            0x8000_0023, // IO_REPARSE_TAG_AF_UNIX
            0x8000_0024, // IO_REPARSE_TAG_LX_FIFO
            0x8000_0025, // IO_REPARSE_TAG_LX_CHR
            0x8000_0026, // IO_REPARSE_TAG_LX_BLK
            0x9000_001C, // IO_REPARSE_TAG_PROJFS
            0x0000_0000, // unknown / zero
        ] {
            assert!(!is_safe_storage_reparse_tag(tag), "reparse tag {tag:#x} must be refused");
        }
    }

    #[test]
    fn atomic_writes_replace() {
        let d = std::env::temp_dir().join(format!("km-util-{}", std::process::id()));
        let f = d.join("a/b.json");
        write_json_atomic(&f, &serde_json::json!({"x": 1})).unwrap();
        write_atomic(&f, b"{\"x\": 2}\n").unwrap();
        let v: serde_json::Value = read_json(&f).unwrap().unwrap();
        assert_eq!(v["x"], 2);
        assert!(!d.join("a/b.json.tmp").exists());
        assert!(read_json::<serde_json::Value>(&d.join("none.json")).unwrap().is_none());
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn review_durable_and_plain_writers_share_a_turn_across_spellings() {
        let d = std::env::temp_dir().join(format!("km-two-writers-{}", uuid_v4().unwrap()));
        std::fs::create_dir_all(&d).unwrap();
        let a = d.join("record.json");
        let b = d.join(".").join("record.json");
        let one = vec![1; 128 * 1024];
        let two = vec![2; 128 * 1024];
        std::thread::scope(|s| {
            s.spawn(|| for _ in 0..50 { write_atomic_durable(&a, &one).unwrap(); });
            s.spawn(|| for _ in 0..50 { write_atomic(&b, &two).unwrap(); });
        });
        let result = std::fs::read(&a).unwrap();
        assert!(result == one || result == two);
        std::fs::remove_dir_all(d).unwrap();
    }

    /// Two writers of one file at once in one process (two threads): they take turns, so neither truncates the other's
    /// temporary file, nothing half-written is renamed into place, and no write fails.
    #[test]
    fn writers_of_one_file_at_once_never_mix_or_fail() {
        let d = std::env::temp_dir().join(format!("km-util-race-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        let f = d.join("kiln-pack.json");
        let payload = |w: u8| vec![b'a' + w; 256 * 1024];
        std::thread::scope(|s| {
            for w in 0..4u8 {
                let (f, data) = (&f, payload(w));
                s.spawn(move || {
                    for _ in 0..50 {
                        write_atomic(f, &data).unwrap();
                    }
                });
            }
        });
        let end = std::fs::read(&f).unwrap();
        assert!((0..4).any(|w| end == payload(w)), "a whole write of one writer");
        let left: Vec<_> = std::fs::read_dir(&d).unwrap().flatten().map(|e| e.file_name()).filter(|n| n != "kiln-pack.json").collect();
        assert!(left.is_empty(), "no temporary file left: {left:?}");
        let _ = std::fs::remove_dir_all(&d);
    }

    /// The launcher's startup snapshot can run on the Windows event thread.
    /// A reader there must leave the record intact without a retry sleep.
    #[cfg(windows)]
    #[test]
    fn a_durable_write_does_not_wait_on_the_windows_event_thread() {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
        use windows_sys::Win32::UI::WindowsAndMessaging::IsGUIThread;
        let dir = std::env::temp_dir().join(format!("km-gui-reader-{}", uuid_v4().unwrap()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("record.json");
        std::fs::write(&path, b"original").unwrap();
        let reader = std::fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ).open(&path).unwrap();
        let (result, elapsed) = std::thread::scope(|scope| scope.spawn(|| {
            // SAFETY: convert this short-lived test thread only. No pointers are passed.
            unsafe { IsGUIThread(1); }
            // SAFETY: query only, on the calling thread.
            assert_ne!(unsafe { IsGUIThread(0) }, 0);
            let start = std::time::Instant::now();
            (write_atomic_durable_exclusive(&path, b"new"), start.elapsed())
        }).join().unwrap());
        drop(reader);
        assert!(result.is_err());
        assert_eq!(std::fs::read(&path).unwrap(), b"original");
        assert_eq!(std::fs::read_dir(&dir).unwrap().count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
        assert!(elapsed < DURABLE_RETRY, "event thread waited {elapsed:?}");
    }

    /// A durable replacement while a reader has the file open for a moment (the launcher's Library page, another thread's
    /// read of the same import record): Windows refuses to rename over an open file ("Access is denied"), and the write
    /// failed at once; it waits for the reader now, as the other replaces of new files do.
    #[cfg(windows)]
    #[test]
    fn a_durable_write_waits_for_a_reader_of_the_file() {
        let dir = std::env::temp_dir().join(format!("km-durable-reader-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("record.json");
        std::fs::write(&path, b"{\"old\": true}").unwrap();
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
        let reader = std::fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ).open(&path).unwrap();
        let held = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(300));
            drop(reader);
        });
        let written = write_atomic_durable_exclusive(&path, b"{\"new\": true}");
        held.join().unwrap();
        assert!(written.is_ok(), "{:?}", written.err().map(|e| e.message));
        assert_eq!(std::fs::read(&path).unwrap(), b"{\"new\": true}");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
