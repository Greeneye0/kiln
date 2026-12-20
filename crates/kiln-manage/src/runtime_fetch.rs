//! Downloading the runtime a launcher is paired with (feature `runtime-fetch`: direct launcher builds only). The
//! launcher's pin ([`crate::runtime_pack::RuntimePin`]) says which runtime, where it is and what its bytes are; nothing
//! here asks a server what the newest one is.
//!
//! [`fetch`] does all of it, for one launcher at a time per data folder:
//! 1. the pack, from Kiln's downloads, then from the release on GitHub, through [`crate::net::Client`] with [`policy`]
//!    and [`crate::fetch`] (the pinned size and SHA-256, resume, cancel);
//! 2. the bundle's zip made again from it ([`crate::runtime_pack::rebuild_zip`]), which must be the published zip;
//! 3. when the pack is not there, not right, or does not give the zip on this machine: the zip itself, the same way;
//! 4. the zip moved into `<data>/runtime/` under its bundle name, in one rename, and noted as Kiln's own download.
//!
//! Until 4 nothing in `<data>/runtime/` changes, so a canceled, failed or cut-off download leaves every bundle as it
//! was. The unfinished files are in `<data>/runtime/.download/`, never in a game folder.
//!
//! [`status`] answers whether the paired runtime is there (cheap: a hash is remembered while the file is unchanged);
//! [`ready`] reads every byte again and is asked before an install. A bundle that only has the version's name, or only
//! its SemVer precedence, is not the paired one.
//!
//! [`clean`] removes earlier downloads of Kiln's own that nothing uses. What it may remove is written down when it is
//! downloaded (`fetched.json`: the file's name and SHA-256); a zip the player imported or an earlier launcher brought is
//! not in it and stays.

use crate::bundle::{self, RuntimeBundle, RuntimeManifest};
use crate::fetch::{self, Meter, PinnedFile, Stop};
use crate::net::{Client, Policy, Response, Transport, WireRequest};
use crate::paths::DataDirs;
use crate::runtime_pack::{self, PinnedArtifact, RuntimePin};
use crate::task::{Progress, Share};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{mpsc, Arc};

const HOSTS: [(&str, &[&str]); 2] = [("frostdev.io", &[]), ("github.com", &crate::updates::github::ASSET_HOSTS)];
/// Unfinished downloads, below `<data>/runtime/`.
const WORK: &str = ".download";
/// Files a download took the place of that were not Kiln's own, below `<data>/runtime/`.
const ASIDE: &str = "replaced";
const LEDGER: &str = "fetched.json";
/// How much of the whole the download is, for the progress bar; making the zip is the rest.
const DOWNLOADING: f32 = 0.85;
/// How often a waiting download looks whether the other one ended.
const WAIT_LOOK: std::time::Duration = std::time::Duration::from_millis(250);

/// Every host a runtime download may reach, none with a credential.
pub fn policy() -> Policy {
    let mut p = Policy::new("Kiln's runtime downloads");
    for (host, redirects) in HOSTS {
        p = p.plain_host(host);
        for r in redirects {
            p = p.plain_host(r);
        }
    }
    p
}

/// `kiln/<version>`: the tool and its version, nothing about the player or the PC.
pub fn user_agent() -> String {
    format!("kiln/{}", crate::VERSION)
}

/// How the paired runtime is in `<data>/runtime/`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum PairState {
    /// Exactly the pinned zip.
    Ready,
    /// A file with its name that is not it: damaged, or another build's.
    Different,
    Missing,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PairStatus {
    pub state: PairState,
    /// The bundle's whole version.
    pub version: String,
    /// Kiln downloaded the file that is there (else the player imported it, or an earlier launcher brought it).
    pub downloaded: bool,
    /// What the download is, in bytes.
    pub size: u64,
    /// How much of it arrived already (a download that was canceled or cut off).
    pub arrived: u64,
    /// The zip to get by hand where this computer has no internet: its name, size and address.
    pub zip_name: String,
    pub zip_size: u64,
    pub zip_url: String,
}

/// What the download was made from.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Source {
    /// It was there already.
    Kept,
    Pack,
    Zip,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Fetched {
    /// The checked file itself, not whatever else in the folder says it is that version.
    pub bundle: RuntimeBundle,
    /// What the check found in it: an install goes by it ([`bundle::verify_checked`]).
    pub manifest: RuntimeManifest,
    pub source: Source,
    /// Bytes fetched in this run.
    pub fetched: u64,
}

/// `<data>/runtime/fetched.json`: the bundles Kiln downloaded itself.
#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Ledger {
    format: u32,
    files: Vec<Entry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    version: String,
    sha256: String,
    size: u64,
    /// When, RFC 3339.
    fetched: String,
    /// The file's own time, in nanoseconds since 1970. An import writes the file anew, also with the same bytes and also
    /// by another launcher: with another time it is no longer this download.
    modified: u64,
}

impl Entry {
    fn is_at(&self, zip: &Path) -> bool {
        file_len(zip) == Some(self.size) && modified(zip) == Some(self.modified)
    }
}

impl Ledger {
    /// An unreadable one knows nothing, so nothing is ever removed because of it.
    fn read(dirs: &DataDirs) -> Ledger {
        crate::util::read_json::<Ledger>(&dirs.runtime().join(LEDGER)).ok().flatten().filter(|l| l.format == 1).unwrap_or(Ledger { format: 1, files: Vec::new() })
    }

    /// The notes of a newer launcher, in a format this one does not know, stay as they are: what this one downloads is
    /// then not noted, so it is never removed.
    fn write(&self, dirs: &DataDirs) -> Result<()> {
        let path = dirs.runtime().join(LEDGER);
        if crate::util::read_json::<serde_json::Value>(&path).ok().flatten().is_some_and(|v| v["format"].as_u64().is_some_and(|f| f > 1)) {
            return Ok(());
        }
        crate::util::write_json_atomic(&path, self)
    }

    /// The notes are read and written by one at a time: a download that ends, [`clean`] and [`import_by_hand`].
    fn lock(dirs: &DataDirs) -> Result<Lock> {
        let (path, f) = lock_file(dirs, "notes.lock")?;
        f.lock().map_err(crate::util::io_at(&path, "locking"))?;
        Ok(Lock(f))
    }

    fn has(&self, version: &str, sha256: &str) -> bool {
        self.files.iter().any(|e| e.version == version && e.sha256 == sha256)
    }

    /// Nobody wrote `zip` since Kiln downloaded it as `version`. Its bytes are not read: a disk can have damaged them.
    fn wrote(&self, version: &str, zip: &Path) -> bool {
        self.files.iter().any(|e| e.version == version && e.is_at(zip))
    }
}

/// Where the paired runtime's zip is (or will be).
pub fn place(dirs: &DataDirs, pin: &RuntimePin) -> PathBuf {
    dirs.runtime().join(bundle::file_name(&pin.version))
}

fn modified(p: &Path) -> Option<u64> {
    let t = std::fs::symlink_metadata(p).ok()?.modified().ok()?;
    t.duration_since(std::time::UNIX_EPOCH).ok()?.as_nanos().try_into().ok()
}

fn file_len(p: &Path) -> Option<u64> {
    std::fs::symlink_metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len())
}

fn state(dirs: &DataDirs, pin: &RuntimePin) -> PairState {
    let zip = place(dirs, pin);
    match std::fs::symlink_metadata(&zip) {
        Err(_) => PairState::Missing,
        Ok(m) if m.is_file() && m.len() == pin.zip.size && crate::filecache::sha256(&zip).is_ok_and(|s| s == pin.zip.sha256) => PairState::Ready,
        Ok(_) => PairState::Different,
    }
}

/// Whether the paired runtime is there, for a page that asks again and again: the zip is hashed once and then only
/// when it changed. [`ready`] is what an install asks.
pub fn status(dirs: &DataDirs, pin: &RuntimePin) -> PairStatus {
    let state = state(dirs, pin);
    let work = work_folder(dirs, pin);
    let arrived = file_len(&work.join(&pin.pack.name)).or_else(|| file_len(&artifact(&pin.pack, "").part(&work))).unwrap_or(0).min(pin.pack.size);
    PairStatus {
        state,
        version: pin.version.clone(),
        downloaded: state == PairState::Ready && Ledger::read(dirs).has(&pin.version, &pin.zip.sha256),
        size: pin.pack.size,
        arrived: if state == PairState::Ready { 0 } else { arrived },
        zip_name: pin.zip.name.clone(),
        zip_size: pin.zip.size,
        zip_url: pin.zip.urls.first().cloned().unwrap_or_default(),
    }
}

/// The paired runtime's zip, every byte of it checked now ([`runtime_pack::check_zip`]), and the manifest in it.
/// `NotFound`: it is not there; `HashMismatch`: what is there is not it.
pub fn ready(dirs: &DataDirs, pin: &RuntimePin) -> Result<(RuntimeBundle, RuntimeManifest)> {
    let zip = place(dirs, pin);
    if std::fs::symlink_metadata(&zip).is_err() {
        return Err(Error::not_found(format!("Kiln {} is not downloaded yet.", pin.kiln())));
    }
    let manifest = runtime_pack::check_zip(&zip, pin)?;
    Ok((pin.bundle(&zip), manifest))
}

/// One folder per pack, so a half-arrived pack of another release or test build is never taken for this one's.
fn work_folder(dirs: &DataDirs, pin: &RuntimePin) -> PathBuf {
    dirs.runtime().join(WORK).join(&pin.pack.sha256[..16])
}

fn artifact<'a>(a: &'a PinnedArtifact, label: &'a str) -> PinnedFile<'a> {
    PinnedFile { name: &a.name, label, url: "", size: a.size, sha256: &a.sha256, redirects: &[] }
}

/// How long a request of [`Cancelable`] waits for its thread before it looks whether the player canceled.
const CANCEL_LOOK: std::time::Duration = std::time::Duration::from_millis(200);

/// A transport whose downloads end when the player cancels, also while the connection gives nothing: reaching the host,
/// its answer and every read may each take a minute before they are given up ([`crate::net::UreqTransport`]), and the
/// sink, which is what knows of a cancel ([`crate::fetch`]), is only written to when bytes arrive. The request runs on
/// a thread of its own, and while that is silent the sink gets empty writes. The thread writes nothing itself: after a
/// cancel its connection ends with its next read.
pub struct Cancelable(Arc<dyn Transport>);

enum Piece {
    Bytes(Vec<u8>),
    End(Result<Response>),
}

struct Pipe(mpsc::SyncSender<Piece>);

impl Write for Pipe {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        self.0.send(Piece::Bytes(buf.to_vec())).map_err(|_| std::io::Error::other("the download was given up"))?;
        Ok(buf.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

impl Cancelable {
    pub fn new(inner: Arc<dyn Transport>) -> Cancelable {
        Cancelable(inner)
    }
}

impl Transport for Cancelable {
    fn exchange(&self, req: WireRequest) -> Result<Response> {
        self.0.exchange(req)
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> Result<Response> {
        let (inner, url) = (self.0.clone(), req.url.clone());
        // few pieces wait: a slow disk holds the connection back, not the memory
        let (send, pieces) = mpsc::sync_channel(8);
        std::thread::Builder::new().name("kiln-download".into()).spawn(move || {
            let end = inner.download(req, &mut Pipe(send.clone()));
            let _ = send.send(Piece::End(end));
        }).map_err(|_| crate::net::network_error(&url))?;
        let kept = |r: std::io::Result<()>| r.map_err(|_| Error::new(ErrorCode::Io, format!("The download from {} could not be kept.", url.redacted())));
        loop {
            match pieces.recv_timeout(CANCEL_LOOK) {
                Ok(Piece::Bytes(b)) => kept(sink.write_all(&b))?,
                Ok(Piece::End(r)) => return r,
                Err(mpsc::RecvTimeoutError::Timeout) => kept(sink.write(&[]).map(drop))?,
                Err(mpsc::RecvTimeoutError::Disconnected) => return Err(crate::net::network_error(&url)),
            }
        }
    }
}

struct Lock(std::fs::File);

impl Drop for Lock {
    fn drop(&mut self) {
        let _ = self.0.unlock();
    }
}

/// A folder of Kiln's own below `<data>/runtime/`: made when missing (the owner's alone on Unix), never a link.
fn own_folder(p: &Path) -> Result<()> {
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut b = std::fs::DirBuilder::new();
    #[cfg(unix)]
    std::os::unix::fs::DirBuilderExt::mode(&mut b, 0o700);
    match b.create(p) {
        Err(e) if e.kind() != std::io::ErrorKind::AlreadyExists => return Err(unwritable(p, e.into())),
        _ => {}
    }
    let m = std::fs::symlink_metadata(p).map_err(|e| unwritable(p, e.into()))?;
    if !m.is_dir() || m.file_type().is_symlink() || crate::hash::is_reparse_point(&m) {
        return Err(said(Error::new(ErrorCode::Refused, format!("{} is not a plain folder. Remove it, then try again.", p.display())),
            "inTheWay", serde_json::json!({ "path": p })));
    }
    Ok(())
}

/// `e` with what it says in parts ([`bundle::SAID`]), besides what its detail has.
fn said(mut e: Error, why: &str, mut with: serde_json::Value) -> Error {
    with["why"] = why.into();
    let mut detail = e.detail.take().unwrap_or_else(|| serde_json::json!({}));
    detail[bundle::SAID] = with;
    e.with_detail(detail)
}

fn lock_file(dirs: &DataDirs, name: &str) -> Result<(PathBuf, std::fs::File)> {
    let runtime = dirs.runtime();
    std::fs::create_dir_all(&runtime).map_err(|e| unwritable(&runtime, e.into()))?;
    let root = runtime.join(WORK);
    own_folder(&root)?;
    let path = root.join(name);
    let f = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(&path).map_err(|e| unwritable(&root, e.into()))?;
    Ok((path, f))
}

/// `folder` cannot be written: where, and what the player can do about it. The system's own words are for a report.
fn unwritable(folder: &Path, e: Error) -> Error {
    let plain = Error::new(e.code, format!(
        "Kiln could not write its download into {}. Check the disk has room, the folder can be written to and no antivirus blocks it, then try again. Nothing was installed.",
        folder.display())).with_detail(serde_json::json!({ "system": e.message }));
    said(plain, "unwritable", serde_json::json!({ "folder": folder }))
}

/// What went wrong with Kiln's own files in `folder`, not with the connection.
fn on_disk(folder: &Path, e: Error) -> Error {
    if e.code != ErrorCode::NotFound {
        return unwritable(folder, e);
    }
    let plain = Error::new(e.code, format!(
        "A file Kiln downloaded is gone from {}. An antivirus may have removed it: allow that folder in it, then try again. Nothing was installed.",
        folder.display())).with_detail(serde_json::json!({ "system": e.message }));
    said(plain, "gone", serde_json::json!({ "folder": folder }))
}

/// Holds the downloads of this data folder, or says that another launcher does.
fn lock(dirs: &DataDirs) -> Result<Lock> {
    let (_, f) = lock_file(dirs, "lock")?;
    match f.try_lock() {
        Ok(()) => Ok(Lock(f)),
        Err(std::fs::TryLockError::WouldBlock) => Err(Error::new(ErrorCode::Busy, "Kiln is already downloading its runtime. Wait for it to finish.")),
        Err(std::fs::TryLockError::Error(e)) => Err(unwritable(&dirs.runtime().join(WORK), e.into())),
    }
}

fn canceled() -> Error {
    Error::new(ErrorCode::Canceled, "The download was canceled. What arrived is kept, so the next download goes on from there.")
}

/// What asking every address for one file gave, when nothing stops the whole download.
enum Got {
    /// It is in the work folder, verified; the bytes fetched for it.
    File(u64),
    /// No address has it as pinned; why, for the player.
    No(Error),
}

/// Fetches one file, asking its addresses in order. A part that arrived from one goes on from the next: the pin, not
/// the server, says what the file is.
fn from_any(work: &Path, a: &PinnedArtifact, pin: &RuntimePin, client: &Client, progress: &mut dyn Progress) -> Result<Got> {
    let dest = work.join(&a.name);
    if file_len(&dest) == Some(a.size) && crate::util::sha256(&dest).map_err(|e| on_disk(work, e))? == a.sha256 {
        return Ok(Got::File(0));
    }
    let label = format!("Kiln {}", pin.kiln());
    let (mut lost, mut no) = (false, None);
    let arrived = || file_len(&f_part(work, a)).unwrap_or(0);
    // what a connection brought before it broke: the next address goes on after it
    let mut fetched = 0u64;
    for url in &a.urls {
        // a connection that hung is given up after a while, and the player may have canceled meanwhile
        if progress.canceled() {
            return Err(canceled());
        }
        let host = crate::net::policy::parse_url(url)?.host;
        let redirects = HOSTS.iter().find(|(h, _)| *h == host).map(|(_, r)| *r).unwrap_or(&[]);
        let f = PinnedFile { url, redirects, ..artifact(a, &label) };
        let before = arrived();
        let why = match fetch::fetch(work, &f, client, Meter { done: 0, total: a.size }, progress) {
            Ok(n) => return Ok(Got::File(fetched + n)),
            Err(Stop::Canceled) => return Err(canceled()),
            Err(Stop::NotPlain(p)) => return Err(said(Error::new(ErrorCode::Refused, format!("{} is not a plain file. Remove it, then try again.", p.display())),
                "inTheWay", serde_json::json!({ "path": p }))),
            Err(Stop::Disk(e) | Stop::Other(e)) => return Err(on_disk(work, e)),
            Err(Stop::Lost(_)) => {
                fetched += arrived().saturating_sub(before);
                lost = true;
                continue;
            }
            Err(Stop::Refused(e)) => e.message.trim_end_matches('.').to_string(),
            Err(Stop::Status(s)) => format!("{host} answered {s}: {}", fetch::status_means(s)),
            Err(Stop::Short(_)) => format!("the download from {host} ended early"),
            Err(Stop::TooLong | Stop::Mismatch) => format!("what {host} sent is not the file this launcher was made with"),
        };
        no.get_or_insert(why);
    }
    if progress.canceled() {
        return Err(canceled());
    }
    // a connection that broke off in the middle: the rest of this file is less than another whole one
    let arrived = arrived() > 0;
    match (lost, no) {
        (true, None) => Err(stopped(pin, arrived)),
        (true, Some(_)) if arrived => Err(stopped(pin, arrived)),
        (_, Some(why)) => Ok(Got::No(said(Error::new(ErrorCode::Network, format!(
            "Kiln {} could not be downloaded: {why}. Nothing was installed. Try again later, or get {} yourself and import it on the Runtime page.", pin.kiln(), pin.zip.name)),
            "unavailable", serde_json::json!({ "kiln": pin.kiln(), "file": pin.zip.name })))),
        (false, None) => Err(Error::invalid("the runtime pin has no address")),
    }
}

fn f_part(work: &Path, a: &PinnedArtifact) -> PathBuf {
    artifact(a, "").part(work)
}

fn stopped(pin: &RuntimePin, arrived: bool) -> Error {
    let plain = Error::new(ErrorCode::Network, if arrived {
        format!("The download of Kiln {} stopped: the connection was lost. What arrived is kept: Try again goes on from there.", pin.kiln())
    } else {
        format!("Kiln {} could not be downloaded: no connection to frostdev.io or GitHub. Nothing was installed. Try again when this computer is online. \
                 If an antivirus or a firewall blocks it, the Runtime page has the file to get by hand.", pin.kiln())
    });
    said(plain, if arrived { "stopped" } else { "offline" }, serde_json::json!({ "kiln": pin.kiln() }))
}

/// Gets the paired runtime into `<data>/runtime/` (see the module). Already there: nothing is fetched. `progress` can
/// cancel it; what arrived is kept for the next time. The caller asked the player first.
pub fn fetch(dirs: &DataDirs, pin: &RuntimePin, client: &Client, progress: &mut dyn Progress) -> Result<Fetched> {
    pin.check()?;
    let _lock = lock(dirs)?;
    fetch_locked(dirs, pin, client, progress)
}

/// [`fetch`] that waits where another download of this data folder is running, instead of `Busy`: two requests share one
/// download, and the second finds the runtime there, or does what is left when the first one ended without it.
/// `progress` can cancel the wait.
pub fn fetch_after_others(dirs: &DataDirs, pin: &RuntimePin, client: &Client, progress: &mut dyn Progress) -> Result<Fetched> {
    pin.check()?;
    let _lock = loop {
        match lock(dirs) {
            Err(e) if e.code == ErrorCode::Busy => {
                if progress.canceled() {
                    return Err(Error::new(ErrorCode::Canceled, "The wait for the running download was canceled."));
                }
                progress.report(None, &format!("waiting for the download of Kiln {} that is already running", pin.kiln()));
                std::thread::sleep(WAIT_LOOK);
            }
            l => break l?,
        }
    };
    fetch_locked(dirs, pin, client, progress)
}

fn fetch_locked(dirs: &DataDirs, pin: &RuntimePin, client: &Client, progress: &mut dyn Progress) -> Result<Fetched> {
    if let Ok((bundle, manifest)) = ready(dirs, pin) {
        // what a launcher that was closed right after it moved the zip left behind
        remove_work(dirs);
        return Ok(Fetched { bundle, manifest, source: Source::Kept, fetched: 0 });
    }
    let work = work_folder(dirs, pin);
    own_folder(&work)?;
    // the rest of the pack, and the zip beside it; the zip again where the fallback downloads it is the same room
    let there = file_len(&work.join(&pin.pack.name)).or_else(|| file_len(&f_part(&work, &pin.pack))).unwrap_or(0);
    fetch::room(&work, pin.pack.size.saturating_sub(there) + pin.zip.size, 2).map_err(|(free, need)| said(Error::new(ErrorCode::Refused, format!(
        "The disk with Kiln's data folder has {} free. Downloading Kiln {} needs {} there, with room to spare so the disk does not fill up. Free some space, then try again. Nothing was downloaded.",
        crate::util::human_size(free), pin.kiln(), crate::util::human_size(need))),
        "full", serde_json::json!({ "kiln": pin.kiln(), "free": free, "need": need })))?;

    let zip = work.join(&pin.zip.name);
    let mut fetched = 0u64;
    let mut source = Source::Pack;
    let got = from_any(&work, &pin.pack, pin, client, &mut Share::new(progress, 0.0, DOWNLOADING))?;
    let made = match got {
        Got::No(_) => None,
        Got::File(n) => {
            fetched += n;
            let made = crate::util::with_suffix(&zip, ".made");
            // one a closed launcher left, or a link: never written through
            if std::fs::symlink_metadata(&made).is_ok() {
                fetch::remove_plain(&made).map_err(|e| on_disk(&work, e))?;
            }
            match runtime_pack::rebuild_zip(&work.join(&pin.pack.name), pin, &made, &mut Share::new(progress, DOWNLOADING, 1.0)) {
                Ok(manifest) => {
                    crate::util::rename_replace_new(&made, &zip).map_err(|e| on_disk(&work, e))?;
                    Some(manifest)
                }
                // the verified pack stays, so the next try does not download it again
                Err(e) if matches!(e.code, ErrorCode::Canceled) => return Err(canceled()),
                Err(e) if matches!(e.code, ErrorCode::Io | ErrorCode::Permission | ErrorCode::NotFound) => return Err(on_disk(&work, e)),
                // this machine does not make the published zip from it: the zip itself
                Err(_) => {
                    let _ = std::fs::remove_file(work.join(&pin.pack.name));
                    None
                }
            }
        }
    };
    let manifest = match made {
        Some(manifest) => manifest,
        None => {
            source = Source::Zip;
            match from_any(&work, &pin.zip, pin, client, progress)? {
                Got::File(n) => fetched += n,
                Got::No(e) => return Err(e),
            }
            runtime_pack::check_zip(&zip, pin).map_err(|e| on_disk(&work, e))?
        }
    };
    if progress.canceled() {
        return Err(canceled());
    }
    let bundle = import(dirs, pin, &zip)?;
    // whole now: every unfinished download goes, this one's and those of launchers before (the lock is held, so no
    // other download is running)
    remove_work(dirs);
    progress.report(Some(1.0), &format!("Kiln {} is downloaded and checked", pin.kiln()));
    Ok(Fetched { bundle, manifest, source, fetched })
}

/// Moves the checked zip to its place in one rename. What has its name there already is not it (another build's bundle,
/// or a damaged one): an earlier download of Kiln's own is replaced, and anything else is the player's and is set aside.
fn import(dirs: &DataDirs, pin: &RuntimePin, zip: &Path) -> Result<RuntimeBundle> {
    let dest = place(dirs, pin);
    let notes = Ledger::lock(dirs)?;
    let mut ledger = Ledger::read(dirs);
    let mut set_aside = None;
    if std::fs::symlink_metadata(&dest).is_ok() && !ledger.wrote(&pin.version, &dest) {
        let aside = dirs.runtime().join(ASIDE);
        own_folder(&aside)?;
        let stem = format!("{}-{}", bundle::file_name(&pin.version).trim_end_matches(".zip"), crate::util::ts_compact(crate::util::now_unix()));
        let free = (1..).map(|n| aside.join(if n == 1 { format!("{stem}.zip") } else { format!("{stem}-{n}.zip") }))
            .find(|p| std::fs::symlink_metadata(p).is_err()).expect("a free name");
        crate::util::rename_replace_new(&dest, &free).map_err(|e| on_disk(&dirs.runtime(), e))?;
        set_aside = Some(free);
    }
    if let Err(e) = crate::util::rename_replace_new(zip, &dest) {
        if let Some(free) = set_aside {
            let _ = std::fs::rename(free, &dest);
        }
        return Err(on_disk(&dirs.runtime(), e));
    }
    ledger.files.retain(|e| e.version != pin.version);
    if let Some(modified) = modified(&dest) {
        ledger.files.push(Entry { version: pin.version.clone(), sha256: pin.zip.sha256.clone(), size: pin.zip.size, fetched: crate::util::now_rfc3339(), modified });
    }
    // without the note the runtime works all the same and is never cleaned up
    let _ = ledger.write(dirs);
    drop(notes);
    // an antivirus can take it the moment it has its name
    match file_len(&dest) {
        Some(_) => Ok(pin.bundle(&dest)),
        None => Err(on_disk(&dirs.runtime(), Error::not_found(format!("{} is gone", dest.display())))),
    }
}

/// [`bundle::import`] of a zip the player has, for a launcher with a paired runtime: a zip that says it is that version
/// must be that runtime, byte for byte. Any other version is the player's choice, as before. What they import is theirs:
/// [`clean`] never removes it, also when Kiln had downloaded the very same file before.
pub fn import_by_hand(dirs: &DataDirs, pin: &RuntimePin, zip: &Path) -> Result<RuntimeBundle> {
    let Ok(m) = bundle::read(zip) else { return bundle::import(dirs, zip) };
    if m.version == pin.version && runtime_pack::check_zip(zip, pin).is_err() {
        let name = zip.file_name().unwrap_or_default().to_string_lossy();
        return Err(said(Error::new(ErrorCode::HashMismatch, format!(
            "{name} says it is Kiln {}, but it is not the file that belongs to this launcher: the download may be damaged or cut short. Get {} again from {}.",
            pin.kiln(), pin.zip.name, pin.zip.urls[0])),
            "wrongFile", serde_json::json!({ "name": name, "kiln": pin.kiln(), "file": pin.zip.name, "url": pin.zip.urls[0] })));
    }
    // the note goes first: an import that then fails only means one download is never cleaned up
    let _notes = Ledger::lock(dirs)?;
    let mut ledger = Ledger::read(dirs);
    if ledger.files.iter().any(|e| e.version == m.version) {
        ledger.files.retain(|e| e.version != m.version);
        ledger.write(dirs)?;
    }
    bundle::import(dirs, zip)
}

/// Removes the unfinished downloads: the folders [`work_folder`] names, and only plain files in them.
fn remove_work(dirs: &DataDirs) {
    for e in std::fs::read_dir(dirs.runtime().join(WORK)).into_iter().flatten().flatten() {
        let name = e.file_name();
        let ours = name.to_str().is_some_and(|n| n.len() == 16 && n.bytes().all(|b| b.is_ascii_hexdigit()));
        if !ours || !e.file_type().is_ok_and(|t| t.is_dir()) {
            continue;
        }
        for f in std::fs::read_dir(e.path()).into_iter().flatten().flatten() {
            if f.file_type().is_ok_and(|t| t.is_file()) {
                let _ = std::fs::remove_file(f.path());
            }
        }
        let _ = std::fs::remove_dir(e.path());
    }
}

/// The runtime versions the player's games and servers have, for [`clean`]: every game the launcher knows (also one whose
/// folder is not there now, by the copy of its receipt in the launcher's record), and the Kiln folders in `servers`.
/// `None`: one of them cannot be read, so what it needs is unknown.
pub fn in_use(dirs: &DataDirs, servers: &[PathBuf]) -> Option<BTreeSet<String>> {
    let mut out = BTreeSet::new();
    let mut add = |dir: &Path| crate::install::read_receipt(dir).ok().map(|r| out.extend(r.map(|r| r.runtime.version)));
    let mut copies = Vec::new();
    let records = match std::fs::read_dir(dirs.installs()) {
        Ok(rd) => rd.map(|e| e.map(|e| e.path())).collect::<std::io::Result<Vec<_>>>().ok()?,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Vec::new(),
        Err(_) => return None,
    };
    for p in records.iter().filter(|p| crate::library::classify_install_json(p) == Some(crate::library::InstallJsonKind::Record)) {
        let r = crate::util::read_json::<crate::game::InstallRecord>(p).ok()??;
        copies.extend(r.receipt.as_ref().and_then(|c| c["runtime"]["version"].as_str()).map(str::to_string));
        if r.install.path.is_dir() {
            add(&r.install.path)?;
        }
    }
    for dir in servers {
        if !dir.is_dir() {
            return None;
        }
        add(dir)?;
    }
    out.extend(copies);
    Some(out)
}

/// A server whose record or kilnctl file is there and cannot be read. Whoever lists the servers leaves it out
/// ([`crate::data_folder::known_servers`]), so what it has is missing from [`in_use`] without a word: while there is one,
/// nothing may be cleaned. `Some`: the file (or the folder of records).
pub fn unread_server(dirs: &DataDirs) -> Option<PathBuf> {
    use crate::server::instance::{self, ServerInstance};
    let dir = dirs.root.join("servers");
    let records = match std::fs::read_dir(&dir).and_then(|rd| rd.map(|e| e.map(|e| e.path())).collect::<std::io::Result<Vec<_>>>()) {
        Ok(v) => v,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Vec::new(),
        Err(_) => return Some(dir),
    };
    let named = |p: &Path| p.extension().is_some_and(|x| x == "json") && p.file_stem().and_then(|s| s.to_str()).is_some_and(|s| instance::validate_name(s).is_ok());
    let unread = |p: &Path| match crate::util::read_json::<ServerInstance>(p) {
        // gone since the folder was listed
        Ok(None) => false,
        Ok(Some(s)) => instance::validate_name(&s.id).is_err(),
        Err(_) => true,
    };
    if let Some(p) = records.into_iter().find(|p| named(p) && unread(p)) {
        return Some(p);
    }
    #[cfg(feature = "server")]
    if let Some(n) = instance::names().into_iter().find(|n| instance::load(n).is_err()) {
        return Some(instance::instance_file(&n));
    }
    None
}

/// Removes bundles Kiln downloaded earlier that nothing needs, and returns their versions. Kept: the paired one, every
/// version in `in_use` ([`in_use`], and what the player is installing now), and the newest two for each side. Only called
/// after a download succeeded, and only with every game's runtime known: with one unknown, the caller does not call it.
/// A file that is not exactly what the note of its download says is not Kiln's any more and stays, and so does whatever
/// the player imported ([`import_by_hand`]).
pub fn clean(dirs: &DataDirs, pin: &RuntimePin, in_use: &BTreeSet<String>) -> Result<Vec<String>> {
    let _lock = lock(dirs)?;
    let _notes = Ledger::lock(dirs)?;
    if state(dirs, pin) != PairState::Ready {
        return Ok(Vec::new());
    }
    let list = bundle::list(dirs)?;
    let mut keep: BTreeSet<&str> = in_use.iter().map(String::as_str).chain([pin.version.as_str()]).collect();
    for side in [crate::manifest::RunSide::Client, crate::manifest::RunSide::Server] {
        keep.extend(list.iter().filter(|b| b.sides.contains(&side)).take(2).map(|b| b.version.as_str()));
    }
    let mut ledger = Ledger::read(dirs);
    let mut removed = Vec::new();
    let before = ledger.files.len();
    ledger.files.retain(|e| {
        // without regard to case: the version is a file name here, and Windows has one file for both
        if keep.iter().any(|v| v.eq_ignore_ascii_case(&e.version)) {
            return true;
        }
        // the version becomes a file name here: one that is no plain name is not a note of Kiln's
        let name = bundle::file_name(&e.version);
        if bundle::safe_rel_path(&name).is_err() || name.contains('/') {
            return false;
        }
        let zip = dirs.runtime().join(name);
        if !e.is_at(&zip) || !crate::util::sha256(&zip).is_ok_and(|s| s == e.sha256) {
            return false;
        }
        // in use on Windows, or a folder that cannot be written: the next time
        if std::fs::remove_file(&zip).is_err() {
            return true;
        }
        removed.push(e.version.clone());
        false
    });
    if ledger.files.len() != before {
        ledger.write(dirs)?;
    }
    Ok(removed)
}
