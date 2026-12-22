//! What was updated: `<data>/updates/history.json`, the newest first, at most [`KEEP`] entries. [`super::apply`] adds
//! an entry when a group was switched; the list above the mods and Undo read it.

use super::before::{Change, Taken};
use crate::paths::DataDirs;
use crate::Result;
use serde::{Deserialize, Serialize};

pub const FILE_NAME: &str = "history.json";
/// How many updates are remembered.
pub const KEEP: usize = 50;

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
    pub changes: Vec<Change>,
    /// What [`super::before::take`] copied before the switch.
    pub taken: Taken,
    /// The player went back from it: its new versions are not offered to this profile again.
    #[serde(default)]
    pub undone: bool,
}

/// Every entry, the newest first.
pub fn list(dirs: &DataDirs) -> Result<Vec<Entry>> {
    let _ = dirs;
    Err(crate::Error::not_implemented("history::list"))
}

/// Marks an entry as taken back (Undo). -> false: there is no such entry.
pub fn mark_undone(dirs: &DataDirs, id: u64) -> Result<bool> {
    let _ = (dirs, id);
    Err(crate::Error::not_implemented("history::mark_undone"))
}
