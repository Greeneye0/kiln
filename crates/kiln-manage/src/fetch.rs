//! Fetching one pinned file into a folder: what every download of a file whose size and SHA-256 Kiln knows beforehand
//! shares ([`crate::vendor::download`] and `kiln_runtime_fetch::runtime_fetch`).
//!
//! - The file goes to `<name>.part`, never more than the pinned size, and is hashed as it arrives. It becomes `<name>`
//!   only when its size and SHA-256 are the pinned ones.
//! - Cancel stops between two writes and keeps the part; so does a lost connection. The next fetch goes on from it with
//!   a range request. When the answer to that is not the rest of the same file (a 200, a 416, another range, a body
//!   that does not verify), the part is deleted and the file is fetched again from its start, once.
//! - `Accept-Encoding: identity`: the bytes on the wire are the file's, so the size bound, the hash and a range all
//!   count the same bytes (the real transport would otherwise ask for gzip, and a range of a compressed answer is not
//!   the file's).
//!
//! Nothing here words a failure for the player: [`Stop`] says what happened, and the caller says it in its own terms.

use crate::net::{Client, Request, Response};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use sha2::Digest;
use std::io::{Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

/// The name a file has until it is whole and verified: `<name>.part` (`<sha256>.part` when that would be too long).
pub const PART_SUFFIX: &str = ".part";
/// The longest file name the common file systems take (bytes).
const MAX_NAME: usize = 255;

/// A file known before it is asked for.
pub struct PinnedFile<'a> {
    /// Its name in the folder: a plain file name.
    pub name: &'a str,
    /// What a progress message calls it.
    pub label: &'a str,
    pub url: &'a str,
    pub size: u64,
    /// Lower-case hex.
    pub sha256: &'a str,
    /// The hosts one redirect of the request may lead to (empty: none).
    pub redirects: &'a [&'a str],
}

impl PinnedFile<'_> {
    pub fn part(&self, folder: &Path) -> PathBuf {
        // a name may be as long as a file system takes: the suffix would make it too long, so its part has a short one
        let name = if self.name.len() + PART_SUFFIX.len() > MAX_NAME { self.sha256 } else { self.name };
        folder.join(format!("{name}{PART_SUFFIX}"))
    }
}

/// Where a file is in the whole of what one download fetches, for its progress.
#[derive(Clone, Copy)]
pub struct Meter {
    /// Bytes of the files before this one.
    pub done: u64,
    /// Bytes of every file this run fetches.
    pub total: u64,
}

/// Why a file was not fetched.
#[derive(Debug)]
pub enum Stop {
    /// The task was canceled. The part is kept.
    Canceled,
    /// Something that is no plain file sits at the part's name.
    NotPlain(PathBuf),
    /// The request was refused before or by the answer (the host policy, a redirect elsewhere).
    Refused(Error),
    /// The part could not be written: the disk, not the network. What arrived is kept.
    Disk(Error),
    /// The connection failed. What arrived is kept.
    Lost(Error),
    /// The server answered something else than the file.
    Status(u16),
    /// The answer is longer than the pinned size. Nothing is kept.
    TooLong,
    /// The answer ended before the pinned size, with this many bytes. Nothing is kept.
    Short(u64),
    /// Its size or SHA-256 is not the pinned one. Nothing is kept.
    Mismatch,
    /// Another failure, as it is.
    Other(Error),
}

impl From<Error> for Stop {
    fn from(e: Error) -> Stop {
        Stop::Other(e)
    }
}

/// The sink of one file: writes to the part file, hashes, reports, and stops when the task is canceled.
struct Sink<'p> {
    file: std::fs::File,
    hasher: sha2::Sha256,
    /// Bytes in the part file (what was there plus what arrived).
    have: u64,
    size: u64,
    meter: Meter,
    label: &'p str,
    progress: &'p mut dyn Progress,
    canceled: bool,
    last: Instant,
}

impl Write for Sink<'_> {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        if self.progress.canceled() {
            self.canceled = true;
            return Err(std::io::Error::other("canceled"));
        }
        self.file.write_all(buf)?;
        self.hasher.update(buf);
        self.have += buf.len() as u64;
        if self.last.elapsed() >= Duration::from_millis(100) {
            self.last = Instant::now();
            let at = self.meter.done + self.have.min(self.size);
            let fraction = if self.meter.total == 0 { None } else { Some((at as f64 / self.meter.total as f64) as f32) };
            let msg = format!("Downloading {}: {} of {}", self.label, crate::util::human_size(self.have), crate::util::human_size(self.size));
            self.progress.report(fraction, &msg);
        }
        Ok(buf.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.file.flush()
    }
}

/// What one request for a file gave.
enum Outcome {
    /// The file is whole in the part file and verified.
    Verified,
    /// Start again from byte 0 (a resume that did not continue the same file).
    Restart,
}

/// Fetches one file into `<folder>/<name>.part`, verifies it and renames it. Returns the bytes fetched.
pub fn fetch(folder: &Path, f: &PinnedFile, client: &Client, meter: Meter, progress: &mut dyn Progress) -> std::result::Result<u64, Stop> {
    let part = f.part(folder);
    let mut fetched = 0u64;
    for attempt in 0..2 {
        match std::fs::symlink_metadata(&part) {
            Ok(m) if !m.is_file() || crate::quick::import_is_link(&m) => return Err(Stop::NotPlain(part)),
            Ok(m) if attempt > 0 || m.len() >= f.size => remove_plain(&part)?,
            _ => {}
        }
        let (outcome, n) = fetch_once(&part, f, client, meter, progress)?;
        fetched += n;
        match outcome {
            Outcome::Verified => {
                crate::util::rename_replace_new(&part, &folder.join(f.name))?;
                return Ok(fetched);
            }
            Outcome::Restart => continue,
        }
    }
    let _ = std::fs::remove_file(&part);
    Err(Stop::Mismatch)
}

// The partial is persistent resume state in the download cache. Only append through
// a plain file handle with a single name, even if the path changed after inspection.
fn open_partial(part: &Path) -> std::result::Result<std::fs::File, Stop> {
    let mut options = std::fs::OpenOptions::new();
    options.read(true).append(true).create(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.custom_flags(windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(part).map_err(crate::util::io_at(part, "writing"))?;
    let m = file.metadata().map_err(crate::util::io_at(part, "checking"))?;
    if !m.is_file() || crate::quick::import_is_link(&m) || crate::util::link_count(&file, &m) != Some(1) {
        return Err(Stop::NotPlain(part.to_owned()));
    }
    Ok(file)
}

/// One request: from byte 0, or the rest of the part file with a range request. Hashes what is there first.
fn fetch_once(part: &Path, f: &PinnedFile, client: &Client, meter: Meter, progress: &mut dyn Progress) -> std::result::Result<(Outcome, u64), Stop> {
    let mut file = open_partial(part)?;
    let mut hasher = sha2::Sha256::new();
    let mut have = 0u64;
    {
        file.seek(std::io::SeekFrom::Start(0)).map_err(crate::util::io_at(part, "reading"))?;
        let mut buf = vec![0u8; 256 * 1024];
        loop {
            let n = file.read(&mut buf).map_err(crate::util::io_at(part, "reading"))?;
            if n == 0 {
                break;
            }
            if n as u64 > f.size - have { return Ok((Outcome::Restart, 0)); }
            hasher.update(&buf[..n]);
            have += n as u64;
            if crate::task::bytes(progress, "Checking download", have, n).is_err() { return Err(Stop::Canceled); }
        }
    }
    let start = have;
    let mut req = Request::get(f.url).header("Accept-Encoding", "identity").max_response(f.size - start).allow_redirect_to(f.redirects);
    if start > 0 {
        req = req.header("Range", &format!("bytes={start}-"));
    }
    let mut sink = Sink { file, hasher, have, size: f.size, meter, label: f.label, progress, canceled: false, last: Instant::now() - Duration::from_secs(1) };
    let answer = client.download(req, &mut sink);
    let fetched = sink.have - start;
    // a part file this request made and left empty (a refusal, an error answer) is not kept
    let drop_empty = |p: &Path| {
        if std::fs::symlink_metadata(p).is_ok_and(|m| m.is_file() && m.len() == 0) {
            let _ = std::fs::remove_file(p);
        }
    };
    if sink.canceled {
        let _ = sink.file.sync_all();
        return Err(Stop::Canceled);
    }
    let r: Response = match answer {
        Ok(r) => r,
        // more than the file's size: not the file (a resume answered with the whole file lands here too)
        Err(e) if crate::net::is_too_large(&e) => {
            drop(sink);
            remove_plain(part)?;
            return if start > 0 { Ok((Outcome::Restart, fetched)) } else { Err(Stop::TooLong) };
        }
        Err(e) => {
            // the part file could not be written (a full disk, a folder made read-only): the disk, not the network
            let stop = match e.code {
                ErrorCode::Refused => Stop::Refused(e),
                ErrorCode::Io => Stop::Disk(e),
                _ => {
                    let _ = sink.file.sync_all();
                    Stop::Lost(e)
                }
            };
            drop(sink);
            drop_empty(part);
            return Err(stop);
        }
    };
    match (r.status, start) {
        (200, 0) => {}
        (206, s) if s > 0 && content_range_is(&r, s, f.size) => {}
        // a resume the server did not continue (whole file, unsatisfiable, another range): from the start
        (200 | 206 | 416, s) if s > 0 => {
            drop(sink);
            remove_plain(part)?;
            return Ok((Outcome::Restart, fetched));
        }
        (status, _) => {
            drop(sink);
            drop_empty(part);
            return Err(Stop::Status(status));
        }
    }
    let Sink { file, hasher, have, .. } = sink;
    file.sync_all().map_err(crate::util::io_at(part, "flushing"))?;
    drop(file);
    let sha = crate::hash::hex(hasher.finalize().as_slice());
    if have == f.size && sha == f.sha256 {
        return Ok((Outcome::Verified, fetched));
    }
    remove_plain(part)?;
    if start > 0 {
        // the piece that was there and the rest that came are not one file: once more, whole
        return Ok((Outcome::Restart, fetched));
    }
    Err(if have < f.size { Stop::Short(have) } else { Stop::Mismatch })
}

pub fn remove_plain(p: &Path) -> Result<()> {
    std::fs::remove_file(p).map_err(crate::util::io_at(p, "removing"))
}

/// `Content-Range: bytes <start>-<size-1>/<size>`
fn content_range_is(r: &Response, start: u64, size: u64) -> bool {
    r.header("content-range").is_some_and(|v| v.trim() == format!("bytes {start}-{}/{size}", size - 1))
}

/// What an HTTP status that is not the file means, as the end of a sentence about the server.
pub fn status_means(status: u16) -> String {
    match status {
        404 | 410 => "the file is not where this build of Kiln expects it".to_string(),
        403 | 429 => "it refused or limited the request; try again later".to_string(),
        s if (500..600).contains(&s) => "it had a problem; try again later".to_string(),
        s => format!("it answered {s}"),
    }
}

// ---------------------------------------------------------------- the disk

thread_local! {
    static FREE: std::cell::Cell<Option<Option<u64>>> = const { std::cell::Cell::new(None) };
}

/// Runs `f` with the disk's free space answered as `free` (None: not known), for tests of the disk check.
#[doc(hidden)]
pub fn with_free_space_for_tests<R>(free: Option<u64>, f: impl FnOnce() -> R) -> R {
    struct Reset(Option<Option<u64>>);
    impl Drop for Reset {
        fn drop(&mut self) {
            FREE.with(|c| c.set(self.0));
        }
    }
    let _reset = Reset(FREE.with(|c| c.replace(Some(free))));
    f()
}

#[cfg(feature = "zip")]
pub(crate) fn same_volume(dirs: &crate::paths::DataDirs, a: &Path, b: &Path) -> bool {
    use crate::data_folder::{RealFacts, SystemFacts};
    existing_folder(a).zip(existing_folder(b)).is_some_and(|(a, b)| RealFacts { dirs }.same_volume(a, b) == Some(true))
}

fn existing_folder(folder: &Path) -> Option<&Path> {
    folder.ancestors().map(|p| if p.as_os_str().is_empty() { Path::new(".") } else { p }).find(|p| p.is_dir())
}

pub(crate) fn space(folder: &Path) -> Option<crate::data_folder::Space> {
    match FREE.with(|c| c.get()) {
        Some(free) => free.map(|free| crate::data_folder::Space { free, unit: 4096 }),
        None => existing_folder(folder).and_then(crate::data_folder::space_at),
    }
}

/// Whether the disk `folder` is (or will be) on has room for `bytes` in `files` files, with the data folder's margin on
/// top ([`crate::data_folder::needed_bytes`]: 256 MiB and 5 %), so a download never fills it. `Err((free, needed))` when
/// it does not. A disk whose free space is not known has room.
pub fn room(folder: &Path, bytes: u64, files: u64) -> std::result::Result<(), (u64, u64)> {
    if bytes == 0 {
        return Ok(());
    }
    let Some(s) = space(folder) else { return Ok(()) };
    let need = crate::data_folder::needed_bytes(bytes, files, s.unit);
    if s.free < need { Err((s.free, need)) } else { Ok(()) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resuming_never_appends_to_an_unrelated_file() {
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "km-resume").unwrap();
        let data = temp.path().join("data");
        let part = temp.path().join("mod.zip.part");
        std::fs::write(&data, "precious").unwrap();
        std::fs::hard_link(&data, &part).unwrap();
        assert!(matches!(open_partial(&part), Err(Stop::NotPlain(_))));
        std::fs::remove_file(&part).unwrap();
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&data, &part).unwrap();
            assert!(open_partial(&part).is_err());
            std::fs::remove_file(&part).unwrap();
        }
        open_partial(&part).unwrap().write_all(b"resume").unwrap();
        assert_eq!(std::fs::read(&data).unwrap(), b"precious");
        assert_eq!(std::fs::read(part).unwrap(), b"resume");
    }

    #[test]
    fn the_part_of_a_file_with_the_longest_name_has_a_name_too() {
        let sha = "ab".repeat(32);
        let part = |name: &str| {
            let f = PinnedFile { name, label: name, url: "", size: 1, sha256: &sha, redirects: &[] };
            f.part(Path::new("x")).file_name().unwrap().to_str().unwrap().to_string()
        };
        assert_eq!(part("mod.zip"), "mod.zip.part");
        let just = format!("{}.zip", "a".repeat(246));
        assert_eq!(part(&just), format!("{just}.part"));
        assert_eq!(part(&format!("{}.zip", "a".repeat(251))), format!("{sha}.part"));
    }
}
