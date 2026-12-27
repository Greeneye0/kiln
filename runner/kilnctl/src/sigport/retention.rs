// SPDX-License-Identifier: MIT
//! The cache is also a host's archive. Only new, verified server copies made by kilnctl have receipts.
use super::{KEEP_NEWEST, cache_dir, to_prune};
use crate::{config, util};
use kiln_manage::filecache::FileKey;
use std::fs::{self, File};
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::SystemTime;

static ADDED: AtomicBool = AtomicBool::new(false);

/// Hold the directory shared through the whole command, including Python tools that reopen the baseline.
pub(crate) struct Reader(File);

pub(crate) fn reader(may_copy: bool) -> Option<Reader> {
    if may_copy { fs::create_dir_all(cache_dir()).ok()?; }
    let dir = File::options().read(true).custom_flags(libc::O_DIRECTORY | libc::O_NOFOLLOW).open(cache_dir()).ok()?;
    dir.lock_shared().ok()?;
    Some(Reader(dir))
}

impl Drop for Reader {
    fn drop(&mut self) {
        if ADDED.swap(false, Ordering::Relaxed) && self.0.unlock().is_ok() && self.0.try_lock().is_ok() {
            // Anchor all removals to the open directory, even if the cache path changes.
            use std::os::fd::AsRawFd;
            let _ = prune(Path::new(&format!("/proc/self/fd/{}", self.0.as_raw_fd())));
        }
    }
}

fn single_file(p: &Path) -> Option<fs::Metadata> {
    let m = p.symlink_metadata().ok()?;
    (m.is_file() && m.nlink() == 1).then_some(m)
}

pub(super) fn record(exe: &Path, sha: &str, copy: &File) {
    if !cache_dir().is_symlink() && let Ok(m) = copy.metadata() && m.nlink() == 1
        && let Some(key) = FileKey::from_metadata(&m)
        && let Ok(f) = File::create_new(exe.with_extension("kilnctl-server"))
        && serde_json::to_writer(f, &(sha, m.dev(), key)).is_ok()
    {
        ADDED.store(true, Ordering::Relaxed);
    }
}

/// A host may have replaced our copy, linked it, or kept an archive beside it for a lab.
fn owned(exe: &Path, sha: &str) -> Option<SystemTime> {
    let marker = exe.with_extension("kilnctl-server");
    let m = single_file(exe)?;
    if single_file(&marker)?.len() > 512
        || !exe.with_extension("kfc").symlink_metadata().is_err_and(|e| e.kind() == std::io::ErrorKind::NotFound)
    {
        return None;
    }
    let receipt: (String, u64, FileKey) = serde_json::from_slice(&fs::read(marker).ok()?).ok()?;
    (receipt.0 == sha && receipt.1 == m.dev() && receipt.2 == FileKey::from_metadata(&m)?).then_some(m.modified().ok()?)
}

/// Other tools can have a baseline open without holding kilnctl's lock. Take one snapshot only when
/// there is actually something to prune. Include executable images as well as open files.
fn open_files() -> std::collections::HashSet<std::path::PathBuf> {
    let mut paths = std::collections::HashSet::new();
    for pid in crate::procs::pids() {
        let root = std::path::PathBuf::from(format!("/proc/{pid}"));
        let fds = fs::read_dir(root.join("fd")).into_iter().flatten().flatten().map(|e| e.path());
        for p in fds.chain([root.join("exe")]) {
            if let Ok(path) = fs::read_link(p) && path.extension().is_some_and(|s| s == "exe") {
                paths.insert(path);
            }
        }
    }
    paths
}

fn prune(dir: &Path) -> Option<()> {
    let mut entries = Vec::new();
    let mut linked = Vec::new();
    for item in fs::read_dir(dir).ok()? {
        let e = item.ok()?;
        if e.file_type().ok()?.is_symlink() {
            if let Ok(target) = e.path().canonicalize() { linked.push(target); }
            continue;
        }
        let name = e.file_name();
        let Some(sha) = name.to_str()?.strip_suffix(".exe") else { continue };
        if sha.len() == 64 && sha.bytes().all(|b| b.is_ascii_hexdigit()) && let Some(time) = owned(&e.path(), sha) {
            entries.push((time, sha.to_string()));
        }
    }
    if entries.len() <= KEEP_NEWEST { return Some(()); }
    // config::list drops read errors. A missing instance or an unreadable exe must keep the whole cache.
    let mut in_use = Vec::new();
    for item in fs::read_dir(config::instances_dir()).ok()? {
        let file = item.ok()?.file_name();
        let Some(name) = file.to_str()?.strip_suffix(".toml") else { continue };
        let inst = kiln_manage::server::instance::load(name).ok()?;
        in_use.push(util::sha256(&inst.exe()).ok()?);
    }
    let old = to_prune(entries, KEEP_NEWEST, &in_use);
    if old.is_empty() { return Some(()); }
    let open = open_files();
    for sha in old {
        let exe = dir.join(format!("{sha}.exe"));
        let path = exe.canonicalize().ok()?;
        if linked.contains(&path) || open.contains(&path) { continue; }
        if owned(&exe, &sha).is_some() && fs::remove_file(&exe).is_ok() {
            let _ = fs::remove_file(exe.with_extension("kilnctl-server"));
        }
    }
    Some(())
}
