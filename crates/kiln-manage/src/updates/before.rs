//! What Kiln copies before a mod is switched to another version, so it can be put back: the mod's settings and its own
//! data; and Undo, which puts a whole update back.
//!
//! | what | where it is | at a switch | at Undo |
//! |---|---|---|---|
//! | settings | the profile's config folder (copy mode: the game's copy of it too) | copied | come back |
//! | files beside the mod | its copies in the game folder | copied | come back |
//! | the mod's own data | `kiln/data/<mod>` (or the profile's) | copied up to [`DATA_COPY_LIMIT`] | stays, unless the player picks the data from before |
//! | worlds, characters, saves | | never read, never written | never |
//!
//! A copy is the **set** of one version of one mod in one profile. A version that comes back into its profile gets its
//! set back, however it comes back (Undo, "Go back to", picking it by hand), and the set in use until then is copied
//! first: nothing a player had is thrown away. [`crate::kept`] tells this module about every change of version.
//!
//! | module | what |
//! |---|---|
//! | `scope` | which files are a mod's (the longest mod id that fits wins), and where they are |
//! | `store` | the sets on disk: `<data>/updates/before/<batch>/`, made whole or not at all, and cleaned up |
//! | `restore` | putting a set back: what waits (`pending.json`), and never over a later change |
//! | `undo` | Undo of one update in [`super::history`] |
//!
//! Nothing here writes outside `<data>/updates` except when a set is put back, and then only the mod's own settings,
//! files and data.

mod restore;
mod scope;
mod store;
mod undo;

pub(crate) use restore::{after_place, follow, Follow};
pub use undo::{latest_for, preview, recover, stop_undo_for_tests, undo, DataState, PreviewMod, UndoPreview, UndoStep, Undone, UndoneMod};

use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::Profile;
use crate::Result;
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

/// A mod's own data (`kiln/data/<mod>`) is copied up to this size. Above it there is no copy, and the player is told.
pub const DATA_COPY_LIMIT: u64 = 64 * 1024 * 1024;

/// One mod of a switch: the version the profile has, and the one it gets.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Change {
    pub kind: ModKind,
    pub id: String,
    pub from: LibraryRef,
    pub to: LibraryRef,
}

/// What [`take`] made: small, kept in the switch's journal and in the history.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Taken {
    /// Names the copy under `<data>/updates/before/`. Empty: nothing had to be copied.
    #[serde(default)]
    pub id: String,
    /// Mods (`<kind>/<id>`) whose data is over [`DATA_COPY_LIMIT`]: no copy of it.
    #[serde(default)]
    pub too_big: Vec<String>,
    /// One sentence each, for the player.
    #[serde(default)]
    pub notes: Vec<String>,
}

pub(crate) fn key(kind: ModKind, id: &str) -> String {
    format!("{}/{id}", kind.as_str())
}

/// Copies the settings and data of every mod in `changes`, as the games in `games` hold them now, before the profile
/// is saved. Writes only under `<data>/updates/before/`; changes no profile, Library entry or game file. An `Err`
/// means no copy was made and the group must not be switched.
pub fn take(dirs: &DataDirs, profile: &str, games: &[PathBuf], changes: &[Change]) -> Result<Taken> {
    if changes.is_empty() {
        return Ok(Taken::default());
    }
    let profile = crate::profile::get(dirs, profile)?;
    let _lock = store::lock(dirs)?;
    let games = scope::games(dirs, &profile.id, games);
    let requests: Vec<store::Request> = changes.iter().map(|c| {
        let from = store::Version::of(c.kind, &c.from);
        // a version whose own set still waits to be put back has that set, not what the folders hold now
        let waiting = restore::waiting(dirs, &profile.id, &from);
        let set = |wanted: bool| waiting.as_ref().filter(|_| wanted).map(|p| (p.batch.clone(), p.n));
        let settings_from = set(waiting.as_ref().is_some_and(|p| !p.config_done));
        let data_from = set(waiting.as_ref().is_some_and(|p| p.data && !p.data_done));
        let carry_beside = set(waiting.as_ref().is_some_and(|p| p.config_done));
        store::Request { version: from, data: store::Data::UpToLimit, note: store::Note::Before, settings_from, data_from, carry_beside }
    }).collect();
    // no clean up here: the older copies go when the switch has happened (restore::Follow::commit)
    let made = store::capture(dirs, &profile, &games, &requests)?;
    Ok(Taken { id: made.batch, too_big: made.too_big, notes: made.notes })
}

/// The switch `taken` was made for did not happen (the profile could not be saved, or a crash before it): what
/// [`take`] copied is dropped, and anything it changed is put back. Safe to call twice and for an empty [`Taken`].
/// -> sentences for the player.
pub fn put_back(dirs: &DataDirs, taken: &Taken) -> Result<Vec<String>> {
    if taken.id.is_empty() {
        return Ok(Vec::new());
    }
    let _lock = store::lock(dirs)?;
    restore::forget_batch(dirs, &taken.id)?;
    store::remove(dirs, &taken.id)?;
    Ok(Vec::new())
}

/// Is the data of mod `id` over [`DATA_COPY_LIMIT`] for this profile, so that an update can make no copy of it? What
/// the update window says beforehand, decided the way [`take`] decides it.
pub fn data_too_big(dirs: &DataDirs, profile: &Profile, games: &[PathBuf], id: &str) -> bool {
    let games = scope::games(dirs, &profile.id, games);
    scope::data_folders(dirs, profile, &games, id).iter().any(|f| scope::over_limit(&f.path, DATA_COPY_LIMIT))
}

/// Settings "Earlier versions to keep" changed, or a copy was added: older copies go, never the last way back.
pub(crate) fn prune(dirs: &DataDirs) {
    if !store::dir(dirs).is_dir() {
        return;
    }
    if let Ok(_lock) = store::lock(dirs) {
        let _ = store::prune_locked(dirs, &restore::referenced(dirs));
    }
}
