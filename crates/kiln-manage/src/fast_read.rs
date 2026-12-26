//! Parallel, memory-bounded reading and hashing for `.kiln` packages and mod folders.
//!
//! Caps CPU workers (Play: at most 8 and cores - 1; background: at most half), bounds concurrent disk reads
//! (`IoLimiter`, 2-3 permits in 1 MiB pieces), relays non-`Sync` `stop` closures from the calling thread
//! (`StopWatch`), and runs inline with zero threads on 1-thread PCs or small workloads.

use crate::{Error, ErrorCode, Result};
use sha2::{Digest, Sha256};
use std::fs::File;
use std::io::Read;
#[cfg(not(feature = "cooktools"))]
use std::num::NonZeroUsize;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
#[cfg(feature = "zip")]
use std::sync::Arc;
use std::sync::{Condvar, Mutex};

/// Per-thread streaming buffer: most files of a mod in one read, so that a hard disk does not jump between them.
pub(crate) const PIECE_BYTES: usize = 1 << 20;
/// Per-worker read buffer for ZIP entries.
#[cfg(feature = "zip")]
pub(crate) const ZIP_BUF_BYTES: usize = 128 * 1024;
/// Cadence for polling `stop()` inside long streaming loops (matches `mod_package` 4 MiB).
pub(crate) const STOP_EVERY_BYTES: u64 = 4 << 20;
/// Below these thresholds we stay inline so 30 small mods pay no thread-spawn overhead.
pub(crate) const PARALLEL_MIN_BYTES: u64 = 512 * 1024;
pub(crate) const PARALLEL_MIN_FILES: usize = 8;
#[cfg(feature = "zip")]
pub(crate) const PARALLEL_MIN_ENTRIES: usize = 4;

#[cfg(test)]
std::thread_local! {
    static TEST_WORKERS: std::cell::Cell<Option<usize>> = const { std::cell::Cell::new(None) };
}

#[cfg(test)]
pub(crate) fn with_test_workers<T>(workers: usize, f: impl FnOnce() -> T) -> T {
    struct Reset(Option<usize>);
    impl Drop for Reset { fn drop(&mut self) { TEST_WORKERS.with(|c| c.set(self.0)); } }
    let _reset = Reset(TEST_WORKERS.with(|c| c.replace(Some(workers.max(1)))));
    f()
}

/// Per-test scoped read/inflate counters (isolated from concurrent unit tests in the same process).
#[cfg(test)]
pub(crate) mod counters {
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::sync::Arc;

    #[derive(Default)]
    pub(crate) struct Bag {
        file_hashes: AtomicU64,
        zip_entries_inflated: AtomicU64,
        zip_whole_hashes: AtomicU64,
        /// Where a package was read, in this order: (from, to).
        pub(crate) reads: std::sync::Mutex<Vec<(u64, u64)>>,
    }

    #[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
    pub(crate) struct Counts {
        pub file_hashes: u64,
        pub zip_entries_inflated: u64,
        pub zip_whole_hashes: u64,
    }

    std::thread_local! {
        static ACTIVE: std::cell::RefCell<Option<Arc<Bag>>> = const { std::cell::RefCell::new(None) };
    }

    pub(crate) fn current() -> Option<Arc<Bag>> { ACTIVE.with(|c| c.borrow().clone()) }

    pub(crate) fn with_bag<T>(bag: Option<Arc<Bag>>, f: impl FnOnce() -> T) -> T {
        struct Reset(Option<Arc<Bag>>);
        impl Drop for Reset { fn drop(&mut self) { ACTIVE.with(|c| *c.borrow_mut() = self.0.take()); } }
        let _r = Reset(ACTIVE.with(|c| std::mem::replace(&mut *c.borrow_mut(), bag)));
        f()
    }

    pub(crate) fn measure<T>(f: impl FnOnce() -> T) -> (T, Counts) {
        let bag = Arc::new(Bag::default());
        let out = with_bag(Some(bag.clone()), f);
        let counts = Counts {
            file_hashes: bag.file_hashes.load(Ordering::Relaxed),
            zip_entries_inflated: bag.zip_entries_inflated.load(Ordering::Relaxed),
            zip_whole_hashes: bag.zip_whole_hashes.load(Ordering::Relaxed),
        };
        (out, counts)
    }

    #[cfg(feature = "zip")]
    pub(crate) fn zip_read(at: u64, len: usize) {
        ACTIVE.with(|c| if let Some(b) = &*c.borrow() { b.reads.lock().unwrap().push((at, at + len as u64)); });
    }
    pub(crate) fn inc_file_hash() { ACTIVE.with(|c| if let Some(b) = &*c.borrow() { b.file_hashes.fetch_add(1, Ordering::Relaxed); }); }
    #[cfg(feature = "zip")]
    pub(crate) fn inc_zip_entry_inflated() { ACTIVE.with(|c| if let Some(b) = &*c.borrow() { b.zip_entries_inflated.fetch_add(1, Ordering::Relaxed); }); }
    #[cfg(feature = "zip")]
    pub(crate) fn inc_zip_whole_hash() { ACTIVE.with(|c| if let Some(b) = &*c.borrow() { b.zip_whole_hashes.fetch_add(1, Ordering::Relaxed); }); }
}

fn host_threads() -> usize {
    #[cfg(feature = "cooktools")]
    { crate::cook_pool::host_threads() }
    #[cfg(not(feature = "cooktools"))]
    { std::thread::available_parallelism().map(NonZeroUsize::get).unwrap_or(1) }
}

/// Play / foreground worker cap: at most 8 and at most all logical cores but one.
pub(crate) fn play_workers() -> usize {
    #[cfg(test)]
    if let Some(n) = TEST_WORKERS.with(|c| c.get()) { return n; }
    host_threads().saturating_sub(1).clamp(1, 8)
}

/// Background worker cap: at most half the cores (matching `cook_pool`), stepping up if Play joined.
#[cfg(feature = "cooktools")]
pub(crate) fn background_workers() -> usize {
    #[cfg(test)]
    if let Some(n) = TEST_WORKERS.with(|c| c.get()) { return n; }
    if crate::cook_pool::is_play() { return play_workers(); }
    (host_threads() / 2).clamp(1, 8)
}

/// Concurrent disk reads allowed at once (2-3 so HDDs do not thrash while CPU cores stay busy).
pub(crate) fn io_concurrency(workers: usize) -> usize { workers.clamp(1, 3) }

/// Semaphore limiting simultaneous blocking disk reads.
pub(crate) struct IoLimiter {
    free: Mutex<usize>,
    cv: Condvar,
}

pub(crate) struct IoPermit<'a>(&'a IoLimiter);

impl Drop for IoPermit<'_> {
    fn drop(&mut self) {
        *self.0.free.lock().unwrap_or_else(|e| e.into_inner()) += 1;
        self.0.cv.notify_one();
    }
}

impl IoLimiter {
    pub(crate) fn new(permits: usize) -> IoLimiter {
        IoLimiter { free: Mutex::new(permits.max(1)), cv: Condvar::new() }
    }
    pub(crate) fn acquire(&self) -> IoPermit<'_> {
        let mut free = self.free.lock().unwrap_or_else(|e| e.into_inner());
        while *free == 0 { free = self.cv.wait(free).unwrap_or_else(|e| e.into_inner()); }
        *free -= 1;
        IoPermit(self)
    }
}

/// How far the one pass over a whole package has come. Its entries are read behind it, out of the system's cache: a hard
/// disk sees one stream from the front to the end, not one per thread.
#[cfg(feature = "zip")]
pub(crate) struct Pass {
    at: Mutex<u64>,
    cv: Condvar,
}

/// Ends the pass however its thread ends, so that nobody waits for it any longer.
#[cfg(feature = "zip")]
struct PassEnd<'a>(&'a Pass);

#[cfg(feature = "zip")]
impl Drop for PassEnd<'_> {
    fn drop(&mut self) { self.0.come_to(u64::MAX); }
}

#[cfg(feature = "zip")]
impl Pass {
    pub(crate) fn new() -> Pass { Pass { at: Mutex::new(0), cv: Condvar::new() } }
    fn come_to(&self, at: u64) {
        *self.at.lock().unwrap_or_else(|e| e.into_inner()) = at;
        self.cv.notify_all();
    }
    /// Waits until the pass is behind `end`; false when `stop` said so first.
    pub(crate) fn wait_for(&self, end: u64, stop: &dyn Fn() -> bool) -> bool {
        let mut at = self.at.lock().unwrap_or_else(|e| e.into_inner());
        while *at < end {
            drop(at);
            if stop() { return false; }
            at = self.at.lock().unwrap_or_else(|e| e.into_inner());
            if *at < end {
                at = self.cv.wait_timeout(at, std::time::Duration::from_millis(10)).unwrap_or_else(|e| e.into_inner()).0;
            }
        }
        true
    }
}

/// Workers only count bytes. The thread polling StopWatch owns the task and reports cumulative work,
/// including the sequential read ahead when it would otherwise leave a large entry waiting in silence.
pub(crate) fn reporting<'a>(
    bytes: &'a AtomicU64, progress: &'a mut dyn crate::task::Progress, action: &'static str,
) -> impl Fn() -> bool + 'a {
    let progress = std::cell::RefCell::new(progress);
    let shown = std::cell::Cell::new(0);
    move || {
        let mut p = progress.borrow_mut();
        let done = bytes.load(Ordering::Relaxed);
        if done / STOP_EVERY_BYTES > shown.get() {
            shown.set(done / STOP_EVERY_BYTES);
            p.report(None, &format!("{action} ({} MiB)", done >> 20));
        }
        p.canceled()
    }
}

/// Relays a non-`Sync` `stop: &dyn Fn() -> bool` into scoped workers by polling `stop` on the calling thread.
struct StopWatch {
    stopped: AtomicBool,
    state: Mutex<(usize, u64)>,
    cv: Condvar,
}

struct WorkerGuard<'a>(&'a StopWatch);

impl Drop for WorkerGuard<'_> {
    fn drop(&mut self) {
        let mut s = self.0.state.lock().unwrap_or_else(|e| e.into_inner());
        s.0 = s.0.saturating_sub(1);
        if s.0 == 0 { self.0.cv.notify_one(); }
    }
}

impl StopWatch {
    fn new(workers: usize) -> StopWatch {
        StopWatch { stopped: AtomicBool::new(false), state: Mutex::new((workers, 0)), cv: Condvar::new() }
    }
    fn guard(&self) -> WorkerGuard<'_> { WorkerGuard(self) }
    fn is_stopped(&self) -> bool { self.stopped.load(Ordering::Acquire) }
    fn poke(&self) {
        if !self.stopped.load(Ordering::Relaxed)
            && let Ok(mut s) = self.state.try_lock()
        {
            s.1 = s.1.wrapping_add(1);
            self.cv.notify_one();
        }
    }
    fn wait(&self, stop: &dyn Fn() -> bool) {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        let mut seen = s.1;
        while s.0 > 0 {
            drop(s);
            if stop() {
                self.stopped.store(true, Ordering::Release);
                return;
            }
            s = self.state.lock().unwrap_or_else(|e| e.into_inner());
            if s.0 == 0 { break; }
            if s.1 != seen { seen = s.1; continue; }
            let (g, _) = self.cv.wait_timeout(s, std::time::Duration::from_millis(10)).unwrap_or_else(|e| e.into_inner());
            s = g;
            seen = s.1;
        }
    }
}

/// Streams `path` into SHA-256 using `buf`, holding `io` only during disk reads.
pub(crate) fn sha256_file_with(
    path: &Path,
    io: Option<&IoLimiter>,
    buf: &mut [u8],
    bytes: Option<&AtomicU64>,
    stop: &dyn Fn() -> bool,
) -> Result<(String, u64)> {
    #[cfg(test)]
    counters::inc_file_hash();
    let mut f = { let _p = io.map(IoLimiter::acquire); File::open(path)? };
    let (mut h, mut total, mut since_stop) = (Sha256::new(), 0u64, 0u64);
    loop {
        let n = {
            let _p = io.map(IoLimiter::acquire);
            loop {
                match f.read(buf) {
                    Ok(n) => break n,
                    Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                    Err(e) => return Err(e.into()),
                }
            }
        };
        if n == 0 { break; }
        h.update(&buf[..n]);
        total += n as u64;
        if let Some(bytes) = bytes { bytes.fetch_add(n as u64, Ordering::Relaxed); }
        since_stop += n as u64;
        if bytes.is_some() || since_stop >= STOP_EVERY_BYTES {
            since_stop = 0;
            if stop() { return Err(Error::new(ErrorCode::Canceled, "Canceled while reading mod files.")); }
        }
    }
    Ok((crate::hash::hex(h.finalize().as_slice()), total))
}

/// Runs `work(idx, state, io_opt, buf, check_stop)` over `0..count`, inline when small/1-thread or across `workers`.
/// `make_state` builds per-worker state once per thread; returns the lowest-index error (or `Canceled`).
pub(crate) fn run_indexed_with<S, M, F>(
    count: usize,
    total_bytes: u64,
    min_items: usize,
    workers: usize,
    stop: &dyn Fn() -> bool,
    make_state: M,
    work: F,
) -> Result<()>
where
    M: Fn() -> S + Sync,
    F: Fn(usize, &mut S, Option<&IoLimiter>, &mut [u8], &dyn Fn() -> bool) -> Result<()> + Sync,
{
    if count == 0 { return Ok(()); }
    let workers = workers.max(1).min(count);
    if workers <= 1 || count < min_items || total_bytes < PARALLEL_MIN_BYTES {
        let mut state = make_state();
        let mut buf = vec![0u8; if total_bytes >= PIECE_BYTES as u64 { PIECE_BYTES } else { 64 * 1024 }];
        for i in 0..count {
            if stop() { return Err(Error::new(ErrorCode::Canceled, "Canceled while reading mod files.")); }
            work(i, &mut state, None, &mut buf, stop)?;
        }
        return Ok(());
    }

    let io = IoLimiter::new(io_concurrency(workers));
    let next = AtomicUsize::new(0);
    let first_err_idx = AtomicUsize::new(usize::MAX);
    let first_err: Mutex<Option<(usize, Error)>> = Mutex::new(None);
    let canceled = AtomicBool::new(false);
    let watch = StopWatch::new(workers);
    #[cfg(test)]
    let bag = counters::current();

    std::thread::scope(|scope| {
        for _ in 0..workers {
            let (w_io, w_next, w_err_idx, w_err, w_canceled, w_watch, w_make, w_work) =
                (&io, &next, &first_err_idx, &first_err, &canceled, &watch, &make_state, &work);
            #[cfg(test)]
            let w_bag = bag.clone();
            scope.spawn(move || {
                let run = || {
                    let _guard = w_watch.guard();
                    let mut state = w_make();
                    let mut buf = vec![0u8; PIECE_BYTES];
                    loop {
                        if w_watch.is_stopped() || w_canceled.load(Ordering::Acquire) {
                            w_canceled.store(true, Ordering::Release);
                            break;
                        }
                        let i = w_next.fetch_add(1, Ordering::Relaxed);
                        if i >= count || i >= w_err_idx.load(Ordering::Acquire) { break; }
                        w_watch.poke();
                        let check = || {
                            w_watch.poke();
                            w_watch.is_stopped() || w_canceled.load(Ordering::Relaxed) || i >= w_err_idx.load(Ordering::Relaxed)
                        };
                        if let Err(e) = w_work(i, &mut state, Some(w_io), &mut buf, &check) {
                            if w_watch.is_stopped() || w_canceled.load(Ordering::Relaxed) {
                                w_canceled.store(true, Ordering::Release);
                                break;
                            }
                            if e.code == ErrorCode::Canceled { continue; }
                            if i < w_err_idx.load(Ordering::Acquire) {
                                w_err_idx.fetch_min(i, Ordering::AcqRel);
                                let mut g = w_err.lock().unwrap_or_else(|x| x.into_inner());
                                if g.as_ref().is_none_or(|(prev, _)| i < *prev) { *g = Some((i, e)); }
                            }
                        }
                    }
                };
                #[cfg(test)]
                counters::with_bag(w_bag, run);
                #[cfg(not(test))]
                run();
            });
        }
        watch.wait(stop);
    });

    if watch.is_stopped() || canceled.load(Ordering::Acquire) || stop() {
        return Err(Error::new(ErrorCode::Canceled, "Canceled while reading mod files."));
    }
    if let Some((_, err)) = first_err.into_inner().unwrap_or_else(|e| e.into_inner()) {
        return Err(err);
    }
    Ok(())
}

/// [`run_indexed_with`] for stateless workers.
pub(crate) fn run_indexed<F>(
    count: usize,
    total_bytes: u64,
    min_items: usize,
    workers: usize,
    stop: &dyn Fn() -> bool,
    work: F,
) -> Result<()>
where
    F: Fn(usize, Option<&IoLimiter>, &mut [u8], &dyn Fn() -> bool) -> Result<()> + Sync,
{
    run_indexed_with(count, total_bytes, min_items, workers, stop, || (), |i, _, io, buf, check| work(i, io, buf, check))
}

/// Hashes `files` (`(abs_path, rel_path, size_hint)`) in directory order across up to `workers` threads.
pub(crate) fn hash_file_list(
    files: &[(PathBuf, String, u64)],
    workers: usize,
    bytes: Option<&AtomicU64>,
    stop: &dyn Fn() -> bool,
) -> Result<Vec<crate::hash::Record>> {
    let total_bytes: u64 = files.iter().map(|(_, _, sz)| *sz).fold(0u64, u64::saturating_add);
    let slots: Vec<Mutex<Option<crate::hash::Record>>> = (0..files.len()).map(|_| Mutex::new(None)).collect();
    run_indexed(files.len(), total_bytes, PARALLEL_MIN_FILES, workers, stop, |i, io, buf, check| {
        let (path, rel, _) = &files[i];
        let (sha256, size) = sha256_file_with(path, io, buf, bytes, check)?;
        *slots[i].lock().unwrap_or_else(|e| e.into_inner()) = Some(crate::hash::Record { path: rel.clone(), size, sha256 });
        Ok(())
    })?;
    Ok(slots.into_iter().map(|s| s.into_inner().unwrap_or_else(|e| e.into_inner()).expect("hashed")).collect())
}

/// Verifies every `(path, expected_sha256_hex, expected_size, size_hint)` across up to `workers` threads.
/// Returns `None` on `stop()`, `Some(true)` if all matched, `Some(false)` on first mismatch or I/O error.
pub(crate) fn verify_files_sha256(
    files: &[(PathBuf, &str, Option<u64>, u64)],
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> Option<bool> {
    let total_bytes: u64 = files.iter().map(|(_, _, _, sz)| *sz).fold(0u64, u64::saturating_add);
    match run_indexed(files.len(), total_bytes, PARALLEL_MIN_FILES, workers, stop, |i, io, buf, check| {
        let (path, want, expected_size, _) = &files[i];
        let (have, actual_size) = sha256_file_with(path, io, buf, None, check)?;
        if !have.eq_ignore_ascii_case(want) || expected_size.is_some_and(|s| s != actual_size) {
            return Err(Error::new(ErrorCode::HashMismatch, "file mismatch"));
        }
        Ok(())
    }) {
        Ok(()) => Some(true),
        Err(e) if e.code == ErrorCode::Canceled => None,
        Err(_) => Some(false),
    }
}

// ------------------------------------------------------------------------------- random-access ZIP reader ----

#[cfg(feature = "zip")]
#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) struct FileIdentity {
    len: u64,
    modified: Option<std::time::SystemTime>,
    #[cfg(unix)]
    dev: u64,
    key: Option<crate::filecache::FileKey>,
}

#[cfg(feature = "zip")]
impl FileIdentity {
    pub(crate) fn of_file(file: &File, _path: &Path) -> std::io::Result<FileIdentity> {
        let md = file.metadata()?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            Ok(FileIdentity { len: md.len(), modified: md.modified().ok(), dev: md.dev(), key: crate::filecache::FileKey::from_metadata(&md) })
        }
        #[cfg(not(unix))]
        {
            Ok(FileIdentity { len: md.len(), modified: md.modified().ok(), key: crate::filecache::FileKey::of(_path) })
        }
    }

    pub(crate) fn is_strong(&self) -> bool { self.key.is_some() }

    /// The same file, as long and written at the same time. The change time does not count here: a hard link made of the
    /// file, or a mark that Windows puts on it, moves that without a byte changing.
    fn same_file(&self, other: &FileIdentity) -> bool {
        let still = |id: &FileIdentity| FileIdentity { key: id.key.map(|k| crate::filecache::FileKey { changed: 0, ..k }), ..*id };
        still(self) == still(other)
    }

    pub(crate) fn of_path(path: &Path) -> Option<FileIdentity> {
        let md = std::fs::metadata(path).ok()?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            Some(FileIdentity { len: md.len(), modified: md.modified().ok(), dev: md.dev(), key: crate::filecache::FileKey::from_metadata(&md) })
        }
        #[cfg(not(unix))]
        {
            Some(FileIdentity { len: md.len(), modified: md.modified().ok(), key: crate::filecache::FileKey::of(path) })
        }
    }
}

/// Cloneable `Read + Seek` over one `.kiln` file for `zip::ZipArchive::clone()`.
/// Unix shares one `Arc<File>` via stateless `read_at`; Windows opens per worker and verifies `FileIdentity`.
#[cfg(feature = "zip")]
pub(crate) struct AtReader {
    path: Arc<PathBuf>,
    #[cfg(unix)]
    file: Arc<File>,
    #[cfg(not(unix))]
    file: Option<File>,
    #[cfg(not(unix))]
    file_pos: u64,
    identity: FileIdentity,
    len: u64,
    pos: u64,
    io: Arc<IoLimiter>,
    buf: Vec<u8>,
    buf_start: u64,
    buf_len: usize,
}

#[cfg(feature = "zip")]
impl Clone for AtReader {
    fn clone(&self) -> Self {
        AtReader {
            path: self.path.clone(),
            #[cfg(unix)]
            file: self.file.clone(),
            #[cfg(not(unix))]
            file: None,
            #[cfg(not(unix))]
            file_pos: 0,
            identity: self.identity,
            len: self.len,
            pos: 0,
            io: self.io.clone(),
            buf: Vec::new(),
            buf_start: 0,
            buf_len: 0,
        }
    }
}

#[cfg(feature = "zip")]
impl AtReader {
    pub(crate) fn open(path: &Path, io: Arc<IoLimiter>) -> std::io::Result<AtReader> {
        let file = File::open(path)?;
        let identity = FileIdentity::of_file(&file, path)?;
        let len = identity.len;
        Ok(AtReader {
            path: Arc::new(path.to_path_buf()),
            #[cfg(unix)]
            file: Arc::new(file),
            #[cfg(not(unix))]
            file: Some(file),
            #[cfg(not(unix))]
            file_pos: 0,
            identity,
            len,
            pos: 0,
            io,
            buf: Vec::new(),
            buf_start: 0,
            buf_len: 0,
        })
    }

    pub(crate) fn len(&self) -> u64 { self.len }
    #[cfg(feature = "cooktools")]
    pub(crate) fn identity(&self) -> FileIdentity { self.identity }

    /// Checks BOTH the open handle (in-place writes) and the path on disk (atomic replace/delete).
    pub(crate) fn unchanged(&self) -> bool {
        let path_ok = FileIdentity::of_path(&self.path).is_some_and(|now| now.same_file(&self.identity));
        if !path_ok { return false; }
        #[cfg(unix)]
        { FileIdentity::of_file(&self.file, &self.path).is_ok_and(|now| now.same_file(&self.identity)) }
        #[cfg(not(unix))]
        {
            match &self.file {
                Some(f) => FileIdentity::of_file(f, &self.path).is_ok_and(|now| now.same_file(&self.identity)),
                None => true,
            }
        }
    }

    fn read_at_raw(&mut self, offset: u64, dst: &mut [u8]) -> std::io::Result<usize> {
        if dst.is_empty() || offset >= self.len { return Ok(0); }
        let _p = self.io.acquire();
        #[cfg(unix)]
        {
            use std::os::unix::fs::FileExt;
            loop {
                match self.file.read_at(dst, offset) {
                    Ok(n) => {
                        #[cfg(test)]
                        counters::zip_read(offset, n);
                        return Ok(n);
                    }
                    Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                    Err(e) => return Err(e),
                }
            }
        }
        #[cfg(not(unix))]
        {
            use std::io::{Seek, SeekFrom};
            if self.file.is_none() {
                let f = File::open(&*self.path)?;
                if !FileIdentity::of_file(&f, &self.path)?.same_file(&self.identity) {
                    return Err(std::io::Error::other("the package changed while it was read"));
                }
                self.file = Some(f);
                self.file_pos = 0;
            }
            let f = self.file.as_mut().expect("opened above");
            if self.file_pos != offset {
                f.seek(SeekFrom::Start(offset))?;
                self.file_pos = offset;
            }
            let n = loop {
                match f.read(dst) {
                    Ok(n) => break n,
                    Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                    Err(e) => return Err(e),
                }
            };
            self.file_pos += n as u64;
            #[cfg(test)]
            counters::zip_read(offset, n);
            Ok(n)
        }
    }

    pub(crate) fn read_exact_at(&mut self, mut offset: u64, mut out: &mut [u8]) -> std::io::Result<()> {
        while !out.is_empty() {
            let n = self.read_at_raw(offset, out)?;
            if n == 0 {
                return Err(std::io::Error::new(std::io::ErrorKind::UnexpectedEof, "unexpected end of .kiln"));
            }
            offset += n as u64;
            out = &mut out[n..];
        }
        Ok(())
    }

    /// Reads the whole file from the front to the end, telling `pass` how far it came; its SHA-256 when `hash`.
    pub(crate) fn pass_over(&self, hash: bool, pass: &Pass, buf: &mut [u8], bytes: Option<&AtomicU64>, stop: &dyn Fn() -> bool, abort: &AtomicBool) -> Result<Option<String>> {
        #[cfg(test)]
        if hash { counters::inc_zip_whole_hash(); }
        let _end = PassEnd(pass);
        let mut reader = self.clone();
        let (mut h, mut offset, mut since_stop) = (hash.then(Sha256::new), 0u64, 0u64);
        loop {
            let n = reader.read_at_raw(offset, buf)?;
            if n == 0 { break; }
            offset += n as u64;
            if let Some(bytes) = bytes { bytes.fetch_add(n as u64, Ordering::Relaxed); }
            pass.come_to(offset);
            if let Some(h) = &mut h { h.update(&buf[..n]); }
            since_stop += n as u64;
            if bytes.is_some() || since_stop >= STOP_EVERY_BYTES {
                since_stop = 0;
                if stop() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
                if abort.load(Ordering::Relaxed) {
                    return Err(Error::new(ErrorCode::Canceled, "Aborted after earlier .kiln error."));
                }
            }
        }
        if offset != self.len || !reader.unchanged() {
            return Err(Error::new(ErrorCode::HashMismatch, "the package changed while it was read"));
        }
        Ok(h.map(|h| crate::hash::hex(h.finalize().as_slice())))
    }
}

#[cfg(feature = "zip")]
impl std::io::Read for AtReader {
    fn read(&mut self, dst: &mut [u8]) -> std::io::Result<usize> {
        if dst.is_empty() || self.pos >= self.len { return Ok(0); }
        if self.buf_len > 0 && self.pos >= self.buf_start && self.pos < self.buf_start + self.buf_len as u64 {
            let off = (self.pos - self.buf_start) as usize;
            let take = (self.buf_len - off).min(dst.len());
            dst[..take].copy_from_slice(&self.buf[off..off + take]);
            self.pos += take as u64;
            return Ok(take);
        }
        if dst.len() >= ZIP_BUF_BYTES {
            let n = self.read_at_raw(self.pos, dst)?;
            self.pos += n as u64;
            return Ok(n);
        }
        self.buf_len = 0;
        if self.buf.len() < ZIP_BUF_BYTES { self.buf.resize(ZIP_BUF_BYTES, 0); }
        let mut tmp = std::mem::take(&mut self.buf);
        let res = self.read_at_raw(self.pos, &mut tmp);
        self.buf = tmp;
        let n = res?;
        self.buf_start = self.pos;
        self.buf_len = n;
        let take = n.min(dst.len());
        dst[..take].copy_from_slice(&self.buf[..take]);
        self.pos += take as u64;
        Ok(take)
    }
}

#[cfg(feature = "zip")]
impl std::io::Seek for AtReader {
    fn seek(&mut self, from: std::io::SeekFrom) -> std::io::Result<u64> {
        let next = match from {
            std::io::SeekFrom::Start(o) => o as i128,
            std::io::SeekFrom::End(d) => self.len as i128 + d as i128,
            std::io::SeekFrom::Current(d) => self.pos as i128 + d as i128,
        };
        if next < 0 {
            return Err(std::io::Error::new(std::io::ErrorKind::InvalidInput, "invalid seek to negative position"));
        }
        self.pos = next as u64;
        Ok(self.pos)
    }
}

/// Bounded in-process handoff of a package's planned `Content` from `cook::plan` to `cook::cook_one_mod`.
/// Validated by strong `FileIdentity` + central-directory SHA-256 so any replacement or overwrite misses.
#[cfg(all(feature = "zip", feature = "cooktools"))]
pub(crate) mod handoff {
    use super::FileIdentity;
    use crate::mod_package::Content;
    use std::collections::VecDeque;
    use std::path::{Path, PathBuf};
    use std::sync::{Mutex, OnceLock};

    const MAX_ENTRIES: usize = 32;
    pub(crate) type Stamp = (FileIdentity, String);

    fn table() -> &'static Mutex<VecDeque<(PathBuf, Stamp, Content)>> {
        static TABLE: OnceLock<Mutex<VecDeque<(PathBuf, Stamp, Content)>>> = OnceLock::new();
        TABLE.get_or_init(|| Mutex::new(VecDeque::new()))
    }

    fn norm(path: &Path) -> PathBuf { std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf()) }

    pub(crate) fn put(path: &Path, stamp: Stamp, content: Content) {
        if !stamp.0.is_strong() { return; }
        let key = norm(path);
        let mut q = table().lock().unwrap_or_else(|e| e.into_inner());
        q.retain(|(p, _, _)| p != &key);
        if q.len() >= MAX_ENTRIES { q.pop_front(); }
        q.push_back((key, stamp, content));
    }

    pub(crate) fn get(path: &Path) -> Option<(Content, Stamp)> {
        let now = FileIdentity::of_path(path)?;
        if !now.is_strong() { return None; }
        let key = norm(path);
        let q = table().lock().unwrap_or_else(|e| e.into_inner());
        q.iter().rev().find(|(p, (id, _), _)| p == &key && *id == now).map(|(_, st, c)| (c.clone(), st.clone()))
    }
}
