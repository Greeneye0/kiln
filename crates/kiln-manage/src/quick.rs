//! The simple flow: drop a mod on the launcher and it is in the game at the next start. One call imports the files
//! into the library, adds what they hold to the game's active profile (enabled), and writes the game's
//! `kiln/profile.json` again. A first-time player has no profile yet: [`ensure_default`] makes "My mods" (every
//! drop-in folder on, so what loaded before still loads) and activates it. Players who already have profiles keep
//! them. With profiles but none active in the game the drop goes to the profile the launcher remembers for that game
//! (its activation record outlives an uninstall of Kiln), activated again; without one, or when `profile.json` names a
//! profile of another data folder, the files are only imported and the result says so in plain words
//! ([`AddReport::library_only`]); [`add_to_profile`] then puts them into the profile the player picks. Modpacks are
//! never added here: they go through the consent flow (`modpack::install`), so [`add`] lists them instead.
//! [`revert`] undoes an add (the toast's Undo): the profile entries go back, the library copies stay.

use crate::game::{GameInstall, GameKind};
use crate::library::{self, ImportReport, LibraryRef, Skipped};
use crate::manifest::{ModKind, RunSide};
use crate::paths::DataDirs;
use crate::profile::{self, Activation, Profile, ProfileMod, ProfileMods};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// Bounds shared by dropped files and the Deck browser, before the library's recursive detection/extraction.
pub const MAX_IMPORT_BYTES: u64 = crate::mod_size::PACK;
pub const MAX_IMPORT_FILE: u64 = crate::mod_size::FILE;
pub const MAX_IMPORT_ENTRIES: usize = 10_000;
pub const MAX_IMPORT_DEPTH: usize = 32;

fn is_loose_dll(path: &Path) -> bool {
    // Detection also treats a file named exactly ".dll" as a DLL.
    path.file_name().and_then(|n| n.to_str()).and_then(|n| n.rsplit_once('.'))
        .is_some_and(|(_, e)| e.eq_ignore_ascii_case("dll") || e.eq_ignore_ascii_case("asi"))
}

fn needs_memory(path: &Path) -> bool {
    let metadata = path.file_name().and_then(|n| n.to_str()).is_some_and(|n| [
        "kiln.mod.json", "native.json", "mod.json", "extended.mod.json", "kiln-modpack.json",
        "dinput8-chain.ini", "Native-Plugin.ini", "cook.json", "flame.json", "shroudtopia.json",
    ].iter().any(|s| n.eq_ignore_ascii_case(s)));
    is_loose_dll(path) || metadata
}

fn memory_limit_error(path: &Path) -> Error {
    if is_loose_dll(path) {
        limit_error("dll", "Loose DLL or ASI file is too large (limit: 512 MiB).")
    } else {
        limit_error("memoryFile", "This file must fit in memory (limit: 512 MiB).")
    }
}

pub(crate) fn check_memory_limit(path: &Path, len: u64) -> Result<()> {
    if len > crate::mod_size::INSPECT && needs_memory(path) { return Err(memory_limit_error(path)); }
    Ok(())
}

/// Some engine companions are identified only when a mod is placed. Bound those reads too.
pub(crate) fn read_in_memory(path: &Path) -> Result<Vec<u8>> {
    use std::io::Read;
    let io = |e| crate::util::io_at(path, "reading")(e);
    let file = std::fs::File::open(path).map_err(io)?;
    let size = file.metadata().map_err(io)?.len();
    if size > crate::mod_size::INSPECT { return Err(memory_limit_error(path)); }
    let mut bytes = Vec::with_capacity(size as usize);
    file.take(crate::mod_size::INSPECT + 1).read_to_end(&mut bytes).map_err(io)?;
    if bytes.len() as u64 > crate::mod_size::INSPECT { return Err(memory_limit_error(path)); }
    Ok(bytes)
}

pub(crate) fn limit_error(kind: &'static str, msg: impl Into<String>) -> Error {
    Error::new(ErrorCode::Refused, msg).with_detail(serde_json::json!({ "importLimit": kind }))
}

#[doc(hidden)]
pub fn import_is_link(meta: &std::fs::Metadata) -> bool {
    #[cfg(windows)] {
        use std::os::windows::fs::MetadataExt;
        // Junctions and other reparse points must not bypass the symlink rule.
        if meta.file_attributes() & 0x400 != 0 { return true; }
    }
    meta.file_type().is_symlink()
}

/// Reject links (including cycles), special files and lossy path names before library detection can follow them.
/// Nested archives are opaque mod assets; the library does not recursively extract them.
pub fn validate_import_path(path: &Path) -> Result<()> {
    validate_tree(path, crate::mod_package::is_package(path).then_some(path))
}

/// Check import paths and archive limits before starting a task. The import checks the payload as it reads it.
pub fn preflight_import_path(path: &Path) -> Result<()> {
    preflight(path, crate::mod_package::is_package(path).then_some(path), &mut crate::task::NoProgress, false)
}

/// Only the package being installed uses archive integrity bounds. Files inside an ordinary mod folder are its
/// opaque assets, even when they use the same extension. A prepared Library entry identifies its exact payload.
pub(crate) fn validate_tree(path: &Path, package: Option<&Path>) -> Result<()> {
    preflight(path, package, &mut crate::task::NoProgress, true)
}

pub(crate) fn is_disk_space_error(e: &Error) -> bool {
    e.code == ErrorCode::Io && e.detail.as_ref().is_some_and(|d| d.get("neededBytes").is_some())
}

/// Only independent file refusals can be skipped. A consent or filesystem check still stops the drop.
pub(crate) fn check_drop_item(p: &Path, batch: bool, skipped: &mut Vec<Skipped>, progress: &mut dyn Progress) -> Result<bool> {
    match preflight(p, crate::mod_package::is_package(p).then_some(p), progress, false) {
        Ok(_) if p.is_dir() && !is_modpack(p) && contains_modpack(p)? => {
            Err(Error::new(ErrorCode::ConsentRequired, "This folder contains a modpack; install its zip through the consent flow."))
        }
        Ok(_) => Ok(true),
        Err(e) if batch && p.is_file() && (e.code == ErrorCode::Parse || e.detail.as_ref().is_some_and(|d| d.get("importLimit").is_some())) => {
            skipped.push(Skipped { path: p.display().to_string(), reason: e.message });
            Ok(false)
        }
        Err(e) => Err(e),
    }
}

pub(crate) fn preflight(path: &Path, package: Option<&Path>, progress: &mut dyn Progress, check_bytes: bool) -> Result<()> {
    scan_tree(path, package, progress, check_bytes, None).map(|_| ())
}

#[derive(Default)]
struct TreeSize {
    bytes: u64,
    files: u64,
    copied_bytes: u64,
    copied_files: u64,
}

/// Validate even omitted entries. Only the files that reach the destination need space.
pub(crate) fn check_tree_copy(from: &Path, to: &Path, skip: Option<&Path>, before_unpack: Option<crate::data_folder::Space>) -> Result<()> {
    let size = scan_tree(from, None, &mut crate::task::NoProgress, false, skip)?;
    if before_unpack.is_some() {
        // The whole scratch tree is still present, but only the selected files are copied out of it.
        crate::mod_size::check(before_unpack, size.bytes + size.copied_bytes, size.files + size.copied_files)
    } else {
        crate::mod_size::room(to, 0, size.copied_bytes, false, size.copied_files)
    }
}

fn scan_tree(path: &Path, package: Option<&Path>, progress: &mut dyn Progress, check_bytes: bool, skip: Option<&Path>) -> Result<TreeSize> {
    let mut pending = vec![(path.to_path_buf(), 0, false)];
    let mut entries = 0;
    let mut size = TreeSize::default();
    while let Some((p, depth, omitted)) = pending.pop() {
        entries += 1;
        if entries > MAX_IMPORT_ENTRIES || depth > MAX_IMPORT_DEPTH {
            return Err(Error::new(ErrorCode::Refused, "Too many files or folders in this mod (limit: 10000 entries, 32 levels)."));
        }
        if p.to_str().is_none() {
            return Err(Error::invalid("Mod paths must be valid UTF-8; rename this file or folder first."));
        }
        let m = std::fs::symlink_metadata(&p).map_err(crate::util::io_at(&p, "reading"))?;
        if import_is_link(&m) || (!m.is_file() && !m.is_dir()) {
            return Err(Error::new(ErrorCode::Refused, format!("{}: links and special files are not allowed in a mod", p.display())));
        }
        if m.is_dir() {
            for e in std::fs::read_dir(&p).map_err(crate::util::io_at(&p, "reading"))? {
                let e = e?;
                let child = e.path();
                let omit = omitted || e.file_name().as_encoded_bytes().starts_with(b".") || (skip == Some(child.as_path()) && e.file_type()?.is_dir());
                pending.push((child, depth + 1, omit));
                if pending.len() + entries > MAX_IMPORT_ENTRIES {
                    return Err(Error::new(ErrorCode::Refused, "Too many files in this mod (limit: 10000 entries)."));
                }
            }
        } else if Some(p.as_path()) == package {
            check_file_size(m.len())?;
            if check_bytes { crate::mod_package::validate_with(&p, progress)?; }
        } else {
            check_file_size(m.len())?;
            check_memory_limit(&p, m.len())?;
            size.bytes += m.len();
            size.files += 1;
            if !omitted {
                size.copied_bytes += m.len();
                size.copied_files += 1;
            }
            if size.bytes > MAX_IMPORT_BYTES {
                return Err(mod_size_error());
            }
        }
    }
    #[cfg(feature = "zip")]
    if path.is_file() && path.extension().is_some_and(|s| s.eq_ignore_ascii_case("zip")) {
        validate_zip(path, progress, check_bytes)?;
    }
    // a 7z: its header (entry count, names, links, declared sizes); a rar is checked after a tool unpacked it
    if path.is_file() && path.extension().is_some_and(|s| s.eq_ignore_ascii_case("7z")) {
        crate::archive::validate_sevenz(path)?;
    }
    Ok(size)
}

pub(crate) fn mod_size_error() -> Error {
    limit_error("modSize", format!("Mod is too large (limit: {} GiB per file, {} GiB total).", MAX_IMPORT_FILE >> 30, MAX_IMPORT_BYTES >> 30))
}

pub(crate) fn check_file_size(size: u64) -> Result<()> {
    crate::mod_size::file_size(size).map_err(|_| mod_size_error())
}

pub(crate) fn expanded_error(kind: &str, limit: u64) -> Error {
    crate::mod_size::too_large(limit).with_detail(serde_json::json!({ "importLimit": kind, "limitMiB": limit >> 20 }))
}

#[cfg(feature = "zip")]
pub(crate) fn zip_password() -> Error {
    limit_error("zipPassword", "This zip needs a password. Extract it first, then drop the folder.")
}

pub(crate) fn download_limit(limit: u64) -> Error {
    Error::new(ErrorCode::Refused, format!("The file is over Kiln's {} GiB download limit.", limit >> 30))
        .with_detail(serde_json::json!({ "importLimit": "nexusDownload", "limitGiB": limit >> 30 }))
}

#[cfg(feature = "zip")]
pub(crate) fn zip_mismatch() -> Error {
    limit_error("zipMismatch", "The zip is damaged or an entry does not match its declared size.")
}

#[cfg(feature = "zip")]
pub(crate) fn copy_zip_entry(mut reader: impl std::io::Read, mut writer: impl std::io::Write, declared: u64,
                             progress: &mut dyn Progress, action: &str) -> Result<()> {
    use std::io::ErrorKind;
    let mut buf = [0; 64 << 10];
    let mut done = 0u64;
    loop {
        let want = (declared - done).saturating_add(1).min(buf.len() as u64) as usize;
        let n = match reader.read(&mut buf[..want]) {
            Ok(0) if done == declared => return Ok(()),
            Ok(n) if n == 0 || n as u64 > declared - done => return Err(zip_mismatch()),
            Ok(n) => n,
            Err(e) if e.kind() == ErrorKind::Interrupted => continue,
            Err(e) if matches!(e.kind(), ErrorKind::InvalidData | ErrorKind::UnexpectedEof) => return Err(zip_mismatch()),
            Err(e) => return Err(e.into()),
        };
        done += n as u64;
        crate::task::bytes(progress, action, done, n)?;
        writer.write_all(&buf[..n])?;
    }
}

/// Check the complete central directory on the same open file that will be unpacked.
#[cfg(feature = "zip")]
pub(crate) fn checked_zip(path: &Path) -> Result<(zip::ZipArchive<std::fs::File>, u64)> {
    checked_zip_with_limit(path, MAX_IMPORT_FILE)
}

/// A server pack may hold several 64 GiB mods. Only the outer container gets the pack limit.
#[cfg(feature = "zip")]
pub(crate) fn checked_server_zip(path: &Path) -> Result<(zip::ZipArchive<std::fs::File>, u64)> {
    let m = std::fs::symlink_metadata(path).map_err(crate::util::io_at(path, "reading"))?;
    if path.to_str().is_none() || import_is_link(&m) || !m.is_file() {
        return Err(Error::invalid("The modpack must be a regular file with a valid UTF-8 path."));
    }
    checked_zip_with_limit(path, crate::modpack::MAX_DOWNLOAD)
}

/// Check the complete central directory on the same open file that will be unpacked.
#[cfg(feature = "zip")]
fn checked_zip_with_limit(path: &Path, max_packed: u64) -> Result<(zip::ZipArchive<std::fs::File>, u64)> {
    let entries = || limit_error("zipEntries", "Too many files in this zip (limit: 10,000 entries).");
    if crate::modpack::check::claimed_entries(path).is_some_and(|n| n > MAX_IMPORT_ENTRIES as u64) {
        return Err(entries());
    }
    let file = std::fs::File::open(path)?;
    let packed = file.metadata()?.len();
    if packed > max_packed {
        return Err(if max_packed == MAX_IMPORT_FILE { mod_size_error() } else { download_limit(max_packed) });
    }
    let limit = crate::mod_size::expanded(packed);
    let mut a = zip::ZipArchive::new(file)
        .map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", path.display())))?;
    if a.len() > MAX_IMPORT_ENTRIES { return Err(entries()); }
    let mut names = std::collections::HashSet::with_capacity(a.len());
    let mut total = 0u64;
    for i in 0..a.len() {
        let e = a.by_index_data(i).map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?;
        let name = e.name().map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?.replace('\\', "/");
        let relative = crate::bundle::safe_rel_path(name.trim_end_matches('/'))?;
        let rel = Path::new(relative);
        if e.encrypted() {
            return Err(zip_password());
        }
        if e.is_symlink() || e.unix_mode().is_some_and(|mode| !matches!(mode & 0o170000, 0 | 0o040000 | 0o100000))
            || rel.components().count() > MAX_IMPORT_DEPTH {
            return Err(limit_error("zipPaths", "The zip contains a link, special file or path deeper than 32 levels."));
        }
        if rel.file_name().and_then(|n| n.to_str()).is_some_and(|n| n.eq_ignore_ascii_case(MODPACK_MANIFEST)) && rel.components().count() != 1 {
            return Err(Error::new(ErrorCode::ConsentRequired, "A wrapped modpack needs its own consent flow; use a zip with kiln-modpack.json at its root."));
        }
        if !names.insert(crate::modpack::pack::fold_name(relative)) || relative.split('/').any(crate::modpack::pack::windows_device) {
            return Err(Error::invalid(format!("duplicate or reserved zip path: {}", rel.display())));
        }
        if e.is_dir() && e.size() != 0 { return Err(zip_mismatch()); }
        check_memory_limit(rel, e.size())?;
        check_file_size(e.size())?;
        total = total.saturating_add(e.size());
        if total > limit { return Err(expanded_error("zipSize", limit)); }
    }
    if a.has_duplicate_names() || a.has_overlapping_entries().map_err(|e| Error::invalid(e.to_string()))? {
        return Err(Error::invalid("duplicate or overlapping entries in release zip"));
    }
    Ok((a, total))
}

#[cfg(feature = "zip")]
fn validate_zip(path: &Path, progress: &mut dyn Progress, check_bytes: bool) -> Result<()> {
    let (mut a, _) = checked_zip(path)?;
    if check_bytes {
        for i in 0..a.len() {
            let e = a.by_index(i).map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?;
            let declared = e.size();
            copy_zip_entry(e, std::io::sink(), declared, progress, "Checking zip")?;
        }
    }
    Ok(())
}

/// Serialize quick operations across threads and launcher processes. Keep the lock file: unlinking a held lock
/// would let another process lock a different inode. Profile/game writes themselves use atomic replacement.
pub(crate) fn lock(dirs: &DataDirs) -> Result<QuickLock> {
    std::fs::create_dir_all(&dirs.root)?;
    let f = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(dirs.root.join("quick.lock"))?;
    // what runs under this lock writes mods' folders and the game's profile file: a background cook stops for it
    let asked = crate::give_way::ask(&dirs.root);
    f.lock()?;
    Ok(QuickLock(crate::util::LockedFile(f), asked))
}

/// The quick flow's lock ([`hold`], [`try_hold`]), released when dropped.
#[derive(Debug)]
pub struct QuickLock(#[allow(dead_code)] crate::util::LockedFile, #[allow(dead_code)] crate::give_way::Asked);

/// Holds the data folder the way an add, a roll back or a DLL replacement does (`quick.lock`), waiting for one that
/// runs. The launcher's own writes of the game's profile.json (a profile page's save, an activation) take it, so they
/// never write native.json and profile.json beside an add that does the same.
pub fn hold(dirs: &DataDirs) -> Result<QuickLock> {
    lock(dirs)
}

/// [`hold`] without waiting: None while an add or another quick operation (this process or another one) runs. The
/// launcher's profile watcher looks again at its next round instead of writing the game's profile.json beside it.
pub fn try_hold(dirs: &DataDirs) -> Result<Option<QuickLock>> {
    std::fs::create_dir_all(&dirs.root)?;
    let f = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(dirs.root.join("quick.lock"))?;
    match f.try_lock() {
        Ok(()) => Ok(Some(QuickLock(crate::util::LockedFile(f), crate::give_way::ask(&dirs.root)))),
        Err(std::fs::TryLockError::WouldBlock) => Ok(None),
        Err(std::fs::TryLockError::Error(e)) => Err(e.into()),
    }
}

/// Names a browser gives a download until it is done: the finished file gets another name, so these are never waited for.
const PARTIAL_DOWNLOAD: [&str; 5] = [".crdownload", ".part", ".partial", ".download", ".opdownload"];

/// How long [`wait_until_ready`] waits for one file at most.
const READY_WAIT: std::time::Duration = std::time::Duration::from_secs(5);

/// Waits until each picked or dropped file can be read and has stopped changing: not there yet, held by another
/// program (Windows' sharing violation, os error 32: a browser finishing the download, an antivirus scan) or written
/// within the last second and still growing. Tried again with a growing pause for [`READY_WAIT`]; then refused with
/// "still downloading or being scanned". A browser's partial download (`.crdownload`, `.part`, ...) is refused at once.
pub fn wait_until_ready(paths: &[PathBuf], progress: &mut dyn Progress) -> Result<()> {
    for p in paths {
        let name = p.file_name().map(|n| n.to_string_lossy().to_lowercase()).unwrap_or_default();
        let still = |why: &str| Error::new(ErrorCode::Refused, format!(
            "{} is still downloading or being scanned ({why}). Wait until the download has finished, then add it again.", p.display()));
        if PARTIAL_DOWNLOAD.iter().any(|s| name.ends_with(s)) {
            return Err(still("the browser has not finished it"));
        }
        let started = std::time::Instant::now();
        let mut pause = std::time::Duration::from_millis(150);
        let mut said = false;
        let mut last: Option<(u64, Option<std::time::SystemTime>)> = None;
        loop {
            let why = match ready_now(p, &mut last) {
                Ready::Yes => break,
                Ready::No(why) => why,
                Ready::Fail(e) => return Err(e),
            };
            if started.elapsed() >= READY_WAIT {
                let e = still(why);
                // a path that never appeared stays "not found" for callers that tell that apart
                return Err(if why == "not there yet" { Error { code: ErrorCode::NotFound, ..e } } else { e });
            }
            if !said {
                said = true;
                progress.report(None, &format!("waiting for {} ({why})", p.display()));
            }
            std::thread::sleep(pause);
            pause = (pause * 2).min(std::time::Duration::from_millis(1200));
        }
    }
    Ok(())
}

enum Ready {
    Yes,
    /// Not yet, and why (for the message).
    No(&'static str),
    Fail(Error),
}

fn ready_now(p: &Path, last: &mut Option<(u64, Option<std::time::SystemTime>)>) -> Ready {
    let m = match std::fs::symlink_metadata(p) {
        Ok(m) if import_is_link(&m) || (!m.is_file() && !m.is_dir()) => {
            return Ready::Fail(Error::new(ErrorCode::Refused, format!("{}: links and special files are not allowed in a mod", p.display())));
        }
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ready::No("not there yet"),
        Err(e) if e.raw_os_error() == Some(32) && cfg!(windows) => return Ready::No("another program holds it"),
        Err(e) => return Ready::Fail(crate::util::io_at(p, "reading")(e)),
    };
    if m.is_dir() {
        return Ready::Yes;
    }
    if let Err(e) = std::fs::File::open(p) {
        return match e.raw_os_error() {
            Some(32 | 33) if cfg!(windows) => Ready::No("another program holds it"),
            _ if e.kind() == std::io::ErrorKind::NotFound => Ready::No("not there yet"),
            _ => Ready::Fail(crate::util::io_at(p, "reading")(e)),
        };
    }
    let now = (m.len(), m.modified().ok());
    // written within the last second: the same size and time a moment later, or it is still being written
    let fresh = now.1.and_then(|t| t.elapsed().ok()).is_some_and(|age| age < std::time::Duration::from_secs(1));
    if fresh && *last != Some(now) {
        *last = Some(now);
        return Ready::No("its size is still changing");
    }
    Ready::Yes
}

/// How long an add waits before it writes the game's profile.json a second time (put_in_profile).
const REFRESH_RETRY: std::time::Duration = std::time::Duration::from_millis(400);

/// The add's write of the game's profile.json ([`profile::refresh_active`]), tried once more after [`REFRESH_RETRY`]
/// before the add is undone: a file another program holds for a moment (an antivirus scan, another Kiln writer) is
/// usually free by then.
fn refresh_for_add(dirs: &DataDirs, install: &GameInstall, progress: &mut dyn Progress) -> Result<Option<profile::Activation>> {
    let once = |progress: &mut dyn Progress| {
        #[cfg(test)]
        if refresh_fault(&dirs.root) {
            return Err(Error::new(ErrorCode::NotFound, "The system cannot find the file specified. (os error 2)"));
        }
        profile::refresh_with(dirs, install, progress)
    };
    match once(progress) {
        Ok(a) => Ok(a),
        Err(e) if e.code == ErrorCode::Canceled || is_disk_space_error(&e) => Err(e),
        Err(e) => {
            progress.report(None, &format!("writing the game's profile.json again ({})", e.message));
            std::thread::sleep(REFRESH_RETRY);
            once(progress)
        }
    }
}

/// Tests: how many of the next profile.json writes of an add fail, for one data folder.
#[cfg(test)]
static REFRESH_FAULTS: std::sync::Mutex<Vec<(std::path::PathBuf, usize)>> = std::sync::Mutex::new(Vec::new());

#[cfg(test)]
fn refresh_fault(root: &Path) -> bool {
    let mut f = REFRESH_FAULTS.lock().unwrap_or_else(|e| e.into_inner());
    match f.iter_mut().find(|(r, n)| r == root && *n > 0) {
        Some((_, n)) => {
            *n -= 1;
            true
        }
        None => false,
    }
}

fn has_profiles(dirs: &DataDirs) -> Result<bool> {
    match std::fs::read_dir(dirs.profiles()) {
        Ok(mut rd) => rd.next().transpose().map(|e| e.is_some()).map_err(Error::from),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e.into()),
    }
}

/// The name of the profile made for a first-time player.
pub const DEFAULT_PROFILE: &str = "My mods";

const MODPACK_MANIFEST: &str = "kiln-modpack.json";

/// One profile entry an add changed: new to the profile (`before` None), another version replaced, or the same one
/// switched on. [`revert`] puts `before` back.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfileChange {
    pub kind: ModKind,
    pub before: Option<ProfileMod>,
    pub after: ProfileMod,
}

/// A library entry in the profile, with its display name.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AddedMod {
    pub kind: ModKind,
    pub id: String,
    pub version: String,
    pub hash: String,
    pub name: String,
}

/// A mod an added mod requires that the profile does not have (enabled).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MissingMod {
    pub id: String,
    /// The version range asked for ("*": any).
    pub range: String,
    /// The id of the mod that requires it.
    pub by: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AddReport {
    /// What the library took (and skipped).
    pub import: ImportReport,
    /// The profile the mods went into; None when nothing could be added, or when profiles exist but none is active in
    /// this game (the files are then only in the library).
    pub profile_id: Option<String>,
    pub profile_name: Option<String>,
    /// "My mods" was made now (and activated).
    pub created: bool,
    /// Now in the profile and enabled: new, another version, or switched on.
    pub added: Vec<AddedMod>,
    /// Already in the profile as they are.
    pub already: Vec<AddedMod>,
    /// What [`revert`] puts back.
    pub changes: Vec<ProfileChange>,
    /// The game's profile.json was written now.
    pub applied: bool,
    /// The game runs: the profile is saved and applies at the next start (Play writes it again first).
    pub running: bool,
    pub activation: Option<Activation>,
    /// Mods the added ones require that the profile lacks.
    pub missing: Vec<MissingMod>,
    /// Modpack zips among the paths: not imported, they need the player's consent (`modpack::install`).
    pub modpacks: Vec<String>,
    /// The game had no active profile (Kiln was uninstalled and installed again): `profile_id` was active here before
    /// and is active again, so the added mods load at the next start.
    pub resumed: bool,
    /// The mods reached the Library only, and why, in words for the player. None when they went into a profile.
    pub library_only: Option<String>,
    /// What the add did in the profile besides adding, in words for the player: another mod's entry replaced (Kiln
    /// takes them for one mod), a second copy of the same DLL switched off, an XHL-Core build kept.
    #[serde(default)]
    pub notices: Vec<String>,
    /// (0.2.0-dev.32.17) "Remove replaced versions" on ([`crate::replaced`]): the earlier versions this add removed from
    /// the Library (the ones it replaced and kept copies this update pushed past retention, once unused).
    #[serde(default)]
    pub removed_from_library: Vec<AddedMod>,
    /// (0.2.0-dev.32.17) The earlier versions it could not remove now, with the reason; they stay in the Library, and
    /// `notices` says so.
    #[serde(default)]
    pub not_removed: Vec<crate::replaced::NotRemoved>,
}

/// The profile [`add`] puts mods into.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Target {
    pub profile: Profile,
    /// Made now ("My mods").
    pub created: bool,
    /// The activation that made it active (only when created or resumed).
    pub activation: Option<Activation>,
    /// The profile the game had before Kiln was reinstalled, activated again.
    pub resumed: bool,
}

fn mods_of(m: &mut ProfileMods, k: ModKind) -> &mut Vec<ProfileMod> {
    m.list_mut(k)
}

fn kiln_in_game(install: &GameInstall) -> Result<()> {
    if install.kind != GameKind::Client {
        return Err(Error::invalid("mods are added to a game client's profile; a server takes them on its Mods page"));
    }
    if !install.path.join(crate::paths::game::KILN).is_dir() {
        return Err(Error::new(ErrorCode::Unsupported, "Kiln is not in this game yet: install it first."));
    }
    Ok(())
}

/// What the game's profile.json names: Ok(Some) a profile of this data folder, Ok(None) no profile.json, Err(()) a
/// profile.json this data folder does not know (another launcher or kilnctl data folder: left alone).
fn active_here(dirs: &DataDirs, install: &GameInstall) -> Result<std::result::Result<Option<Profile>, ()>> {
    match profile::read_game_profile(&install.path)? {
        None => Ok(Ok(None)),
        Some(f) => match profile::get(dirs, &f.id) {
            // the same id in another data folder (profile::game_profile_owner) is not this folder's profile
            Ok(p) if profile::file_is_here(dirs, install, &f) => Ok(Ok(Some(p))),
            Ok(_) => Ok(Err(())),
            Err(e) if e.code == ErrorCode::NotFound => Ok(Err(())),
            Err(e) => Err(e),
        },
    }
}

/// What `path` leads to, links followed, as the game opens it. None: nothing is there (a link to nothing, a link to
/// itself), so the game reads nothing there either.
fn behind(path: &Path) -> Result<Option<std::fs::Metadata>> {
    #[cfg(unix)]
    const LINK_LOOP: i32 = libc::ELOOP;
    #[cfg(windows)]
    const LINK_LOOP: i32 = windows_sys::Win32::Foundation::ERROR_CANT_RESOLVE_FILENAME as i32;
    match std::fs::metadata(path) {
        Ok(m) => Ok(Some(m)),
        Err(e) if matches!(e.kind(), std::io::ErrorKind::NotFound | std::io::ErrorKind::NotADirectory)
            || e.raw_os_error() == Some(LINK_LOOP) => Ok(None),
        Err(e) => Err(crate::util::io_at(path, "reading")(e)),
    }
}

/// Copies a settings folder with what its links (symlinks, junctions) lead to: the copy holds plain files and folders
/// only. (`util::copy_tree` refuses links; here that would keep a player whose settings work out of the launcher.)
/// `way`: the real paths of the folders being copied and of the copy itself. One of them met again is a loop and is
/// left out. So is what is neither a file nor a folder (a pipe): opening it could wait forever.
fn copy_settings(from: &Path, to: &Path, way: &mut Vec<PathBuf>) -> Result<()> {
    let real = crate::data_folder::canonical(from);
    if way.contains(&real) {
        return Ok(());
    }
    std::fs::create_dir_all(to).map_err(crate::util::io_at(to, "creating"))?;
    way.push(real);
    for e in std::fs::read_dir(from).map_err(crate::util::io_at(from, "reading"))? {
        let e = e.map_err(crate::util::io_at(from, "reading"))?;
        let name = e.file_name();
        let (src, dst) = (e.path(), to.join(&name));
        match behind(&src)? {
            Some(m) if m.is_dir() => copy_settings(&src, &dst, way)?,
            Some(m) if m.is_file() => {
                // Leave lock files (e.g. .ini.lock) out: they are transient runtime guards, not player settings.
                if name.to_string_lossy().to_ascii_lowercase().ends_with(".lock") {
                    continue;
                }
                std::fs::copy(&src, &dst).map_err(crate::util::io_at(&src, "copying"))?;
            }
            _ => {}
        }
    }
    way.pop();
    Ok(())
}

/// Copies the game's `kiln/config` (key bindings, HUD layout, the mods' settings, which native mods are off) into
/// `to`, the empty config folder of a new "My mods". A game without a profile reads `kiln/config`, a profile its own
/// folder only: without this the player finds everything at its default. The originals stay.
fn take_settings_along(install: &GameInstall, to: &Path) -> Result<()> {
    let from = install.path.join(crate::paths::game::CONFIG);
    let copy = || -> Result<()> {
        if !behind(&from)?.is_some_and(|m| m.is_dir()) {
            return Ok(());
        }
        let copied = copy_settings(&from, to, &mut vec![crate::data_folder::canonical(to)]);
        // a copy keeps a read-only mark: the settings must stay savable, and a half-made profile removable
        let writable = crate::util::make_tree_writable(to);
        copied?;
        writable?;
        crate::durable::flush_contents(to)
    };
    copy().map_err(|e| Error {
        message: format!("Kiln could not copy your settings into a new profile ({}). Nothing changed: the game still uses \
            your settings. Check that this file or folder opens and that the disk is not full, then start the launcher \
            again.", e.message.trim_end_matches('.')),
        ..e
    })
}

/// Makes "My mods" (every drop-in folder on), gives it the settings the game reads now ([`take_settings_along`]) and
/// activates it. Cleanup failures are reported; an in-use backing profile is kept when the game started during
/// activation.
fn create_default(dirs: &DataDirs, install: &GameInstall) -> Result<Target> {
    let made = profile::create(dirs, DEFAULT_PROFILE, None)?;
    let id = made.id.clone();
    // copy path mode puts a second copy into the game: with the profile gone, a later "My mods" would take it for newer
    // settings. One that was there before is not ours to remove.
    let in_game = install.path.join(crate::paths::game::COPY_PROFILES).join(&id);
    let ours = std::fs::symlink_metadata(&in_game).is_err();
    let undo = |e: Error| {
        let e = cleanup_created(dirs, install, &id, e);
        if ours && !dirs.profile(&id).exists() {
            let _ = std::fs::remove_dir_all(&in_game);
        }
        e
    };
    let mut p = made;
    // what loaded before (the legacy layout loads every drop-in folder) keeps loading
    p.dropins = ModKind::ALL.into_iter().filter(|k| *k != ModKind::Xhl).collect();
    let p = profile::save(dirs, &p).map_err(undo)?;
    take_settings_along(install, &dirs.profile(&p.id).join("config")).map_err(undo)?;
    let a = profile::activate_locked(dirs, &p.id, install).map_err(undo)?;
    Ok(Target { profile: p, created: true, activation: Some(a), resumed: false })
}

fn rollback_error(mut original: Error, rollback: Error) -> Error {
    original.message = format!("{}; rollback failed: {}", original.message, rollback.message);
    original
}

fn cleanup_created(dirs: &DataDirs, install: &GameInstall, id: &str, error: Error) -> Error {
    let cleanup = || -> Result<()> {
        if profile::read_game_profile(&install.path)?.is_some_and(|f| f.id == id) {
            // If the game started, keep its backing profile rather than deleting data it is using.
            profile::deactivate_locked(dirs, install, "quick::cleanup_created")?;
        }
        std::fs::remove_dir_all(dirs.profile(id))?;
        Ok(())
    };
    match cleanup() { Ok(()) => error, Err(e) => rollback_error(error, e) }
}

/// The profile the launcher remembers for this game while none is active in it: `<data>/installs/<id>.active.json`
/// names the profile that was activated last. Uninstalling Kiln leaves that record (and the profile) alone while
/// `kiln/profile.json` goes with the game's Kiln files, so after a reinstall it is what the player was playing. A
/// deliberate "No profile" (`profile::deactivate`) removes the record: nothing is remembered then. Only a profile that
/// still exists counts.
fn remembered(dirs: &DataDirs, install: &GameInstall) -> Option<Profile> {
    let a: Activation = crate::util::read_json(&dirs.installs().join(format!("{}.active.json", install.id))).ok().flatten()?;
    (a.game_id == install.id).then(|| profile::get(dirs, &a.profile_id).ok()).flatten()
}

/// Where a drop goes in a game.
enum Dest {
    /// The game's active profile.
    Active(Profile),
    /// No profile in this data folder at all: "My mods" is made and activated.
    Make,
    /// Profiles exist and none is active in the game, but this one was before: activated again.
    Resume(Profile),
    /// Only the Library takes it. Why, for the player.
    Library(String),
}

fn destination(dirs: &DataDirs, install: &GameInstall) -> Result<Dest> {
    Ok(match active_here(dirs, install)? {
        Ok(Some(p)) => Dest::Active(p),
        Err(()) => Dest::Library("This game runs a profile from another Kiln data folder, so the mod is only in your Library. \
            Add it to a profile of this launcher to play with it.".into()),
        Ok(None) if !has_profiles(dirs)? => Dest::Make,
        Ok(None) => match remembered(dirs, install) {
            Some(p) => Dest::Resume(p),
            None => Dest::Library("No profile is active in this game, so the mod is only in your Library. \
                Add it to a profile to play with it.".into()),
        },
    })
}

#[cfg(feature = "datapack-links")]
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DatapackTarget {
    kind: DatapackTargetKind,
    profile_id: Option<String>,
    profile_name: Option<String>,
    previous: Option<ProfileMod>,
}

#[cfg(feature = "datapack-links")]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum DatapackTargetKind { Active, Resume, New, Library }

#[cfg(feature = "datapack-links")]
impl DatapackTarget {
    fn of(dest: &Dest, id: &str) -> Self {
        let (kind, profile) = match dest {
            Dest::Active(p) => (DatapackTargetKind::Active, Some(p)),
            Dest::Resume(p) => (DatapackTargetKind::Resume, Some(p)),
            Dest::Make => (DatapackTargetKind::New, None),
            Dest::Library(_) => (DatapackTargetKind::Library, None),
        };
        Self {
            kind,
            profile_id: profile.map(|p| p.id.clone()),
            profile_name: profile.map(|p| p.name.clone()).or_else(|| (kind == DatapackTargetKind::New).then(|| DEFAULT_PROFILE.into())),
            previous: profile.and_then(|p| p.mods.kiln.iter().find(|m| m.id == id)).cloned(),
        }
    }
}

#[cfg(feature = "datapack-links")]
fn datapack_id_available(dirs: &DataDirs, id: &str) -> Result<()> {
    crate::datapack::validate_id(id)?;
    // A link never chooses a path, but an existing library ancestor must not redirect the generated files.
    // Check on every target review and again under quick.lock immediately before each import/profile write.
    let mut path = dirs.root.clone();
    for component in ["library", "kiln", id] {
        match std::fs::symlink_metadata(&path) {
            Ok(meta) => {
                if import_is_link(&meta) || !meta.is_dir() {
                    return Err(Error::new(ErrorCode::Refused, "The data pack's library path contains a link or is not a folder."));
                }
                for entry in std::fs::read_dir(&path)? {
                    let name = entry?.file_name();
                    if let Some(name) = name.to_str()
                        && name.eq_ignore_ascii_case(component) && name != component
                    {
                        return Err(Error::new(ErrorCode::Conflict, "The data pack's library path has a Windows case alias. Rename that folder before importing."));
                    }
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(crate::util::io_at(&path, "reading")(e)),
        }
        path.push(component);
    }
    match std::fs::symlink_metadata(&path) {
        Ok(meta) => {
            if import_is_link(&meta) || !meta.is_dir() {
                return Err(Error::new(ErrorCode::Refused, "The data pack's library folder is a link or is not a folder."));
            }
            let mut names = std::collections::HashSet::new();
            for entry in std::fs::read_dir(&path)? {
                let entry = entry?;
                let meta = std::fs::symlink_metadata(entry.path())?;
                if import_is_link(&meta) || (!meta.is_file() && !meta.is_dir()) {
                    return Err(Error::new(ErrorCode::Refused, "The data pack's library versions contain a link or special file."));
                }
                if !names.insert(entry.file_name().to_string_lossy().to_ascii_lowercase()) {
                    return Err(Error::new(ErrorCode::Conflict, "The data pack's library versions have a Windows case collision."));
                }
            }
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(crate::util::io_at(&path, "reading")(e)),
    }
    for (folder, entry) in library::records(dirs, ModKind::Kiln) {
        if entry.id == id && !crate::manifest::read_kiln(&folder)?.entry_assembly.is_empty() {
            return Err(Error::new(ErrorCode::Conflict, "An installed mod uses this ID and contains code. Choose a different mod ID in the generator."));
        }
    }
    Ok(())
}

#[cfg(feature = "datapack-links")]
pub fn datapack_target(dirs: &DataDirs, install: &GameInstall, id: &str) -> Result<DatapackTarget> {
    kiln_in_game(install)?;
    datapack_id_available(dirs, id)?;
    Ok(DatapackTarget::of(&destination(dirs, install)?, id))
}

fn needs_activation(dest: &Dest) -> bool {
    matches!(dest, Dest::Make | Dest::Resume(_))
}

fn running_error(dest: &Dest) -> Error {
    let what = match dest {
        Dest::Resume(p) => format!("Kiln turns {} back on in the game folder", p.name),
        _ => "the new profile is activated in the game folder".to_string(),
    };
    Error::new(ErrorCode::GameRunning, format!("Close the game first: {what}."))
}

/// Makes the profile active again (the game's profile.json is gone). Failing, the caller falls back to the Library.
fn resume(dirs: &DataDirs, install: &GameInstall, p: Profile) -> std::result::Result<Target, (Profile, Error)> {
    match profile::activate_locked(dirs, &p.id, install) {
        Ok(a) => Ok(Target { profile: p, created: false, activation: Some(a), resumed: true }),
        Err(e) => Err((p, e)),
    }
}

/// The profile the simple flow uses in a game: the active one; else, when this data folder has no profile at all, a
/// new "My mods", activated; else the profile the launcher remembers for the game (see [`remembered`]), activated
/// again. None when profiles exist but none is active here and none is remembered, or the game's profile.json names a
/// profile of another data folder: those players chose that, and are left alone.
pub fn ensure_default(dirs: &DataDirs, install: &GameInstall) -> Result<Option<Target>> {
    let running = crate::proc::check_game(install)?.is_some();
    ensure_default_with(dirs, install, running)
}

/// [`ensure_default`] with the game's running state given (tests).
pub fn ensure_default_with(dirs: &DataDirs, install: &GameInstall, running: bool) -> Result<Option<Target>> {
    kiln_in_game(install)?;
    let _lock = lock(dirs)?;
    let dest = destination(dirs, install)?;
    if needs_activation(&dest) && running {
        return Err(running_error(&dest));
    }
    match dest {
        Dest::Active(p) => Ok(Some(Target { profile: p, created: false, activation: None, resumed: false })),
        Dest::Library(_) => Ok(None),
        Dest::Make => create_default(dirs, install).map(Some),
        Dest::Resume(p) => resume(dirs, install, p).map(Some).or_else(|(_, e)| if e.code == ErrorCode::GameRunning { Err(e) } else { Ok(None) }),
    }
}

/// After Kiln is installed into a game (a reinstall after an uninstall): the profile the launcher remembers for the game
/// is made the active one again, so the player's mods load without a step. Ok(None): nothing to do (a profile is
/// active, none is remembered, or `profile.json` names a profile of another data folder). Refused (GameRunning) while
/// the game runs, like any activation. An active profile is written again when it renders differently for the runtime
/// the game has now (an update or a rollback: a path form an older core refuses, profile::render), so a start from
/// Steam does not boot with a file the installed core calls invalid; its activation is returned too (what it kept in the
/// game folder belongs in the install's result), as is profile::refresh_active's report for a current file. A dedicated
/// server resumes no remembered profile, but its active one follows its runtime the same way.
pub fn resume_active(dirs: &DataDirs, install: &GameInstall) -> Result<Option<Activation>> {
    if install.kind != GameKind::Client {
        if !install.path.join(crate::paths::game::KILN).is_dir() {
            return Err(Error::new(ErrorCode::Unsupported, "Kiln is not in this game yet: install it first."));
        }
        let _lock = lock(dirs)?;
        return profile::refresh_active(dirs, install);
    }
    kiln_in_game(install)?;
    let _lock = lock(dirs)?;
    match destination(dirs, install)? {
        Dest::Resume(p) => profile::activate_locked(dirs, &p.id, install).map(Some),
        Dest::Active(_) => profile::refresh_active(dirs, install),
        _ => Ok(None),
    }
}

/// A modpack: a folder or zip with kiln-modpack.json at its root.
pub fn is_modpack(path: &Path) -> bool {
    if path.is_dir() {
        return path.join(MODPACK_MANIFEST).is_file();
    }
    path.to_string_lossy().to_lowercase().ends_with(".zip") && zip_has(path, MODPACK_MANIFEST)
}

fn contains_modpack(path: &Path) -> Result<bool> {
    let mut pending = vec![path.to_path_buf()];
    while let Some(dir) = pending.pop() {
        for e in std::fs::read_dir(&dir)? {
            let e = e?;
            let ty = e.file_type()?;
            if ty.is_file() && e.file_name().eq_ignore_ascii_case(MODPACK_MANIFEST) { return Ok(true); }
            if ty.is_dir() { pending.push(e.path()); }
        }
    }
    Ok(false)
}

#[cfg(feature = "zip")]
fn zip_has(zip: &Path, name: &str) -> bool {
    let Ok(f) = std::fs::File::open(zip) else { return false };
    let Ok(a) = zip::ZipArchive::new(f) else { return false };
    // Windows resolves manifest names without regard to case, unlike a zip's by_name lookup.
    a.file_names().filter_map(|n| n.ok()).any(|n| n.replace('\\', "/").eq_ignore_ascii_case(name))
}

#[cfg(not(feature = "zip"))]
fn zip_has(_zip: &Path, _name: &str) -> bool {
    false
}

/// Puts `refs` into `mods` (enabled; another version of the same mod is replaced). Returns the changes, the refs that
/// were in already as they are, and what the player is told besides ([`AddReport::notices`]):
/// - an entry replaced by one with another name: Kiln takes the two for one mod, which may not be what they are;
/// - a Kiln-made native that brings the same proxy DLL as another enabled Kiln-made native (the same bytes, or another
///   copy of the same package, as one dev.23 named after its version): only one of them stays on, the one with the
///   package's files, else the one added now. A native with its author's own native.json is never switched off;
/// - XHL-Core that came with another mod's package does not replace the enabled XHL-Core with an older build, or with
///   a build of unknown age; XHL-Core dropped on its own does (the player's choice).
pub(crate) fn merge_with_opt_outs(
    dirs: &DataDirs,
    mods: &mut ProfileMods,
    opt_outs: &mut Vec<String>,
    refs: &[LibraryRef],
) -> (Vec<ProfileChange>, Vec<LibraryRef>, Vec<String>) {
    let (mut changes, mut already, mut notices) = (Vec::new(), Vec::new(), Vec::new());
    let name = |r: &LibraryRef| library::record(dirs, r).ok().and_then(|x| x.name).filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone());
    let lref = |kind: ModKind, m: &ProfileMod| LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let mut expanded = refs.to_vec();
    let exp = crate::companions::expand_with_opt_outs(dirs, mods, opt_outs, &mut expanded);
    for r in &expanded {
        let list = mods_of(mods, r.kind);
        let opted_out = crate::companions::is_opted_out(opt_outs, r.kind, &r.id);
        let keep_off = exp.keep_off.contains(&(r.kind, r.id.clone())) && (opted_out || list.iter().any(|m| m.id == r.id && !m.enabled));
        let after = ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: !keep_off };
        if !keep_off && opted_out {
            crate::companions::clear_opt_out(opt_outs, r.kind, &r.id);
        }
        if keep_off {
            notices.push(format!("{}:{} stays switched off in this profile. Turn it on in Mods when you want it.", r.kind.as_str(), r.id));
            if list.contains(&after) { continue; }
        }
        match list.iter().position(|m| m.id == r.id) {
            Some(i) if list[i] == after => { already.push(r.clone()); continue; }
            Some(i) => {
                let old_ref = lref(r.kind, &list[i]);
                if r.kind == ModKind::Native && generated_proxy(dirs, r).is_some()
                    && library::path_of(dirs, &old_ref).ok().and_then(|p| crate::manifest::read_native(&p).ok())
                        .is_some_and(|m| !m.description.as_deref().is_some_and(|d| d.starts_with("Generated by Kiln from ")))
                {
                    notices.push(format!("{} stays as selected: its author supplied native.json. {} has the same inferred id ({}), so it is only in your Library.",
                        name(&old_ref), name(r), r.id));
                    continue;
                }
                if r.kind == ModKind::Native && list[i].enabled
                    && generated_proxy(dirs, r).zip(generated_proxy(dirs, &old_ref))
                        .is_some_and(|(new, old)| new.lone && !old.lone && new.sha == old.sha && new.file.eq_ignore_ascii_case(&old.file))
                {
                    notices.push(format!("{} stays enabled with the files of its package: {} is the same DLL alone, now in your Library.", name(&old_ref), name(r)));
                    continue;
                }
                if let Some(why) = keep_xhl_core(r, &list[i], refs, &name) {
                    notices.push(why);
                    continue;
                }
                let (old, new) = (name(&lref(r.kind, &list[i])), name(r));
                if library::package_stem(&old) != library::package_stem(&new) {
                    notices.push(format!("{new} took the place of {old}: Kiln reads the two as one mod ({} {}). Undo puts {old} back.", r.kind.as_str(), r.id));
                }
                let before = std::mem::replace(&mut list[i], after.clone());
                changes.push(ProfileChange { kind: r.kind, before: Some(before), after });
            }
            None => {
                list.push(after.clone());
                changes.push(ProfileChange { kind: r.kind, before: None, after });
            }
        }
        // one copy of a proxy DLL runs
        if r.kind != ModKind::Native { continue; }
        let Some(new) = generated_proxy(dirs, r) else { continue };
        let others: Vec<ProfileMod> = mods.native.iter().filter(|m| m.enabled && m.id != r.id).cloned().collect();
        for other in others {
            let o = lref(ModKind::Native, &other);
            let Some(old) = generated_proxy(dirs, &o) else { continue };
            let (new_name, old_name) = (name(r), name(&o));
            let same_bytes = old.sha == new.sha;
            if !old.file.eq_ignore_ascii_case(&new.file)
                || !(same_bytes || library::package_stem(&old_name) == library::package_stem(&new_name)) { continue; }
            if new.lone && !old.lone {
                // the DLL alone, next to its package with the files it reads: the package's copy stays on
                if let Some(m) = mods.native.iter_mut().find(|m| m.id == r.id) { m.enabled = false; }
                if let Some(c) = changes.iter_mut().rev().find(|c| c.kind == ModKind::Native && c.after.id == r.id) { c.after.enabled = false; }
                notices.push(format!("{new_name} is in the profile switched off: {old_name} already runs the same {}, with the files of its package.", new.file));
                break;
            }
            if let Some(m) = mods.native.iter_mut().find(|m| m.id == other.id) { m.enabled = false; }
            changes.push(ProfileChange { kind: ModKind::Native, before: Some(other.clone()), after: ProfileMod { enabled: false, ..other } });
            notices.push(if same_bytes {
                format!("{old_name} is switched off: {new_name} brings the same {}, and both copies would load.", new.file)
            } else {
                format!("{old_name} is switched off: {new_name} is another copy of the same mod with its own {}, and both would load.", new.file)
            });
        }
    }
    if exp.warn {
        notices.extend(crate::companions::warnings(dirs, mods));
    }
    (changes, already, notices)
}

/// A native mod Kiln made from a DLL under a proxy name (its generated native.json): that DLL's file name and sha256,
/// and whether the folder is the DLL alone.
struct GeneratedProxy {
    file: String,
    sha: String,
    lone: bool,
}

fn generated_proxy(dirs: &DataDirs, r: &LibraryRef) -> Option<GeneratedProxy> {
    let folder = library::path_of(dirs, r).ok()?;
    let m: serde_json::Value = crate::util::read_json(&folder.join(crate::manifest::NATIVE_MANIFEST)).ok()??;
    if !m.get("description")?.as_str()?.starts_with("Generated by Kiln from ") { return None; }
    let primary = m.get("dlls")?.get(0)?.as_str()?;
    let file = Path::new(primary).file_name()?.to_str()?.to_string();
    if !crate::engines::is_proxy_name(&file) { return None; }
    let sha = crate::hash::sha256_file(&folder.join(primary)).ok()?.0;
    let lone = std::fs::read_dir(&folder).ok()?.count() <= 2;
    Some(GeneratedProxy { file, sha, lone })
}

/// Why the enabled XHL-Core stays instead of `r` (another build of it), or None to replace it: with both versions known,
/// only an older build stays out; with one unknown, a build that came with other mods in the same drop (an XHL mod's
/// archive bundling it) stays out, and XHL-Core dropped on its own is taken.
fn keep_xhl_core(r: &LibraryRef, have: &ProfileMod, refs: &[LibraryRef], name: &dyn Fn(&LibraryRef) -> String) -> Option<String> {
    if r.kind != ModKind::Native || r.id != library::XHL_CORE_ID || !have.enabled { return None; }
    let came_with = refs.iter().find(|o| *o != r).map(|o| name(o));
    let parse = |v: &str| crate::semver::SemVersion::parse(v).ok().filter(|_| v != "0.0.0");
    match (parse(&have.version), parse(&r.version)) {
        (Some(a), Some(b)) if b.compare(&a).is_lt() => Some(format!("XHL-Core {} stays in the profile: {} brought XHL-Core {}, an older build; it is in your Library.",
            have.version, came_with.unwrap_or_else(|| "this download".into()), r.version)),
        (Some(_), Some(_)) => None,
        _ => came_with.map(|with| format!("The XHL-Core you have stays in the profile: {with} brought another build of XHL-Core{}, now in your \
            Library. Switch to it on the profile's Native mods if you want that one.", if r.version != "0.0.0" { format!(" ({})", r.version) } else { String::new() })),
    }
}

fn named(dirs: &DataDirs, r: &LibraryRef) -> Result<AddedMod> {
    let name = library::record(dirs, r)?.name.filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone());
    Ok(AddedMod { kind: r.kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), name })
}

/// What the added Kiln and native mods require that `profile` lacks (enabled, compatible version).
fn missing_for(dirs: &DataDirs, profile: &Profile, added: &[ProfileChange]) -> Result<Vec<MissingMod>> {
    let has = |id: &str, range: &str| {
        profile.mods.kiln.iter().chain(&profile.mods.native).any(|m| {
            m.enabled && m.id == id && crate::semver::VersionRange::parse(range)
                .and_then(|r| Ok(r.satisfies(&crate::semver::SemVersion::parse(&m.version)?))).unwrap_or(false)
        })
    };
    let mut out: Vec<MissingMod> = Vec::new();
    let mut need = |id: &str, range: &str, by: &str| {
        if id != crate::manifest::KILN_ID && !has(id, range) && !out.iter().any(|m| m.id == id && m.range == range && m.by == by) {
            out.push(MissingMod { id: id.into(), range: range.into(), by: by.into() });
        }
    };
    for c in added {
        let r = LibraryRef { kind: c.kind, id: c.after.id.clone(), version: c.after.version.clone(), hash: c.after.hash.clone() };
        let folder = library::path_of(dirs, &r)?;
        match c.kind {
            ModKind::Kiln => {
                let m = crate::manifest::read_kiln(&folder)?;
                for d in m.dependencies.iter().filter(|d| !d.optional) {
                    need(&d.id, &d.range, &m.id);
                }
            }
            ModKind::Native => {
                let m = crate::manifest::read_native(&folder)?;
                for id in &m.requires {
                    need(id, "*", &m.id);
                }
            }
            _ => {}
        }
    }
    Ok(out)
}

/// Imports `paths` and adds what they hold to the game's active profile (making "My mods" for a first-time player),
/// then writes the game's profile.json again. Refused before anything changes when Kiln is not in the game, or when
/// "My mods" would have to be activated while the game runs. When writing profile.json fails, the profile change is
/// undone (and a profile made for it removed) before the error returns; rollback failures are included in the
/// error, and the library keeps what it imported.
pub fn add(dirs: &DataDirs, install: &GameInstall, paths: &[PathBuf], progress: &mut dyn Progress) -> Result<AddReport> {
    add_impl(dirs, install, paths, &|| Ok(crate::proc::check_game(install)?.is_some()), |_, _| Ok(()), progress)
}

/// [`add`] with the game's running state given (tests).
pub fn add_with(dirs: &DataDirs, install: &GameInstall, paths: &[PathBuf], running: bool, progress: &mut dyn Progress) -> Result<AddReport> {
    add_impl(dirs, install, paths, &|| Ok(running), |_, _| Ok(()), progress)
}

#[cfg(feature = "datapack-links")]
pub(crate) fn add_datapack(dirs: &DataDirs, install: &GameInstall, path: PathBuf, id: &str, expected: &DatapackTarget, progress: &mut dyn Progress) -> Result<AddReport> {
    add_impl(dirs, install, &[path], &|| Ok(crate::proc::check_game(install)?.is_some()), |dirs, dest| {
        if DatapackTarget::of(dest, id) != *expected {
            return Err(Error::new(ErrorCode::Conflict, "The profile or its copy of this pack changed. Review the updated details before trying again."));
        }
        datapack_id_available(dirs, id)
    }, progress)
}

/// Reserve direct packages in drop order against one reading per volume. A failed
/// package consumes no budget, so later, smaller packages still get a chance.
#[cfg(feature = "zip")]
fn add_space(dirs: &DataDirs, install: &GameInstall, dest: &Dest, files: &mut Vec<PathBuf>, skipped: &mut Vec<Skipped>,
             progress: &mut dyn Progress) -> Result<library::PackageSizes> {
    let mut reserved = library::PackageSizes::new();
    if !files.iter().any(|p| p.is_file() && crate::mod_package::is_package(p)) { return Ok(reserved); }
    let library = dirs.library();
    let game = install.path.join("kiln");
    let mode = match dest {
        Dest::Library(_) => None,
        Dest::Active(_) => profile::read_game_profile(&install.path)?.and_then(|f| f.path_mode).or(Some(crate::game::path_mode(install, dirs)?)),
        _ => Some(crate::game::path_mode(install, dirs)?),
    };
    let shared = crate::fetch::same_volume(dirs, &library, &game);
    let lib_space = crate::fetch::space(&library);
    let game_space = if shared || mode.is_none() { None } else { crate::fetch::space(&game) };
    let (mut lib_bytes, mut lib_files, mut game_bytes, mut game_files) = (0u64, 0u64, 0u64, 0u64);
    let mut refusal = None;
    let batch = files.len() > 1;
    for path in std::mem::take(files) {
        if path.is_file() && crate::mod_package::is_package(&path) {
            let reserve = (|| -> Result<()> {
                let size = std::fs::metadata(&path)?.len();
                let copy = if mode == Some(crate::game::PathMode::Copy) { size } else { 0 };
                let (bytes, count) = if mode.is_some() { crate::mod_package::game_space(&path, copy, progress)? } else { (0, 0) };
                let lib = lib_bytes.saturating_add(size);
                let game = game_bytes.saturating_add(bytes);
                if shared {
                    crate::mod_size::check(lib_space, lib.saturating_add(game), lib_files + 1 + game_files + count)?;
                } else {
                    crate::mod_size::check(lib_space, lib, lib_files + 1)?;
                    crate::mod_size::check(game_space, game, game_files + count)?;
                }
                lib_bytes = lib;
                lib_files += 1;
                game_bytes = game;
                game_files += count;
                reserved.insert(path.clone(), size);
                Ok(())
            })();
            if let Err(e) = reserve {
                if !batch || matches!(e.code, ErrorCode::Canceled | ErrorCode::ConsentRequired) { return Err(e); }
                skipped.push(Skipped { path: path.display().to_string(), reason: e.message.clone() });
                refusal.get_or_insert(e);
                continue;
            }
        }
        files.push(path);
    }
    if files.is_empty() && let Some(e) = refusal { return Err(e); }
    Ok(reserved)
}

fn add_impl(dirs: &DataDirs, install: &GameInstall, paths: &[PathBuf], is_running: &dyn Fn() -> Result<bool>,
    check: impl Fn(&DataDirs, &Dest) -> Result<()>, progress: &mut dyn Progress) -> Result<AddReport> {
    if paths.is_empty() {
        return Err(Error::invalid("Nothing to add."));
    }
    kiln_in_game(install)?;
    // a picked or dropped file a browser is still writing or an antivirus is still scanning: waited for (a few seconds)
    // before the data folder is held
    wait_until_ready(paths, progress)?;
    let _lock = lock(dirs)?;
    // where the mods go is decided before anything is imported, so a refusal changes nothing
    let dest = destination(dirs, install)?;
    check(dirs, &dest)?;
    let running = is_running()?;
    if needs_activation(&dest) && running {
        return Err(running_error(&dest));
    }
    let mut report = AddReport { running, ..AddReport::default() };
    let mut files = Vec::new();
    let mut skipped = Vec::new();
    for p in paths {
        if !check_drop_item(p, paths.len() > 1, &mut skipped, progress)? { continue; }
        if !is_modpack(p) {
            files.push(p.clone());
        } else if p.is_dir() {
            skipped.push(Skipped { path: p.display().to_string(), reason: "a modpack folder: drop its zip to install it".into() });
        } else {
            validate_import_path(p)?;
            report.modpacks.push(p.display().to_string());
        }
    }
    #[cfg(feature = "zip")]
    let reserved = add_space(dirs, install, &dest, &mut files, &mut skipped, progress)?;
    #[cfg(not(feature = "zip"))]
    let reserved = library::PackageSizes::new();
    if !files.is_empty() { report.import = library::import_reserved(dirs, &files, progress, reserved)?; }
    report.import.skipped.extend(skipped);
    let current = match &dest { Dest::Active(p) | Dest::Resume(p) => Some(&p.mods), _ => None };
    let refs = pick_one_per_mod(dirs, &report.import, current);
    for r in report.import.imported.iter().chain(&report.import.existing) {
        if let Some(selected) = refs.iter().find(|s| s.kind == r.kind && s.id == r.id && *s != r) {
            let notice = pick_notice(dirs, &report.import, current, selected, r)?;
            if !report.notices.contains(&notice) { report.notices.push(notice); }
        }
    }
    if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "canceled")); }
    if refs.is_empty() {
        return Ok(report);
    }
    // Imports may take seconds. Re-read both the active profile and process state before any game write.
    let dest = destination(dirs, install)?;
    check(dirs, &dest)?;
    let running = is_running()?;
    report.running = running;
    if needs_activation(&dest) && running {
        return Err(running_error(&dest));
    }
    let target = match dest {
        Dest::Active(p) => Target { profile: p, created: false, activation: None, resumed: false },
        Dest::Make => {
            progress.report(None, &format!("making the profile {DEFAULT_PROFILE}"));
            create_default(dirs, install)?
        }
        Dest::Resume(p) => {
            progress.report(None, &format!("turning {} back on", p.name));
            match resume(dirs, install, p) {
                Ok(t) => t,
                Err((p, e)) => {
                    report.library_only = Some(format!("Kiln could not turn {} back on ({}), so the mod is only in your Library.", p.name, e.message));
                    return Ok(report);
                }
            }
        }
        // profiles exist but none is active here (or another data folder's is): only the library takes them
        Dest::Library(why) => {
            report.library_only = Some(why);
            return Ok(report);
        }
    };
    report.profile_id = Some(target.profile.id.clone());
    report.profile_name = Some(target.profile.name.clone());
    report.created = target.created;
    report.resumed = target.resumed;
    report.activation = target.activation.clone();
    report.applied = target.created || target.resumed;
    put_in_profile(dirs, install, &target, &refs, running, progress, &mut report)?;
    Ok(report)
}

/// What decides between two entries of one mod in one drop, best first (`Ord`: the greater wins).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Why {
    /// No reason left: the copies are the same entry.
    Same,
    /// The one that comes first in the drop (folders sorted by name).
    Order,
    /// The one the profile has now.
    InProfile,
    /// The one made or packed for the game ([`library::side_fit`]).
    Side,
    /// The newer version.
    Version,
}

/// How `a` compares with `b` (two entries of one mod in one drop) for a game client's profile, and what decided it: the
/// newer version; then the copy made or packed for the game (a download with a client and a server copy of one version,
/// inbox 91); then the copy the profile has now; then the one that comes first in the drop. Never the hash: a repeated
/// drop picks the same entry, however import divides it into its imported/existing lists.
fn compare_for_client(dirs: &DataDirs, import: &ImportReport, current: Option<&ProfileMods>, a: &LibraryRef, b: &LibraryRef)
                      -> (std::cmp::Ordering, Why) {
    use std::cmp::Ordering::Equal;
    let v = crate::bundle::compare_versions(&a.version, &b.version);
    if v != Equal { return (v, Why::Version); }
    let fit = |r: &LibraryRef| library::record(dirs, r).ok().map(|rec| library::side_fit(RunSide::Client, &rec));
    let s = fit(a).cmp(&fit(b));
    if s != Equal { return (s, Why::Side); }
    let has = |r: &LibraryRef| current.is_some_and(|m| m.list(r.kind).iter().any(|e| e.id == r.id && e.hash == r.hash));
    let p = has(a).cmp(&has(b));
    if p != Equal { return (p, Why::InProfile); }
    let pos = |r: &LibraryRef| import.order.iter().position(|o| o == r).unwrap_or(usize::MAX);
    let o = pos(b).cmp(&pos(a)); // earlier in the drop is better
    (o, if o == Equal { Why::Same } else { Why::Order })
}

/// One entry per mod of a drop ([`compare_for_client`]).
fn pick_one_per_mod(dirs: &DataDirs, import: &ImportReport, current: Option<&ProfileMods>) -> Vec<LibraryRef> {
    let mut refs: Vec<LibraryRef> = Vec::new();
    for r in import.imported.iter().chain(&import.existing) {
        if let Some(i) = refs.iter().position(|old| old.kind == r.kind && old.id == r.id) {
            if compare_for_client(dirs, import, current, r, &refs[i]).0.is_gt() {
                refs[i] = r.clone();
            }
        } else {
            refs.push(r.clone());
        }
    }
    refs
}

/// What the player reads when a drop held another entry of a mod than the one that went in, in words that say why.
fn pick_notice(dirs: &DataDirs, import: &ImportReport, current: Option<&ProfileMods>, chosen: &LibraryRef, other: &LibraryRef) -> Result<String> {
    let (c, o) = (named(dirs, chosen)?, named(dirs, other)?);
    let short = |h: &str| h.trim_start_matches("kdh1:").chars().take(8).collect::<String>();
    let why = compare_for_client(dirs, import, current, chosen, other).1;
    Ok(match why {
        Why::Version => format!("Kiln selected {} {} ({}) over {} {} ({}) for this drop: both have the id {} {}. Both are in your Library.",
            c.name, c.version, short(&c.hash), o.name, o.version, short(&o.hash), other.kind.as_str(), other.id),
        // the other copy does not run on the game (its manifest), or the drop packed it for a server
        Why::Side if library::record(dirs, other).is_ok_and(|rec| library::side_fit(RunSide::Client, &rec) < (true, 1)) =>
            format!("This drop holds two copies of {} {}: one for the game and one for a dedicated server. Kiln selected the game copy; \
                the dedicated server copy stays in your Library for a server.", c.name, c.version),
        Why::Side => format!("This drop holds two copies of {} {}, and its client folder holds the one for the game: Kiln selected that copy. \
            Both are in your Library.", c.name, c.version),
        Why::InProfile | Why::Order | Why::Same => {
            // two packages that only share the id and version (another name each) are named both
            let which = if c.name == o.name {
                format!("two different copies of {} {} ({} and {})", c.name, c.version, short(&c.hash), short(&o.hash))
            } else {
                format!("two different packages with the id {} {} and the version {}: {} ({}) and {} ({})", other.kind.as_str(), other.id,
                    c.version, c.name, short(&c.hash), o.name, short(&o.hash))
            };
            let how = if why == Why::InProfile { "the one your profile already has" } else { "the first one in this drop" };
            format!("This drop holds {which}, and nothing in them says which one is for the game. Kiln selected {how} ({}). \
                Both are in your Library: if the mod misbehaves, pick the other one on its row.", short(&c.hash))
        }
    })
}

/// Merges `refs` into the target profile, saves it and, when the game is not running, writes the game's profile.json
/// again; fills the report (`already`, `added`, `changes`, `missing`). The profile change is undone (and a profile made
/// for it removed) when the game's profile.json cannot be written.
fn put_in_profile(dirs: &DataDirs, install: &GameInstall, target: &Target, refs: &[LibraryRef], running: bool, progress: &mut dyn Progress,
                  report: &mut AddReport) -> Result<()> {
    let mut p = target.profile.clone();
    let before_opt_outs = p.companion_opt_outs.clone();
    let (changes, already, notices) = merge_with_opt_outs(dirs, &mut p.mods, &mut p.companion_opt_outs, refs);
    report.already = already.iter().map(|r| named(dirs, r)).collect::<Result<_>>()?;
    report.notices.extend(notices);
    if changes.is_empty() && p.companion_opt_outs == before_opt_outs {
        return Ok(());
    }
    // Finish fallible report work before saving the profile. Corrupt library records must not become a success
    // with an empty dependency list, or an error after the mods have already been applied.
    let details = || -> Result<(Vec<MissingMod>, Vec<AddedMod>)> {
        let missing = missing_for(dirs, &p, &changes)?;
        // an entry switched off (a second copy of one DLL) is a change, not a mod that now runs
        let added = changes.iter().filter(|c| c.after.enabled).map(|c| named(dirs, &LibraryRef {
            kind: c.kind, id: c.after.id.clone(), version: c.after.version.clone(), hash: c.after.hash.clone()
        })).collect::<Result<_>>()?;
        Ok((missing, added))
    };
    let (missing, added) = details().map_err(|e| if target.created { cleanup_created(dirs, install, &p.id, e) } else { e })?;
    progress.report(None, &format!("adding to {}", p.name));
    // "Remove replaced versions" (crate::replaced): the replaced versions and kept copies before this update
    let replaced = crate::replaced::Watch::start(dirs, &changes);
    // another version of a mod in the profile: the one it replaced is kept for a roll back, with its settings as its
    // game-folder copy holds them now (before the placement below carries them over), unless Settings keeps none. One
    // transaction with the profile save (kept::prepare): committed when the save is done, undone when it is not.
    let kept = crate::kept::prepare_changes(dirs, &p, Some(&install.path), &changes, false);
    let saved = match profile::save(dirs, &p) {
        Ok(saved) => saved,
        Err(e) => {
            kept.abort();
            return Err(if target.created { cleanup_created(dirs, install, &p.id, e) } else { e });
        }
    };
    report.notices.extend(kept.commit());
    if !running {
        progress.report(None, "writing the game's profile.json");
        match refresh_for_add(dirs, install, progress) {
            Ok(Some(mut a)) => {
                // another active profile that had changed is written again too; only the target's write counts here
                report.applied = a.profile_id == saved.id;
                // a new or resumed profile was activated just before: what that activation kept or noted stays in the result
                if let Some(first) = report.activation.take() { a.keep_notes_of(first); }
                report.activation = Some(a);
            }
            Ok(None) => {}
            Err(mut e) => {
                if target.created {
                    e = cleanup_created(dirs, install, &saved.id, e);
                } else {
                    if let Err(rollback) = revert_unlocked(dirs, &saved.id, &changes, Some(&before_opt_outs)) {
                        e = rollback_error(e, rollback);
                    } else if let Err(rollback) = profile::refresh_active(dirs, install) {
                        e = rollback_error(e, rollback);
                    }
                }
                return Err(Error { message: format!("could not apply the added mods: {}", e.message), ..e });
            }
        }
    }
    // the profile is saved and (with the game closed) in the game: what nothing uses of the versions left goes, by Clean
    // up's rule; what cannot go stays, said in the notices, and the add stands
    if let Some(w) = replaced {
        progress.report(None, "removing the replaced versions from the Library");
        let out = w.finish(dirs, running);
        report.removed_from_library = out.removed;
        report.not_removed = out.not_removed;
        report.notices.extend(out.notices);
    }
    report.missing = missing;
    report.added = added;
    report.changes = changes;
    let n = report.added.len();
    progress.report(Some(1.0), &format!("{n} added to {}{}", saved.name, if report.running { " (applies at the next start)" } else { "" }));
    Ok(())
}

/// Puts library versions into the profile the player picked, for a drop that only reached the Library
/// ([`AddReport::library_only`]). The report is [`add`]'s with an empty `import`; the game's profile.json is written
/// again when that profile is the game's active one and the game is not running. A profile that is not active stays
/// as it is: the result says which profile took the mods, and the player turns it on.
pub fn add_to_profile(dirs: &DataDirs, install: &GameInstall, profile_id: &str, refs: &[LibraryRef], progress: &mut dyn Progress) -> Result<AddReport> {
    let running = crate::proc::check_game(install)?.is_some();
    add_to_profile_with(dirs, install, profile_id, refs, running, progress)
}

/// [`add_to_profile`] with the game's running state given (tests).
pub fn add_to_profile_with(dirs: &DataDirs, install: &GameInstall, profile_id: &str, refs: &[LibraryRef], running: bool,
                           progress: &mut dyn Progress) -> Result<AddReport> {
    if refs.is_empty() {
        return Err(Error::invalid("Nothing to add."));
    }
    let _lock = lock(dirs)?;
    for r in refs {
        library::record(dirs, r)?; // each must be in the library
    }
    let profile = profile::get(dirs, profile_id)?;
    let mut report = AddReport { running, ..AddReport::default() };
    report.profile_id = Some(profile.id.clone());
    report.profile_name = Some(profile.name.clone());
    let target = Target { profile, created: false, activation: None, resumed: false };
    put_in_profile(dirs, install, &target, refs, running, progress, &mut report)?;
    Ok(report)
}

/// Undoes an add: each changed entry goes back to what it was (removed when it was new), newest change first. An entry
/// changed since (another version now) is left as it is, and so is one whose version before is no longer in the Library
/// (0.2.0-dev.32.17: "Remove replaced versions" or Clean up removed it; the profile never names a version the Library
/// lacks). Saves the profile when anything went back; the caller writes the game's profile.json again (as after any
/// profile save).
pub fn revert(dirs: &DataDirs, profile_id: &str, changes: &[ProfileChange]) -> Result<Profile> {
    let _lock = lock(dirs)?;
    revert_unlocked(dirs, profile_id, changes, None)
}

fn revert_unlocked(dirs: &DataDirs, profile_id: &str, changes: &[ProfileChange], restore_opt_outs: Option<&[String]>) -> Result<Profile> {
    let mut p = profile::get(dirs, profile_id)?;
    let mut changed = false;
    let mut reverted = Vec::new();
    for c in changes.iter().rev() {
        let list = mods_of(&mut p.mods, c.kind);
        let Some(i) = list.iter().position(|m| m.id == c.after.id) else { continue };
        if list[i] != c.after {
            continue;
        }
        // the version before is gone from the Library: the entry stays as it is
        if let Some(b) = c.before.as_ref().filter(|b| b.version != c.after.version || b.hash != c.after.hash)
            && library::record(dirs, &LibraryRef { kind: c.kind, id: b.id.clone(), version: b.version.clone(), hash: b.hash.clone() }).is_err()
        {
            continue;
        }
        match &c.before {
            Some(b) => list[i] = b.clone(),
            None => {
                list.remove(i);
            }
        }
        reverted.push(c.clone());
        changed = true;
    }
    if let Some(prev_opt_outs) = restore_opt_outs
        && p.companion_opt_outs != prev_opt_outs
    {
        p.companion_opt_outs = prev_opt_outs.to_vec();
        changed = true;
    }
    if !changed {
        return Ok(p);
    }
    // an Undo of an update or of a roll back is a change between versions too: the version left is kept, a kept one
    // that comes back gets its settings at its next placement (kept::prepare, one transaction with the save)
    let kept = crate::kept::prepare_changes(dirs, &p, None, &reverted, true);
    match profile::save(dirs, &p) {
        Ok(saved) => {
            kept.commit();
            Ok(saved)
        }
        Err(e) => {
            kept.abort();
            Err(e)
        }
    }
}

#[cfg(test)]
mod refresh_retry_tests {
    use super::*;
    use crate::game::{PathMode, Platform};
    use crate::task::NoProgress;

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    fn kiln_mod(root: &Path, id: &str) -> PathBuf {
        let d = root.join(format!("src/{id}"));
        put(&d, "kiln.mod.json", format!(r#"{{ "id": "{id}", "name": "{id} mod", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#).as_bytes());
        put(&d, "M.dll", id.as_bytes());
        d
    }

    fn setup(tag: &str) -> (PathBuf, DataDirs, GameInstall) {
        let root = std::env::temp_dir().join(format!("km-quick-retry-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let root = root.canonicalize().unwrap();
        let g = root.join("game");
        put(&g, "enshrouded.exe", b"MZ");
        std::fs::create_dir_all(g.join("kiln")).unwrap();
        let install = GameInstall {
            id: "g-retry".into(), kind: GameKind::Client, path: g, exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID,
            library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
            path_mode: PathMode::Copy, source: "manual".into(),
        };
        (root.clone(), DataDirs::at(root.join("data")), install)
    }

    fn enabled_in_game(g: &GameInstall) -> Vec<String> {
        let f = profile::read_game_profile(&g.path).unwrap().expect("profile.json");
        f.mods.kiln.iter().filter(|m| m.enabled).map(|m| m.id.clone()).collect()
    }

    /// The game's profile.json could not be written once (another writer's moment, a scan): the add writes it again
    /// after a short pause instead of undoing itself ("Not added: The system cannot find the file specified").
    #[test]
    fn an_add_writes_the_games_profile_again_once_before_it_is_undone() {
        let (root, dirs, g) = setup("once");
        add_with(&dirs, &g, &[kiln_mod(&root, "a")], false, &mut NoProgress).unwrap();
        REFRESH_FAULTS.lock().unwrap().push((dirs.root.clone(), 1));
        let r = add_with(&dirs, &g, &[kiln_mod(&root, "b")], false, &mut NoProgress);
        REFRESH_FAULTS.lock().unwrap().retain(|(r, _)| r != &dirs.root);
        let r = r.expect("added after the second write");
        assert!(r.applied && r.added.len() == 1, "{r:?}");
        let mut ids = enabled_in_game(&g);
        ids.sort();
        assert_eq!(ids, ["a", "b"]);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// Failing twice: undone as before, the profile without the mod.
    #[test]
    fn an_add_whose_profile_write_fails_twice_is_undone() {
        let (root, dirs, g) = setup("twice");
        let first = add_with(&dirs, &g, &[kiln_mod(&root, "a")], false, &mut NoProgress).unwrap();
        REFRESH_FAULTS.lock().unwrap().push((dirs.root.clone(), 2));
        let r = add_with(&dirs, &g, &[kiln_mod(&root, "b")], false, &mut NoProgress);
        REFRESH_FAULTS.lock().unwrap().retain(|(r, _)| r != &dirs.root);
        let e = r.unwrap_err();
        assert!(e.message.starts_with("could not apply the added mods"), "{}", e.message);
        assert_eq!(enabled_in_game(&g), ["a"]);
        let p = profile::get(&dirs, first.profile_id.as_deref().unwrap()).unwrap();
        assert_eq!(p.mods.kiln.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["a"]);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A browser's partial download is refused at once, with words a player understands.
    #[test]
    fn a_partial_download_is_refused_as_still_downloading() {
        let (root, dirs, g) = setup("partial");
        let f = root.join("Cool Mod.zip.crdownload");
        std::fs::write(&f, b"PK").unwrap();
        let t0 = std::time::Instant::now();
        let e = add_with(&dirs, &g, &[f], false, &mut NoProgress).unwrap_err();
        assert!(e.message.contains("still downloading or being scanned"), "{}", e.message);
        assert!(t0.elapsed() < std::time::Duration::from_secs(1), "not waited for");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A dropped file that is not there yet (a browser moving the finished download into place) is waited for.
    #[test]
    fn a_file_that_arrives_a_moment_later_is_added() {
        let (root, dirs, g) = setup("late");
        let src = kiln_mod(&root, "late");
        let target = root.join("late-mod");
        let mover = {
            let (src, target) = (src.clone(), target.clone());
            std::thread::spawn(move || {
                std::thread::sleep(std::time::Duration::from_millis(400));
                std::fs::rename(src, target).unwrap();
            })
        };
        let r = add_with(&dirs, &g, std::slice::from_ref(&target), false, &mut NoProgress);
        mover.join().unwrap();
        let r = r.expect("added once it arrived");
        assert_eq!(r.added.len(), 1, "{r:?}");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A file that never arrives: refused after the wait, as still downloading.
    #[test]
    fn a_file_that_never_arrives_is_refused_after_the_wait() {
        let (root, _dirs, _g) = setup("never");
        let e = wait_until_ready(&[root.join("gone.zip")], &mut NoProgress).unwrap_err();
        assert!(e.message.contains("still downloading or being scanned (not there yet)"), "{}", e.message);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A file still growing is waited for until its size stays the same.
    #[test]
    fn a_growing_file_is_waited_for() {
        let (root, _dirs, _g) = setup("grow");
        let f = root.join("big.zip");
        std::fs::write(&f, b"PK").unwrap();
        let writer = {
            let f = f.clone();
            std::thread::spawn(move || {
                use std::io::Write;
                let mut h = std::fs::OpenOptions::new().append(true).open(&f).unwrap();
                for _ in 0..6 {
                    std::thread::sleep(std::time::Duration::from_millis(100));
                    h.write_all(&[0u8; 4096]).unwrap();
                }
            })
        };
        std::thread::sleep(std::time::Duration::from_millis(30));
        wait_until_ready(std::slice::from_ref(&f), &mut NoProgress).unwrap();
        writer.join().unwrap();
        assert_eq!(std::fs::metadata(&f).unwrap().len(), 2 + 6 * 4096, "ready only once the writes were done");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// While an add holds the data folder, [`try_hold`] says so (the launcher's watcher waits for its next round);
    /// once the add is done it holds it.
    #[test]
    fn try_hold_is_refused_while_the_folder_is_held() {
        let (root, dirs, _g) = setup("hold");
        let held = hold(&dirs).unwrap();
        assert!(try_hold(&dirs).unwrap().is_none(), "held by another holder in this process");
        drop(held);
        assert!(try_hold(&dirs).unwrap().is_some());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn space_check_uses_the_parent_volume_and_only_known_writes() {
        let t = library::TempDir::new(&std::env::temp_dir(), "km-space").unwrap();
        crate::fetch::with_free_space_for_tests(Some(0), || {
            let error = crate::mod_size::room(&t.path().join("absent"), 512 << 20, 0, false, 1).unwrap_err();
            assert!(is_disk_space_error(&error));
            crate::mod_size::room(t.path(), 0, 0, false, 1).unwrap();
        });
        crate::fetch::with_free_space_for_tests(None, || crate::mod_size::room(t.path(), 4096, 0, false, 1)).unwrap();
    }

    #[test]
    fn check_free_space_refuses_with_plain_words_and_structured_bytes() {
        let t = library::TempDir::new(&std::env::temp_dir(), "km-disk").unwrap();
        let free = 100 << 20;
        let need = crate::data_folder::needed_bytes(500 << 20, 1, 4096);
        let e = crate::fetch::with_free_space_for_tests(Some(free), || {
            crate::mod_size::room(t.path(), 500 << 20, 0, false, 1)
        }).unwrap_err();
        assert!(is_disk_space_error(&e));
        assert!(e.message.contains(&crate::util::human_size(need)) && e.message.contains(&crate::util::human_size(free)));
        let d = e.detail.unwrap();
        assert_eq!(d["neededBytes"], need);
        assert_eq!(d["freeBytes"], free);
    }
}
