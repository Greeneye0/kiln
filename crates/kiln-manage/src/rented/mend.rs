//! Files an upload left damaged on the host. Up to 0.2.0-dev.33.29 a broken SFTP upload went on where the host's copy
//! ended, and Pterodactyl's file server empties a file it opens to write: such a file has its size, zeros up to where
//! the first try broke off, and the right bytes after that. Uploads go whole there now ([`super::transport`]); what is
//! there already is found here and sent again with the next change of the server.
//!
//! Only copies the launcher put there are looked at: Kiln's own files by its receipt, mods by the launcher's marker or
//! receipt, and a mod's file only when the Library's copy proves the damage (the same size, zeros, then the same bytes
//! to the end). A file somebody changed is never one of them.

use super::path::RPath;
use super::transport::Session;
use crate::library::LibraryRef;
use crate::paths::DataDirs;
use crate::task::Progress;
use crate::Result;
use std::collections::BTreeSet;
use std::io::Read;
use std::path::{Path, PathBuf};

/// How much of a file's beginning is looked at.
const HEAD: usize = 4096;
/// Up to this size a file goes up in one write (32 KiB with its header): all of it arrives, or nothing.
const ONE_WRITE: u64 = 32_000;

fn zeros(head: &[u8]) -> bool {
    head.len() == HEAD && head.iter().all(|b| *b == 0)
}

/// Which of Kiln's files (path, size) begin with zeros on the host. None: the host keeps what it has when a file is
/// opened again, nothing to look for.
pub(super) fn kiln_files<'a>(s: &mut Session, files: impl Iterator<Item = (&'a str, u64)>, progress: &mut dyn Progress) -> Result<Option<BTreeSet<String>>> {
    let look: Vec<&str> = files.filter(|(_, size)| *size > ONE_WRITE).map(|(p, _)| p).collect();
    let mut out = BTreeSet::new();
    for (i, f) in look.iter().enumerate() {
        progress.report(Some(i as f32 / look.len() as f32), &format!("checking {f} on the server"));
        match s.head(&RPath::new(f)?, HEAD) {
            Ok(None) => return Ok(None),
            Ok(Some(h)) if zeros(&h) => {
                out.insert(f.to_string());
            }
            Ok(Some(_)) => {}
            Err(e) if super::transport::retryable(&e) || e.code == crate::ErrorCode::Canceled => return Err(e),
            // a file the host won't give: left as it is
            Err(_) => {}
        }
    }
    Ok(Some(out))
}

/// A damaged file of a mod the launcher put on the server.
pub(super) struct Broken {
    /// The mod's folder or package in the mirror.
    pub unit: PathBuf,
    pub library: LibraryRef,
    ours: PathBuf,
    there: PathBuf,
}

/// The damaged files of the launcher's mods in `mirror` (the host's bytes, on this PC) whose Library entry is still here.
pub(super) fn mods(dirs: &DataDirs, mirror: &Path) -> Result<Vec<Broken>> {
    let mut out = Vec::new();
    for (unit, library) in crate::server::control::placed(mirror)? {
        let Ok(src) = crate::library::path_of(dirs, &library) else { continue };
        let pairs = if unit.is_file() {
            let Ok(rec) = crate::library::record(dirs, &library) else { continue };
            crate::mod_package::payload(&rec).map(|name| (src.join(name), unit.clone())).into_iter().collect()
        } else {
            files_of(&src, &unit)?
        };
        for (ours, there) in pairs {
            if damaged(&ours, &there)? {
                out.push(Broken { unit: unit.clone(), library: library.clone(), ours, there });
            }
        }
    }
    Ok(out)
}

/// Puts the Library's bytes over the damaged ones in the mirror: the plan's comparison then sends them.
pub(super) fn put_right(broken: &[Broken]) -> Result<()> {
    for b in broken {
        std::fs::copy(&b.ours, &b.there).map_err(crate::util::io_at(&b.there, "copying to"))?;
    }
    Ok(())
}

/// Every file of the Library's `src` with its place in `unit`.
fn files_of(src: &Path, unit: &Path) -> Result<Vec<(PathBuf, PathBuf)>> {
    let mut out = Vec::new();
    let mut todo = vec![(src.to_path_buf(), unit.to_path_buf())];
    while let Some((from, to)) = todo.pop() {
        for e in std::fs::read_dir(&from).map_err(crate::util::io_at(&from, "reading"))? {
            let e = e?;
            let pair = (e.path(), to.join(e.file_name()));
            let kind = e.file_type()?;
            if kind.is_dir() {
                todo.push(pair);
            } else if kind.is_file() {
                out.push(pair);
            }
        }
    }
    Ok(out)
}

/// `there` is `ours` with its beginning replaced by zeros.
fn damaged(ours: &Path, there: &Path) -> Result<bool> {
    let size = |p: &Path| std::fs::symlink_metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len());
    match (size(ours), size(there)) {
        (Some(a), Some(b)) if a == b && a > ONE_WRITE => {}
        _ => return Ok(false),
    }
    let open = |p: &Path| std::fs::File::open(p).map_err(crate::util::io_at(p, "reading"));
    let block = |f: &mut std::fs::File, n: usize| -> std::io::Result<Vec<u8>> {
        let mut v = Vec::with_capacity(n);
        f.take(n as u64).read_to_end(&mut v)?;
        Ok(v)
    };
    let (mut a, mut b) = (open(ours)?, open(there)?);
    let mut n = HEAD;
    let mut start = true; // still in the zeros
    let mut lost = false;
    loop {
        let (x, y) = (block(&mut a, n)?, block(&mut b, n)?);
        if n == HEAD && !zeros(&y) {
            return Ok(false);
        }
        n = 1 << 20;
        if x.len() != y.len() {
            return Ok(false);
        }
        if y.is_empty() {
            return Ok(lost);
        }
        for (x, y) in x.iter().zip(&y) {
            start &= *y == 0;
            if x != y {
                if !start {
                    return Ok(false);
                }
                lost = true;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_lost_beginnings_count_as_damage() {
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "rented-mend").unwrap();
        let (a, b) = (t.path().join("a"), t.path().join("b"));
        let good: Vec<u8> = (0..100_000u32).map(|i| (i % 251) as u8).collect();
        std::fs::write(&a, &good).unwrap();
        let is = |edit: &dyn Fn(&mut Vec<u8>)| {
            let mut v = good.clone();
            edit(&mut v);
            std::fs::write(&b, &v).unwrap();
            damaged(&a, &b).unwrap()
        };
        assert!(is(&|v| v[..40_000].fill(0)));
        assert!(is(&|v| v[..99_999].fill(0)));
        assert!(!is(&|_| {}), "whole");
        assert!(!is(&|v| v[..100].fill(0)), "less than one write");
        assert!(!is(&|v| v[50_000..60_000].fill(0)), "zeros in the middle: somebody's change");
        assert!(!is(&|v| { v[..40_000].fill(0); v[70_000] ^= 1; }), "changed after the zeros too");
        assert!(!is(&|v| { v[..40_000].fill(0); v.push(1); }), "another size");
    }
}
