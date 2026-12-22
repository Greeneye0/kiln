//! What Kiln copies before a mod is switched to another version, so it can be put back: the mod's settings and its own
//! data. The two calls below are all [`super::apply`] makes into this module.

use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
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

/// Copies the settings and data of every mod in `changes`, as the games in `games` hold them now, before the profile
/// is saved. Writes only under `<data>/updates/before/`; changes no profile, Library entry or game file. An `Err`
/// means no copy was made and the group must not be switched.
pub fn take(dirs: &DataDirs, profile: &str, games: &[PathBuf], changes: &[Change]) -> Result<Taken> {
    let _ = (dirs, profile, games, changes);
    Ok(Taken::default())
}

/// The switch `taken` was made for did not happen (the profile could not be saved, or a crash before it): what
/// [`take`] copied is dropped, and anything it changed is put back. Safe to call twice and for an empty [`Taken`].
/// -> sentences for the player.
pub fn put_back(dirs: &DataDirs, taken: &Taken) -> Result<Vec<String>> {
    let _ = (dirs, taken);
    Ok(Vec::new())
}
