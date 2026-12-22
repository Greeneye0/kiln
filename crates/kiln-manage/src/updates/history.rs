//! What was updated: `<data>/updates/history.json`, the newest first. [`super::apply`] adds an entry when a group was
//! switched; the list above the mods and Undo read it. The newest [`KEEP`] stay, and older ones as long as the player is
//! back on an earlier version than they brought: that version must not be offered again.

use super::apply::newer;
use super::before::{Change, Taken};
use crate::library::LibraryRef;
use crate::paths::DataDirs;
use crate::profile::Profile;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

pub const FILE_NAME: &str = "history.json";
/// How many updates are remembered, and how many older ones the player went back from.
pub const KEEP: usize = 50;
const KEEP_LEFT_BEHIND: usize = 200;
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
    /// When that profile was made: another one may get its id once it is deleted.
    #[serde(default)]
    pub created: String,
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
    /// What the player has to know about it beside the versions: a setting not carried over, a game Kiln could not write
    /// the mods into.
    #[serde(default)]
    pub notes: Vec<String>,
    /// The player went back from it: its new versions are not offered to this profile again.
    #[serde(default)]
    pub undone: bool,
}

impl Entry {
    /// Whether this is about `profile`, not about a deleted one of the same id.
    pub(crate) fn is_of(&self, profile: &Profile) -> bool {
        self.profile == profile.id && self.created == profile.created
    }
}

/// What updates brought to `profile` and the player went back from: with Undo, or by picking an older version.
pub(crate) fn left_behind<'a>(entries: &'a [Entry], profile: &'a Profile) -> impl Iterator<Item = &'a Change> {
    entries.iter().filter(|e| e.is_of(profile)).flat_map(|e| e.changes.iter().map(move |c| (e, c))).filter(|(e, c)| {
        profile.mods.list(c.kind).iter().find(|m| m.id == c.id).is_some_and(|m| {
            newer(&c.to.version, &m.version) || (e.undone && !newer(&m.version, &c.to.version))
        })
    }).map(|(_, c)| c)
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
        return Err(Error::new(ErrorCode::Unsupported, "A newer Kiln wrote the list of updates, so this one can't add to it. Update Kiln, then try again."));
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

/// Adds what the player has to know about entry `id`: some of it is found only after the entry is written down.
pub(crate) fn note(dirs: &DataDirs, id: u64, notes: &[String]) -> Result<()> {
    if id == 0 || notes.is_empty() {
        return Ok(());
    }
    let _lock = super::lock(dirs)?;
    let mut file = load(dirs)?;
    let Some(e) = file.entries.iter_mut().find(|e| e.id == id) else { return Ok(()) };
    for n in notes {
        if !e.notes.contains(n) {
            e.notes.push(n.clone());
        }
    }
    save(dirs, &file)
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
    let mut old: Vec<Entry> = file.entries.drain(..extra).collect();
    old.retain(|e| crate::profile::get(dirs, &e.profile).is_ok_and(|p| left_behind(std::slice::from_ref(e), &p).next().is_some()));
    old.drain(..old.len().saturating_sub(KEEP_LEFT_BEHIND));
    file.entries.splice(..0, old);
    save(dirs, &file)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::manifest::ModKind;
    use crate::profile::{self, ProfileMod};

    /// The version a player went back from is still not offered after many other updates; an ordinary old entry goes.
    #[test]
    fn what_was_left_behind_outlives_the_newest_fifty() {
        let root = std::env::temp_dir().join(format!("kiln-updates-history-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let at = |id: &str, version: &str| LibraryRef { kind: ModKind::Kiln, id: id.into(), version: version.into(), hash: format!("kdh1:{}", "a".repeat(64)) };
        let mut p = profile::create(&dirs, "Main", None).unwrap();
        for (id, version) in [("undone", "1.0.0"), ("picked", "1.0.0"), ("busy", "1.0.0")] {
            p.mods.kiln.push(ProfileMod { id: id.into(), version: version.into(), hash: at(id, version).hash, enabled: true });
        }
        let p = profile::save(&dirs, &p).unwrap();
        let add = |mod_id: &str, version: &str| {
            let id = next_id(&dirs).unwrap();
            let change = Change { kind: ModKind::Kiln, id: mod_id.into(), from: at(mod_id, "1.0.0"), to: at(mod_id, version) };
            record(&dirs, Entry { id, at: String::new(), profile: p.id.clone(), created: p.created.clone(), names: Vec::new(), changes: vec![change],
                added: Vec::new(), switched_on: Vec::new(), taken: Taken::default(), notes: Vec::new(), undone: false }).unwrap();
            id
        };
        let undone = add("undone", "1.1.0");
        assert!(mark_undone(&dirs, undone).unwrap());
        let picked = add("picked", "1.1.0");
        // the profile has what these bring
        let first = add("busy", "1.0.0");
        for _ in 0..KEEP {
            add("busy", "1.0.0");
        }
        let entries = list(&dirs).unwrap();
        assert_eq!(entries.len(), KEEP + 2);
        assert!(entries.iter().any(|e| e.id == undone && e.undone) && entries.iter().any(|e| e.id == picked));
        assert!(entries.iter().all(|e| e.id != first));
        let left: Vec<&str> = left_behind(&entries, &p).map(|c| c.id.as_str()).collect();
        assert_eq!(left, ["picked", "undone"]);
        // a new profile of that id has left nothing behind
        let other = Profile { created: "later".into(), ..p.clone() };
        assert_eq!(left_behind(&entries, &other).count(), 0);
        let _ = std::fs::remove_dir_all(&root);
    }
}
