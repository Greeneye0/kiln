//! What a DLL under a loader's name is, as Kiln Doctor's checks need it (the check before Play and the data-file
//! checks): the whole file by the same markers as the full check ([`crate::pe::inspect_bytes`]), no digest. A marker
//! text can be anywhere in the file, so a part of it would not give the same class. What keeps it cheap:
//! - a file the launcher already classified, or one read here before, is not read again while it is unchanged;
//! - it is read in pieces, so a slow disk runs out of the check's time between two pieces, not after the whole file;
//! - a file over [`MAX_LOADER_DLL`] is not read, and the caller is told so.
//!
//! The check before Play also asks questions the rest of Kiln answers (who owns the data files, which route
//! ShroudForge's mods take), and those answers read every loader DLL. [`within`] holds these reads to the check's time too.

use crate::filecache::Memo;
use crate::pe::ProxyClass;
use std::io::Read;
use std::path::Path;
use std::sync::LazyLock;
use std::time::Instant;

/// The largest DLL read to tell what it is: over three times the largest loader known (EML's own `dbghelp.dll`,
/// 20,614,895 bytes on 2026-12-22; ShroudForge's, 10.7 MB), and what Kiln reads elsewhere to tell what a DLL is
/// ([`crate::found::MAX_DLL`]). It was 8 MiB before 0.2.0-dev.33.28, which left both of those loaders out unnoticed.
pub(super) const MAX_LOADER_DLL: u64 = crate::found::MAX_DLL;

/// Read at a time.
pub(super) const PIECE: u64 = 1 << 20;

/// Why a DLL was not looked at.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Unread {
    /// The check's time was up before the whole file was read.
    OutOfTime,
    /// A link, a junction or another special file: never followed.
    Link,
    /// Over [`MAX_LOADER_DLL`].
    TooLarge(u64),
    /// Another program wrote to it while it was read.
    Changed,
    /// Locked or unreadable.
    Failed(std::io::ErrorKind),
}

impl Unread {
    /// For the log and [`super::quick::Quick::skipped`] (English).
    pub(crate) fn why(self) -> String {
        match self {
            Unread::OutOfTime => "out of time".into(),
            Unread::Link => "a link or special file".into(),
            Unread::TooLarge(len) => format!("{len} bytes, more than the {} MiB Kiln reads here", MAX_LOADER_DLL >> 20),
            Unread::Changed => "it changed while it was read".into(),
            Unread::Failed(kind) => format!("could not be read ({kind})"),
        }
    }
}

#[cfg(test)]
thread_local! {
    /// A slow disk for this thread's tests: waited before each piece after a file's first.
    pub(super) static SLOW_DISK: std::cell::Cell<std::time::Duration> = const { std::cell::Cell::new(std::time::Duration::ZERO) };
    /// The files this thread's tests read (a file found in the memo is not read).
    pub(super) static READ: std::cell::RefCell<Vec<std::path::PathBuf>> = const { std::cell::RefCell::new(Vec::new()) };
}

/// The classes of the files read here, while they are unchanged.
static READ_CLASSES: LazyLock<Memo<ProxyClass>> = LazyLock::new(|| Memo::new(64));

/// What [`within`] holds this thread's reads to, and what was not read for it.
#[derive(Clone, Copy)]
struct Limit {
    deadline: Instant,
    missed: Option<Unread>,
}

thread_local! {
    static LIMIT: std::cell::Cell<Option<Limit>> = const { std::cell::Cell::new(None) };
}

/// Runs `f` with this thread's reads of whole files held to `deadline`: what a DLL is ([`crate::pe::classify_proxy`],
/// so [`crate::own_loaders::find`], [`crate::engines::scan_proxies`] and [`crate::sfi_routing::route_of`] too), the
/// shroudlink look of `engines`, and the data files' digests. Also returns why a file was not read, if one was not (out
/// of time before any other reason): `f`'s answer then lacks that file, and the caller must not state what depends on it.
/// Without a deadline `f` just runs.
pub(super) fn within<T>(deadline: Option<Instant>, f: impl FnOnce() -> T) -> (T, Option<Unread>) {
    /// Puts the limit from before back, also when `f` panics (the check before Play goes on after that).
    struct Restore(Option<Limit>);
    impl Drop for Restore {
        fn drop(&mut self) {
            LIMIT.set(self.0);
        }
    }
    let Some(deadline) = deadline else { return (f(), None) };
    let _restore = Restore(LIMIT.replace(Some(Limit { deadline, missed: None })));
    let value = f();
    (value, LIMIT.get().and_then(|l| l.missed))
}

/// `read` with the deadline of [`within`], noting a file it did not read; None outside of it.
fn limited<T>(read: impl FnOnce(Option<Instant>) -> Result<T, Unread>) -> Option<Result<T, Unread>> {
    let limit = LIMIT.get()?;
    let result = read(Some(limit.deadline));
    if let Err(why) = result
        && limit.missed != Some(Unread::OutOfTime)
    {
        LIMIT.set(Some(Limit { missed: Some(why), ..limit }));
    }
    Some(result)
}

/// [`loader_class`] inside [`within`]; None outside of it.
pub(crate) fn limited_class(path: &Path) -> Option<Result<Option<ProxyClass>, Unread>> {
    limited(|deadline| loader_class(path, deadline))
}

/// The whole file at `path` inside [`within`] (None when there is no such file); None outside of it.
pub(crate) fn limited_bytes(path: &Path) -> Option<Result<Option<Vec<u8>>, Unread>> {
    limited(|deadline| dll_bytes(path, deadline))
}

/// The class of the DLL at `path`; None when there is no such file. Past `deadline` nothing (more) is read.
pub(super) fn loader_class(path: &Path, deadline: Option<Instant>) -> Result<Option<ProxyClass>, Unread> {
    let Some(len) = size(path)? else { return Ok(None) };
    if let Some(class) = known(path) {
        return Ok(Some(class));
    }
    READ_CLASSES.get(path, |p| read(p, len, deadline).map(|bytes| crate::pe::inspect_bytes(&bytes))).map(Some)
}

/// The class of the file at `path` when the launcher or this module already read it and it is unchanged. Reads nothing.
pub(super) fn known(path: &Path) -> Option<ProxyClass> {
    crate::pe::known_class(path).or_else(|| READ_CLASSES.peek(path))
}

/// The whole DLL at `path` within the same limits; None when there is no such file.
pub(crate) fn dll_bytes(path: &Path, deadline: Option<Instant>) -> Result<Option<Vec<u8>>, Unread> {
    let Some(len) = size(path)? else { return Ok(None) };
    read(path, len, deadline).map(Some)
}

fn size(path: &Path) -> Result<Option<u64>, Unread> {
    match std::fs::symlink_metadata(path) {
        Ok(meta) if !meta.is_file() || crate::hash::is_reparse_point(&meta) => Err(Unread::Link),
        Ok(meta) => Ok(Some(meta.len())),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(Unread::Failed(e.kind())),
    }
}

/// The file that just had `len` bytes: never more than those, and nothing of a file that changed meanwhile.
fn read(path: &Path, len: u64, deadline: Option<Instant>) -> Result<Vec<u8>, Unread> {
    if len > MAX_LOADER_DLL {
        return Err(Unread::TooLarge(len));
    }
    let late = || deadline.is_some_and(|d| Instant::now() >= d);
    // before the open too: a virus scanner may look through the whole file there
    if late() {
        return Err(Unread::OutOfTime);
    }
    #[cfg(test)]
    READ.with_borrow_mut(|read| read.push(path.to_path_buf()));
    let failed = |e: std::io::Error| Unread::Failed(e.kind());
    let mut file = std::fs::File::open(path).map_err(failed)?;
    let state = |file: &std::fs::File| file.metadata().map(|m| (m.len(), m.modified().ok())).map_err(failed);
    let opened = state(&file)?;
    let mut bytes = Vec::with_capacity(len as usize);
    while (bytes.len() as u64) < len {
        #[cfg(test)]
        if !bytes.is_empty() {
            std::thread::sleep(SLOW_DISK.get());
        }
        // once all of it is here, the time is not asked again
        if late() {
            return Err(Unread::OutOfTime);
        }
        if (&mut file).take(PIECE.min(len - bytes.len() as u64)).read_to_end(&mut bytes).map_err(failed)? == 0 {
            break;
        }
    }
    if opened.0 != len || bytes.len() as u64 != len || state(&file)? != opened {
        return Err(Unread::Changed);
    }
    Ok(bytes)
}
