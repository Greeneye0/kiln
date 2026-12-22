//! What each server got here: `<data>/updates/servers/<id>.json`, the server's own "What changed". A profile's list
//! (`history.json`) never holds a server's update, and the other way around.

use super::Reach;
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::updates::auto::Waiting;
use crate::util::{io_at, LockedFile};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

const FORMAT: u32 = 1;
/// The newest entries kept, and the older ones that still matter: what waits, and what the player went back from.
const KEEP: usize = 50;
const KEEP_OLDER: usize = 200;

/// Where an update of a server stands.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum State {
    /// In place, not yet seen loaded: it starts with the server's next start.
    Waiting,
    /// Seen loaded after a start.
    Done,
    /// After a start, not all of it loaded ([`Entry::problems`]).
    Half,
    /// Taken back before the server started with it.
    TakenBack,
    /// Gone back from: these versions are not offered to this server again.
    WentBack,
}

/// One mod of an update.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Moved {
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    /// Its folder or package file on the server afterwards.
    pub folder: String,
    /// The Library entry it was; `hash` empty when the Library has none. None: the update added it.
    pub from: Option<LibraryRef>,
    pub to: LibraryRef,
    /// The update switched it on, for a mod that needs it.
    #[serde(default)]
    pub switched_on: bool,
    /// A way back switches it off again.
    #[serde(default)]
    pub switched_off: bool,
    /// It is taken off the server; `from` and `to` are what it was.
    #[serde(default)]
    pub removed: bool,
    /// When the server took it, by the server's own clock: its records are compared with this.
    #[serde(default)]
    pub since: Option<String>,
}

/// A mod that did not load after the start.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Problem {
    pub name: String,
    /// What Kiln on the server says about it; empty: it says nothing.
    pub why: String,
}

/// One update of a server: mods that went in together.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Entry {
    pub id: u64,
    /// RFC 3339, UTC.
    pub at: String,
    pub how: Reach,
    /// Nobody pressed a button for it.
    #[serde(default)]
    pub automatic: bool,
    pub mods: Vec<Moved>,
    /// The backup holding what it replaced: a server's mod backup ([`Reach::Direct`]) or a rented server's.
    #[serde(default)]
    pub backup: Option<String>,
    pub state: State,
    #[serde(default)]
    pub problems: Vec<Problem>,
    #[serde(default)]
    pub notes: Vec<String>,
    /// After a start: the mods that are in place, but of which the server does not say that they loaded (one that is
    /// switched off, one of another engine).
    #[serde(default)]
    pub quiet: Vec<String>,
    /// The player has read how it went.
    #[serde(default)]
    pub told: bool,
    /// This one is the way back from that one.
    #[serde(default)]
    pub back_of: Option<u64>,
    /// While it waits: not all of it is on the server, or it isn't known. The connection broke off in the middle, or
    /// somebody took a part of it back there.
    #[serde(default)]
    pub part: bool,
    /// A way back that also put the settings from before back: the ones it replaced are this entry's own copy.
    #[serde(default)]
    pub settings_back: bool,
}

impl Entry {
    pub(super) fn waiting(how: Reach, mods: Vec<Moved>) -> Entry {
        Entry { id: 0, at: crate::util::now_rfc3339(), how, automatic: false, mods, backup: None, state: State::Waiting, problems: Vec::new(),
            notes: Vec::new(), quiet: Vec::new(), told: false, back_of: None, part: false, settings_back: false }
    }

    pub(super) fn has(&self, kind: ModKind, id: &str) -> bool {
        self.mods.iter().any(|m| m.kind == kind && m.id == id)
    }
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub(super) struct File {
    format: u32,
    /// Where that server is: a new one may get the id of a removed one.
    place: String,
    /// The newest number given out: one taken out of the list is never used again.
    last: u64,
    /// Oldest first.
    pub entries: Vec<Entry>,
    /// Why mods set to Automatic did not update this server, as of the last pass.
    pub waiting: Vec<Waiting>,
}

fn place(instance: &ServerInstance) -> String {
    match (instance.runner, &instance.dir, &instance.remote) {
        (ServerRunner::Rented, _, _) => crate::server::rented::load(&instance.id).map(|s| s.describe()).unwrap_or_default(),
        (_, Some(dir), _) => dir.display().to_string(),
        (_, None, Some(r)) => format!("{}:{}", r.host, r.dir),
        _ => String::new(),
    }
}

/// `<data>/updates/servers/<id><suffix>`
pub(super) fn path(dirs: &DataDirs, instance: &ServerInstance, suffix: &str) -> Result<PathBuf> {
    let id = &instance.id;
    if id.is_empty() || id.starts_with('.') || id.contains(['/', '\\', ':']) {
        return Err(Error::invalid(format!("{id:?} is not a server's name")));
    }
    let root = crate::updates::root_of(dirs).join("servers");
    std::fs::create_dir_all(&root).map_err(io_at(&root, "creating"))?;
    Ok(root.join(format!("{id}{suffix}")))
}

pub(super) fn load(dirs: &DataDirs, instance: &ServerInstance) -> Result<File> {
    let path = path(dirs, instance, ".json")?;
    let file = crate::util::read_json::<File>(&path).or_else(|e| if e.code == ErrorCode::Parse {
        // a list that cannot be read is set aside: an update never fails over it
        let _ = std::fs::rename(&path, crate::util::with_suffix(&path, ".unreadable"));
        Ok(None)
    } else {
        Err(e)
    })?;
    let fresh = || File { format: FORMAT, place: place(instance), ..Default::default() };
    match file {
        None => Ok(fresh()),
        Some(f) if f.format != FORMAT => Err(Error::new(ErrorCode::Unsupported,
            "A newer Kiln wrote this server's list of updates, so this one can't add to it. Update Kiln, then try again.")),
        Some(f) if f.place != place(instance) => Ok(fresh()),
        Some(f) => Ok(f),
    }
}

pub(super) fn change<T>(dirs: &DataDirs, instance: &ServerInstance, f: impl FnOnce(&mut File) -> T) -> Result<T> {
    let _lock = crate::updates::lock(dirs)?;
    let mut file = load(dirs, instance)?;
    let out = f(&mut file);
    crate::util::write_json_atomic(&path(dirs, instance, ".json")?, &file)?;
    Ok(out)
}

/// One change to a server at a time, the launcher's windows, its own pass and a second launcher included.
pub(super) fn hold(dirs: &DataDirs, instance: &ServerInstance) -> Result<LockedFile> {
    let path = path(dirs, instance, ".lock")?;
    let file = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(&path).map_err(io_at(&path, "opening"))?;
    match file.try_lock() {
        Ok(()) => Ok(LockedFile(file)),
        Err(std::fs::TryLockError::WouldBlock) => Err(super::fail(ErrorCode::Busy, super::trouble::BUSY,
            "Another update of this server is going on. Try again when it is done.")),
        Err(std::fs::TryLockError::Error(e)) => Err(io_at(&path, "locking")(e)),
    }
}

/// [`hold`], after a short wait for what is just ending: the page looks at a waiting update every minute, and a click
/// at that moment must not fail over it.
pub(super) fn hold_soon(dirs: &DataDirs, instance: &ServerInstance, progress: &dyn crate::task::Progress) -> Result<LockedFile> {
    let until = std::time::Instant::now() + std::time::Duration::from_secs(20);
    loop {
        match hold(dirs, instance) {
            Err(e) if e.code == ErrorCode::Busy && std::time::Instant::now() < until && !progress.canceled() => {
                std::thread::sleep(std::time::Duration::from_millis(100));
            }
            held => return held,
        }
    }
}

/// Adds `entry` under a new number; the settings copies of the ones it pushes out of the list go with them.
pub(super) fn add(dirs: &DataDirs, instance: &ServerInstance, mut entry: Entry) -> Result<u64> {
    let (id, dropped) = change(dirs, instance, |file| {
        entry.id = file.entries.iter().map(|e| e.id).fold(file.last, u64::max) + 1;
        let id = entry.id;
        file.last = id;
        file.entries.push(entry);
        let extra = file.entries.len().saturating_sub(KEEP);
        let mut old: Vec<Entry> = file.entries.drain(..extra).collect();
        let mut dropped = Vec::new();
        old.retain(|e| {
            let keep = matches!(e.state, State::Waiting | State::WentBack);
            if !keep {
                dropped.push(e.id);
            }
            keep
        });
        let over = old.len().saturating_sub(KEEP_OLDER);
        dropped.extend(old.drain(..over).map(|e| e.id));
        file.entries.splice(..0, old);
        (id, dropped)
    })?;
    // (and any copy left under the new number by a server that had this one's name before)
    for old in dropped.into_iter().chain([id]) {
        super::settings::forget(dirs, instance, old);
    }
    Ok(id)
}

/// Drops the entries `which` picks, with their settings copies.
pub(super) fn take_out(dirs: &DataDirs, instance: &ServerInstance, which: impl Fn(&Entry) -> bool) -> Result<()> {
    let gone: Vec<u64> = change(dirs, instance, |f| f.entries.extract_if(.., |e| which(e)).map(|e| e.id).collect())?;
    gone.into_iter().for_each(|id| super::settings::forget(dirs, instance, id));
    Ok(())
}

/// The server's updates, the newest first.
pub fn entries(dirs: &DataDirs, instance: &ServerInstance) -> Result<Vec<Entry>> {
    let mut entries = load(dirs, instance)?.entries;
    entries.reverse();
    Ok(entries)
}

pub(super) fn get(dirs: &DataDirs, instance: &ServerInstance, id: u64) -> Result<Entry> {
    load(dirs, instance)?.entries.into_iter().find(|e| e.id == id)
        .ok_or_else(|| Error::not_found("That update is not in this server's list any more."))
}

/// The player has read how these went. One that still waits for a start has not gone yet: what loaded is told after it.
pub fn told(dirs: &DataDirs, instance: &ServerInstance, ids: &[u64]) -> Result<()> {
    change(dirs, instance, |f| f.entries.iter_mut().filter(|e| ids.contains(&e.id) && e.state != State::Waiting).for_each(|e| e.told = true))
}

/// A version the player went back from on this server.
pub(super) struct Left {
    pub kind: ModKind,
    pub id: String,
    pub version: String,
}

fn versions_of(entries: &[Entry], state: State) -> Vec<Left> {
    entries.iter().filter(|e| e.state == state).flat_map(|e| &e.mods)
        .map(|m| Left { kind: m.kind, id: m.id.clone(), version: m.to.version.clone() }).collect()
}

pub(super) fn left_behind(dirs: &DataDirs, instance: &ServerInstance) -> Result<Vec<Left>> {
    Ok(versions_of(&load(dirs, instance)?.entries, State::WentBack))
}

/// What was taken back before it started: not to be put in again by itself, though the button still offers it.
pub(super) fn taken_back(dirs: &DataDirs, instance: &ServerInstance) -> Result<Vec<Left>> {
    Ok(versions_of(&load(dirs, instance)?.entries, State::TakenBack))
}
