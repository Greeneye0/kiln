//! What a DLL under a loader's name is, as Kiln Doctor's checks need it (the check before Play and the data-file
//! checks): the whole file by the same markers as the full check ([`crate::pe::inspect_bytes`]), no digest. A marker
//! text can be anywhere in the file, so a part of it would not give the same class. What keeps it cheap:
//! - a file the launcher already classified, or one read here before, is not read again while it is unchanged;
//! - it is read in pieces, so a slow disk runs out of the check's time between two pieces, not after the whole file;
//! - a file over [`MAX_LOADER_DLL`] is not read, and the caller is told so.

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
pub(super) enum Unread {
    /// The check's time was up before the whole file was read.
    OutOfTime,
    /// A link, a junction or another special file: never followed.
    Link,
    /// Over [`MAX_LOADER_DLL`].
    TooLarge(u64),
    /// Locked or unreadable.
    Failed(std::io::ErrorKind),
}

impl Unread {
    /// For the log and [`super::quick::Quick::skipped`] (English).
    pub(super) fn why(self) -> String {
        match self {
            Unread::OutOfTime => "out of time".into(),
            Unread::Link => "a link or special file".into(),
            Unread::TooLarge(len) => format!("{len} bytes, more than the {} MiB Kiln reads here", MAX_LOADER_DLL >> 20),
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

/// The class of the DLL at `path`; None when there is no such file. Past `deadline` no further piece is read.
pub(super) fn loader_class(path: &Path, deadline: Option<Instant>) -> Result<Option<ProxyClass>, Unread> {
    let meta = match std::fs::symlink_metadata(path) {
        Ok(meta) => meta,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(Unread::Failed(e.kind())),
    };
    if !meta.is_file() || crate::hash::is_reparse_point(&meta) {
        return Err(Unread::Link);
    }
    if meta.len() > MAX_LOADER_DLL {
        return Err(Unread::TooLarge(meta.len()));
    }
    if let Some(class) = crate::pe::known_class(path) {
        return Ok(Some(class));
    }
    READ_CLASSES.get(path, |p| read(p, meta.len(), deadline).map(|bytes| crate::pe::inspect_bytes(&bytes))).map(Some)
}

fn read(path: &Path, len: u64, deadline: Option<Instant>) -> Result<Vec<u8>, Unread> {
    #[cfg(test)]
    READ.with_borrow_mut(|read| read.push(path.to_path_buf()));
    let failed = |e: std::io::Error| Unread::Failed(e.kind());
    let mut file = std::fs::File::open(path).map_err(failed)?;
    // room for the file and one piece past it, so it is not moved while it is read
    let mut bytes = Vec::with_capacity((len + PIECE) as usize);
    // the size looked at before is what is read: once all of it is here, the time is not asked again. A file rewritten
    // meanwhile has another key afterwards, so nothing is remembered of it
    while (bytes.len() as u64) < len {
        #[cfg(test)]
        if !bytes.is_empty() {
            std::thread::sleep(SLOW_DISK.get());
        }
        if deadline.is_some_and(|d| Instant::now() >= d) {
            return Err(Unread::OutOfTime);
        }
        if (&mut file).take(PIECE).read_to_end(&mut bytes).map_err(failed)? == 0 {
            break;
        }
    }
    Ok(bytes)
}
