//! Undo of one update in [`crate::updates::history`]: the mods go back to the versions they had, with the settings
//! and files they had then ([`super::restore`] copies what is in use first). Mods the update brought along leave the
//! profile again, unless another mod needs them by now. The data stays as it is, so nothing since the update is lost,
//! unless the player takes the data from before.
//!
//! It runs only while no game of the profile does. Before the profile is saved everything that can refuse it is asked:
//! the older versions in the Library, a file another program holds open, the room for the copy. After the save it is
//! finished by [`recover`] if it is cut off (`<data>/updates/before/undo.json`).

use super::scope::{self, Owners};
use super::store::{self, crash_point, Step, Version};
use crate::game::GameInstall;
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::task::NoProgress;
use crate::updates::history;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

pub use super::store::{stop_for_tests as stop_undo_for_tests, Step as UndoStep};

const JOURNAL: &str = "undo.json";

/// A mod's own data, as Undo finds it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum DataState {
    /// It has none.
    None,
    /// The same as before the update.
    Same,
    /// Changed since: the player chooses, today's or the data from before.
    Changed,
    /// There is no copy of the data from before (it was too big): today's stays.
    NoCopy,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PreviewMod {
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    /// The version it goes back to, and the one it has now.
    pub from: String,
    pub to: String,
    /// There is a copy of the settings it had.
    pub settings: bool,
    pub data: DataState,
}

/// What Undo of an update would do, for the window.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UndoPreview {
    pub possible: bool,
    /// Why not, in a sentence.
    pub why_not: Option<String>,
    pub mods: Vec<PreviewMod>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UndoneMod {
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    /// The version the profile has now; None: the mod left the profile.
    pub version: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Undone {
    pub profile: String,
    pub history: u64,
    pub mods: Vec<UndoneMod>,
    pub notes: Vec<String>,
    pub activated: Vec<crate::profile::Activation>,
    /// Games the profile could not be written into now, with why: the next Play writes it.
    pub not_activated: Vec<String>,
}

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Journal {
    history: u64,
}

fn entry(dirs: &DataDirs, id: u64) -> Result<history::Entry> {
    history::list(dirs)?.into_iter().find(|e| e.id == id)
        .ok_or_else(|| Error::not_found("This update is not in the list any more (Kiln remembers the last 50)."))
}

fn record(dirs: &DataDirs, r: &LibraryRef) -> Option<crate::library::ImportRecord> {
    crate::library::record(dirs, r).ok()
}

fn name(dirs: &DataDirs, r: &LibraryRef) -> String {
    record(dirs, r).and_then(|x| x.name).filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone())
}

fn in_library(dirs: &DataDirs, r: &LibraryRef) -> bool {
    record(dirs, r).is_some() && crate::library::path_of(dirs, r).is_ok_and(|p| p.exists())
}

fn current<'a>(p: &'a Profile, kind: ModKind, id: &str) -> Option<&'a ProfileMod> {
    p.mods.list(kind).iter().find(|m| m.id == id)
}

fn is(m: &ProfileMod, r: &LibraryRef) -> bool {
    m.version == r.version && m.hash == r.hash
}

/// The mod ids the mod in a Library entry needs.
fn needs(dirs: &DataDirs, kind: ModKind, m: &ProfileMod) -> Vec<String> {
    let r = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let Ok(folder) = crate::library::path_of(dirs, &r) else { return Vec::new() };
    if let Ok(k) = crate::manifest::read_kiln(&folder) {
        return k.dependencies.iter().filter(|d| !d.optional).map(|d| d.id.clone()).collect();
    }
    crate::manifest::read_native(&folder).map(|n| n.requires).unwrap_or_default()
}

/// The profile as it is after going back, or why it cannot.
struct Back {
    after: Profile,
    notes: Vec<String>,
}

fn back(dirs: &DataDirs, e: &history::Entry, profile: &Profile) -> Result<Back> {
    let mut after = profile.clone();
    let mut notes = Vec::new();
    for c in &e.changes {
        let Some(now) = current(profile, c.kind, &c.id) else {
            return Err(Error::new(ErrorCode::Conflict, format!("{} is not in this profile any more, so there is nothing to go back from.", name(dirs, &c.to))));
        };
        if is(now, &c.from) {
            continue;
        }
        if !is(now, &c.to) {
            return Err(Error::new(ErrorCode::Conflict, format!("{} was changed after this update (it is {} now). Undo the newer update first, or pick its version in the mod's menu.",
                name(dirs, &c.to), now.version)));
        }
        if !in_library(dirs, &c.from) {
            return Err(Error::not_found(format!("{} {} is no longer in the Library (Clean up removed it), so there is nothing to go back to. Nothing was changed.",
                name(dirs, &c.to), c.from.version)));
        }
        if let Some(m) = after.mods.list_mut(c.kind).iter_mut().find(|m| m.id == c.id) {
            m.version = c.from.version.clone();
            m.hash = c.from.hash.clone();
        }
    }
    for added in &e.added {
        if !current(&after, added.kind, &added.id).is_some_and(|m| is(m, added)) {
            continue;
        }
        let wanted = ModKind::ALL.iter().find_map(|k| after.mods.list(*k).iter()
            .filter(|m| !(*k == added.kind && m.id == added.id) && m.enabled)
            .find(|m| needs(dirs, *k, m).contains(&added.id)).map(|m| m.id.clone()));
        match wanted {
            Some(by) => notes.push(format!("{} stays: {by} needs it.", name(dirs, added))),
            None => after.mods.list_mut(added.kind).retain(|m| m.id != added.id),
        }
    }
    for key in &e.switched_on {
        for k in ModKind::ALL {
            for m in after.mods.list_mut(k).iter_mut().filter(|m| super::key(k, &m.id) == *key) {
                m.enabled = false;
            }
        }
    }
    Ok(Back { after, notes })
}

/// The newest set of the version a change goes back to.
fn set_of(dirs: &DataDirs, profile: &str, c: &super::Change) -> Option<(String, store::Set)> {
    store::latest(dirs, profile, &Version::of(c.kind, &c.from))
}

/// What Undo of the update `history` would do. Changes nothing.
pub fn preview(dirs: &DataDirs, history: u64) -> Result<UndoPreview> {
    let e = entry(dirs, history)?;
    let profile = crate::profile::get(dirs, &e.profile)?;
    let why_not = if e.undone { Some("You already went back from this update.".to_string()) } else { back(dirs, &e, &profile).err().map(|x| x.message) };
    let games = scope::games(dirs, &profile.id, &[]);
    // a mod the update only switched on has no other version to go back to
    let mods = e.changes.iter().filter(|c| c.from != c.to).map(|c| {
        let set = set_of(dirs, &e.profile, c);
        let data = match &set {
            _ if e.taken.too_big.contains(&super::key(c.kind, &c.id)) => DataState::NoCopy,
            None if scope::data_folders(dirs, &profile, &games, &c.id).is_empty() => DataState::None,
            None => DataState::NoCopy,
            Some((_, s)) => match s.data_state {
                store::DataState::None => DataState::None,
                store::DataState::Copied if super::restore::data_differs(dirs, &profile, &games, s) => DataState::Changed,
                store::DataState::Copied => DataState::Same,
                store::DataState::TooBig => DataState::NoCopy,
            },
        };
        PreviewMod { kind: c.kind, id: c.id.clone(), name: name(dirs, &c.to), from: c.from.version.clone(), to: c.to.version.clone(),
            settings: set.is_some(), data }
    }).collect();
    Ok(UndoPreview { possible: why_not.is_none(), why_not, mods })
}

/// The update Undo takes back for "Go back to <version>" in a mod's menu: the newest one that brought the version the
/// profile has now.
pub fn latest_for(dirs: &DataDirs, profile: &str, kind: ModKind, id: &str) -> Result<Option<u64>> {
    let p = crate::profile::get(dirs, profile)?;
    let Some(now) = current(&p, kind, id) else { return Ok(None) };
    Ok(history::list(dirs)?.into_iter()
        .find(|e| !e.undone && e.profile == profile && e.changes.iter().any(|c| c.kind == kind && c.id == id && c.from != c.to && is(now, &c.to)))
        .map(|e| e.id))
}

/// Can this file be replaced or removed now? Windows refuses while a program holds it open.
fn can_replace(path: &Path) -> Result<()> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const GENERIC_WRITE: u32 = 0x4000_0000;
        const DELETE: u32 = 0x0001_0000;
        std::fs::OpenOptions::new().access_mode(GENERIC_WRITE | DELETE).share_mode(7).open(path)
            .map(|_| ()).map_err(|e| store::io_error(path, e))
    }
    #[cfg(not(windows))]
    {
        match path.parent().and_then(|p| std::fs::metadata(p).ok()) {
            Some(m) if m.permissions().readonly() => Err(Error::new(ErrorCode::Permission,
                format!("The folder of {} is read-only, so Kiln cannot put the earlier settings back. Allow writing to it, then try again.", path.display()))),
            _ => Ok(()),
        }
    }
}

/// Every file going back may write or remove can be, now.
fn preflight(dirs: &DataDirs, profile: &Profile, games: &[PathBuf], e: &history::Entry, data_from_before: &[String]) -> Result<()> {
    let mut owners = Owners::read(dirs, &profile.id, games);
    for c in &e.changes {
        owners = owners.with(c.kind, &c.id);
    }
    for c in &e.changes {
        let Some((_, set)) = set_of(dirs, &profile.id, c) else { continue };
        for root in scope::config_roots(dirs, &profile.id, games) {
            for (rel, path) in scope::config_files(&root, &mut Vec::new()) {
                if owners.owns(c.kind, &c.id, &rel) {
                    can_replace(&path)?;
                }
            }
        }
        for b in &set.beside {
            let path = Path::new(&b.game).join(&b.file.path);
            if path.is_file() {
                can_replace(&path)?;
            }
        }
        if data_from_before.contains(&super::key(c.kind, &c.id)) {
            for f in scope::data_folders(dirs, profile, games, &c.id) {
                for (_, path) in scope::data_files(&f.root, &f.path, &mut Vec::new()) {
                    can_replace(&path)?;
                }
            }
        }
    }
    Ok(())
}

fn journal(dirs: &DataDirs) -> PathBuf {
    store::dir(dirs).join(JOURNAL)
}

fn drop_journal(dirs: &DataDirs) -> Result<()> {
    let p = journal(dirs);
    match std::fs::remove_file(&p) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(store::io_error(&p, e)),
        _ => Ok(()),
    }
}

fn mods_of(dirs: &DataDirs, e: &history::Entry, after: &Profile) -> Vec<UndoneMod> {
    let changed = e.changes.iter().map(|c| (c.kind, &c.id, &c.to));
    let added = e.added.iter().map(|a| (a.kind, &a.id, a));
    changed.chain(added).map(|(kind, id, r)| UndoneMod { kind, id: id.clone(), name: name(dirs, r),
        version: current(after, kind, id).map(|m| m.version.clone()) }).collect()
}

/// Goes back from the update `history`. `game`: the launcher's selected game, if any. `data_from_before`: the mods
/// (`<kind>/<id>`) whose data goes back too. Refused, with nothing changed, while a game of the profile runs, when an
/// older version is gone, when a file cannot be replaced or when there is no room to keep what is in use now.
pub fn undo(dirs: &DataDirs, game: Option<&GameInstall>, running: &dyn Fn(&GameInstall) -> Result<bool>, history: u64,
            data_from_before: &[String]) -> Result<Undone> {
    // an Undo that was cut off is finished first: one journal at a time
    let mut earlier = recover(dirs, running)?;
    let (e, after, mut notes) = {
        let _quick = crate::quick::hold(dirs)?;
        let e = entry(dirs, history)?;
        if e.undone {
            return Err(Error::new(ErrorCode::Refused, "You already went back from this update."));
        }
        let profile = crate::profile::get(dirs, &e.profile)?;
        let Back { after, mut notes } = back(dirs, &e, &profile)?;
        let mut all = crate::modpack::pack::games_of(dirs, &profile.id)?;
        all.extend(game.filter(|g| !all.iter().any(|x| scope::same(&x.path, &g.path))).cloned());
        for g in &all {
            if running(g)? {
                return Err(Error::new(ErrorCode::GameRunning, "Close Enshrouded first, then undo the update."));
            }
        }
        let games = scope::games(dirs, &profile.id, &all.iter().map(|g| g.path.clone()).collect::<Vec<_>>());
        for key in data_from_before {
            let copied = e.changes.iter().find(|c| super::key(c.kind, &c.id) == *key && c.from != c.to)
                .and_then(|c| set_of(dirs, &profile.id, c))
                .is_some_and(|(_, s)| s.data_state == store::DataState::Copied);
            if !copied {
                return Err(Error::invalid(format!("There is no copy of the data from before for {key}. Nothing was changed.")));
            }
        }
        preflight(dirs, &profile, &games, &e, data_from_before)?;
        let _ = store::lock(dirs)?; // the folder is there
        let text = serde_json::to_vec(&Journal { history })?;
        crate::util::write_atomic_durable(&journal(dirs), &text)?;
        crash_point(Step::Journaled);
        let prepared = crate::kept::prepare_undo(dirs, &profile, &after, data_from_before);
        let why = prepared.follow_failure().cloned()
            .or_else(|| prepared.failure().map(|w| Error::new(ErrorCode::Io, w.to_string())));
        if let Some(why) = why {
            prepared.abort();
            drop_journal(dirs)?;
            return Err(Error::new(why.code, format!("Kiln could not keep a copy of what is in use now, so nothing changed. {}", why.message)));
        }
        let saved = match crate::profile::save(dirs, &after) {
            Ok(s) => s,
            Err(e) => {
                prepared.abort();
                drop_journal(dirs)?;
                return Err(e);
            }
        };
        crash_point(Step::Saved);
        notes.extend(prepared.commit());
        (e, saved, notes)
    };
    let (activated, not_activated, more) = finish(dirs, &e)?;
    notes.extend(more);
    earlier.append(&mut notes);
    let notes = earlier;
    Ok(Undone { profile: after.id.clone(), history, mods: mods_of(dirs, &e, &after), notes, activated, not_activated })
}

/// The history says it, the journal goes, the games get the profile.
type Finished = (Vec<crate::profile::Activation>, Vec<String>, Vec<String>);

fn finish(dirs: &DataDirs, e: &history::Entry) -> Result<Finished> {
    crash_point(Step::PutBack);
    history::mark_undone(dirs, e.id)?;
    drop_journal(dirs)?;
    let (activated, not_activated) = crate::modpack::pack::activate_loaded(dirs, &e.profile, &mut NoProgress);
    let notes = activated.iter().flat_map(|a| a.kept_files.iter().cloned()).collect();
    Ok((activated, not_activated, notes))
}

/// Finishes an Undo that was cut off, or takes it back when the profile was never saved. Call it at the launcher's
/// start, after [`crate::updates::apply::recover`]. -> sentences for the player.
pub fn recover(dirs: &DataDirs, running: &dyn Fn(&GameInstall) -> Result<bool>) -> Result<Vec<String>> {
    let Some(j) = crate::util::read_json::<Journal>(&journal(dirs))? else { return Ok(Vec::new()) };
    let (e, mut notes) = {
        let _quick = crate::quick::hold(dirs)?;
        let Ok(e) = entry(dirs, j.history) else {
            drop_journal(dirs)?;
            return Ok(Vec::new());
        };
        let list = e.names.join(", ");
        let profile = match crate::profile::get(dirs, &e.profile) {
            Ok(p) => p,
            Err(x) if x.code == ErrorCode::NotFound => {
                drop_journal(dirs)?;
                return Ok(Vec::new());
            }
            Err(x) => return Err(x),
        };
        let saved = e.changes.iter().all(|c| current(&profile, c.kind, &c.id).is_some_and(|m| is(m, &c.from)));
        let games = crate::modpack::pack::games_of(dirs, &e.profile)?;
        let busy = |p: &Path| games.iter().any(|g| scope::same(&g.path, p) && running(g).unwrap_or(true));
        // what waits for a version the profile does not list is dropped here too
        let mut notes = super::restore::apply(dirs, &e.profile, None, &busy);
        if !saved {
            drop_journal(dirs)?;
            // (versions changed since by other means: nothing to say about the cut-off one)
            if e.changes.iter().all(|c| current(&profile, c.kind, &c.id).is_some_and(|m| is(m, &c.to))) {
                notes.push(format!("Going back from the update of {list} was cut off before it changed anything."));
            }
            return Ok(notes);
        }
        for g in &games {
            if running(g)? {
                return Ok(notes); // again at the next start
            }
        }
        notes.push(format!("Kiln finished going back from the update of {list}."));
        (e, notes)
    };
    let (_, not, more) = finish(dirs, &e)?;
    notes.extend(more);
    notes.extend(not);
    Ok(notes)
}
