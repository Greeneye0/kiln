//! What was updated: `<data>/updates/history.json`, the newest first, at most [`KEEP`] entries. [`super::apply`] adds
//! an entry when a group was switched; the list above the mods and Undo read it.

use super::before::{Change, Taken};
use crate::library::LibraryRef;
use crate::paths::DataDirs;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

pub const FILE_NAME: &str = "history.json";
/// How many updates are remembered.
pub const KEEP: usize = 50;
const FORMAT: u32 = 1;

/// One group that was switched.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Entry {
    /// Unique and increasing.
    pub id: u64,
    /// RFC 3339, UTC.
    pub at: String,
    pub profile: String,
    /// The mods' names, in the changes' order.
    pub names: Vec<String>,
    /// The mods the profile had, on or off, with the version before and after.
    pub changes: Vec<Change>,
    /// Mods the update put into the profile that it did not have: Undo takes them out.
    #[serde(default)]
    pub added: Vec<LibraryRef>,
    /// Mods (`<kind>/<id>`) that were off and were switched on: Undo switches them off.
    #[serde(default)]
    pub switched_on: Vec<String>,
    /// What [`super::before::take`] copied before the switch.
    pub taken: Taken,
    /// The player went back from it: its new versions are not offered to this profile again.
    #[serde(default)]
    pub undone: bool,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct File {
    format: u32,
    /// Oldest first on disk.
    #[serde(default)]
    entries: Vec<Entry>,
}

fn path(dirs: &DataDirs) -> PathBuf {
    super::root_of(dirs).join(FILE_NAME)
}

fn load(dirs: &DataDirs) -> Result<File> {
    let p = path(dirs);
    let Some(file) = crate::util::read_json::<File>(&p).or_else(|e| if e.code == ErrorCode::Parse {
        // a list that cannot be read is set aside: an update never fails over it
        let _ = std::fs::rename(&p, crate::util::with_suffix(&p, ".unreadable"));
        Ok(None)
    } else {
        Err(e)
    })? else {
        return Ok(File { format: FORMAT, entries: Vec::new() });
    };
    if file.format != FORMAT {
        return Err(Error::new(ErrorCode::Unsupported, format!("{}: written by another Kiln version; it is left as it is", p.display())));
    }
    Ok(file)
}

fn save(dirs: &DataDirs, file: &File) -> Result<()> {
    crate::util::write_json_atomic(&path(dirs), file)
}

/// Every entry, the newest first.
pub fn list(dirs: &DataDirs) -> Result<Vec<Entry>> {
    let mut entries = load(dirs)?.entries;
    entries.reverse();
    Ok(entries)
}

/// Marks an entry as taken back (Undo). -> false: there is no such entry.
pub fn mark_undone(dirs: &DataDirs, id: u64) -> Result<bool> {
    let _lock = super::lock(dirs)?;
    let mut file = load(dirs)?;
    let Some(e) = file.entries.iter_mut().find(|e| e.id == id) else { return Ok(false) };
    e.undone = true;
    save(dirs, &file)?;
    Ok(true)
}

/// The id the next entry gets.
pub(crate) fn next_id(dirs: &DataDirs) -> Result<u64> {
    Ok(load(dirs)?.entries.iter().map(|e| e.id).max().unwrap_or(0) + 1)
}

/// Adds `entry` unless one of its id is there (a switch a crash cut off, finished again).
pub(crate) fn record(dirs: &DataDirs, entry: Entry) -> Result<()> {
    let _lock = super::lock(dirs)?;
    let mut file = load(dirs)?;
    if file.entries.iter().any(|e| e.id == entry.id) {
        return Ok(());
    }
    file.entries.push(entry);
    let extra = file.entries.len().saturating_sub(KEEP);
    file.entries.drain(..extra);
    save(dirs, &file)
}
