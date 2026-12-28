// SPDX-License-Identifier: GPL-3.0-or-later
// kiln-eml: build privately, then publish the header last. While installing data the live header is vanilla,
// whose containers and resource prefix are immutable. A crash at any publication boundary leaves a usable game.
use std::{collections::BTreeMap, fs::{self, File, OpenOptions}, io::{self, Read, Seek, SeekFrom}, path::{Path, PathBuf}, rc::Rc, time::{Duration, Instant}};
use crate::progress::archive_work::{self, Note};
use kfc::{container::{KFCFile, KFCReader, KFCWriter, KFCWriteError}, guid::{ContentHash, ResourceId}, reflection::TypeRegistry};

pub type Writer = KFCWriter<Rc<KFCFile>, Rc<TypeRegistry>>;
pub(crate) const VANILLA_HEADER: &str = ".vanilla-header";
#[cfg(test)]
thread_local! { pub(crate) static BEFORE_PUBLISH: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) }; }
#[cfg(test)]
thread_local! { static TEMP_OPEN: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) }; }
#[cfg(test)]
thread_local! { static TEMP_RECORDED: crate::cleanup::TestPoint = const { std::cell::Cell::new(None) }; }
// kiln-eml: deterministic validation/seal race seam; production has no callback here.
#[cfg(test)]
thread_local! { static AFTER_STAGE_VALIDATED: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) }; }
// kiln-eml: between the two copies of a restore (load.rs), for the tests that look at what is held meanwhile
#[cfg(test)]
thread_local! { pub(crate) static DURING_RESTORE: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) }; }
// kiln-eml: in HeldDir::remove on Windows, between letting the hold go and opening the path again (its path)
#[cfg(all(test, windows))]
thread_local! { static HOLD_RELEASED: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) }; }

pub fn regular(path: &Path) -> io::Result<()> {
    let m = fs::symlink_metadata(path)?;
    if !m.is_file() || m.file_type().is_symlink() {
        return Err(io::Error::other(format!("not a regular file: {}", path.display())));
    }
    #[cfg(windows)] {
        use std::os::windows::fs::MetadataExt;
        if (m.file_attributes() | attributes_by_name(path)?) & 0x400 != 0 { return Err(io::Error::other("reparse point")); }
    }
    Ok(())
}

/// kiln-eml: the attributes of `path` asked by name, under Wine (0 on Windows proper). Wine follows links made on the
/// Linux side even with OPEN_REPARSE_POINT, so the handle-based metadata above shows a plain folder there; asked by
/// name, Wine reports directory links as reparse points (discover.rs does the same). Wine shows file links to neither
/// query. Windows proper reports junctions and links through the handle query already, and a raw by-name query of a
/// path longer than MAX_PATH fails there where std's (verbatim) one works: a deep game folder must not stop every
/// publication.
#[cfg(windows)]
pub(crate) fn attributes_by_name(path: &Path) -> io::Result<u32> {
    use std::os::windows::ffi::OsStrExt;
    if !under_wine() { return Ok(0); }
    #[link(name = "kernel32")]
    unsafe extern "system" { fn GetFileAttributesW(path: *const u16) -> u32; }
    let name: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
    let attributes = unsafe { GetFileAttributesW(name.as_ptr()) };
    if attributes == u32::MAX { return Err(io::Error::last_os_error()); }
    Ok(attributes)
}

/// kiln-eml: a flush to the drive that takes longer than this gets a kiln.log line: a drive busy with another
/// program's writes makes a start slow, and the line says where the time went.
const SLOW_SYNC: Duration = Duration::from_secs(2);

/// kiln-eml: `file.sync_all()`, with that line (`what`: the file, for the line).
pub(crate) fn sync_file(file: &File, what: &Path) -> io::Result<()> {
    let began = Instant::now();
    file.sync_all()?;
    slow_sync(began, what);
    Ok(())
}

fn slow_sync(began: Instant, what: &Path) {
    let took = began.elapsed();
    if took >= SLOW_SYNC {
        let name = what.file_name().map_or_else(|| what.display().to_string(), |n| n.to_string_lossy().into_owned());
        tracing::warn!("Flushing {name} to the drive took {:.1} s: the drive is busy or slow, which makes this start slow", took.as_secs_f64());
    }
}

pub(crate) fn sync_dir(dir: &Path) -> io::Result<()> {
    #[cfg(unix)] { sync_file(&File::open(dir)?, dir)?; }
    #[cfg(windows)] {
        if under_wine() {
            use std::os::windows::fs::OpenOptionsExt;
            // Wine's MoveFileEx ignores WRITE_THROUGH. A writable directory handle maps FlushFileBuffers to
            // fsync(dirfd), making the vanilla-header barrier and each subsequent rename durable on Unix too.
            let handle = OpenOptions::new().read(true).write(true).custom_flags(0x02000000) // FILE_FLAG_BACKUP_SEMANTICS
                .open(dir)?;
            sync_file(&handle, dir)?;
        }
    }
    #[cfg(not(any(unix, windows)))] { let _ = dir; }
    Ok(())
}

#[cfg(windows)]
fn under_wine() -> bool {
    // (asked once and kept, the first time on the boot thread: a later check may run on
    // kiln-sfi's deadline thread while a package's DllMain holds the loader lock, which Wine's GetModuleHandleW and
    // GetProcAddress take)
    use std::sync::atomic::{AtomicU8, Ordering};
    static UNDER_WINE: AtomicU8 = AtomicU8::new(0);
    match UNDER_WINE.load(Ordering::Acquire) {
        1 => return false,
        2 => return true,
        _ => {}
    }
    unsafe extern "system" {
        fn GetModuleHandleW(name: *const u16) -> *mut std::ffi::c_void;
        fn GetProcAddress(module: *mut std::ffi::c_void, name: *const u8) -> *mut std::ffi::c_void;
    }
    let name: Vec<u16> = "ntdll.dll".encode_utf16().chain(Some(0)).collect();
    let ntdll = unsafe { GetModuleHandleW(name.as_ptr()) };
    let wine = !ntdll.is_null() && !unsafe { GetProcAddress(ntdll, c"wine_get_version".as_ptr().cast()) }.is_null();
    UNDER_WINE.store(if wine { 2 } else { 1 }, Ordering::Release);
    wine
}

/// kiln-eml: asks now, on the calling thread, what the checks of a startup witness later ask the system once
/// (whether this is Wine): kiln-eml's early phase calls it on the boot thread, so a check on kiln-sfi's deadline thread
/// while a package's DllMain holds the loader lock resolves no symbol.
pub fn prime_witness_checks() {
    #[cfg(windows)]
    let _ = under_wine();
}

pub fn replace(src: &Path, dst: &Path) -> io::Result<()> {
    if dst.exists() { regular(dst)?; }
    #[cfg(windows)] {
        use std::os::windows::ffi::OsStrExt;
        unsafe extern "system" { fn MoveFileExW(a: *const u16, b: *const u16, flags: u32) -> i32; }
        let a: Vec<_> = src.as_os_str().encode_wide().chain(Some(0)).collect();
        let b: Vec<_> = dst.as_os_str().encode_wide().chain(Some(0)).collect();
        if unsafe { MoveFileExW(a.as_ptr(), b.as_ptr(), 1 | 8) } == 0 { return Err(io::Error::last_os_error()); }
    }
    #[cfg(not(windows))] { fs::rename(src, dst)?; }
    sync_dir(dst.parent().ok_or_else(|| io::Error::other("no parent"))?)
}

/// A same-volume rename that can never replace an existing recovery file.
pub(crate) fn move_new(src: &Path, dst: &Path) -> io::Result<()> {
    regular(src)?;
    sync_file(&OpenOptions::new().read(true).write(true).open(src)?, src)?;
    #[cfg(target_os = "linux")] {
        use std::{ffi::CString, os::unix::ffi::OsStrExt};
        unsafe extern "C" { fn renameat2(a: i32, src: *const std::ffi::c_char, b: i32, dst: *const std::ffi::c_char, flags: u32) -> i32; }
        let src = CString::new(src.as_os_str().as_bytes())?;
        let dst = CString::new(dst.as_os_str().as_bytes())?;
        if unsafe { renameat2(-100, src.as_ptr(), -100, dst.as_ptr(), 1) } != 0 { return Err(io::Error::last_os_error()); }
    }
    #[cfg(windows)] {
        use std::os::windows::ffi::OsStrExt;
        unsafe extern "system" { fn MoveFileExW(a: *const u16, b: *const u16, flags: u32) -> i32; }
        // std produces verbatim absolute paths, including for game folders longer than MAX_PATH.
        let source = fs::canonicalize(src)?;
        let target = fs::canonicalize(dst.parent().ok_or_else(|| io::Error::other("no recovery parent"))?)?.join(dst.file_name().ok_or_else(|| io::Error::other("no recovery name"))?);
        let a: Vec<_> = source.as_os_str().encode_wide().chain(Some(0)).collect();
        let b: Vec<_> = target.as_os_str().encode_wide().chain(Some(0)).collect();
        if unsafe { MoveFileExW(a.as_ptr(), b.as_ptr(), 8) } == 0 { return Err(io::Error::last_os_error()); }
    }
    #[cfg(not(any(target_os = "linux", windows)))]
    return Err(io::Error::other("exclusive recovery rename is unsupported on this platform"));
    sync_dir(dst.parent().ok_or_else(|| io::Error::other("no recovery parent"))?)?;
    sync_dir(src.parent().ok_or_else(|| io::Error::other("no archive parent"))?)
}

pub fn atomic_copy(src: &Path, dst: &Path) -> io::Result<()> { copy_retrying(src, dst, |s, d| copy_via_temp(s, d, true), wait) }

/// kiln-eml: atomic_copy into a held stage (`PatchWriter::at`). The stage's own cleanup record covers the temps inside
/// it, so the copy writes no record of its own (on Linux the held path is /proc/self/fd/<fd>, under which record_temp
/// would otherwise create kiln/eml/ownership inside the stage).
pub(crate) fn stage_copy(src: &Path, dst: &Path) -> io::Result<()> { copy_retrying(src, dst, |s, d| copy_via_temp(s, d, false), wait) }

/// kiln-eml (sosmic, 0.2.0-dev.31.25): the pauses between the tries of a copy or rename whose file another program has
/// open: about 2.5 s in all, six tries. A game that is still closing, an antivirus scan or a backup program holds the
/// file for a moment, and the next start a few minutes later worked, so a short wait is worth it; a longer one would
/// only hold up the start of a game whose file stays held.
pub(crate) const IN_USE_WAITS: [Duration; 5] =
    [Duration::from_millis(100), Duration::from_millis(200), Duration::from_millis(400), Duration::from_millis(800), Duration::from_millis(1000)];

/// kiln-eml: Windows' ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33): another program has the file open
/// without sharing it, or holds a lock on it. Only these are tried again (Wine reports the same codes). Other systems
/// have other codes under these numbers, so the host tests' copy function (cfg(test)) stands for Windows there.
/// A rename over a target another program holds fails with ERROR_ACCESS_DENIED (5) instead: only a copy's own rename over
/// its target tries that again, once the target is shown to be held ([`replace_retrying`]).
fn in_use_code(e: &io::Error) -> Option<i32> {
    let code = e.raw_os_error()?;
    (cfg!(any(windows, test)) && matches!(code, 32 | 33)).then_some(code)
}

/// kiln-eml: a copy or rename that still found its source in use by another program after every pause of
/// [`IN_USE_WAITS`]. Its text is the plain message for kiln.log and the players' status (`in_use`); the system's own
/// error (in the player's language) and the paths are in the kiln.log line written when it gave up.
#[derive(Debug)]
pub struct InUse {
    /// The file another program has open: the source of the copy or rename, or the target a copy's temp goes over
    /// ([`replace_retrying`]) (its name only; the paths are in kiln.log). With `into`, the source of a copy that was made
    /// and only its move into place was refused.
    pub file: String,
    /// GitHub #171: the folder a copy of `file` was moved into when that move was what stayed refused ([`MoveRefused`]):
    /// the folder or the new copy was in use, not `file`.
    pub into: Option<String>,
    source: io::Error,
}
impl std::fmt::Display for InUse {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match &self.into {
            None => write!(f, "another program has {} open (the game still closing, an antivirus or a backup); try again in a moment", self.file),
            Some(folder) => write!(f, "the copy of {} could not be moved into {folder}: the folder or the copy was in use (an antivirus, \
                                       a backup or a file indexer); try again in a moment", self.file),
        }
    }
}

/// kiln-eml (GitHub #171): the rename of a copy's temp into place, refused with a sharing or lock violation (the system's
/// error inside). The copy had read its source whole by then: what was in use is the folder the copy goes into (Kiln's
/// own stage hold on Windows 10 until 0.2.0-dev.32.4) or the temp itself (a scanner that opened it). The copy's tries
/// ([`retry_held`]) say so instead of naming the source.
#[derive(Debug)]
struct MoveRefused(io::Error);
impl std::fmt::Display for MoveRefused {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result { self.0.fmt(f) }
}
impl std::error::Error for MoveRefused {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> { Some(&self.0) }
}
/// `error` without a [`MoveRefused`] around it, and whether it had one.
fn move_refused(error: io::Error) -> (io::Error, bool) {
    if !error.get_ref().is_some_and(|e| e.is::<MoveRefused>()) { return (error, false); }
    match error.into_inner().map(|e| e.downcast::<MoveRefused>()) {
        Some(Ok(refused)) => (refused.0, true),
        _ => unreachable!("a MoveRefused was checked above"),
    }
}
impl std::error::Error for InUse {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> { Some(&self.source) }
}

/// kiln-eml: the [`InUse`] message, when a step of `error` gave up on a file another program had open.
pub fn in_use(error: &anyhow::Error) -> Option<String> {
    error.chain().find_map(|cause| {
        cause.downcast_ref::<InUse>()
            .or_else(|| cause.downcast_ref::<io::Error>()?.get_ref()?.downcast_ref::<InUse>())
            .map(ToString::to_string)
    })
}

/// kiln-eml: the pause between tries; host tests make it instant (and count it) through IN_USE_WAIT.
fn wait(pause: Duration) {
    #[cfg(test)]
    if IN_USE_WAIT.with(|w| w.get()).is_some_and(|w| { w(pause); true }) { return; }
    std::thread::sleep(pause);
}
#[cfg(test)]
thread_local! {
    /// The copy function's stand-in for a held file: called before each try with its source, target and number (1 to
    /// 6), it answers the OS error code that try fails with, if any.
    pub(crate) static IN_USE_COPY: std::cell::Cell<Option<fn(&Path, &Path, usize) -> Option<i32>>> = const { std::cell::Cell::new(None) };
    pub(crate) static IN_USE_WAIT: std::cell::Cell<Option<fn(Duration)>> = const { std::cell::Cell::new(None) };
    /// The same for the rename of a copy's temp over its target (`replace_retrying`): called with the target and the try's
    /// number, it answers the OS error code that rename fails with, if any.
    pub(crate) static IN_USE_REPLACE: std::cell::Cell<Option<fn(&Path, usize) -> Option<i32>>> = const { std::cell::Cell::new(None) };
    /// The answer of the target opened for deletion (`target_held`): the OS error code of that open, None when it opens.
    pub(crate) static IN_USE_PROBE: std::cell::Cell<Option<fn(&Path) -> Option<i32>>> = const { std::cell::Cell::new(None) };
}

/// kiln-eml: `copy(src, dst)`, tried again after each pause of [`IN_USE_WAITS`] while it fails because another program
/// has a file of it open; then [`InUse`]. Any other error returns at once. `copy` must leave nothing behind when it fails
/// (copy_via_temp removes its temp), so a new try starts clean.
pub(crate) fn copy_retrying(src: &Path, dst: &Path, mut copy: impl FnMut(&Path, &Path) -> io::Result<()>,
                            pause: impl FnMut(Duration)) -> io::Result<()> {
    let mut tries = 0usize;
    retry_in_use(src, dst, || {
        tries += 1;
        #[cfg(test)]
        if let Some(code) = IN_USE_COPY.with(|c| c.get()).and_then(|c| c(src, dst, tries)) { return Err(io::Error::from_raw_os_error(code)); }
        copy(src, dst)
    }, pause)
}

/// kiln-eml: a same-volume rename (`std::fs::rename`) with the tries of [`copy_retrying`].
pub(crate) fn rename_retrying(src: &Path, dst: &Path) -> io::Result<()> {
    retry_in_use(src, dst, || fs::rename(src, dst), wait)
}

/// kiln-eml (0.2.0-dev.31.25 review): the rename of a copy's temp over its target (`replace`), tried again with the
/// pauses of [`IN_USE_WAITS`] while another program holds the target, then [`InUse`] naming it. Windows refuses a rename
/// over a file another program has open as access denied (5), which is also the answer to a real permission problem (a
/// read-only file, an ACL): a 5 counts only when [`target_held`] says the target is held, everything else fails at once
/// with the system's words. A sharing violation (32) on the rename is the temp's own (a scanner that opened it) or the
/// folder's (GitHub #171): it goes to the copy's own tries ([`copy_retrying`]), which start the copy again and name the
/// move, not the source ([`MoveRefused`]).
fn replace_retrying(tmp: &Path, dst: &Path) -> io::Result<()> {
    let mut tries = 0usize;
    retry_held(dst, tmp, dst, || {
        tries += 1;
        #[cfg(test)]
        if let Some(code) = IN_USE_REPLACE.with(|r| r.get()).and_then(|r| r(dst, tries)) { return Err(io::Error::from_raw_os_error(code)); }
        replace(tmp, dst)
    }, |e| (e.raw_os_error() == Some(5) && target_held(dst)).then_some(5), wait)
}

/// kiln-eml: whether another program holds `p` open without letting it be deleted or renamed over: `p` opened for
/// deletion (DELETE access, every sharing allowed, nothing changed or deleted) answers a sharing violation (32) or a lock
/// violation (33). An open that works, or any other answer (access denied: a real permission problem), is not a hold.
/// Windows only (Wine checks the same sharing); host tests answer through IN_USE_PROBE.
fn target_held(p: &Path) -> bool {
    #[cfg(test)]
    if let Some(probe) = IN_USE_PROBE.with(|h| h.get()) { return matches!(probe(p), Some(32 | 33)); }
    #[cfg(windows)] {
        use std::os::windows::fs::OpenOptionsExt;
        const DELETE: u32 = 0x0001_0000;
        const SHARE_ALL: u32 = 0x1 | 0x2 | 0x4;  // FILE_SHARE_READ | WRITE | DELETE
        return matches!(OpenOptions::new().access_mode(DELETE).share_mode(SHARE_ALL).open(p).map(drop).err().and_then(|e| e.raw_os_error()),
            Some(32 | 33));
    }
    #[allow(unreachable_code)]
    { let _ = p; false }
}

fn retry_in_use(src: &Path, dst: &Path, step: impl FnMut() -> io::Result<()>, pause: impl FnMut(Duration)) -> io::Result<()> {
    retry_held(src, src, dst, step, in_use_code, pause)
}

/// The tries of [`retry_in_use`]: `step` again after each pause while `code_of` says its error is a file another program
/// holds (`held`, named in the logs and the [`InUse`] message), then [`InUse`]; any other error returns at once. A copy's
/// move into place that was refused ([`MoveRefused`]) is said as that: the copy of `held` into `dst`'s folder.
fn retry_held(held: &Path, src: &Path, dst: &Path, mut step: impl FnMut() -> io::Result<()>, code_of: impl Fn(&io::Error) -> Option<i32>,
              mut pause: impl FnMut(Duration)) -> io::Result<()> {
    let name = |p: &Path| p.file_name().map_or_else(|| p.display().to_string(), |n| n.to_string_lossy().into_owned());
    let folder = || dst.parent().map_or_else(String::new, name);
    let what = |moved: bool| if moved { format!("Moving the copy of {} into {}", name(held), folder()) } else { name(held) };
    let mut waited = Duration::ZERO;
    let mut moved = false;
    for n in 0..=IN_USE_WAITS.len() {
        let failed = match step() {
            Ok(()) => {
                if n > 0 {
                    let held_up = if moved { "was refused at first" } else { "was in use by another program" };
                    tracing::info!("{} {held_up}; it went through on try {} of {}, after {:.1} s",
                        what(moved), n + 1, IN_USE_WAITS.len() + 1, waited.as_secs_f64());
                }
                return Ok(());
            }
            Err(e) => e,
        };
        let (error, was_moved) = move_refused(failed);
        moved = was_moved;
        let Some(code) = code_of(&error) else { return Err(error) };
        match IN_USE_WAITS.get(n) {
            Some(&next) => {
                if n == 0 && moved {
                    tracing::info!("{} was refused (os error {code}): the folder or the copy is in use; trying again for up to {:.1} s",
                        what(true), IN_USE_WAITS.iter().sum::<Duration>().as_secs_f64());
                } else if n == 0 {
                    tracing::info!("{} is in use by another program (os error {code}); trying again for up to {:.1} s",
                        name(held), IN_USE_WAITS.iter().sum::<Duration>().as_secs_f64());
                }
                pause(next);
                waited += next;
            }
            None => {
                let why = if moved { "stayed refused (the folder or the copy in use)" } else { "stayed in use by another program" };
                tracing::warn!("{} {why} through {} tries over {:.1} s (os error {code}: {error}); {} to {} was not done",
                    what(moved), n + 1, waited.as_secs_f64(), src.display(), dst.display());
                let into = moved.then(folder);
                return Err(io::Error::new(io::ErrorKind::ResourceBusy, InUse { file: name(held), into, source: error }));
            }
        }
    }
    unreachable!("the last try returns")
}

fn copy_via_temp(src: &Path, dst: &Path, own_record: bool) -> io::Result<()> {
    regular(src)?;
    if fs::symlink_metadata(dst).is_ok() { regular(dst)?; }
    let tmp = dst.with_extension(format!("kiln-{}", uuid::Uuid::new_v4()));
    let record = if own_record { crate::cleanup::record_temp(dst, &tmp)? } else { None };
    failpoint!(if record.is_some(), "temp.recorded", dst);
    #[cfg(test)]
    if record.is_some() { crate::cleanup::test_point(&TEMP_RECORDED, &tmp); }
    // A recorded name alone is not ours to delete before create_new succeeds or after the move.
    let mut owns_temp = false;
    let result = (|| {
        let mut f = OpenOptions::new().write(true).create_new(true).open(&tmp)?;
        owns_temp = true;
        #[cfg(test)]
        TEMP_OPEN.with(|check| { if let Some(check) = check.take() { check(&tmp); } });
        copy_counted(&mut File::open(src)?, &mut f)?;
        sync_file(&f, dst)?;
        drop(f);
        failpoint!("temp.written", dst);
        // kiln-eml (0.2.0-dev.31.25 review): a target another program holds (a restore over the live enshrouded.kfc of a
        // game still closing) is waited for as a held source is; a real permission problem fails at once. A sharing or
        // lock violation of the move itself is the folder's or the temp's, not the source's (GitHub #171): MoveRefused.
        replace_retrying(&tmp, dst).map_err(|e| match in_use_code(&e) {
            Some(_) => io::Error::new(io::ErrorKind::ResourceBusy, MoveRefused(e)),
            None => e,
        })?;
        owns_temp = false;
        failpoint!("temp.replaced", dst);
        Ok(())
    })();
    if owns_temp { let _ = fs::remove_file(&tmp); }
    if !owns_temp || !tmp.try_exists().unwrap_or(true) {
        if let Some(record) = record {
            // The rename/removal must persist before its write-ahead cleanup proof can disappear.
            sync_dir(dst.parent().unwrap())?;
            fs::remove_file(record)?;
            failpoint!("temp.record-removed", dst);
        }
    }
    result
}

/// kiln-eml: `io::copy` in 1 MiB steps, each counted for the startup pass's progress (`archive_work`). Windows' std
/// copies 8 KiB at a time, a system call each way (and through Wine's file layer under Proton): the resource backup
/// alone is over 200 MiB on a client.
fn copy_counted(src: &mut File, dst: &mut File) -> io::Result<u64> {
    use std::io::Write;
    let mut buffer = vec![0u8; 1 << 20];
    let mut copied = 0u64;
    loop {
        let n = match src.read(&mut buffer) {
            Ok(0) => return Ok(copied),
            Ok(n) => n,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e),
        };
        dst.write_all(&buffer[..n])?;
        archive_work::add(n as u64);
        copied += n as u64;
    }
}

pub fn atomic_write(dst: &Path, bytes: &[u8]) -> io::Result<()> {
    use std::io::Write;
    let tmp = dst.with_extension(format!("kiln-{}", uuid::Uuid::new_v4()));
    let record = crate::cleanup::record_temp(dst, &tmp)?;
    failpoint!(if record.is_some(), "temp.recorded", dst);
    #[cfg(test)]
    if record.is_some() { crate::cleanup::test_point(&TEMP_RECORDED, &tmp); }
    // A recorded name alone is not ours to delete before create_new succeeds or after the move.
    let mut owns_temp = false;
    let result = (|| {
        let mut f = OpenOptions::new().write(true).create_new(true).open(&tmp)?;
        owns_temp = true;
        f.write_all(bytes)?;
        sync_file(&f, dst)?;
        drop(f);
        failpoint!("temp.written", dst);
        replace(&tmp, dst)?;
        owns_temp = false;
        failpoint!("temp.replaced", dst);
        Ok(())
    })();
    if owns_temp { let _ = fs::remove_file(&tmp); }
    if !owns_temp || !tmp.try_exists().unwrap_or(true) {
        if let Some(record) = record {
            // The rename/removal must persist before its write-ahead cleanup proof can disappear.
            sync_dir(dst.parent().unwrap())?;
            fs::remove_file(record)?;
            failpoint!("temp.record-removed", dst);
        }
    }
    result
}

// kiln-eml: identity comes from an open handle, not an interchangeable caller path.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FileIdentity {
    // A FAT directory slot can be reused. Never use this identity alone once the hold has ended.
    pub(crate) index_only: bool,
    #[cfg(unix)]
    id: (u64, u64),
    #[cfg(windows)]
    id: (u64, [u8; 16]),
}
/// kiln-eml: FAT and exFAT (and other drivers without the newer questions, such as some network and Linux folders) answer
/// a question they do not know with one of these: ERROR_INVALID_PARAMETER (87), ERROR_INVALID_FUNCTION (1),
/// ERROR_NOT_SUPPORTED (50). The managed side takes the same three (ModFileDirectory.FileIdUnsupported).
#[cfg(any(windows, test))]
fn question_unknown(error: &io::Error) -> bool { matches!(error.raw_os_error(), Some(87 | 1 | 50)) }

/// kiln-eml: a file's volume and id: what `FileIdInfo` answered (`full`), as it is; where the file system does not know that
/// question, the volume serial number and 64-bit file index every Windows file system is asked for (`by_handle`). Any
/// other error stays one. An index of 0 is what a file system without file ids reports, and all ones is "no id fits
/// here": neither is an identity, as every file would have the same one.
#[cfg(any(windows, test))]
fn choose_identity(full: io::Result<(u64, [u8; 16])>, by_handle: impl FnOnce() -> io::Result<(u32, u64)>) -> io::Result<(u64, [u8; 16])> {
    match full {
        Err(error) if question_unknown(&error) => {}
        known => return known,
    }
    let (volume, index) = by_handle()?;
    if index == 0 || index == u64::MAX {
        return Err(io::Error::other("the file system of this drive gives this file or folder no identity of its own, so Kiln cannot \
                                     tell it from another one; move the game to a drive that does (NTFS)"));
    }
    let mut id = [0; 16];
    id[..8].copy_from_slice(&index.to_le_bytes());
    Ok((u64::from(volume), id))
}

#[cfg(test)]
thread_local! {
    /// The stand-in for a file system without `FileIdInfo`: the OS error code that question fails with.
    pub(crate) static FILE_ID_ERROR: std::cell::Cell<Option<i32>> = const { std::cell::Cell::new(None) };
}

/// kiln-eml: on FAT the identity comes from the place of the file's entry in its folder (Microsoft's
/// documentation of `nFileIndexLow`), so a rename can give the file another one, and a deleted file's place can be taken
/// by a new file. An identity is therefore only ever compared with one of the same path from before any rename of it:
/// the game folder and stage are not renamed while Kiln works, and files that are moved are compared by
/// their bytes. Treat every fallback index, including exFAT's, as reusable.
impl FileIdentity {
    pub(crate) fn of(file: &File) -> io::Result<Self> {
        #[cfg(unix)] {
            use std::os::unix::fs::MetadataExt;
            let m = file.metadata()?;
            #[cfg(test)]
            if let Some(code) = FILE_ID_ERROR.with(|e| e.get()) {
                let (volume, id) = choose_identity(Err(io::Error::from_raw_os_error(code)), || Ok((m.dev() as u32, m.ino())))?;
                return Ok(Self { index_only: true, id: (volume, u64::from_le_bytes(id[..8].try_into().unwrap())) });
            }
            Ok(Self { index_only: false, id: (m.dev(), m.ino()) })
        }
        #[cfg(windows)] {
            let full = file_id_info(file);
            Ok(Self { index_only: full.is_err(), id: choose_identity(full, || volume_and_index(file))? })
        }
        #[cfg(not(any(unix, windows)))]
        { let _ = file; Err(io::Error::other("archive identity unsupported on this platform")) }
    }
    /// A stable text form for durable records (cleanup proof): equal tokens <=> equal identities on this platform.
    pub(crate) fn token(&self) -> String {
        // Keep 33.41's spelling for full ids. A copied cleanup record must never confuse the two kinds.
        let prefix = if self.index_only { "index:" } else { "" };
        #[cfg(unix)]
        { format!("{prefix}unix:{:x}:{:x}", self.id.0, self.id.1) }
        #[cfg(windows)]
        { format!("{prefix}win:{:x}:{}", self.id.0, self.id.1.iter().map(|b| format!("{b:02x}")).collect::<String>()) }
        #[cfg(not(any(unix, windows)))]
        { String::new() }
    }
    pub(crate) fn directory(path: &Path) -> io::Result<Self> {
        let mut options = OpenOptions::new();
        options.read(true);
        #[cfg(windows)] {
            use std::os::windows::fs::OpenOptionsExt;
            options.custom_flags(0x02000000); // FILE_FLAG_BACKUP_SEMANTICS
        }
        Self::of(&options.open(path)?)
    }
}

/// The borrowed install lock can be empty. On drives without FileIdInfo, compare the two open
/// handles' resolved device paths (even when no index is available), then test the lock itself.
#[derive(PartialEq, Eq)]
pub(crate) enum LockIdentity {
    File(FileIdentity),
    #[cfg(windows)]
    DevicePath(Vec<u16>),
}
impl LockIdentity {
    pub(crate) fn of(file: &File) -> io::Result<Self> {
        #[cfg(not(windows))]
        { FileIdentity::of(file).map(Self::File) }
        #[cfg(windows)] {
            use std::os::windows::io::AsRawHandle;
            match file_id_info(file) {
                Ok(id) => return Ok(Self::File(FileIdentity { index_only: false, id })),
                Err(error) if question_unknown(&error) => {}
                Err(error) => return Err(error),
            }
            #[link(name = "kernel32")]
            unsafe extern "system" {
                fn GetFinalPathNameByHandleW(handle: *mut std::ffi::c_void, path: *mut u16, size: u32, flags: u32) -> u32;
            }
            // VOLUME_NAME_NT | FILE_NAME_NORMALIZED. A device name distinguishes drives with the same serial.
            let mut path = vec![0u16; 32768];
            // SAFETY: the borrowed handle is open and the size is the buffer's length in wide characters.
            let len = unsafe { GetFinalPathNameByHandleW(file.as_raw_handle(), path.as_mut_ptr(), path.len() as u32, 2) } as usize;
            if len == 0 { return Err(io::Error::last_os_error()); }
            if len >= path.len() { return Err(io::Error::other("the install lock's path is too long to check")); }
            path.truncate(len);
            Ok(Self::DevicePath(path))
        }
    }
}

/// `FileIdInfo` (18) of an open file: 64-bit volume serial number and 128-bit file id (NTFS, ReFS).
#[cfg(windows)]
fn file_id_info(file: &File) -> io::Result<(u64, [u8; 16])> {
    use std::os::windows::io::AsRawHandle;
    #[repr(C)]
    struct IdInfo { volume: u64, id: [u8; 16] }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetFileInformationByHandleEx(handle: *mut std::ffi::c_void, class: i32,
            info: *mut std::ffi::c_void, size: u32) -> i32;
    }
    #[cfg(test)]
    if let Some(code) = FILE_ID_ERROR.with(|e| e.get()) { return Err(io::Error::from_raw_os_error(code)); }
    let mut info = IdInfo { volume: 0, id: [0; 16] };
    // FileIdInfo (18): volume + 128-bit file id. No pointer or Rust object escapes this call.
    if unsafe { GetFileInformationByHandleEx(file.as_raw_handle(), 18,
        (&mut info as *mut IdInfo).cast(), std::mem::size_of::<IdInfo>() as u32) } == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok((info.volume, info.id))
}

/// `GetFileInformationByHandle` of an open file: 32-bit volume serial number and 64-bit file index (FAT and exFAT too).
#[cfg(windows)]
fn volume_and_index(file: &File) -> io::Result<(u32, u64)> {
    use std::os::windows::io::AsRawHandle;
    #[cfg(test)]
    if FILE_ID_ERROR.with(|e| e.get().is_some()) {
        let meta = file.metadata()?;
        if meta.is_file() && meta.len() == 0 { return Ok((1, 0)); }
    }
    /// BY_HANDLE_FILE_INFORMATION
    #[repr(C)]
    #[derive(Default)]
    struct Information {
        attributes: u32, times: [u32; 6], volume: u32, size_high: u32, size_low: u32, links: u32, index_high: u32, index_low: u32,
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetFileInformationByHandle(handle: *mut std::ffi::c_void, info: *mut Information) -> i32;
    }
    let mut info = Information::default();
    // SAFETY: the struct has the call's layout (13 32-bit fields); the handle is open for the call.
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 { return Err(io::Error::last_os_error()); }
    Ok((info.volume, u64::from(info.index_high) << 32 | u64::from(info.index_low)))
}

/// kiln-eml: a directory held open while Kiln works inside it, so its path keeps naming exactly this directory.
/// - Windows (the real target, Wine included): the handle is opened WITHOUT FILE_SHARE_DELETE, so the directory cannot
///   be renamed, moved or deleted while it is held; `path()` is its own path. The handle has no DELETE access itself
///   (GitHub #171, 0.2.0-dev.32.4): for a rename into a folder Windows 10 opens that folder for FILE_WRITE_DATA, sharing
///   only READ | WRITE, which a holder with DELETE access refuses (os error 32), so every staging copy into the stage
///   failed there (Windows 11 25H2 and Wine let it through). `remove` deletes the directory at the path only when it is
///   the one held.
/// - Linux (host tests and kiln-eml-run only; the plugin never runs natively here): `path()` is /proc/self/fd/<fd>, which
///   reaches the held directory wherever it was moved, so a replacement at the old path is never enumerated or touched.
/// - other unix: the path itself (best available; not a Kiln target).
///
/// The identity comes from the held handle, never from a second open by path.
pub(crate) struct HeldDir {
    file: File,
    path: PathBuf,
}
impl HeldDir {
    pub(crate) fn open(path: &Path) -> io::Result<Self> {
        let mut options = OpenOptions::new();
        options.read(true);
        #[cfg(windows)] {
            use std::os::windows::fs::OpenOptionsExt;
            // GENERIC_READ (list and identify it; no DELETE access, GitHub #171); FILE_FLAG_BACKUP_SEMANTICS (a directory);
            // share READ | WRITE (a rename into it opens it for writing), deliberately not DELETE
            options.access_mode(0x8000_0000).custom_flags(0x02000000).share_mode(0x1 | 0x2);
        }
        let file = options.open(path)?;
        if !file.metadata()?.is_dir() { return Err(io::Error::other("not a directory")); }
        #[cfg(target_os = "linux")]
        let via = {
            use std::os::fd::AsRawFd;
            PathBuf::from(format!("/proc/self/fd/{}", file.as_raw_fd()))
        };
        #[cfg(not(target_os = "linux"))]
        let via = path.to_path_buf();
        Ok(Self { file, path: via })
    }
    pub(crate) fn identity(&self) -> io::Result<FileIdentity> { FileIdentity::of(&self.file) }
    pub(crate) fn path(&self) -> &Path { &self.path }
    /// The held directory's children, as paths below `path()`, listed through the hold and never by opening the
    /// directory's path again. Windows: a new handle opened RELATIVE to the held one (an empty name: the held directory
    /// itself, wherever it is), sharing everything, enumerated and closed. (Until 0.2.0-dev.32.4 the hold had DELETE
    /// access, which refused `fs::read_dir` under Wine 11.0: its FindFirstFileExW shares only READ | WRITE.) A fresh
    /// handle per listing, because Wine keeps a listing per open directory and a restarted scan of the hold itself shows
    /// what was there at its first listing. Linux: `path()` is the held directory's /proc/self/fd link already.
    pub(crate) fn children(&self) -> io::Result<Vec<PathBuf>> {
        #[cfg(windows)]
        match list_through(&self.file) {
            // (a file system that knows no opening relative to a handle: by the path, which the hold keeps in place, as
            // it does not share deletion)
            Err(error) if question_unknown(&error) => fs::read_dir(&self.path)?.map(|e| e.map(|e| e.path())).collect(),
            listed => Ok(listed?.into_iter().map(|name| self.path.join(name)).collect()),
        }
        #[cfg(not(windows))]
        { fs::read_dir(&self.path)?.map(|e| e.map(|e| e.path())).collect() }
    }
    /// Delete the held (empty) directory, and only it: its path may name another directory by now.
    /// Windows: the hold has no DELETE access (GitHub #171), so it is let go and the path opened again for deletion, not
    /// sharing deletion (from there on it cannot be renamed or swapped), and not following a link put there (Wine follows
    /// a link made on the Linux side anyway: the identity check still lets only the held directory go). Only when
    /// that open is the held directory (its identity) is it marked delete-on-close and closed. It fails, keeping the
    /// directory, when it is not empty, when another handle has it without sharing deletion, or when the path names
    /// another directory now. Returns false where no handle-based removal exists (non-Windows host builds): the directory
    /// is kept.
    pub(crate) fn remove(self) -> io::Result<bool> {
        #[cfg(windows)] {
            use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
            #[link(name = "kernel32")]
            unsafe extern "system" {
                fn SetFileInformationByHandle(handle: *mut std::ffi::c_void, class: i32, info: *const std::ffi::c_void, size: u32) -> i32;
            }
            let held = self.identity()?;
            // Once the hold is released, even a different file can occupy this directory slot.
            if held.index_only { return Ok(false); }
            drop(self.file);
            #[cfg(test)]
            HOLD_RELEASED.with(|hook| { if let Some(hook) = hook.take() { hook(&self.path); } });
            // DELETE | FILE_READ_ATTRIBUTES; share READ | WRITE; FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
            let file = OpenOptions::new().access_mode(0x0001_0000 | 0x80).share_mode(0x1 | 0x2)
                .custom_flags(0x0200_0000 | 0x0020_0000).open(&self.path)?;
            if FileIdentity::of(&file)? != held {
                return Err(io::Error::other("the stage's path names another directory now; that one is kept"));
            }
            // FileDispositionInfo (4): FILE_DISPOSITION_INFO { BOOLEAN DeleteFile }. Only this handle's directory, at close.
            let delete: u8 = 1;
            if unsafe { SetFileInformationByHandle(file.as_raw_handle(), 4, (&delete as *const u8).cast(), 1) } == 0 {
                return Err(io::Error::last_os_error());
            }
            drop(file);
            Ok(true)
        }
        #[cfg(not(windows))]
        { drop(self); Ok(false) }
    }
}

/// kiln-eml: the names in the directory `held` is open on (not "." or ".."), through a handle opened relative to it
/// (HeldDir::children).
#[cfg(windows)]
fn list_through(held: &File) -> io::Result<Vec<std::ffi::OsString>> {
    use std::{ffi::c_void, os::windows::{ffi::OsStringExt, io::{AsRawHandle, FromRawHandle}}};
    #[repr(C)]
    struct UnicodeString { length: u16, maximum_length: u16, buffer: *mut u16 }
    #[repr(C)]
    struct ObjectAttributes {
        length: u32, root: *mut c_void, name: *const UnicodeString, attributes: u32, descriptor: *mut c_void, qos: *mut c_void,
    }
    #[repr(C)]
    struct IoStatusBlock { status: usize, information: usize }
    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn NtCreateFile(handle: *mut *mut c_void, access: u32, attributes: *const ObjectAttributes, io: *mut IoStatusBlock,
            allocation: *const i64, file_attributes: u32, share: u32, disposition: u32, options: u32, ea: *const c_void,
            ea_length: u32) -> i32;
        fn RtlNtStatusToDosError(status: i32) -> u32;
    }
    #[link(name = "kernel32", kind = "raw-dylib")]
    unsafe extern "system" {
        fn GetFileInformationByHandleEx(handle: *mut c_void, class: i32, info: *mut c_void, size: u32) -> i32;
    }
    let name = UnicodeString { length: 0, maximum_length: 0, buffer: std::ptr::null_mut() };
    let attributes = ObjectAttributes {
        length: size_of::<ObjectAttributes>() as u32, root: held.as_raw_handle(), name: &name, attributes: 0,
        descriptor: std::ptr::null_mut(), qos: std::ptr::null_mut(),
    };
    let mut io_status = IoStatusBlock { status: 0, information: 0 };
    let mut handle = std::ptr::null_mut();
    // FILE_LIST_DIRECTORY | SYNCHRONIZE; FILE_SHARE_READ | WRITE | DELETE; FILE_OPEN; FILE_DIRECTORY_FILE |
    // FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT
    let status = unsafe {
        NtCreateFile(&mut handle, 0x1 | 0x0010_0000, &attributes, &mut io_status, std::ptr::null(), 0, 0x1 | 0x2 | 0x4, 1,
            0x1 | 0x20 | 0x4000, std::ptr::null(), 0)
    };
    if status < 0 { return Err(io::Error::from_raw_os_error(unsafe { RtlNtStatusToDosError(status) } as i32)); }
    let listing = unsafe { File::from_raw_handle(handle) };
    // FILE_FULL_DIR_INFO records: NextEntryOffset at 0, FileNameLength (bytes) at 60, FileName (UTF-16) at 68
    const RESTART: i32 = 15; // FileFullDirectoryRestartInfo
    const NEXT: i32 = 14; // FileFullDirectoryInfo
    const ERROR_NO_MORE_FILES: i32 = 18;
    let mut buffer = vec![0u64; 8192];
    let mut names = Vec::new();
    let mut class = RESTART;
    loop {
        let size = (buffer.len() * 8) as u32;
        if unsafe { GetFileInformationByHandleEx(listing.as_raw_handle(), class, buffer.as_mut_ptr().cast(), size) } == 0 {
            let error = io::Error::last_os_error();
            if error.raw_os_error() == Some(ERROR_NO_MORE_FILES) { return Ok(names); }
            return Err(error);
        }
        class = NEXT;
        let bytes: &[u8] = unsafe { std::slice::from_raw_parts(buffer.as_ptr().cast(), buffer.len() * 8) };
        let field = |at: usize| bytes.get(at..at + 4).map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]) as usize);
        let mut at = 0;
        loop {
            let bad = || io::Error::other("a malformed directory listing");
            let (next, length) = (field(at).ok_or_else(bad)?, field(at + 60).ok_or_else(bad)?);
            let wide: Vec<u16> = bytes.get(at + 68..at + 68 + length).ok_or_else(bad)?
                .chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            if wide != [0x2e] && wide != [0x2e, 0x2e] { names.push(std::ffi::OsString::from_wide(&wide)); }
            if next == 0 { break; }
            at += next;
        }
    }
}

/// The captured input witness is NOT a receipt or a lock. Existing callers retain their install guard.
/// Only the facade additionally borrows/checks that guard; legacy run_with already holds it in its caller.
pub(crate) struct TargetSnapshot {
    root: FileIdentity,
    stage: Option<FileIdentity>,
    input: InputWitness,
    baseline: Rc<KFCFile>,
}
impl TargetSnapshot {
    pub(crate) fn capture(game: &Path, name: &str, baseline: Rc<KFCFile>) -> io::Result<Self> {
        let input = InputWitness::capture(game, name, baseline.containers().len())?;
        Self::witnessed(input, baseline)
    }
    /// kiln-eml: a snapshot over inputs witnessed earlier (`StartupHost::open_matching`, after its check).
    pub(crate) fn witnessed(input: InputWitness, baseline: Rc<KFCFile>) -> io::Result<Self> {
        if input.containers != baseline.containers().len() {
            return Err(io::Error::other("the input witness covers another number of containers than the baseline"));
        }
        Ok(Self { root: input.root.clone(), stage: None, input, baseline })
    }
    pub(crate) fn input(&self) -> &InputWitness { &self.input }
    /// Refuses unless `game` and the stage's own path still name the directories captured and held. Only ever refuses:
    /// Kiln's writes and clean-up go through the held stage (`PatchWriter::at`), not through these paths.
    fn check_directories(&self, game: &Path, stage: &Path, held: Option<&HeldDir>) -> io::Result<()> {
        crate::ownership::checked_path(game, stage)?;
        if FileIdentity::directory(game)? != self.root
            || self.stage.as_ref() != Some(&FileIdentity::directory(stage)?)
            || held.map(HeldDir::identity).transpose()?.is_some_and(|id| self.stage.as_ref() != Some(&id)) {
            return Err(io::Error::other("archive root or private stage identity changed"));
        }
        Ok(())
    }
    fn check(&self, game: &Path, stage: &Path, held: Option<&HeldDir>) -> io::Result<()> {
        self.check_directories(game, stage, held)?;
        self.check_inputs(game)
    }
    fn check_root(&self, game: &Path) -> io::Result<()> {
        if FileIdentity::directory(game)? != self.root { return Err(io::Error::other("archive root identity changed")); }
        Ok(())
    }
    pub(crate) fn check_inputs(&self, game: &Path) -> io::Result<()> { self.input.check(game) }
}
fn optional_digest(root: &Path, path: &Path) -> io::Result<Option<crate::ownership::Digest>> {
    crate::ownership::checked_path(root, path)?;
    match fs::symlink_metadata(path) {
        Ok(_) => crate::ownership::digest(root, path).map(Some),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(error) => Err(error),
    }
}

/// kiln-eml: what the game's archive inputs were when a start looked at them, checked again before every step
/// that relies on them (`StartupHost` opening, staging, preparing and publishing) without reading the large files.
///
/// - The files whose bytes are parsed (`<stem>.kfc`, `.kfc.bak`, `.kfc.bak.integrity`: small) keep their SHA-256
///   and are hashed again at every check.
/// - The large ones (`<stem>.kfc_resources`, `.kfc_resources.bak`, every `<stem>_NNN.dat`) keep a stamp: the file's
///   identity and change time (`cache::stamp`, the change cache's own reader: device, inode and ctime on Unix; volume,
///   128-bit file id and ChangeTime on Windows and under Wine), its length and its last-write time. A check opens them
///   for their metadata only (Linux O_PATH, Windows FILE_READ_ATTRIBUTES), so it cannot read a byte of them.
///   The change time moves on every write, including a same-length rewrite whose last-write time is put back, and on
///   a rename onto the path the identity is another file's.
/// - A large file is hashed instead (and at every check) when no stamp can vouch for it: `KILN_EML_FULL_HASH` is set
///   (the change cache's escape hatch turns every use of the stamp off, this one too), the file system reports no
///   identity or change time, or keeps no reliable one (FAT, exFAT, CDFS, UDF on Windows), or the file changed less
///   than the change cache's racy window before the capture (the file system's clock may not have moved on since, so a
///   change right after the capture could keep the same change time).
/// - The containers on a file system known to keep no reliable change time (about 48 GiB, which would be hashed at every
///   check) keep the change cache's other proof instead: length, last-write time and a checksum over a few blocks
///   (`cache::blocks`; prints.rs says what it cannot see). A check reads those blocks again. The resources and their backup
///   stay hashed there, and so does everything on a file system that cannot be identified.
/// - An input absent at the capture is witnessed as absent: its presence alone is a change, so a large one that
///   appears is not read to say so.
/// - The working baseline's backups (`BaselineIdentity`) are hashed once, at the capture: the resource backup's SHA-256
///   is taken between two equal stamps, so it belongs to the file the stamp then vouches for.
///
/// Unlike the change cache, the witness runs no scratch-file test of the volume (it writes nothing). Under Wine a host
/// mount of FAT or exFAT can report itself as NTFS (stamp.rs), so its large files are stamped: Linux keeps their change
/// time in memory, where every write moves it, and gives an inode it reads back from the disk a new number, so the
/// file id differs where the change time fell back to the last-write time.
///
/// Not caught: a program written to hide an in-place edit by setting the Windows ChangeTime back (the change cache's
/// stamp has the same limit); one that replaces the file is told by the file id. `Send + Sync + Clone`: `check` runs on
/// any thread.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InputWitness {
    game: PathBuf,
    root: FileIdentity,
    stem: String,
    containers: usize,
    inputs: BTreeMap<PathBuf, Option<Proof>>,
    baseline: crate::startup_host::BaselineIdentity,
    /// kiln-eml: when every large input hashed only because it changed within the racy window before the
    /// capture is out of that window (ns, the change cache's clock); None when no input was hashed for that reason.
    settles: Option<i128>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum Proof {
    /// A small file whose bytes are parsed: hashed again at every check.
    Sha256(crate::ownership::Digest),
    /// A large file: its identity and change time, length and last-write time; never read by a check.
    Stamp { stamp: crate::cache::stamp::Stamp, len: u64, modified: std::time::SystemTime },
    /// A baseline container on a file system without change stamps.
    Blocks { len: u64, modified: u128, sample: BlockSample },
}

/// Keep writers out of the unsampled parts for the lifetime of the witness. Two captures
/// compare the evidence from their handles, never the handle numbers.
#[derive(Debug, Clone)]
struct BlockSample {
    sum: u64,
    #[cfg(windows)]
    _hold: std::sync::Arc<File>,
}
impl PartialEq for BlockSample {
    fn eq(&self, other: &Self) -> bool { self.sum == other.sum }
}
impl Eq for BlockSample {}

/// The inputs whose bytes Kiln parses (always hashed) and the large ones (stamped where a stamp can vouch for them).
const PARSED: [&str; 3] = ["kfc", "kfc.bak", "kfc.bak.integrity"];
const LARGE: [&str; 2] = ["kfc_resources", "kfc_resources.bak"];

impl InputWitness {
    /// Witnesses `<stem>.kfc`, `.kfc_resources`, `.kfc.bak`, `.kfc_resources.bak`, `.kfc.bak.integrity` and
    /// `<stem>_000.dat` up to `containers` (the baseline's container count) in `game` (resolved first), and the live
    /// header's own containers past them. Reads the small files and the working baseline's backups in full,
    /// once; stamps the rest.
    pub fn capture(game: &Path, stem: &str, containers: usize) -> io::Result<Self> {
        crate::ownership::check_stem(stem)?;
        let game = fs::canonicalize(game)?;
        let root = FileIdentity::directory(&game)?;
        let stamps = !crate::cache::full_hash_requested(std::env::var_os("KILN_EML_FULL_HASH").as_deref());
        let mut inputs = BTreeMap::new();
        let mut settles: Option<i128> = None;
        for (path, large) in Self::paths(&game, stem, containers) {
            let proof = if large {
                let (proof, racy) = capture_large(&game, &path, stamps, containers)?;
                if let Some(until) = racy { settles = Some(settles.map_or(until, |s| s.max(until))); }
                proof
            } else { optional_digest(&game, &path)?.map(Proof::Sha256) };
            inputs.insert(path, proof);
        }
        let mut files = BTreeMap::new();
        for ext in ["kfc.bak", "kfc_resources.bak", "kfc.bak.integrity"] {
            let path = game.join(format!("{stem}.{ext}"));
            let digest = match inputs.get(&path).and_then(Option::as_ref) {
                None => None,
                Some(Proof::Sha256(digest)) => Some(digest.clone()),
                // (containers only)
                Some(Proof::Blocks { .. }) => return Err(io::Error::other("a backup is witnessed by its content")),
                Some(Proof::Stamp { stamp, len, modified }) => {
                    let digest = crate::ownership::digest(&game, &path)?;
                    if stamped(&path)? != Some((*stamp, *len, *modified)) || digest.size != *len {
                        return Err(io::Error::other(format!("archive input changed while it was read: {}", path.display())));
                    }
                    Some(digest)
                }
            };
            files.insert(ext, digest);
        }
        let witness = Self {
            game,
            root,
            stem: stem.to_owned(),
            containers,
            inputs,
            baseline: crate::startup_host::BaselineIdentity::of(files),
            settles,
        };
        // the root and every small file once more: a change while the large ones were looked at is not missed
        witness.check(&witness.game)?;
        Ok(witness)
    }

    /// Refuses unless `game` still resolves to the folder captured and every input is as witnessed (present or absent,
    /// same proof). Reads the small files only (and a large one hashed at the capture, or the blocks of one, see above).
    pub fn check(&self, game: &Path) -> io::Result<()> {
        if fs::canonicalize(game)? != self.game || FileIdentity::directory(&self.game)? != self.root {
            return Err(io::Error::other("archive root identity changed"));
        }
        for (path, expected) in &self.inputs {
            let now = match expected {
                Some(Proof::Sha256(_)) => optional_digest(&self.game, path)?.map(Proof::Sha256),
                Some(Proof::Blocks { len, modified, .. }) => {
                    crate::ownership::checked_path(&self.game, path)?;
                    match regular(path) {
                        Err(error) if error.kind() == io::ErrorKind::NotFound => None,
                        Err(error) => return Err(error),
                        Ok(()) => blocks_of(path, (*len, *modified))?,
                    }
                }
                // a stamped input by its metadata; one absent at the capture by its presence alone
                _ => {
                    crate::ownership::checked_path(&self.game, path)?;
                    match regular(path) {
                        Err(error) if error.kind() == io::ErrorKind::NotFound => None,
                        Err(error) => return Err(error),
                        Ok(()) if expected.is_none() => {
                            return Err(io::Error::other(format!("archive input changed: {}", path.display())));
                        }
                        Ok(()) => stamped(path)?.map(|(stamp, len, modified)| Proof::Stamp { stamp, len, modified }),
                    }
                }
            };
            if now.as_ref() != expected.as_ref() {
                return Err(io::Error::other(format!("archive input changed: {}", path.display())));
            }
        }
        Ok(())
    }

    /// The working baseline these inputs hold, hashed at the capture.
    pub fn baseline(&self) -> &crate::startup_host::BaselineIdentity { &self.baseline }

    /// kiln-eml: how long until a capture again would stamp every large input this one had to hash because it
    /// changed within the change cache's racy window before the capture (a check hashes such an input in full every
    /// time). None: no input was hashed for that reason (`KILN_EML_FULL_HASH` or a file system without stamps hash
    /// for good, and waiting would not change that).
    pub fn settles_in(&self) -> Option<std::time::Duration> {
        let left = self.settles? - crate::cache::now_ns();
        Some(std::time::Duration::from_nanos(left.clamp(0, u64::MAX as i128) as u64))
    }

    /// kiln-eml: size and SHA-256 (lower-case hex) of the parsed input `<stem>.<ext>` (`kfc`, `kfc.bak` or
    /// `kfc.bak.integrity`) as captured; None when it was absent.
    pub fn parsed(&self, ext: &str) -> Option<(u64, &str)> {
        if !PARSED.contains(&ext) { return None; }
        self.sha256(&self.game.join(format!("{}.{ext}", self.stem))).map(|d| (d.size, d.sha256()))
    }

    /// kiln-eml: the archive stem and the container count this witness covers, in the folder it resolved.
    pub fn stem(&self) -> &str { &self.stem }
    pub fn game(&self) -> &Path { &self.game }
    pub fn containers(&self) -> usize { self.containers }

    /// Whether this witness was captured for exactly these inputs: the archive `stem` with `containers` containers in
    /// the folder `game` resolves to now. (`check` says whether they are unchanged.)
    pub fn covers(&self, game: &Path, stem: &str, containers: usize) -> bool {
        self.stem == stem && self.containers == containers && fs::canonicalize(game).is_ok_and(|g| g == self.game)
    }

    /// The SHA-256 captured for `path` when it is one of the parsed (small) inputs; None for a stamped or absent one.
    pub(crate) fn sha256(&self, path: &Path) -> Option<&crate::ownership::Digest> {
        match self.inputs.get(path)? {
            Some(Proof::Sha256(digest)) => Some(digest),
            _ => None,
        }
    }

    fn paths(game: &Path, stem: &str, containers: usize) -> Vec<(PathBuf, bool)> {
        let mut paths = Vec::new();
        for ext in PARSED { paths.push((game.join(format!("{stem}.{ext}")), false)); }
        for ext in LARGE { paths.push((game.join(format!("{stem}.{ext}")), true)); }
        for i in 0..containers { paths.push((game.join(format!("{stem}_{i:03}.dat")), true)); }
        // (a published or cached generation's own containers)
        // The live header's containers past the baseline's (the ones the generation Kiln published added) are stamped
        // as the baseline's are, so a package DLL that rewrites one in place during a kiln start is seen. The live
        // header is a parsed input (hashed at every check), so this list cannot change unseen; a header that cannot be
        // read adds none (its digest still refuses any change).
        let live = read_index(&game.join(format!("{stem}.kfc"))).map_or(0, |index| index.containers().len());
        for i in containers..live { paths.push((game.join(format!("{stem}_{i:03}.dat")), true)); }
        paths
    }
}

/// A large input as captured: its stamp when one can vouch for it (see `InputWitness`; never when `stamps` is false,
/// `KILN_EML_FULL_HASH`), else its SHA-256.
/// kiln-eml: with the time (ns) the input leaves the racy window, when that window alone made it hashed.
fn capture_large(root: &Path, path: &Path, stamps: bool, containers: usize) -> io::Result<(Option<Proof>, Option<i128>)> {
    crate::ownership::checked_path(root, path)?;
    match fs::symlink_metadata(path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok((None, None)),
        Err(error) => return Err(error),
        Ok(_) => regular(path)?,
    }
    let seen = crate::cache::now_ns();
    let file = open_metadata(path)?;
    let mut racy = None;
    // is this file system known to keep no usable change time?
    let mut coarse = None;
    if stamps {
        match crate::cache::stamp::file_system_is_trustworthy(&file) {
            Ok(()) => match stamp_of(&file)? {
                Some((stamp, len, modified)) => {
                    let settles = stamp.changed.saturating_add(crate::cache::racy_window().as_nanos() as i128);
                    if settles <= seen {
                        return Ok((Some(Proof::Stamp { stamp, len, modified }), None));
                    }
                    racy = Some(settles);
                }
                None => {} // a failed stamp read on a normally reliable volume still requires a full hash
            },
            Err(distrust) if distrust.coarse => coarse = Some(file.metadata()?),
            Err(_) => {}
        }
    }
    if let Some(meta) = coarse
        && crate::cache::blocks::candidate(path, meta.len()).is_some_and(|(_, i)| i < containers)
    {
        let (window, modified) = (crate::cache::racy_window(), crate::cache::mtime_ns(&meta)?);
        if !crate::cache::blocks::settled(modified, seen, window) {
            racy = Some((modified as i128).saturating_add((window + crate::cache::blocks::COARSE).as_nanos() as i128));
        } else if let Some(proof) = blocks_of(path, (meta.len(), modified))? {
            return Ok((Some(proof), None));
        }
    }
    crate::ownership::digest(root, path).map(|digest| (Some(Proof::Sha256(digest)), racy))
}

/// The container at `path` by its length, last-write time and blocks; None when it changed while it was looked at, or is not
/// of the length and time `expected` (then none of it is read).
fn blocks_of(path: &Path, expected: (u64, u128)) -> io::Result<Option<Proof>> {
    let mut options = OpenOptions::new();
    #[cfg(windows)] {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(0x1); // FILE_SHARE_READ only. Kiln never replaces a baseline container.
    }
    let mut file = options.read(true).open(path)?;
    let of = |file: &File| -> io::Result<(u64, u128)> { let m = file.metadata()?; Ok((m.len(), crate::cache::mtime_ns(&m)?)) };
    let (len, modified) = of(&file)?;
    if expected != (len, modified) { return Ok(None); }
    let sum = match crate::cache::blocks::sample(&mut file, len, |_| {}) {
        Err(error) if error.kind() == io::ErrorKind::UnexpectedEof => return Ok(None),
        sum => sum?,
    };
    if of(&file)? != expected { return Ok(None); }
    let sample = BlockSample {
        sum,
        #[cfg(windows)]
        _hold: std::sync::Arc::new(file),
    };
    Ok(Some(Proof::Blocks { len, modified, sample }))
}

/// The stamp of the regular file at `path`, from a handle that cannot read its bytes; None when the file system reports
/// no identity or change time.
fn stamped(path: &Path) -> io::Result<Option<(crate::cache::stamp::Stamp, u64, std::time::SystemTime)>> {
    stamp_of(&open_metadata(path)?)
}
fn stamp_of(file: &File) -> io::Result<Option<(crate::cache::stamp::Stamp, u64, std::time::SystemTime)>> {
    let meta = file.metadata()?;
    if !meta.is_file() { return Err(io::Error::other("not a regular file")); }
    let Some(stamp) = crate::cache::stamp::read(file) else { return Ok(None) };
    Ok(Some((stamp, meta.len(), meta.modified()?)))
}

/// Opens `path` for its metadata only, never following a link at its last component: Linux O_PATH | O_NOFOLLOW (a
/// read on it fails, and a FIFO swapped in does not block the open); Windows FILE_READ_ATTRIBUTES only, every sharing
/// mode and FILE_FLAG_OPEN_REPARSE_POINT (no data access, so another program's handle that shares nothing does not
/// stop it either).
fn open_metadata(path: &Path) -> io::Result<File> {
    let mut options = OpenOptions::new();
    #[cfg(target_os = "linux")] {
        use std::os::unix::fs::OpenOptionsExt;
        const O_PATH: i32 = 0o1000_0000;
        #[cfg(any(target_arch = "aarch64", target_arch = "arm"))]
        const O_NOFOLLOW: i32 = 0o10_0000;
        #[cfg(not(any(target_arch = "aarch64", target_arch = "arm")))]
        const O_NOFOLLOW: i32 = 0o40_0000;
        options.read(true).custom_flags(O_PATH | O_NOFOLLOW);
    }
    #[cfg(windows)] {
        use std::os::windows::fs::OpenOptionsExt;
        // FILE_READ_ATTRIBUTES; FILE_SHARE_READ | WRITE | DELETE; FILE_FLAG_OPEN_REPARSE_POINT
        options.access_mode(0x80).share_mode(0x1 | 0x2 | 0x4).custom_flags(0x0020_0000);
    }
    #[cfg(not(any(target_os = "linux", windows)))]
    options.read(true);
    options.open(path)
}

pub struct PatchWriter {
    pub(crate) writer: Option<Writer>,
    /// The stage's own path in the game folder: its name, and the path checks that only refuse. Kiln's operations on
    /// the stage go through `at()`.
    pub(crate) stage: PathBuf,
    pub(crate) game: PathBuf,
    pub(crate) name: String,
    pub(crate) target: Option<TargetSnapshot>,
    /// The stage create_writer made, held from right after its creation until this writer is dropped (after `writer`):
    /// every staging copy, write, check, publication move and the final clean-up go through it. None only for the
    /// tests' hand-made stages.
    pub(crate) held: Option<HeldDir>,
}
impl PatchWriter {
    /// `held`: the stage create_writer holds since right after creating it; its identity (from that handle, never a
    /// second open by path, which a directory swapped in meanwhile could answer) is the stage's captured identity.
    pub(crate) fn staged(game: PathBuf, stage: PathBuf, name: String, mut target: TargetSnapshot, held: HeldDir) -> io::Result<Self> {
        target.stage = Some(held.identity()?);
        Ok(Self { writer: None, game, stage, name, target: Some(target), held: Some(held) })
    }
    /// Where Kiln reaches the stage: the held directory (wherever its path points now), else the stage path.
    pub(crate) fn at(&self) -> &Path { self.held.as_ref().map_or(&self.stage, HeldDir::path) }
    /// The stage's children, through the hold (HeldDir::children), else by the stage path (the tests' hand-made stages).
    fn children(&self) -> io::Result<Vec<PathBuf>> {
        match &self.held {
            Some(held) => held.children(),
            None => fs::read_dir(&self.stage)?.map(|e| e.map(|e| e.path())).collect(),
        }
    }
}
impl std::ops::Deref for PatchWriter {
    type Target = Writer;
    fn deref(&self) -> &Writer { self.writer.as_ref().unwrap() }
}
impl std::ops::DerefMut for PatchWriter {
    fn deref_mut(&mut self) -> &mut Writer { self.writer.as_mut().unwrap() }
}
impl Drop for PatchWriter {
    fn drop(&mut self) {
        self.writer.take();
        let held = self.held.take();
        // The record of this stage is in the game folder captured: none of it is touched in a replaced one.
        if let Some(target) = &self.target {
            let unchanged = if held.is_some() { target.check_root(&self.game) } else { target.check_directories(&self.game, &self.stage, None) };
            if unchanged.is_err() { return; }
        }
        // The held stage is this run's own directory wherever its path points now: it is emptied through the handle and
        // removed only while its path still names it (HeldDir::remove), so a directory swapped in at the path is never
        // touched (a hand-made test stage without one goes by its path).
        if let Some(name) = self.stage.file_name().and_then(|n| n.to_str()) { crate::cleanup::finish_stage(&self.game, name, held); }
    }
}
impl PatchWriter {
    /// prepare then publish in one step, for the tests' hand-built writers (run_steps composes them itself, lib.rs).
    #[cfg(test)]
    pub fn finalize(self) -> Result<(), KFCWriteError> {
        self.prepare()?.publish()?;
        Ok(())
    }

    /// kiln-eml: finalize/close/flush/read-validate only. No ownership::prepare, SF access, or live replace.
    pub(crate) fn prepare(mut self) -> Result<PreparedArchive, KFCWriteError> {
        archive_work::mark(Note::Checking);
        self.writer.take().ok_or_else(|| io::Error::other("archive writer already finalized"))?.finalize()?;
        failpoint!("prepare.finalized", self.stage);
        let target = self.target.as_ref().ok_or_else(|| io::Error::other("no captured archive target"))?;
        target.check(&self.game, &self.stage, self.held.as_ref())?;
        let files = self.stage_files()?;
        for path in &files { sync_file(&OpenOptions::new().read(true).write(true).open(path)?, path)?; }
        sync_dir(self.at())?;
        failpoint!("prepare.synced", self.stage);
        // Bind validation to the SAME bytes, not a new digest taken only after the reader passed.
        let mut proof = BTreeMap::new();
        for path in files { proof.insert(path.clone(), crate::ownership::digest(self.at(), &path)?); }
        let index = validate_stage(&self, &target.baseline)?;
        #[cfg(test)]
        AFTER_STAGE_VALIDATED.with(|check| { if let Some(check) = check.take() { check(&self.stage); } });
        failpoint!("prepare.validated", self.stage);
        let prepared = PreparedArchive { patch: self, index, proof };
        prepared.check()?;
        Ok(prepared)
    }

    // Children are checked below the held stage (`at`): on Linux it is reached through /proc/self/fd, a link the game
    // folder's own check would refuse; the stage's own path is checked by `check_directories`.
    fn stage_files(&self) -> io::Result<Vec<PathBuf>> {
        crate::ownership::checked_path(&self.game, &self.stage)?;
        let mut files = Vec::new();
        for path in self.children()? {
            let name = path.file_name().and_then(|n| n.to_str()).ok_or_else(|| io::Error::other("invalid stage filename"))?;
            if name != VANILLA_HEADER && !crate::ownership::valid_name(&self.name, name) {
                return Err(io::Error::other("unexpected private archive child"));
            }
            crate::ownership::checked_path(self.at(), &path)?;
            regular(&path)?;
            files.push(path);
        }
        files.sort();
        Ok(files)
    }

    // Hook is used by crash-boundary tests; production never injects a failure.
    #[cfg(test)]
    fn publish(&self, boundary: impl FnMut(usize) -> io::Result<()>) -> io::Result<()> {
        self.publish_as(&crate::ownership::Publication::default(), boundary)
    }
    /// kiln-eml: the publication in a ShroudForge handoff mode, recording a BASE origin (`Publication`).
    fn publish_as(&self, publication: &crate::ownership::Publication, mut boundary: impl FnMut(usize) -> io::Result<()>) -> io::Result<()> {
        archive_work::mark(Note::Publishing);
        let header = format!("{}.kfc", self.name);
        let mut data = self.children()?;
        data.retain(|p| p.file_name() != Some(std::ffi::OsStr::new(VANILLA_HEADER)));
        data.sort();
        for p in &data { regular(p)?; sync_file(&OpenOptions::new().read(true).write(true).open(p)?, p)?; }
        // SF's locks (when its prepared-output state was handed over) stay held until the patched header is live
        let mut prepared = crate::ownership::prepare_from(&self.game, self.at(), &self.name, &data, publication)?;
        // No old patched header may refer to the containers we are about to replace.
        atomic_copy(&self.at().join(VANILLA_HEADER), &self.game.join(&header))?;
        failpoint!("publish.vanilla-header", self.game.join(&header));
        boundary(0)?;
        let mut n = 1;
        prepared.after_barrier(&self.game, || { boundary(n)?; n += 1; Ok(()) })?;
        for p in data.iter().filter(|p| p.file_name() != Some(std::ffi::OsStr::new(&header))) {
            replace(p, &self.game.join(p.file_name().unwrap()))?;
            failpoint!("publish.replaced", self.game.join(p.file_name().unwrap()));
            boundary(n)?;
            n += 1;
        }
        replace(&self.at().join(&header), &self.game.join(&header))?;
        failpoint!("publish.header", self.game.join(&header));
        // the new set is what the game runs now: the previous generation is no proof any more, and the containers only
        // it had go. A failure here leaves the receipt's previous generation (it can only match if those exact files
        // come back) or those containers (unreferenced) in place; the publication stands.
        if let Err(error) = crate::ownership::committed(&self.game, &self.name) {
            tracing::warn!(%error, "EML output published; tidying up after the output it replaced did not finish");
        }
        boundary(n)
    }
}

/// kiln-eml: a sealed PRIVATE view. Neither construction nor possession claims any live output.
/// No Clone, no writer/path accessor, and publish consumes self; error/drop uses the same recorded cleanup.
pub(crate) struct PreparedArchive {
    patch: PatchWriter,
    index: KFCFile,
    proof: BTreeMap<PathBuf, crate::ownership::Digest>,
}
impl PreparedArchive {
    pub(crate) fn index(&self) -> &KFCFile { &self.index }
    fn check(&self) -> io::Result<()> {
        self.patch.target.as_ref().ok_or_else(|| io::Error::other("missing target witness"))?
            .check(&self.patch.game, &self.patch.stage, self.patch.held.as_ref())?;
        if self.patch.stage_files()? != self.proof.keys().cloned().collect::<Vec<_>>() {
            return Err(io::Error::other("prepared archive file set changed"));
        }
        for (path, expected) in &self.proof {
            if crate::ownership::digest(self.patch.at(), path)? != *expected {
                return Err(io::Error::other("prepared archive bytes changed"));
            }
        }
        Ok(())
    }
    pub(crate) fn read_resource(&self, id: &ResourceId) -> io::Result<Option<Vec<u8>>> {
        self.check()?;
        KFCReader::new(self.patch.at(), &self.patch.name).map_err(io::Error::other)?
            .into_cursor().map_err(io::Error::other)?.read_resource(id)
    }
    pub(crate) fn read_content(&self, id: &ContentHash) -> io::Result<Option<Vec<u8>>> {
        self.check()?;
        read_content(&self.patch, &self.index, id)
    }
    #[cfg(test)]
    pub(crate) fn publish(self) -> io::Result<()> {
        self.publish_with(&crate::ownership::Publication::default())
    }
    /// kiln-eml: `publish` in a ShroudForge handoff mode, recording a BASE origin (`Publication`).
    pub(crate) fn publish_with(self, publication: &crate::ownership::Publication) -> io::Result<()> {
        self.check()?;
        // Existing test seam remains AFTER the last input barrier, as before. This hook models a foreign
        // edit during publication; run_with's later cache barrier still notices it and refuses cache completion.
        #[cfg(test)]
        BEFORE_PUBLISH.with(|check| { if let Some(check) = check.take() { check(&self.patch.game); } });
        self.patch.publish_as(publication, |_| Ok(()))
    }
}

fn range(offset: u64, size: u64, limit: u64) -> io::Result<()> {
    if offset.checked_add(size).is_none_or(|end| end > limit) {
        return Err(io::Error::other("staged archive reference out of bounds"));
    }
    Ok(())
}

// Structure source: kfc-base/src/container/header.rs:9-39. Bound table reads BEFORE parser allocation.
fn read_index(path: &Path) -> io::Result<KFCFile> {
    let mut f = File::open(path)?;
    let mut header = [0u8; 144];
    f.read_exact(&mut header)?;
    let word = |i| u32::from_le_bytes(header[i..i + 4].try_into().unwrap()) as u64;
    if &header[..4] != b"KFC4" || word(4) < 144 || word(4) > f.metadata()?.len() {
        return Err(io::Error::other("invalid staged archive header"));
    }
    for (i, width) in [1, 16, 0, 0, 12, 4, 8, 16, 16, 8, 32, 8, 8, 4, 12, 20].into_iter().enumerate() {
        if width != 0 { let field = 16 + i * 8; range(field as u64 + word(field), word(field + 4) * width, word(4))?; }
    }
    let file = KFCFile::from_path(path, false).map_err(io::Error::other)?;
    validate_map(file.contents())?;
    validate_map(file.resources())?;
    validate_map(file.resource_bundles())?;
    let count = word(60) as usize;
    if count != file.resources().len() { return Err(io::Error::other("staged resource catalog count mismatch")); }
    f.seek(SeekFrom::Start(56 + word(56)))?;
    let mut indices = Vec::with_capacity(count);
    for _ in 0..count {
        let mut bytes = [0; 4];
        f.read_exact(&mut bytes)?;
        let index = u32::from_le_bytes(bytes) as usize;
        if index >= file.resources().len() { return Err(io::Error::other("staged resource catalog index out of range")); }
        indices.push(index);
    }
    let mut covered = vec![false; count];
    for (hash, bundle) in file.resource_bundles().iter() {
        range(bundle.index as u64, bundle.count as u64, count as u64)?;
        for &index in &indices[bundle.index..bundle.index + bundle.count] {
            if covered[index] || file.resources().keys()[index].type_hash() != *hash {
                return Err(io::Error::other("staged resource bundle identity mismatch"));
            }
            covered[index] = true;
        }
    }
    if covered.iter().any(|present| !present) { return Err(io::Error::other("staged resource missing from catalog")); }
    Ok(file)
}
fn validate_map<K: PartialEq + kfc::container::StaticHash, V>(map: &kfc::container::StaticMap<K, V>) -> io::Result<()> {
    // Parser checks bucket spans, but not that lookup reaches every exact entry (or duplicate-key identity).
    for (key, entry) in map.iter() {
        if map.get(key).is_none_or(|found| !std::ptr::eq(found, entry)) {
            return Err(io::Error::other("staged archive lookup bucket mismatch"));
        }
    }
    Ok(())
}

fn container_path(patch: &PatchWriter, index: usize) -> io::Result<PathBuf> {
    let baseline = &patch.target.as_ref().ok_or_else(|| io::Error::other("missing baseline"))?.baseline;
    let name = format!("{}_{index:03}.dat", patch.name);
    let path = if index < baseline.containers().len() {
        if patch.at().join(&name).try_exists()? { return Err(io::Error::other("private output overlaps an immutable baseline DAT")); }
        patch.game.join(name)
    } else { patch.at().join(name) };
    crate::ownership::checked_path(if path.starts_with(patch.at()) { patch.at() } else { &patch.game }, &path)?;
    regular(&path)?;
    Ok(path)
}
fn read_content(patch: &PatchWriter, index: &KFCFile, id: &ContentHash) -> io::Result<Option<Vec<u8>>> {
    let Some(entry) = index.contents().get(id) else { return Ok(None) };
    let info = index.containers().get(entry.container_index).ok_or_else(|| io::Error::other("content container missing"))?;
    range(entry.offset, id.size() as u64, info.size)?;
    let mut f = File::open(container_path(patch, entry.container_index)?)?;
    f.seek(SeekFrom::Start(entry.offset))?;
    let mut bytes = vec![0; id.size() as usize];
    f.read_exact(&mut bytes)?;
    archive_work::add(bytes.len() as u64);
    if ContentHash::from_data(&bytes) != *id {
        let baseline = entry.container_index < patch.target.as_ref()
            .ok_or_else(|| io::Error::other("missing baseline"))?.baseline.containers().len();
        return Err(io::Error::other(if baseline { "staged content hash mismatch in baseline container" }
            else { "staged content hash mismatch" }));
    }
    Ok(Some(bytes))
}

fn same_prefix(a: &Path, b: &Path, len: u64) -> io::Result<()> {
    let (mut a, mut b) = (File::open(a)?.take(len), File::open(b)?.take(len));
    let (mut x, mut y) = ([0; 65536], [0; 65536]);
    loop {
        let n = a.read(&mut x)?;
        b.read_exact(&mut y[..n])?;
        archive_work::add(2 * n as u64);
        if x[..n] != y[..n] { return Err(io::Error::other("staged resources changed the immutable baseline prefix")); }
        if n == 0 { return Ok(()); }
    }
}

fn validate_stage(patch: &PatchWriter, base: &KFCFile) -> io::Result<KFCFile> {
    let target = patch.target.as_ref().ok_or_else(|| io::Error::other("missing baseline"))?;
    let backup = patch.game.join(format!("{}.kfc.bak", patch.name));
    if optional_digest(patch.at(), &patch.at().join(VANILLA_HEADER))?.as_ref()
        != target.input().sha256(&backup) {
        return Err(io::Error::other("private vanilla header differs from captured baseline"));
    }
    let file = read_index(&patch.at().join(format!("{}.kfc", patch.name)))?;
    if file.game_version() != base.game_version() || file.containers().len() < base.containers().len() {
        return Err(io::Error::other("staged archive changed baseline identity"));
    }
    for (i, info) in file.containers().iter().enumerate() {
        if let Some(old) = base.containers().get(i) {
            if (old.size, old.count) != (info.size, info.count) { return Err(io::Error::other("baseline DAT metadata changed")); }
        }
        let actual_size = fs::metadata(container_path(patch, i)?)?.len();
        // Legacy run_with historically tolerates an overlong baseline DAT (including unreferenced padding).
        // Never truncate/rewrite that immutable input here. The new facade requires an exact validated base.
        if actual_size < info.size || (i >= base.containers().len() && actual_size != info.size) {
            return Err(io::Error::other("staged DAT size mismatch"));
        }
        if file.contents().values().iter().filter(|e| e.container_index == i).count() != info.count {
            return Err(io::Error::other("staged DAT count mismatch"));
        }
    }
    let resource_path = patch.at().join(format!("{}.kfc_resources", patch.name));
    let size = fs::metadata(&resource_path)?.len();
    let mut logical_end = 0;
    for chunk in file.resource_chunks() {
        range(chunk.offset, chunk.size, size)?;
        if chunk.compressed_size > chunk.size || chunk.uncompressed_offset != logical_end {
            return Err(io::Error::other("invalid staged resource chunk"));
        }
        logical_end = logical_end.checked_add(chunk.uncompressed_size).ok_or_else(|| io::Error::other("resource size overflow"))?;
    }
    let resource_backup = patch.game.join(format!("{}.kfc_resources.bak", patch.name));
    let source = if resource_backup.try_exists()? { resource_backup } else { patch.game.join(format!("{}.kfc_resources", patch.name)) };
    let prefix = base.resource_chunks().iter().map(|c| c.offset.checked_add(c.size))
        .collect::<Option<Vec<_>>>().ok_or_else(|| io::Error::other("baseline chunk overflow"))?.into_iter().max().unwrap_or(0);
    range(0, prefix, size)?;
    range(0, prefix, fs::metadata(&source)?.len())?;
    same_prefix(&source, &resource_path, prefix)?;
    // Reader caches are local to this validation and drop before a PreparedArchive can be returned.
    let mut reader = KFCReader::new(patch.at(), &patch.name).map_err(io::Error::other)?.into_cursor().map_err(io::Error::other)?;
    for (id, entry) in file.resources().iter() {
        let size = reader.resource_size(id).ok_or_else(|| io::Error::other("resource size missing"))?;
        range(entry.offset, size, logical_end)?;
        let bytes = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| reader.read_resource(id)))
            .map_err(|_| io::Error::other("invalid staged resource data"))??.ok_or_else(|| io::Error::other("resource has no chunk"))?;
        if bytes.len() as u64 != size { return Err(io::Error::other("staged resource decoded size mismatch")); }
        archive_work::add(size);
    }
    // kiln-eml: every content of the stage's own containers is read back and its hash checked, and so is any content of a
    // baseline container that the baseline index does not list at the same place. The others, the game's own (the
    // writer only appends containers: `container_path` refuses a stage file over a baseline one), are not all read
    // again: that read was the whole game install (48 GiB on a client) at every publication that is not cached. The
    // input witness holds those files (identity, change time, length) from the capture until the publication
    // (`TargetSnapshot::check` before and after this validation, and again before publishing), but it cannot say that the
    // baseline index described them in the first place, and neither can the backup's own checks (version and seal,
    // `load::validate_backup`) or the containers' lengths: a backup left from an earlier run over other game files passes
    // all of them (seen in the field). So a few contents of each baseline container (`baseline_samples`: spread from its
    // first to its last) are read back and checked too; every content keeps its range check.
    {
        let mut in_place: BTreeMap<usize, Vec<(u64, u64, &ContentHash)>> = BTreeMap::new();
        for (id, entry) in file.contents().iter() {
            let baseline = entry.container_index < base.containers().len()
                && base.contents().get(id).is_some_and(|b| (b.offset, b.flags, b.container_index) == (entry.offset, entry.flags, entry.container_index));
            if baseline {
                let info = file.containers().get(entry.container_index).ok_or_else(|| io::Error::other("content container missing"))?;
                range(entry.offset, id.size() as u64, info.size)?;
                in_place.entry(entry.container_index).or_default().push((entry.offset, id.size() as u64, id));
            } else {
                read_content(patch, &file, id)?;
            }
        }
        for contents in in_place.values_mut() {
            contents.sort_unstable_by_key(|&(offset, ..)| offset);
            for id in baseline_samples(contents) { read_content(patch, &file, id)?; }
        }
    }
    Ok(file)
}

/// kiln-eml: how many contents of each baseline container validation reads back (`validate_stage`), and the largest one
/// it picks: a few spread over a container show whether the baseline index still describes it, for a few MiB a
/// container (a client's 48 GiB in about 60 containers: some 100 MiB).
const BASELINE_SAMPLES: usize = 4;
const BASELINE_SAMPLE_MAX: u64 = 4 << 20;

/// The contents `validate_stage` reads back of one baseline container. `contents`: offset, size and id of those the
/// baseline index lists there, sorted by offset. `BASELINE_SAMPLES` places spread from the first to the last, each the
/// nearest content of at most `BASELINE_SAMPLE_MAX` bytes not picked yet; the smallest content when none near is.
fn baseline_samples<'a>(contents: &[(u64, u64, &'a ContentHash)]) -> Vec<&'a ContentHash> {
    let n = contents.len();
    let places = BASELINE_SAMPLES.min(n);
    let mut picked: Vec<usize> = Vec::with_capacity(places);
    for k in 0..places {
        let place = if places == 1 { 0 } else { k * (n - 1) / (places - 1) };
        let near = (0..=64usize).flat_map(|d| [place.checked_sub(d), place.checked_add(d)]).flatten()
            .find(|&i| i < n && contents[i].1 <= BASELINE_SAMPLE_MAX && !picked.contains(&i));
        picked.extend(near);
    }
    if picked.is_empty() && let Some(i) = (0..n).min_by_key(|&i| contents[i].1) { picked.push(i); }
    picked.into_iter().map(|i| contents[i].2).collect()
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    // kiln-eml (sosmic, 0.2.0-dev.31.25): a file another program has open is tried again for about 2.5 s, then said
    // plainly. The copy function is injected: these run on any host.
    const PLAIN: &str = "another program has enshrouded.kfc.bak open (the game still closing, an antivirus or a backup); try again in a moment";
    fn held(code: i32) -> io::Error { io::Error::from_raw_os_error(code) }

    /// The stand-in for a drive without `FileIdInfo` (FAT, exFAT) on this thread, until it is dropped.
    pub(crate) struct NoFileId;
    impl NoFileId {
        pub(crate) fn new(code: i32) -> Self { FILE_ID_ERROR.with(|e| e.set(Some(code))); Self }
    }
    impl Drop for NoFileId {
        fn drop(&mut self) { FILE_ID_ERROR.with(|e| e.set(None)); }
    }

    #[test]
    fn a_file_system_without_file_ids_is_asked_for_the_file_index_and_only_then() {
        let index = 0x0001_0000_0000_2a40u64;
        for code in [87, 1, 50] {
            let (volume, id) = choose_identity(Err(held(code)), || Ok((0xfeed_beef, index))).unwrap();
            assert_eq!(volume, 0xfeed_beef, "os error {code}");
            assert_eq!((&id[..8], &id[8..]), (index.to_le_bytes().as_slice(), [0u8; 8].as_slice()), "os error {code}");
            // no index: no identity, in words, never one that every file has
            for none in [0, u64::MAX] {
                let error = choose_identity(Err(held(code)), || Ok((0xfeed_beef, none))).unwrap_err().to_string();
                assert!(error.contains("no identity of its own") && error.contains("NTFS"), "{error}");
            }
            assert_eq!(choose_identity(Err(held(code)), || Err(held(5))).unwrap_err().raw_os_error(), Some(5), "the second question's own error");
        }
        // any other error stays one, and what the file system answers itself (NTFS, ReFS) is taken as it is
        for code in [2, 5, 6, 32, 1117] {
            let error = choose_identity(Err(held(code)), || panic!("asked after os error {code}")).unwrap_err();
            assert_eq!(error.raw_os_error(), Some(code));
        }
        assert_eq!(choose_identity(Ok((7, [9; 16])), || panic!("asked for an NTFS file")).unwrap(), (7, [9; 16]));
    }

    #[test]
    fn a_file_keeps_one_identity_on_a_drive_without_file_ids() {
        let dir = std::env::temp_dir().join(format!("kiln-no-file-id-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir).unwrap();
        let (a, b) = (dir.join("a"), dir.join("b"));
        fs::write(&a, "a").unwrap();
        fs::write(&b, "b").unwrap();
        let of = |p: &Path| FileIdentity::of(&File::open(p).unwrap()).unwrap();
        let full = of(&a);
        for code in [87, 1, 50] {
            let _drive = NoFileId::new(code);
            assert!(of(&a) == of(&a) && of(&a) != of(&b), "os error {code}");
            assert_eq!(of(&a).token(), of(&a).token());
            let held = HeldDir::open(&dir).unwrap();
            assert_eq!(held.identity().unwrap(), FileIdentity::directory(&dir).unwrap(), "a folder, held and by its path");
        }
        {
            let _drive = NoFileId::new(5);
            assert_eq!(FileIdentity::of(&File::open(&a).unwrap()).unwrap_err().raw_os_error(), Some(5), "any other error stays one");
        }
        assert_eq!(of(&a), full, "a drive with file ids answers as before");
        #[cfg(windows)] {
            // NTFS: the record's text is volume serial and 128-bit id as FileIdInfo gives them, and the 64-bit index is
            // that id's lower half
            let (volume, id) = file_id_info(&File::open(&a).unwrap()).unwrap();
            assert_eq!(full.token(), format!("win:{volume:x}:{}", id.iter().map(|b| format!("{b:02x}")).collect::<String>()));
            let (serial, index) = volume_and_index(&File::open(&a).unwrap()).unwrap();
            assert_eq!((serial, index.to_le_bytes().as_slice()), (volume as u32, &id[..8]));
        }
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn coarse_witness_hashes_published_containers_beyond_the_baseline() {
        let _drive = crate::cache::stamp::OnFileSystem::named("exFAT");
        let game = twenty_contents("coarse-output", 0);
        let path = game.join("g_000.dat");
        let time = std::time::SystemTime::now() - Duration::from_secs(3600);
        let put = |byte| {
            let mut bytes = vec![0; 4 << 20];
            bytes[300 << 10] = byte;
            fs::write(&path, bytes).unwrap();
            File::options().write(true).open(&path).unwrap().set_modified(time).unwrap();
        };
        put(1);
        // The live header lists one more container than this baseline.
        let witness = InputWitness::capture(&game, "g", 0).unwrap();
        put(2);
        assert!(witness.check(&game).is_err(), "an edit between blocks of published output went unseen");
        fs::remove_dir_all(game).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn coarse_witness_protects_the_gaps_while_starting() {
        let _drive = crate::cache::stamp::OnFileSystem::named("FAT32");
        let game = twenty_contents("coarse-writer", 0);
        let path = game.join("g_000.dat");
        let write = || File::options().write(true).open(&path);
        write().unwrap().set_len(4 << 20).unwrap();
        write().unwrap().set_modified(std::time::SystemTime::now() - Duration::from_secs(3600)).unwrap();
        let witness = InputWitness::capture(&game, "g", 1).unwrap();
        let copy = witness.clone();
        drop(witness);
        assert!(File::open(&path).is_ok());
        assert!(write().is_err(), "a writer can still change an unsampled byte");
        assert!(fs::rename(&path, path.with_extension("other")).is_err());
        copy.check(&game).unwrap();
        drop(copy);
        assert!(write().is_ok(), "the witness kept holding a game file after startup");
        fs::remove_dir_all(game).unwrap();
    }

    /// The startup witness on a drive without change stamps: a check reads a few blocks of each container, and still finds
    /// a changed one; the resources stay hashed.
    #[test]
    fn a_witness_on_a_drive_without_change_stamps_reads_blocks_of_the_containers() {
        use crate::cache::{blocks::SAMPLED, stamp::OnFileSystem};
        const MIB: usize = 1 << 20;
        let dir = std::env::temp_dir().join(format!("kiln-coarse-witness-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir).unwrap();
        let hour = std::time::SystemTime::now() - std::time::Duration::from_secs(3600);
        let put = |name: &str, bytes: &[u8]| {
            let path = dir.join(name);
            fs::write(&path, bytes).unwrap();
            File::options().write(true).open(&path).unwrap().set_modified(hour).unwrap();
            path
        };
        let small = [("g.kfc", 100), ("g.kfc.bak", 100), ("g.kfc.bak.integrity", 64), ("g.kfc_resources", 3 * MIB), ("g.kfc_resources.bak", 3 * MIB)];
        for (name, len) in small { put(name, &vec![5u8; len]); }
        let containers: Vec<_> = (0..2).map(|i| put(&format!("g_{i:03}.dat"), &vec![i; 8 * MIB])).collect();
        let in_full: u64 = small.iter().map(|(_, len)| *len as u64).sum();
        // (bytes hashed, bytes of blocks) of one piece of work
        let cost = |work: &dyn Fn()| {
            let before = (crate::ownership::read(), SAMPLED.with(|s| s.get()).1);
            work();
            (crate::ownership::read() - before.0, SAMPLED.with(|s| s.get()).1 - before.1)
        };
        for name in ["exFAT", "FAT32"] {
            let _drive = OnFileSystem::named(name);
            let _no_ids = NoFileId::new(87);
            let w = InputWitness::capture(&dir, "g", 2).unwrap();
            assert_eq!(cost(&|| w.check(&dir).unwrap()), (in_full, 2 * 2 * MIB as u64), "{name}");
            assert_eq!(w.settles_in(), None);
            assert_eq!(InputWitness::capture(&dir, "g", 2).unwrap(), w);
            // On Windows the live holds prevent the following edits (tested separately).
            // Release those handles to exercise detection too, keeping the exact captured evidence.
            #[cfg(windows)]
            let w = {
                let mut w = w;
                for (path, proof) in &mut w.inputs {
                    if let Some(Proof::Blocks { sample, .. }) = proof {
                        sample._hold = std::sync::Arc::new(File::open(path).unwrap());
                    }
                }
                w
            };
            let refused = |path: &Path| {
                let error = w.check(&dir).unwrap_err().to_string();
                assert!(error.contains("archive input changed") && error.contains(&*path.file_name().unwrap().to_string_lossy()), "{error}");
            };
            for path in &containers {
                let bytes = fs::read(path).unwrap();
                let name = path.file_name().unwrap().to_str().unwrap();
                // the last byte with the time put back; the time alone; the length; gone
                let mut edited = bytes.clone();
                *edited.last_mut().unwrap() ^= 0x55;
                put(name, &edited);
                refused(path);
                fs::write(path, &bytes).unwrap();
                refused(path);
                put(name, &bytes[..7 * MIB]);
                refused(path);
                put(name, &bytes);
                w.check(&dir).unwrap();
                // Keep the same file for the next check. Recreating it can change its index and creation time.
                let away = path.with_extension("tmp");
                fs::rename(path, &away).unwrap();
                refused(path);
                fs::rename(away, path).unwrap();
                w.check(&dir).unwrap();
            }
            let resources = put("g.kfc_resources", &[vec![5u8; 2 * MIB], vec![6u8; MIB]].concat());
            refused(&resources);
            put("g.kfc_resources", &vec![5u8; 3 * MIB]);
            // one written a moment ago is hashed, until it settled
            File::options().write(true).open(&containers[1]).unwrap().set_modified(std::time::SystemTime::now()).unwrap();
            let young = InputWitness::capture(&dir, "g", 2).unwrap();
            assert_eq!(cost(&|| young.check(&dir).unwrap()), (in_full + 8 * MIB as u64, 2 * MIB as u64));
            assert!(young.settles_in().is_some());
            drop(young);
            put("g_001.dat", &vec![1; 8 * MIB]);
        }
        // a file system that cannot be identified: every byte
        let _drive = OnFileSystem::named("");
        let w = InputWitness::capture(&dir, "g", 2).unwrap();
        assert_eq!(cost(&|| w.check(&dir).unwrap()), (in_full + 16 * MIB as u64, 0));
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_copy_in_use_is_tried_again_and_goes_through() {
        for code in [32, 33] {
            let (mut tries, mut waits) = (0, Vec::new());
            copy_retrying(Path::new("game/enshrouded.kfc.bak"), Path::new("stage/.vanilla-header"),
                |_, _| { tries += 1; if tries < 3 { Err(held(code)) } else { Ok(()) } }, |d| waits.push(d)).unwrap();
            assert_eq!(tries, 3, "os error {code}");
            assert_eq!(waits, IN_USE_WAITS[..2], "os error {code}");
        }
    }

    #[test]
    fn a_copy_that_stays_in_use_gives_up_after_about_two_and_a_half_seconds_with_the_plain_message() {
        for code in [32, 33] {
            let (mut tries, mut waits) = (0, Vec::new());
            let e = copy_retrying(Path::new("game/enshrouded.kfc.bak"), Path::new("stage/.vanilla-header"),
                |_, _| { tries += 1; Err(held(code)) }, |d| waits.push(d)).unwrap_err();
            assert_eq!(tries, 6);
            assert_eq!(waits, IN_USE_WAITS);
            let total: Duration = waits.iter().sum();
            assert!(total >= Duration::from_secs(2) && total <= Duration::from_secs(3), "{total:?}");
            assert_eq!(e.kind(), io::ErrorKind::ResourceBusy);
            assert_eq!(e.to_string(), PLAIN);
            // the system's own error stays its source, for the log
            let source = std::error::Error::source(e.get_ref().unwrap()).unwrap().downcast_ref::<io::Error>().unwrap();
            assert_eq!(source.raw_os_error(), Some(code));
            // found through the contexts a preparation step adds (create_writer's)
            let chained = anyhow::Error::new(e).context("create_writer: could not copy a to b").context("outer");
            assert_eq!(in_use(&chained).as_deref(), Some(PLAIN));
        }
    }

    #[test]
    fn other_errors_are_not_tried_again() {
        let errors: [fn() -> io::Error; 4] = [|| io::Error::from(io::ErrorKind::NotFound), || held(5), || held(2), || io::Error::other("full drive")];
        for error in errors {
            let (mut tries, mut waits) = (0, Vec::new());
            let e = copy_retrying(Path::new("a"), Path::new("b"), |_, _| { tries += 1; Err(error()) }, |d| waits.push(d)).unwrap_err();
            assert_eq!((tries, waits.len()), (1, 0), "{e}");
            assert_eq!(e.to_string(), error().to_string());
            assert!(in_use(&anyhow::Error::new(e)).is_none());
        }
    }

    thread_local! { static WAITED: std::cell::Cell<Duration> = const { std::cell::Cell::new(Duration::ZERO) }; }

    // (0.2.0-dev.31.25 review) a copy's last step renames its temp over the target (a restore's: the live enshrouded.kfc).
    // Windows refuses that rename as access denied (5) while another program holds the target, the code of a real
    // permission problem too. The target, opened for deletion with every sharing allowed, tells them apart: a sharing
    // violation is the hold (tried again as 32 and 33 are), an open that works or any other answer is a real problem,
    // said at once with the system's words. The rename and the open are injected: these run on any host.
    fn game_with_backup(tag: &str) -> PathBuf {
        let game = std::env::temp_dir().join(format!("kiln-in-use-{tag}-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        fs::write(game.join("enshrouded.kfc.bak"), "vanilla header").unwrap();
        fs::write(game.join("enshrouded.kfc"), "patched").unwrap();
        game
    }
    fn temps_left(game: &Path) -> Vec<String> {
        fs::read_dir(game).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).filter(|n| n.contains(".kiln-")).collect()
    }

    #[test]
    fn a_rename_over_a_target_another_program_holds_is_tried_again() {
        let game = game_with_backup("held-target");
        WAITED.with(|t| t.set(Duration::ZERO));
        IN_USE_WAIT.with(|w| w.set(Some(|d| WAITED.with(|t| t.set(t.get() + d)))));
        IN_USE_REPLACE.with(|r| r.set(Some(|dst, n| (dst.file_name() == Some("enshrouded.kfc".as_ref()) && n < 3).then_some(5))));
        IN_USE_PROBE.with(|p| p.set(Some(|_| Some(32))));
        atomic_copy(&game.join("enshrouded.kfc.bak"), &game.join("enshrouded.kfc")).unwrap();
        assert_eq!(fs::read(game.join("enshrouded.kfc")).unwrap(), b"vanilla header");
        assert_eq!(WAITED.with(|t| t.get()), IN_USE_WAITS[0] + IN_USE_WAITS[1]);
        assert!(temps_left(&game).is_empty(), "{:?}", temps_left(&game));
        // held through every try (a lock violation on the open counts too): the plain message names the target, which
        // stays as it was, and no temp is left
        fs::write(game.join("enshrouded.kfc"), "patched").unwrap();
        WAITED.with(|t| t.set(Duration::ZERO));
        IN_USE_REPLACE.with(|r| r.set(Some(|_, _| Some(5))));
        IN_USE_PROBE.with(|p| p.set(Some(|_| Some(33))));
        let e = atomic_copy(&game.join("enshrouded.kfc.bak"), &game.join("enshrouded.kfc")).unwrap_err();
        assert_eq!(e.to_string(), PLAIN.replace("enshrouded.kfc.bak", "enshrouded.kfc"));
        assert_eq!(WAITED.with(|t| t.get()), IN_USE_WAITS.iter().sum::<Duration>(), "about 2.5 s, not a second round of the copy's own tries");
        assert_eq!(in_use(&anyhow::Error::new(e)).as_deref(), Some(PLAIN.replace("enshrouded.kfc.bak", "enshrouded.kfc").as_str()));
        assert_eq!(fs::read(game.join("enshrouded.kfc")).unwrap(), b"patched");
        assert!(temps_left(&game).is_empty(), "{:?}", temps_left(&game));
        IN_USE_REPLACE.with(|r| r.set(None));
        IN_USE_PROBE.with(|p| p.set(None));
        fs::remove_dir_all(game).unwrap();
    }

    #[test]
    fn a_real_access_denied_on_the_rename_fails_at_once_with_the_systems_words() {
        let game = game_with_backup("denied-target");
        IN_USE_WAIT.with(|w| w.set(Some(|_| panic!("a real permission problem is not tried again"))));
        IN_USE_REPLACE.with(|r| r.set(Some(|_, _| Some(5))));
        // the target opens for deletion (nobody holds it: a read-only file, an ACL), or that open is refused too
        let probes: [fn(&Path) -> Option<i32>; 3] = [|_| None, |_| Some(5), |_| Some(2)];
        for probe in probes {
            IN_USE_PROBE.with(|p| p.set(Some(probe)));
            let e = atomic_copy(&game.join("enshrouded.kfc.bak"), &game.join("enshrouded.kfc")).unwrap_err();
            assert_eq!(e.raw_os_error(), Some(5), "{e}");
            assert!(in_use(&anyhow::Error::new(e)).is_none());
            assert_eq!(fs::read(game.join("enshrouded.kfc")).unwrap(), b"patched");
            assert!(temps_left(&game).is_empty(), "{:?}", temps_left(&game));
        }
        // other refusals of the rename are not probed at all
        IN_USE_PROBE.with(|p| p.set(Some(|_| panic!("only access denied is probed"))));
        IN_USE_REPLACE.with(|r| r.set(Some(|_, _| Some(2))));
        assert_eq!(atomic_copy(&game.join("enshrouded.kfc.bak"), &game.join("enshrouded.kfc")).unwrap_err().raw_os_error(), Some(2));
        IN_USE_REPLACE.with(|r| r.set(None));
        IN_USE_PROBE.with(|p| p.set(None));
        fs::remove_dir_all(game).unwrap();
    }

    #[test]
    fn atomic_and_stage_copies_wait_out_a_brief_hold_and_leave_no_temp() {
        let game = std::env::temp_dir().join(format!("kiln-in-use-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        fs::write(game.join("enshrouded.kfc"), "vanilla header").unwrap();
        IN_USE_WAIT.with(|w| w.set(Some(|d| WAITED.with(|t| t.set(t.get() + d)))));
        IN_USE_COPY.with(|c| c.set(Some(|_, _, n| (n < 3).then_some(32))));
        atomic_copy(&game.join("enshrouded.kfc"), &game.join("enshrouded.kfc.bak")).unwrap();
        stage_copy(&game.join("enshrouded.kfc.bak"), &game.join("staged")).unwrap();
        assert_eq!(fs::read(game.join("enshrouded.kfc.bak")).unwrap(), b"vanilla header");
        assert_eq!(fs::read(game.join("staged")).unwrap(), b"vanilla header");
        assert_eq!(WAITED.with(|t| t.get()), 2 * (IN_USE_WAITS[0] + IN_USE_WAITS[1]));
        let left: Vec<_> = fs::read_dir(&game).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned())
            .filter(|n| n.contains(".kiln-")).collect();
        assert!(left.is_empty(), "{left:?}");
        // held through every try: the plain message, and the target is untouched
        IN_USE_COPY.with(|c| c.set(Some(|_, _, _| Some(33))));
        let e = stage_copy(&game.join("enshrouded.kfc.bak"), &game.join("staged-again")).unwrap_err();
        assert_eq!(e.to_string(), PLAIN);
        assert!(!game.join("staged-again").exists());
        fs::remove_dir_all(game).unwrap();
    }

    /// The real thing on Windows (and Wine): a file another handle holds without sharing it.
    #[cfg(windows)]
    #[test]
    fn a_file_held_without_sharing_is_waited_for_then_said_plainly() {
        use std::os::windows::fs::OpenOptionsExt;
        thread_local! { static HOLD: std::cell::RefCell<Option<File>> = const { std::cell::RefCell::new(None) }; }
        let game = std::env::temp_dir().join(format!("kiln-in-use-win-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        let bak = game.join("enshrouded.kfc.bak");
        fs::write(&bak, "vanilla header").unwrap();
        let hold = || OpenOptions::new().read(true).share_mode(0).open(game.join("enshrouded.kfc.bak")).unwrap();
        // held through every try
        HOLD.with(|h| *h.borrow_mut() = Some(hold()));
        IN_USE_WAIT.with(|w| w.set(Some(|_| {})));
        let e = stage_copy(&bak, &game.join("staged")).unwrap_err();
        assert_eq!(e.to_string(), PLAIN);
        let source = std::error::Error::source(e.get_ref().unwrap()).unwrap().downcast_ref::<io::Error>().unwrap();
        assert_eq!(source.raw_os_error(), Some(32), "{source}");
        // let go during the first pause: the next try copies
        IN_USE_WAIT.with(|w| w.set(Some(|_| HOLD.with(|h| drop(h.borrow_mut().take())))));
        stage_copy(&bak, &game.join("staged")).unwrap();
        assert_eq!(fs::read(game.join("staged")).unwrap(), b"vanilla header");
        // a held target: Windows refuses the rename over it as access denied (5); the target opened for deletion answers a
        // sharing violation, so it is tried again (0.2.0-dev.31.25 review): held through every try, the plain message
        // names it and it stays as it was; let go during the first pause, the next try replaces it
        let live = game.join("enshrouded.kfc");
        fs::write(&live, "patched").unwrap();
        HOLD.with(|h| *h.borrow_mut() = Some(OpenOptions::new().read(true).share_mode(0).open(game.join("enshrouded.kfc")).unwrap()));
        IN_USE_WAIT.with(|w| w.set(Some(|_| {})));
        let e = atomic_copy(&bak, &live).unwrap_err();
        assert_eq!(e.to_string(), PLAIN.replace("enshrouded.kfc.bak", "enshrouded.kfc"));
        let source = std::error::Error::source(e.get_ref().unwrap()).unwrap().downcast_ref::<io::Error>().unwrap();
        assert_eq!(source.raw_os_error(), Some(5), "{source}");
        assert_eq!(fs::read(&live).unwrap_or_default(), b"");  // (still held: not even readable)
        IN_USE_WAIT.with(|w| w.set(Some(|_| HOLD.with(|h| drop(h.borrow_mut().take())))));
        atomic_copy(&bak, &live).unwrap();
        assert_eq!(fs::read(&live).unwrap(), b"vanilla header");
        // a real permission problem, a read-only target: access denied at once, never waited for
        fs::write(&live, "patched").unwrap();
        let mut ro = fs::metadata(&live).unwrap().permissions();
        ro.set_readonly(true);
        fs::set_permissions(&live, ro.clone()).unwrap();
        IN_USE_WAIT.with(|w| w.set(Some(|_| panic!("a read-only target is not tried again"))));
        let e = atomic_copy(&bak, &live).unwrap_err();
        assert_eq!(e.raw_os_error(), Some(5), "{e}");
        #[allow(clippy::permissions_set_readonly_false)]
        ro.set_readonly(false);
        fs::set_permissions(&live, ro).unwrap();
        assert_eq!(fs::read(&live).unwrap(), b"patched");
        fs::remove_dir_all(game).unwrap();
    }

    /// GitHub #171 (a player on native Windows 10 22H2, build 19045): every EML start that rebuilt the vanilla header
    /// failed with "another program has enshrouded.kfc.bak open" (os error 32), six tries in a row, at every start. The
    /// staging copy into the stage create_writer holds ends in a rename of its temp into that folder, and for a rename
    /// Windows opens the target's folder: FILE_WRITE_DATA | SYNCHRONIZE, sharing READ | WRITE (Windows 10; Windows 11
    /// 25H2, kiln-win1, shares DELETE there too, so a rename alone does not show it there). The hold had DELETE access,
    /// which refused that open. The open is made here as Windows 10 makes it: the hold must let it through, and still
    /// refuse a rename of the stage itself. Then the real path on this Windows, no stand-ins: the staging copy into a
    /// held stage, create_writer and a publication through its hold, the stage removed after it.
    #[cfg(windows)]
    #[test]
    fn a_held_stage_lets_windows_open_it_for_a_rename_into_it() {
        use kfc::guid::ContentHash;
        use std::os::windows::fs::OpenOptionsExt;
        let game = std::env::temp_dir().join(format!("kiln-held-stage-{}", uuid::Uuid::new_v4()));
        let stage = game.join(format!(".kiln-eml-stage-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&stage).unwrap();
        let held = HeldDir::open(&stage).unwrap();
        // FILE_WRITE_DATA | SYNCHRONIZE; FILE_SHARE_READ | WRITE; FILE_FLAG_BACKUP_SEMANTICS
        let rename_into = OpenOptions::new().access_mode(0x2 | 0x10_0000).share_mode(0x1 | 0x2).custom_flags(0x0200_0000).open(&stage);
        assert!(rename_into.is_ok(), "Windows 10's open of the held stage for a rename into it: {:?}", rename_into.err());
        drop(rename_into);
        let bak = game.join("enshrouded.kfc.bak");
        fs::write(&bak, vec![7u8; 1 << 20]).unwrap();
        stage_copy(&bak, &held.path().join(VANILLA_HEADER)).unwrap();
        assert_eq!(fs::read(stage.join(VANILLA_HEADER)).unwrap().len(), 1 << 20);
        assert!(fs::rename(&stage, game.join("moved")).is_err(), "a held stage was renamed");
        drop(held);
        fs::remove_dir_all(&game).unwrap();
        let game = twenty_contents("held-171", 0);
        let dir = camino::Utf8Path::from_path(&game).unwrap();
        crate::load::create_backup(dir.join("g.kfc")).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        let mut patch = crate::load::create_writer(dir, "g", &Rc::new(TypeRegistry::default()), &base)
            .unwrap_or_else(|e| panic!("create_writer: {e:#}"));
        patch.write_content(&ContentHash::from_data(b"a mod's content"), b"a mod's content").unwrap();
        let stage = patch.stage.clone();
        patch.finalize().unwrap();
        assert!(crate::ownership::owns_output(&game, "g").unwrap());
        assert!(!stage.exists(), "the stage is removed after the publication");
        fs::remove_dir_all(game).unwrap();
    }

    /// GitHub #171: the hold has no DELETE access, so `remove` lets it go and opens the path again; a directory put at the
    /// path in between (the held one moved away) is not the held one and is never removed.
    #[cfg(windows)]
    #[test]
    fn a_held_stage_swapped_while_its_removal_lets_go_is_never_removed() {
        let root = std::env::temp_dir().join(format!("kiln-held-swap-{}", uuid::Uuid::new_v4()));
        let stage = root.join(format!(".kiln-eml-stage-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&stage).unwrap();
        let held = HeldDir::open(&stage).unwrap();
        HOLD_RELEASED.with(|hook| hook.set(Some(|path| {
            fs::rename(path, format!("{}-moved", path.display())).unwrap();
            fs::create_dir(path).unwrap();
        })));
        let e = held.remove().unwrap_err();
        assert!(e.to_string().contains("names another directory"), "{e}");
        assert!(stage.is_dir(), "the directory swapped in at the stage's path was removed");
        assert!(PathBuf::from(format!("{}-moved", stage.display())).is_dir(), "the moved stage itself is kept, unheld");
        fs::remove_dir_all(root).unwrap();
    }

    /// GitHub #171: a copy whose move into place is refused with a sharing violation (the folder or the new copy in use)
    /// is tried again as a held source is, and said as that move, not as its source in use.
    #[test]
    fn a_copy_whose_move_into_place_is_refused_names_the_move_not_its_source() {
        thread_local! { static MOVES: std::cell::Cell<usize> = const { std::cell::Cell::new(0) }; }
        let game = game_with_backup("move-refused");
        let stage = game.join(".kiln-eml-stage-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
        fs::create_dir(&stage).unwrap();
        WAITED.with(|t| t.set(Duration::ZERO));
        IN_USE_WAIT.with(|w| w.set(Some(|d| WAITED.with(|t| t.set(t.get() + d)))));
        // refused twice, then it goes through
        MOVES.with(|m| m.set(0));
        IN_USE_REPLACE.with(|r| r.set(Some(|_, _| MOVES.with(|m| { m.set(m.get() + 1); (m.get() < 3).then_some(32) }))));
        stage_copy(&game.join("enshrouded.kfc.bak"), &stage.join(VANILLA_HEADER)).unwrap();
        assert_eq!(fs::read(stage.join(VANILLA_HEADER)).unwrap(), b"vanilla header");
        assert_eq!(WAITED.with(|t| t.get()), IN_USE_WAITS[0] + IN_USE_WAITS[1]);
        // refused at every try: the copy's six tries, then the move is named, with the system's error inside
        WAITED.with(|t| t.set(Duration::ZERO));
        IN_USE_REPLACE.with(|r| r.set(Some(|_, _| Some(32))));
        let e = stage_copy(&game.join("enshrouded.kfc.bak"), &stage.join("g.kfc")).unwrap_err();
        assert_eq!(e.to_string(), "the copy of enshrouded.kfc.bak could not be moved into .kiln-eml-stage-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0: \
                                   the folder or the copy was in use (an antivirus, a backup or a file indexer); try again in a moment");
        assert!(!e.to_string().contains("another program has enshrouded.kfc.bak open"));
        let source = std::error::Error::source(e.get_ref().unwrap()).unwrap().downcast_ref::<io::Error>().unwrap();
        assert_eq!(source.raw_os_error(), Some(32), "{source}");
        assert_eq!(WAITED.with(|t| t.get()), IN_USE_WAITS.iter().sum::<Duration>());
        assert!(in_use(&anyhow::Error::new(e)).is_some_and(|m| m.starts_with("the copy of enshrouded.kfc.bak could not be moved")));
        assert!(!stage.join("g.kfc").exists());
        assert!(temps_left(&stage).is_empty(), "{:?}", temps_left(&stage));
        // a source in use is still said as before
        IN_USE_REPLACE.with(|r| r.set(None));
        IN_USE_COPY.with(|c| c.set(Some(|_, _, _| Some(32))));
        assert_eq!(stage_copy(&game.join("enshrouded.kfc.bak"), &stage.join("g.kfc")).unwrap_err().to_string(), PLAIN);
        IN_USE_COPY.with(|c| c.set(None));
        fs::remove_dir_all(game).unwrap();
    }
    #[test]
    fn a_temp_name_taken_before_creation_is_never_ours_to_remove() {
        let root = std::env::temp_dir().join(format!("kiln-temp-taken-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&root).unwrap();
        let src = root.join("g.kfc");
        fs::write(&src, "live").unwrap();
        for copy in [true, false] {
            TEMP_RECORDED.with(|h| h.set(Some(|tmp| fs::write(tmp, "another file").unwrap())));
            let dst = root.join("g.kfc.bak");
            let result = if copy { atomic_copy(&src, &dst) } else { atomic_write(&dst, b"backup") };
            assert!(result.is_err() && !dst.exists());
            crate::prune(&root, "g");
            let files: Vec<_> = fs::read_dir(&root).unwrap().flatten().filter(|e| e.file_name().to_string_lossy().starts_with("g.kfc.kiln-")).collect();
            assert_eq!(files.len(), 1, "the other file was deleted (copy={copy})");
            assert_eq!(fs::read(files[0].path()).unwrap(), b"another file");
            fs::remove_file(files[0].path()).unwrap();
        }
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn killed_resource_temp_has_durable_cleanup_proof_before_any_copy() {
        let game = std::env::temp_dir().join(format!("kiln-temp-proof-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        fs::write(game.join("g.kfc_resources"), "live resources").unwrap();
        TEMP_OPEN.with(|check| check.set(Some(|tmp| {
            let root = tmp.parent().unwrap();
            let records: Vec<_> = fs::read_dir(root.join("kiln/eml/ownership")).unwrap().flatten().collect();
            assert_eq!(records.len(), 1);
            let proof: serde_json::Value = serde_json::from_slice(&fs::read(records[0].path()).unwrap()).unwrap();
            assert_eq!(proof["name"], tmp.file_name().unwrap().to_str().unwrap());
            assert_eq!(fs::metadata(tmp).unwrap().len(), 0, "proof precedes staged bytes");
            fs::write(tmp, "half copied").unwrap();
            panic!("simulated killed copy");
        })));
        let killed = std::panic::catch_unwind(|| atomic_copy(&game.join("g.kfc_resources"), &game.join("g.kfc_resources.bak")));
        assert!(killed.is_err());
        crate::prune(&game, "g");
        assert_eq!(fs::read_dir(game.join("kiln/eml/ownership")).unwrap().count(), 0);
        assert!(crate::recovery_guidance(&game, "g").unwrap().is_empty());
        assert_eq!(fs::read(game.join("g.kfc_resources")).unwrap(), b"live resources");
        assert!(!game.join("g.kfc_resources.bak").exists());
        fs::remove_dir_all(game).unwrap();
    }
    #[test]
    fn directory_barrier_propagates_sync_errors() {
        #[cfg(windows)]
        if !under_wine() { return; } // native Windows uses MoveFileEx's WRITE_THROUGH instead
        let absent = std::env::temp_dir().join(format!("kiln-missing-directory-{}", uuid::Uuid::new_v4()));
        assert!(sync_dir(&absent).is_err());
    }
    #[test]
    fn interrupted_publication_keeps_vanilla_until_header_is_ready() {
        for fail in 0..=3 {
            let game = std::env::temp_dir().join(format!("kiln-transaction-{}", uuid::Uuid::new_v4()));
            let stage = game.join("stage");
            fs::create_dir_all(&stage).unwrap();
            for (n, b) in [("g.kfc", "old patch"), ("g.kfc.bak", "vanilla"), ("g.kfc_resources", "base old")] {
                fs::write(game.join(n), b).unwrap();
            }
            for (n, b) in [("g.kfc", "new patch"), ("g.kfc_resources", "base new"), ("g_002.dat", "new")] {
                fs::write(stage.join(n), b).unwrap();
            }
            fs::write(stage.join(VANILLA_HEADER), "vanilla").unwrap();
            let w = PatchWriter { writer: None, game: game.clone(), stage, name: "g".into(), target: None, held: None };
            assert!(w.publish(|n| if n == fail { Err(io::Error::other("power loss")) } else { Ok(()) }).is_err());
            assert_eq!(fs::read(game.join("g.kfc")).unwrap(), if fail == 3 { b"new patch".as_slice() } else { b"vanilla".as_slice() });
            assert!(fs::read(game.join("g.kfc_resources")).unwrap().starts_with(b"base"));
            assert_eq!(crate::owns_output(&game, "g").unwrap(), fail == 3,
                "a partial publication must never authorize restoring shared backups");
            drop(w);
            fs::remove_dir_all(game).unwrap();
        }
    }
    // The receipt is written ahead of the first change. Until that change happens, the previous (owned) output is what
    // is live: it must stay provable, or a player who then switches EML off keeps the old patch for good.
    #[test]
    fn a_publication_that_fails_before_its_first_change_keeps_the_previous_proof() {
        let game = std::env::temp_dir().join(format!("kiln-generations-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&game).unwrap();
        for (n, b) in [("g.kfc", "vanilla"), ("g.kfc.bak", "vanilla"), ("g.kfc_resources", "base"), ("g.kfc_resources.bak", "base")] {
            fs::write(game.join(n), b).unwrap();
        }
        let stage = |tag: &str, vanilla: bool| {
            let stage = game.join(format!("stage-{tag}"));
            fs::create_dir_all(&stage).unwrap();
            for (n, b) in [("g.kfc", "patch"), ("g.kfc_resources", "base+"), ("g_002.dat", "data")] {
                fs::write(stage.join(n), format!("{b} {tag}")).unwrap();
            }
            if vanilla { fs::write(stage.join(VANILLA_HEADER), "vanilla").unwrap(); }
            PatchWriter { writer: None, game: game.clone(), stage, name: "g".into(), target: None, held: None }
        };
        stage("one", true).publish(|_| Ok(())).unwrap();
        assert!(crate::owns_output(&game, "g").unwrap());
        // the first step (the vanilla header) fails: nothing of the new set is live
        assert!(stage("two", false).publish(|_| Ok(())).is_err());
        assert_eq!(fs::read(game.join("g.kfc")).unwrap(), b"patch one");
        assert!(crate::owns_output(&game, "g").unwrap(), "the live previous output is still EML's");
        // a publication that completes replaces the proof: the older set is no longer EML's current output
        stage("three", true).publish(|_| Ok(())).unwrap();
        assert!(crate::owns_output(&game, "g").unwrap());
        for (n, b) in [("g.kfc", "patch one"), ("g.kfc_resources", "base+ one"), ("g_002.dat", "data one")] { fs::write(game.join(n), b).unwrap(); }
        assert!(!crate::owns_output(&game, "g").unwrap(), "only the last published generation is proof");
        fs::remove_dir_all(game).unwrap();
    }
    /// Is ShroudForge's write lock in `game` held by someone (this process's handoff guard, in these tests)?
    pub(crate) fn sf_write_lock_busy(game: &Path) -> bool {
        // The probe's own lock, if it gets one, is held under the test gate too (test_gate.rs).
        let _hold = crate::test_gate::lock_hold();
        OpenOptions::new().read(true).write(true).open(game.join("shroudforge/config/.shroudforge-write.lock"))
            .is_ok_and(|f| f.try_lock().is_err())
    }
    /// ShroudForge's state after it prepared asset mods for `stem` (asset-preparation.schema.json).
    pub(crate) fn sf_applied(game: &Path, stem: &str) {
        fs::create_dir_all(game.join("shroudforge/config")).unwrap();
        fs::write(game.join("shroudforge/state.json"), serde_json::to_vec(&serde_json::json!({"schemaVersion":1,"assets":{
            "schemaVersion":1,"status":"applied","phase":"startup","target":stem,"fingerprint":"a".repeat(64),
            "completedAt":42,"mods":[{"id":"sf-mod","version":"1.0.0"}]}})).unwrap()).unwrap();
    }
    // SF writes `preparing` under its write lock before its own preparation touches an archive: the handoff's lock is
    // held from the state edit through every step of the publication.
    #[test]
    fn the_sf_write_lock_is_held_at_every_publication_boundary() {
        let game = std::env::temp_dir().join(format!("kiln-sf-lock-{}", uuid::Uuid::new_v4()));
        let stage = game.join("stage");
        fs::create_dir_all(&stage).unwrap();
        for (n, b) in [("g.kfc", "old patch"), ("g.kfc.bak", "vanilla"), ("g.kfc_resources", "base old")] {
            fs::write(game.join(n), b).unwrap();
        }
        for (n, b) in [("g.kfc", "new patch"), ("g.kfc_resources", "base new"), ("g_002.dat", "new")] { fs::write(stage.join(n), b).unwrap(); }
        fs::write(stage.join(VANILLA_HEADER), "vanilla").unwrap();
        sf_applied(&game, "g");
        let w = PatchWriter { writer: None, game: game.clone(), stage, name: "g".into(), target: None, held: None };
        let mut seen = Vec::new();
        w.publish(|n| { seen.push((n, sf_write_lock_busy(&game))); Ok(()) }).unwrap();
        assert_eq!(seen, [(0, true), (1, true), (2, true), (3, true)], "held at every boundary");
        assert!(!sf_write_lock_busy(&game), "released once published");
        drop(w);
        fs::remove_dir_all(game).unwrap();
    }
    #[test]
    fn sf_lock_also_covers_missing_state_and_byte_identical_publications() {
        for unchanged in [true, false] {
            let game = std::env::temp_dir().join(format!("kiln-sf-all-writes-{}", uuid::Uuid::new_v4()));
            let stage = game.join("stage");
            fs::create_dir_all(&stage).unwrap();
            for (name, old, new) in [("g.kfc", "old patch", "new patch"), ("g.kfc_resources", "base old", "base new")] {
                fs::write(game.join(name), if unchanged { new } else { old }).unwrap();
                fs::write(stage.join(name), new).unwrap();
            }
            fs::write(game.join("g.kfc.bak"), "vanilla").unwrap();
            fs::write(stage.join(VANILLA_HEADER), "vanilla").unwrap();
            fs::create_dir_all(game.join("shroudforge")).unwrap();
            if unchanged { sf_applied(&game, "g"); }
            let state = game.join("shroudforge/state.json");
            let original = fs::read(&state).ok();
            let w = PatchWriter { writer: None, game: game.clone(), stage, name: "g".into(), target: None, held: None };
            w.publish(|n| {
                assert!(sf_write_lock_busy(&game), "SF lock missing at boundary {n}, unchanged={unchanged}");
                Ok(())
            }).unwrap();
            assert_eq!(fs::read(&state).ok(), original, "no state invented or unchanged claim invalidated");
            assert!(!sf_write_lock_busy(&game));
            drop(w);
            fs::remove_dir_all(game).unwrap();
        }
    }
    #[test]
    fn busy_sf_without_state_refuses_before_any_archive_write() {
        // This test locks ShroudForge's file itself: no kill-matrix child is created meanwhile (test_gate.rs).
        let _locks = crate::test_gate::lock_hold();
        let game = std::env::temp_dir().join(format!("kiln-sf-first-start-{}", uuid::Uuid::new_v4()));
        let stage = game.join("stage");
        fs::create_dir_all(&stage).unwrap();
        fs::create_dir_all(game.join("shroudforge/config")).unwrap();
        let lock = File::create(game.join("shroudforge/config/.shroudforge-write.lock")).unwrap();
        lock.lock().unwrap();
        for name in ["g.kfc", "g.kfc_resources"] {
            fs::write(game.join(name), "old").unwrap();
            fs::write(stage.join(name), "new").unwrap();
        }
        fs::write(game.join("g.kfc.bak"), "vanilla").unwrap();
        fs::write(stage.join(VANILLA_HEADER), "vanilla").unwrap();
        let w = PatchWriter { writer: None, game: game.clone(), stage, name: "g".into(), target: None, held: None };
        assert!(w.publish(|_| panic!("busy SF allowed an archive write")).is_err());
        assert_eq!(fs::read(game.join("g.kfc")).unwrap(), b"old");
        drop((w, lock));
        fs::remove_dir_all(game).unwrap();
    }
    /// kiln-eml: a new folder with an archive `g` of twenty 64-byte contents (`fill` + i) in one container.
    fn twenty_contents(tag: &str, fill: u8) -> std::path::PathBuf {
        use kfc::guid::ContentHash;
        let game = std::env::temp_dir().join(format!("kiln-validate-{tag}-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        File::create(game.join("g.kfc")).unwrap();
        File::create(game.join("g.kfc_resources")).unwrap();
        let mut vanilla = Writer::new(&game, "g", Rc::new(TypeRegistry::default()), "fixture").unwrap();
        for i in 0..20u8 {
            let content = [fill.wrapping_add(i); 64];
            vanilla.write_content(&ContentHash::from_data(&content), &content).unwrap();
        }
        vanilla.finalize().unwrap();
        game
    }
    /// kiln-eml: flips the first byte of the content of `g_000.dat` that `index` lists second by place (one
    /// `baseline_samples` does not pick out of twenty).
    fn change_second_content(game: &Path, index: &KFCFile) {
        let mut places: Vec<u64> = index.contents().values().iter().filter(|e| e.container_index == 0).map(|e| e.offset).collect();
        places.sort_unstable();
        let dat = game.join("g_000.dat");
        let mut bytes = fs::read(&dat).unwrap();
        bytes[places[1] as usize] ^= 0xff;
        fs::write(&dat, &bytes).unwrap();
    }
    #[test]
    fn baseline_samples_spread_from_the_first_content_to_the_last_and_skip_large_ones() {
        let ids: Vec<ContentHash> = (0..20u8).map(|i| ContentHash::from_data(&[i; 8])).collect();
        let at = |picked: Vec<&ContentHash>| picked.iter().map(|p| ids.iter().position(|id| id == *p).unwrap()).collect::<Vec<_>>();
        let small: Vec<(u64, u64, &ContentHash)> = ids.iter().enumerate().map(|(i, id)| (i as u64 * 64, 64, id)).collect();
        assert_eq!(at(baseline_samples(&small)), [0, 6, 12, 19]);
        assert_eq!(at(baseline_samples(&small[..1])), [0]);
        // the nearest one of at most BASELINE_SAMPLE_MAX bytes stands in for a large one at a place
        let mut large = small.clone();
        large[19].1 = BASELINE_SAMPLE_MAX + 1;
        large[0].1 = BASELINE_SAMPLE_MAX + 1;
        assert_eq!(at(baseline_samples(&large)), [1, 6, 12, 18]);
        // none small enough: the smallest
        let huge: Vec<(u64, u64, &ContentHash)> = ids.iter().enumerate().map(|(i, id)| (i as u64, BASELINE_SAMPLE_MAX + 20 - i as u64, id)).collect();
        assert_eq!(at(baseline_samples(&huge)), [19]);
        assert!(baseline_samples(&[]).is_empty());
    }
    // kiln-eml: validation reads the stage's own containers back and checks every content's hash there; of a baseline
    // container's contents that the baseline lists at the same place (the game's own, held by the witness) it reads a few,
    // not all (a client's containers hold 48 GiB).
    #[test]
    fn validation_reads_the_stages_own_containers_back_and_not_the_baselines() {
        use kfc::guid::ContentHash;
        let game = twenty_contents("reads", 0);
        let types = Rc::new(TypeRegistry::default());
        let dir = camino::Utf8Path::from_path(&game).unwrap();
        crate::load::create_backup(dir.join("g.kfc")).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        // a byte of a content of the game's own container that validation does not pick (never so in a real install: here
        // it shows that validation does not read that whole container back)
        change_second_content(&game, &base);
        let mut patch = crate::load::create_writer(dir, "g", &types, &base).unwrap();
        patch.write_content(&ContentHash::from_data(b"new content"), b"new content").unwrap();
        patch.writer.take().unwrap().finalize().unwrap();
        let index = validate_stage(&patch, &base).expect("the baseline's container is not read back whole");
        assert_eq!(index.contents().len(), 21);
        // the stage's own container is read back: a byte changed there is refused
        let own = patch.at().join("g_001.dat");
        let mut staged = fs::read(&own).unwrap();
        staged[0] ^= 0xff;
        fs::write(&own, &staged).unwrap();
        let error = validate_stage(&patch, &base).unwrap_err();
        assert_eq!(error.to_string(), "staged content hash mismatch");
        let text = format!("{:#}", crate::load::stage_refusal("g")(error.into()));
        assert!(!text.contains("move g.kfc.bak"), "the new container does not implicate the backup: {text}");
        drop(patch);
        fs::remove_dir_all(game).unwrap();
    }
    // kiln-eml: a working baseline whose index no longer describes the game's containers (a backup left from an earlier run,
    // made over other game files: seen in the field as "staged content hash mismatch") passes the backup's own checks
    // (version, seal) and the containers' lengths; validation reads a few of each baseline container's contents back and
    // refuses it before anything is published.
    #[test]
    fn validation_refuses_a_baseline_whose_containers_hold_other_bytes_at_its_places() {
        use kfc::guid::ContentHash;
        let game = twenty_contents("stale", 0);
        let types = Rc::new(TypeRegistry::default());
        let dir = camino::Utf8Path::from_path(&game).unwrap();
        crate::load::create_backup(dir.join("g.kfc")).unwrap();
        // the game's container moved on after the backup was made (another build: every content at another place, the
        // file longer, which the legacy check of a baseline container's length lets through)
        let dat = game.join("g_000.dat");
        let old = fs::read(&dat).unwrap();
        fs::write(&dat, [vec![0x5a; 4096], old].concat()).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        let mut patch = crate::load::create_writer(dir, "g", &types, &base).unwrap();
        patch.write_content(&ContentHash::from_data(b"new content"), b"new content").unwrap();
        patch.writer.take().unwrap().finalize().unwrap();
        let error = validate_stage(&patch, &base).expect_err("a baseline that no longer describes its containers");
        assert!(error.to_string().contains("staged content hash mismatch"), "{error}");
        drop(patch);
        fs::remove_dir_all(game).unwrap();
    }
    // kiln-eml: a content of one of the baseline's containers that the baseline index does not list at that place (a writer
    // that only appends containers never stages one) is read back and its hash checked, as the stage's own are.
    #[test]
    fn validation_reads_a_baseline_containers_content_the_baseline_does_not_list_there() {
        use kfc::guid::ContentHash;
        // two archives of one container with twenty contents of the same sizes: the game's, and another one whose index
        // stands in for a baseline that lists other contents there
        let game = twenty_contents("unlisted", 0);
        let other = twenty_contents("other", 100);
        let types = Rc::new(TypeRegistry::default());
        let dir = camino::Utf8Path::from_path(&game).unwrap();
        crate::load::create_backup(dir.join("g.kfc")).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        change_second_content(&game, &base);
        let mut patch = crate::load::create_writer(dir, "g", &types, &base).unwrap();
        patch.write_content(&ContentHash::from_data(b"new content"), b"new content").unwrap();
        patch.writer.take().unwrap().finalize().unwrap();
        // the game's baseline lists the changed content there and validation does not pick it: its range is checked only
        validate_stage(&patch, &base).expect("listed at the same place by the baseline");
        // a baseline that does not list it there: read back, and the changed byte is refused
        let unlisted = KFCFile::from_path(other.join("g.kfc"), false).unwrap();
        assert_eq!(unlisted.containers().iter().map(|c| (c.size, c.count)).collect::<Vec<_>>(),
            base.containers().iter().map(|c| (c.size, c.count)).collect::<Vec<_>>(), "the same container layout");
        let error = validate_stage(&patch, &unlisted).unwrap_err();
        assert!(error.to_string().contains("staged content hash mismatch"), "{error}");
        drop(patch);
        fs::remove_dir_all(game).unwrap();
        fs::remove_dir_all(other).unwrap();
    }
    #[test]
    fn real_kfc_is_readable_at_every_publication_boundary() {
        use kfc::{container::KFCReader, guid::ContentHash};
        for fail in 0..=3 {
            let game = std::env::temp_dir().join(format!("kiln-real-transaction-{}", uuid::Uuid::new_v4()));
            fs::create_dir(&game).unwrap();
            File::create(game.join("g.kfc")).unwrap();
            File::create(game.join("g.kfc_resources")).unwrap();
            let types = Rc::new(TypeRegistry::default());
            let mut vanilla = Writer::new(&game, "g", types.clone(), "fixture").unwrap();
            vanilla.write_content(&ContentHash::from_data(b"original"), b"original").unwrap();
            vanilla.finalize().unwrap();
            let header = fs::read(game.join("g.kfc")).unwrap();
            let resources = fs::read(game.join("g.kfc_resources")).unwrap();
            let dir = camino::Utf8Path::from_path(&game).unwrap();
            crate::load::create_backup(dir.join("g.kfc")).unwrap();
            let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
            let mut patch = crate::load::create_writer(dir, "g", &types, &base).unwrap();
            patch.write_content(&ContentHash::from_data(b"new content"), b"new content").unwrap();
            patch.writer.take().unwrap().finalize().unwrap();
            // The barrier must use the validated private snapshot, even if the public backup changes mid-run.
            fs::write(game.join("g.kfc.bak"), b"damaged after preparation").unwrap();
            assert!(patch.publish(|n| if n == fail { Err(io::Error::other("interrupted")) } else { Ok(()) }).is_err());
            let live = KFCFile::from_path(game.join("g.kfc"), false).unwrap();
            for (index, info) in live.containers().iter().enumerate() {
                assert_eq!(game.join(format!("g_{index:03}.dat")).metadata().unwrap().len(), info.size);
            }
            assert!(fs::read(game.join("g.kfc_resources")).unwrap().starts_with(&resources));
            let mut reader = KFCReader::new(&game, "g").unwrap().into_cursor().unwrap();
            assert_eq!(reader.read_content(&ContentHash::from_data(b"original")).unwrap().unwrap(), b"original");
            if fail < 3 { assert_eq!(fs::read(game.join("g.kfc")).unwrap(), header); }
            else { assert_eq!(reader.read_content(&ContentHash::from_data(b"new content")).unwrap().unwrap(), b"new content"); }
            drop(reader);
            let stage = patch.stage.clone();
            drop(patch.held.take()); // abrupt exit: the process's handles close, no PatchWriter::drop
            std::mem::forget(patch);
            crate::prune(&game, "g");
            assert!(crate::cleanup::tests::reclaimed(&stage), "restart reclaims staged bytes at publication boundary {fail}");
            assert!(crate::recovery_guidance(&game, "g").unwrap().is_empty());
            fs::remove_dir_all(game).unwrap();
        }
    }
    fn collision_patch() -> PatchWriter {
        use kfc::{container::KFCWriteOptions, guid::ContentHash};
        let game = std::env::temp_dir().join(format!("kiln-displace-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        File::create(game.join("g.kfc")).unwrap();
        File::create(game.join("g.kfc_resources")).unwrap();
        let types = Rc::new(TypeRegistry::default());
        let mut original = Writer::new_with_options(&game, "g", types.clone(), "fixture", KFCWriteOptions { max_container_size: 1, ..Default::default() }).unwrap();
        for blob in [b"vanilla one", b"vanilla two"] { original.write_content(&ContentHash::from_data(blob), blob).unwrap(); }
        original.finalize().unwrap();
        crate::load::create_backup(camino::Utf8Path::from_path(&game).unwrap().join("g.kfc")).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        let mut patch = crate::load::create_writer(camino::Utf8Path::from_path(&game).unwrap(), "g", &types, &base).unwrap();
        patch.write_content(&ContentHash::from_data(b"new content"), b"new content").unwrap();
        patch.writer.take().unwrap().finalize().unwrap();
        fs::write(game.join("g_002.dat"), b"foreign content").unwrap();
        fs::write(game.join("g_003.dat"), b"").unwrap();
        patch
    }
    #[test]
    fn staged_index_rejects_misrouted_content_buckets() {
        use kfc::guid::ContentHash;
        let game = std::env::temp_dir().join(format!("kiln-bucket-validation-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        File::create(game.join("g.kfc")).unwrap();
        File::create(game.join("g.kfc_resources")).unwrap();
        let mut writer = Writer::new(&game, "g", Rc::new(TypeRegistry::default()), "fixture").unwrap();
        for data in [b"one", b"two"] { writer.write_content(&ContentHash::from_data(data), data).unwrap(); }
        writer.finalize().unwrap();
        let mut bytes = fs::read(game.join("g.kfc")).unwrap();
        // Swap the two valid bucket spans: counts/ranges still pass the parser, lookup no longer matches the keys.
        let start = 64 + u32::from_le_bytes(bytes[64..68].try_into().unwrap()) as usize;
        assert_eq!(u32::from_le_bytes(bytes[68..72].try_into().unwrap()), 2);
        for i in 0..8 { bytes.swap(start + i, start + 8 + i); }
        fs::write(game.join("g.kfc"), bytes).unwrap();
        let rejected = read_index(&game.join("g.kfc")).is_err();
        fs::remove_dir_all(game).unwrap();
        assert!(rejected, "parsed content keys with invalid lookup buckets must not become a prepared index");
    }
    #[test]
    fn staged_index_rejects_out_of_range_resource_catalog_entries() {
        let game = std::env::temp_dir().join(format!("kiln-index-validation-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        File::create(game.join("g.kfc")).unwrap();
        File::create(game.join("g.kfc_resources")).unwrap();
        Writer::new(&game, "g", Rc::new(TypeRegistry::default()), "fixture").unwrap().finalize().unwrap();
        let mut bytes = fs::read(game.join("g.kfc")).unwrap();
        // resource_indices (header.rs:23-24): a single index 0, but there are NO resources.
        bytes[56..60].copy_from_slice(&0u32.to_le_bytes());
        bytes[60..64].copy_from_slice(&1u32.to_le_bytes());
        fs::write(game.join("g.kfc"), bytes).unwrap();
        let rejected = read_index(&game.join("g.kfc")).is_err();
        fs::remove_dir_all(game).unwrap();
        assert!(rejected, "a parsed but invalid resource catalog must not become a prepared index");
    }
    #[test]
    fn changed_bytes_between_read_validation_and_sealing_never_get_a_prepared_token() {
        use kfc::guid::ContentHash;
        let game = std::env::temp_dir().join(format!("kiln-seal-race-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&game).unwrap();
        File::create(game.join("g.kfc")).unwrap();
        File::create(game.join("g.kfc_resources")).unwrap();
        let types = Rc::new(TypeRegistry::default());
        Writer::new(&game, "g", types.clone(), "fixture").unwrap().finalize().unwrap();
        let dir = camino::Utf8Path::from_path(&game).unwrap();
        crate::load::create_backup(dir.join("g.kfc")).unwrap();
        let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
        let mut patch = crate::load::create_writer(dir, "g", &types, &base).unwrap();
        patch.write_content(&ContentHash::from_data(b"new bytes"), b"new bytes").unwrap();
        let live = fs::read(game.join("g.kfc")).unwrap();
        AFTER_STAGE_VALIDATED.with(|check| check.set(Some(|stage| {
            use std::io::Write;
            // A same-size in-place change after the complete reader passed.
            OpenOptions::new().write(true).open(stage.join("g_001.dat")).unwrap().write_all(b"bad bytes").unwrap();
        })));
        assert!(patch.prepare().is_err(), "unvalidated replacement bytes acquired a prepared token");
        assert_eq!(fs::read(game.join("g.kfc")).unwrap(), live);
        assert!(!crate::owns_output(&game, "g").unwrap());
        fs::remove_dir_all(game).unwrap();
    }
    fn move_folders(game: &Path) -> Vec<PathBuf> {
        fs::read_dir(game.join("kiln/eml/displaced")).unwrap().flatten().map(|e| e.path()).collect()
    }
    #[test]
    fn displacement_is_recoverable_at_every_move_and_archive_publication_boundary() {
        use kfc::{container::KFCReader, guid::ContentHash};
        for fail in 0..=6 {
            let patch = collision_patch();
            let (game, stage) = (patch.game.clone(), patch.stage.clone());
            sf_applied(&game, "g");
            let vanilla = fs::read(game.join("g.kfc.bak")).unwrap();
            assert!(patch.publish(|n| {
                assert!(sf_write_lock_busy(&game), "lock missing at displacement boundary {n}");
                let folders = move_folders(&game);
                assert_eq!(folders.len(), 1);
                let journal: serde_json::Value = serde_json::from_slice(&fs::read(folders[0].join("moves.json")).unwrap()).unwrap();
                assert_eq!(journal["vanillaContainers"], 2);
                assert_eq!(journal["files"]["g_002.dat"]["size"], 15);
                if n < 6 { assert_eq!(fs::read(game.join("g.kfc")).unwrap(), vanilla, "moves and data writes use the vanilla barrier"); }
                if n == fail { Err(io::Error::other("killed publication")) } else { Ok(()) }
            }).is_err());
            let folder = move_folders(&game).pop().unwrap();
            for (n, name, original) in [(1, "g_002.dat", b"foreign content".as_slice()), (2, "g_003.dat", b"".as_slice())] {
                let path = if fail >= n { folder.join(name) } else { game.join(name) };
                assert_eq!(fs::read(path).unwrap(), original, "original preserved at boundary {fail}");
            }
            let mut reader = KFCReader::new(&game, "g").unwrap().into_cursor().unwrap();
            for blob in [b"vanilla one", b"vanilla two"] { assert_eq!(reader.read_content(&ContentHash::from_data(blob)).unwrap().unwrap(), blob); }
            drop(reader);
            let mut patch = patch;
            drop(patch.held.take());
            std::mem::forget(patch);
            crate::prune(&game, "g");
            assert!(crate::cleanup::tests::reclaimed(&stage));
            // A following enabled start can finish from the baseline; saved originals are never consumed or pruned.
            let types = Rc::new(TypeRegistry::default());
            let base = Rc::new(KFCFile::from_path(game.join("g.kfc.bak"), false).unwrap());
            let mut next = crate::load::create_writer(camino::Utf8Path::from_path(&game).unwrap(), "g", &types, &base).unwrap();
            next.write_content(&ContentHash::from_data(b"next patch"), b"next patch").unwrap();
            next.finalize().unwrap();
            assert!(crate::owns_output(&game, "g").unwrap());
            for (name, original) in [("g_002.dat", b"foreign content".as_slice()), ("g_003.dat", b"".as_slice())] {
                let saved: Vec<_> = move_folders(&game).iter().map(|d| d.join(name)).filter(|p| p.exists()).map(|p| fs::read(p).unwrap()).collect();
                assert_eq!(saved, [original], "each foreign original is saved exactly once after restart, boundary {fail}");
            }
            assert!(crate::restore(camino::Utf8Path::from_path(&game).unwrap(), "g"));
            assert_eq!(fs::read(game.join("g.kfc")).unwrap(), vanilla);
            fs::remove_dir_all(game).unwrap();
        }
    }
    #[test]
    fn an_interrupted_move_never_overwrites_recovery_or_publishes_more_archives() {
        for stop in [0, 1] {
            let patch = collision_patch();
            let game = patch.game.clone();
            let resources = fs::read(game.join("g.kfc_resources")).unwrap();
            let name = if stop == 0 { "g_002.dat" } else { "g_003.dat" };
            let result = patch.publish(|n| {
                if n == stop { fs::write(move_folders(&game)[0].join(name), "existing recovery").unwrap(); }
                Ok(())
            });
            assert!(result.is_err(), "an existing recovery destination must stop publication");
            assert_eq!(fs::read(move_folders(&game)[0].join(name)).unwrap(), b"existing recovery");
            assert!(game.join(name).exists(), "failed move leaves source in place");
            assert_eq!(fs::read(game.join("g.kfc_resources")).unwrap(), resources, "no data archive was written after a failed move");
            assert_eq!(fs::read(game.join("g.kfc")).unwrap(), fs::read(game.join("g.kfc.bak")).unwrap());
            drop(patch);
            fs::remove_dir_all(game).unwrap();
        }
    }
    #[test]
    fn a_written_ahead_receipt_cannot_claim_identical_unmoved_foreign_bytes() {
        let patch = collision_patch();
        let game = patch.game.clone();
        for name in ["g.kfc", "g.kfc_resources", "g_002.dat", "g_003.dat"] { fs::copy(patch.stage.join(name), game.join(name)).unwrap(); }
        let files: Vec<_> = ["g.kfc", "g.kfc_resources", "g_002.dat", "g_003.dat"].iter().map(|n| patch.stage.join(n)).collect();
        let prepared = crate::ownership::prepare(&game, "g", &files).unwrap();
        drop(prepared); // killed after receipt, before the vanilla barrier or any move
        assert!(!crate::owns_output(&game, "g").unwrap(), "future digests cannot claim untouched foreign bytes");
        let original = fs::read(game.join("g_002.dat")).unwrap();
        let prepared = crate::ownership::prepare(&game, "g", &files).unwrap();
        drop(prepared);
        let receipt: serde_json::Value = serde_json::from_slice(&fs::read(game.join("kiln/eml/ownership/g.json")).unwrap()).unwrap();
        assert_eq!(receipt["unproven"].as_array().unwrap().len(), 2, "even identical empty padding still needs displacement");
        assert_eq!(fs::read(game.join("g_002.dat")).unwrap(), original);
        patch.publish(|_| Ok(())).unwrap();
        assert!(crate::owns_output(&game, "g").unwrap());
        let saved: Vec<_> = move_folders(&game).iter().map(|d| d.join("g_002.dat")).filter(|p| p.exists()).map(|p| fs::read(p).unwrap()).collect();
        assert_eq!(saved, [original]);
        drop(patch);
        fs::remove_dir_all(game).unwrap();
    }
    #[test]
    fn a_destination_referenced_by_the_vanilla_header_is_never_displaced() {
        let patch = collision_patch();
        let game = patch.game.clone();
        fs::copy(game.join("g_000.dat"), patch.stage.join("g_000.dat")).unwrap();
        let original = fs::read(game.join("g_000.dat")).unwrap();
        assert!(patch.publish(|_| panic!("must refuse before even the vanilla barrier")).is_err());
        assert_eq!(fs::read(game.join("g_000.dat")).unwrap(), original);
        assert!(!game.join("kiln/eml/displaced").exists());
        drop(patch);
        fs::remove_dir_all(game).unwrap();
    }
    // A game folder deep enough that its stage files pass MAX_PATH (Steam libraries in long folder names).
    #[cfg(windows)]
    #[test]
    fn a_long_game_folder_path_passes_the_link_checks() {
        let mut game = std::env::temp_dir().join(format!("kiln-long-{}", uuid::Uuid::new_v4()));
        while game.as_os_str().len() < 300 { game = game.join("a-rather-long-steam-library-folder-name"); }
        fs::create_dir_all(&game).unwrap();
        let file = game.join(".kiln-eml-stage-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0").join("enshrouded.kfc_resources");
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(&file, "staged").unwrap();
        regular(&file).unwrap();
        crate::ownership::tests::checked(&game, &file).unwrap();
        let saved = file.with_extension("saved");
        move_new(&file, &saved).unwrap();
        fs::write(&file, "another original").unwrap();
        assert!(move_new(&file, &saved).is_err(), "even a long recovery path must never be overwritten");
        assert_eq!(fs::read(&saved).unwrap(), b"staged");
        assert_eq!(fs::read(&file).unwrap(), b"another original");
        let mut top = game.as_path();
        while top.parent() != Some(&std::env::temp_dir()) { top = top.parent().unwrap(); }
        fs::remove_dir_all(top).unwrap();
    }
    #[cfg(unix)]
    #[test]
    fn atomic_copy_rejects_symlink_backup() {
        let d = std::env::temp_dir().join(format!("kiln-copy-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&d).unwrap();
        fs::write(d.join("src"), "original").unwrap();
        fs::write(d.join("victim"), "keep").unwrap();
        std::os::unix::fs::symlink(d.join("victim"), d.join("dst")).unwrap();
        assert!(atomic_copy(&d.join("src"), &d.join("dst")).is_err());
        assert_eq!(fs::read(d.join("victim")).unwrap(), b"keep");
        fs::remove_dir_all(d).unwrap();
    }
}
