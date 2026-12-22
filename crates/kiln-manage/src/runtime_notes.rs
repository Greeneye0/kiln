//! Kiln's own notes in `<data>/runtime/`: which bundles it downloaded itself (`fetched.json`), the lock they are read and
//! written under, and what counts as a plain file or folder there. For [`crate::runtime_fetch`], which writes them, and
//! [`crate::runtime_cleanup`], which strikes out what it removed.
#![cfg_attr(not(feature = "runtime-fetch"), allow(dead_code))]

use crate::paths::DataDirs;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// Unfinished downloads and the locks, below `<data>/runtime/`.
pub(crate) const WORK: &str = ".download";
/// Files a download took the place of that were not Kiln's own, below `<data>/runtime/`.
pub(crate) const ASIDE: &str = "replaced";
const LEDGER: &str = "fetched.json";

/// `<data>/runtime/fetched.json`: the bundles Kiln downloaded itself.
#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Ledger {
    format: u32,
    pub(crate) files: Vec<Entry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Entry {
    pub(crate) version: String,
    pub(crate) sha256: String,
    pub(crate) size: u64,
    /// When, RFC 3339.
    pub(crate) fetched: String,
    /// The file's own time, in nanoseconds since 1970. An import writes the file anew, also with the same bytes and also
    /// by another launcher: with another time it is no longer this download.
    pub(crate) modified: u64,
}

impl Entry {
    pub(crate) fn is_at(&self, zip: &Path) -> bool {
        file_len(zip) == Some(self.size) && modified(zip) == Some(self.modified)
    }
}

impl Ledger {
    /// An unreadable one knows nothing, so nothing is ever removed because of it.
    pub(crate) fn read(dirs: &DataDirs) -> Ledger {
        crate::util::read_json::<Ledger>(&dirs.runtime().join(LEDGER)).ok().flatten().filter(|l| l.format == 1).unwrap_or(Ledger { format: 1, files: Vec::new() })
    }

    /// The notes of a newer launcher, in a format this one does not know, stay as they are: what this one downloads is
    /// then not noted, so it is never removed.
    pub(crate) fn write(&self, dirs: &DataDirs) -> Result<()> {
        let path = dirs.runtime().join(LEDGER);
        if crate::util::read_json::<serde_json::Value>(&path).ok().flatten().is_some_and(|v| v["format"].as_u64().is_some_and(|f| f > 1)) {
            return Ok(());
        }
        crate::util::write_json_atomic(&path, self)
    }

    /// The notes are read and written by one at a time: a download that ends, [`crate::runtime_fetch::clean`],
    /// [`crate::runtime_fetch::import_by_hand`] and [`crate::runtime_cleanup::remove`].
    pub(crate) fn lock(dirs: &DataDirs) -> Result<Lock> {
        let (path, f) = lock_file(dirs, "notes.lock")?;
        f.lock().map_err(crate::util::io_at(&path, "locking"))?;
        Ok(Lock(f))
    }

    /// [`Ledger::lock`], without making its folder where nothing was ever downloaded: there are no notes then.
    pub(crate) fn lock_if_any(dirs: &DataDirs) -> Result<Option<Lock>> {
        match std::fs::symlink_metadata(dirs.runtime().join(WORK)) {
            Ok(_) => Ledger::lock(dirs).map(Some),
            Err(_) => Ok(None),
        }
    }

    pub(crate) fn has(&self, version: &str, sha256: &str) -> bool {
        self.files.iter().any(|e| e.version == version && e.sha256 == sha256)
    }

    /// Nobody wrote `zip` since Kiln downloaded it as `version`. Its bytes are not read: a disk can have damaged them.
    pub(crate) fn wrote(&self, version: &str, zip: &Path) -> bool {
        self.files.iter().any(|e| e.version == version && e.is_at(zip))
    }
}

pub(crate) fn modified(p: &Path) -> Option<u64> {
    let t = std::fs::symlink_metadata(p).ok()?.modified().ok()?;
    t.duration_since(std::time::UNIX_EPOCH).ok()?.as_nanos().try_into().ok()
}

pub(crate) fn file_len(p: &Path) -> Option<u64> {
    std::fs::symlink_metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len())
}

pub(crate) struct Lock(pub(crate) std::fs::File);

impl Drop for Lock {
    fn drop(&mut self) {
        let _ = self.0.unlock();
    }
}

/// A folder that is there and no link.
pub(crate) fn plain_folder(p: &Path) -> std::io::Result<bool> {
    let m = std::fs::symlink_metadata(p)?;
    Ok(m.is_dir() && !m.file_type().is_symlink() && !crate::hash::is_reparse_point(&m))
}

/// A folder of Kiln's own below `<data>/runtime/`: made when missing (the owner's alone on Unix), never a link.
pub(crate) fn own_folder(p: &Path) -> Result<()> {
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut b = std::fs::DirBuilder::new();
    #[cfg(unix)]
    std::os::unix::fs::DirBuilderExt::mode(&mut b, 0o700);
    match b.create(p) {
        Err(e) if e.kind() != std::io::ErrorKind::AlreadyExists => return Err(unwritable(p, e.into())),
        _ => {}
    }
    if !plain_folder(p).map_err(|e| unwritable(p, e.into()))? {
        return Err(said(Error::new(ErrorCode::Refused, format!("{} is not a plain folder. Remove it, then try again.", p.display())),
            "inTheWay", serde_json::json!({ "path": p })));
    }
    Ok(())
}

/// `e` with what it says in parts ([`crate::bundle::SAID`]), besides what its detail has.
pub(crate) fn said(mut e: Error, why: &str, mut with: serde_json::Value) -> Error {
    with["why"] = why.into();
    let mut detail = e.detail.take().unwrap_or_else(|| serde_json::json!({}));
    detail[crate::bundle::SAID] = with;
    e.with_detail(detail)
}

/// `folder` cannot be written: where, and what the player can do about it. The system's own words are for a report.
pub(crate) fn unwritable(folder: &Path, e: Error) -> Error {
    let plain = Error::new(e.code, format!(
        "Kiln could not write its download into {}. Check the disk has room, the folder can be written to and no antivirus blocks it, then try again. Nothing was installed.",
        folder.display())).with_detail(serde_json::json!({ "system": e.message }));
    said(plain, "unwritable", serde_json::json!({ "folder": folder }))
}

pub(crate) fn lock_file(dirs: &DataDirs, name: &str) -> Result<(PathBuf, std::fs::File)> {
    let runtime = dirs.runtime();
    std::fs::create_dir_all(&runtime).map_err(|e| unwritable(&runtime, e.into()))?;
    let root = runtime.join(WORK);
    own_folder(&root)?;
    let path = root.join(name);
    let f = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(&path).map_err(|e| unwritable(&root, e.into()))?;
    Ok((path, f))
}
