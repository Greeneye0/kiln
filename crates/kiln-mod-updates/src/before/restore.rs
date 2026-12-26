//! Putting a set back.
//!
//! [`follow`] runs before a profile that changes a mod's version is saved ([`crate::kept`] calls it). When the version
//! coming into the profile has a set, the set in use now is copied first, and the older one is written down as waiting
//! (`<data>/updates/before/pending.json`), with what every file it may write held at that moment. What waits is put
//! back after the save while no game of the profile runs, and at the next activation otherwise (and for the files
//! beside the mod, which need its copy in the game). It is safe to cut off and to run again:
//!
//! - nothing is put back for a version its profile does not list;
//! - a file is replaced or removed only when its content is in the copy made when the set was queued (or is what Kiln
//!   itself last wrote there): anything changed since, or too large to copy, stays.

use super::scope::{self, ConfigRoot, Owners};
use super::store::{self, Data, Note, Request, Set, Step, Version};
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::path::{Path, PathBuf};

const PENDING_FILE: &str = "pending.json";
const FORMAT: u32 = 1;
const SHARED: &str = "shroudtopia/shroudtopia.json";

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Pending {
    pub profile: String,
    #[serde(flatten)]
    pub version: Version,
    pub batch: String,
    pub n: u32,
    /// The data comes back with the settings.
    #[serde(default)]
    pub data: bool,
    #[serde(default)]
    pub config_done: bool,
    #[serde(default)]
    pub data_done: bool,
    /// Games whose files beside the mod are back.
    #[serde(default)]
    pub beside_done: Vec<String>,
    /// What may be replaced or removed there: contents the copy made when this was queued holds.
    #[serde(default)]
    pub seen: BTreeMap<String, BTreeSet<String>>,
    /// The version whose settings the folders held when this was queued.
    #[serde(default)]
    pub holds: Option<Version>,
    /// Writing has begun: until it is done the folders may hold a mix.
    #[serde(default)]
    pub started: bool,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct File {
    format: u32,
    #[serde(default)]
    restores: Vec<Pending>,
}

fn path(dirs: &DataDirs) -> PathBuf {
    store::dir(dirs).join(PENDING_FILE)
}

/// What waits. A file that does not read is set aside: nothing is put back on the strength of it.
fn load(dirs: &DataDirs) -> Result<Vec<Pending>> {
    let p = path(dirs);
    match crate::util::read_json::<File>(&p) {
        Ok(Some(f)) if f.format == FORMAT => Ok(f.restores),
        Ok(Some(_)) => Err(Error::new(ErrorCode::Unsupported, format!("{}: written by another Kiln version; it is left as it is", p.display()))),
        Ok(None) => Ok(Vec::new()),
        Err(e) if e.code == ErrorCode::Parse => {
            let _ = std::fs::rename(&p, crate::util::with_suffix(&p, ".unreadable"));
            Ok(Vec::new())
        }
        Err(e) => Err(e),
    }
}

fn save(dirs: &DataDirs, restores: Vec<Pending>) -> Result<()> {
    let p = path(dirs);
    if restores.is_empty() {
        return match std::fs::remove_file(&p) {
            Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(store::io_error(&p, e)),
            _ => Ok(()),
        };
    }
    let mut text = serde_json::to_vec_pretty(&File { format: FORMAT, restores })?;
    text.push(b'\n');
    crate::util::write_atomic_durable(&p, &text)
}

/// What still waits of the set of exactly this version.
pub(super) fn waiting(dirs: &DataDirs, profile: &str, v: &Version) -> Option<Pending> {
    load(dirs).ok()?.into_iter().find(|p| p.profile == profile && p.version == *v)
}

/// The sets something waits for: clean up keeps them.
pub(super) fn referenced(dirs: &DataDirs) -> HashSet<(String, u32)> {
    load(dirs).unwrap_or_default().into_iter().map(|p| (p.batch, p.n)).collect()
}

/// A batch is dropped: nothing waits for it any more.
pub(super) fn forget_batch(dirs: &DataDirs, batch: &str) -> Result<()> {
    let mut all = load(dirs)?;
    let had = all.len();
    all.retain(|p| p.batch != batch);
    if all.len() == had { Ok(()) } else { save(dirs, all) }
}

fn lists(p: &Profile, v: &Version) -> bool {
    p.mods.list(v.kind).iter().any(|m| m.id == v.id && m.version == v.version && m.hash == v.hash)
}

// ------------------------------------------------------------------------------------------------ follow

/// What [`follow`] did, until the profile is saved ([`Follow::commit`]) or not ([`Follow::abort`]).
pub(crate) struct Follow {
    dirs: DataDirs,
    profile: String,
    /// The copy of the sets that were in use.
    captured: Option<String>,
    /// `pending.json` as it was, when this changed it.
    was: Option<Vec<Pending>>,
    notes: Vec<String>,
    failed: Option<Error>,
    /// A version changed and copies exist: the older ones go once the profile is saved.
    prune: bool,
}

impl Follow {
    fn none(dirs: &DataDirs, profile: &str) -> Follow {
        Follow { dirs: dirs.clone(), profile: profile.to_string(), captured: None, was: None, notes: Vec::new(), failed: None, prune: false }
    }

    /// Why the sets could not follow: nothing waits then, and everything stays as it is.
    pub(crate) fn failure(&self) -> Option<&Error> {
        self.failed.as_ref()
    }

    /// The profile is saved. -> sentences for the player.
    pub(crate) fn commit(mut self) -> Vec<String> {
        let mut notes = std::mem::take(&mut self.notes);
        if self.was.is_some() {
            notes.extend(apply(&self.dirs, &self.profile, None, &|g| scope::runs(&self.dirs, g)));
        }
        // only now: a switch that did not happen must leave the older copies as they were
        if self.prune {
            super::prune(&self.dirs);
        }
        notes
    }

    /// The profile was not saved.
    pub(crate) fn abort(self) {
        let Some(was) = self.was else { return };
        let Ok(_lock) = store::lock(&self.dirs) else { return };
        let _ = save(&self.dirs, was);
        if let Some(batch) = &self.captured {
            let _ = store::remove(&self.dirs, batch);
        }
    }
}

impl kiln_manage::updates::Follow for Follow {
    fn failure(&self) -> Option<&Error> {
        Follow::failure(self)
    }

    fn commit(self: Box<Self>) -> Vec<String> {
        Follow::commit(*self)
    }

    fn abort(self: Box<Self>) {
        Follow::abort(*self)
    }
}

/// Before `after` is saved, for the entries whose version `changes` (before, after): every version that comes back to a
/// set of its own gets it queued, after the set in use is copied. `data_from_before`: mods (`<kind>/<id>`) whose data
/// comes back too.
pub(crate) fn follow(dirs: &DataDirs, after: &Profile, changes: &[(ModKind, ProfileMod, ProfileMod)], data_from_before: &[String]) -> Follow {
    // nothing was ever copied: nothing can come back
    if (changes.is_empty() && data_from_before.is_empty()) || !store::dir(dirs).is_dir() {
        return Follow::none(dirs, &after.id);
    }
    let mut out = Follow::none(dirs, &after.id);
    out.prune = true;
    if let Err(e) = queue(dirs, after, changes, data_from_before, &mut out) {
        out.notes = vec![format!("Kiln could not keep a copy of the settings in use, so it leaves them as they are: {}", e.message)];
        out.was = None;
        out.failed = Some(e);
    }
    out
}

struct Coming {
    set: Set,
    batch: String,
    swap: bool,
    holds: Version,
    /// Nothing of the settings or the files beside the mod has to go back (only the data does).
    settings_stay: bool,
    beside_done: Vec<String>,
}

fn queue(dirs: &DataDirs, after: &Profile, changes: &[(ModKind, ProfileMod, ProfileMod)], data_from_before: &[String],
         out: &mut Follow) -> Result<()> {
    let _lock = store::lock(dirs)?;
    let was = load(dirs)?;
    let mut waiting = was.clone();
    let mut coming: Vec<Coming> = Vec::new();
    let mut requests = Vec::new();
    let mut stale = false;
    let version = |kind: ModKind, m: &ProfileMod| Version { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let mut moves: Vec<(Version, Version)> = changes.iter().map(|(kind, from, to)| (version(*kind, from), version(*kind, to))).collect();
    // a mod that is on its old version already, whose data is asked for: only that goes back
    for kind in ModKind::ALL {
        for m in after.mods.list(kind) {
            if data_from_before.contains(&super::key(kind, &m.id)) && !moves.iter().any(|(_, to)| to.kind == kind && to.id == m.id) {
                moves.push((version(kind, m), version(kind, m)));
            }
        }
    }
    for (from, to) in moves {
        let data_only = from == to;
        if data_only && !store::latest(dirs, after, &to).is_some_and(|(_, s)| s.data_state == store::DataState::Copied) {
            continue;
        }
        // it stays written down until the profile is saved: the change may still be cut off
        let old = waiting.iter().find(|p| p.profile == after.id && p.version == from).cloned();
        stale |= old.is_some();
        let carry = old.as_ref().filter(|p| p.config_done).map(|p| (p.batch.clone(), p.n));
        let settings_stay = data_only && old.as_ref().is_none_or(|p| p.config_done);
        let beside_done = old.as_ref().filter(|_| data_only).map(|p| p.beside_done.clone());
        // whose settings the folders hold now, and whether they are a mix of two versions'
        let (mut holds, mut loose) = (from.clone(), false);
        if let Some(p) = old.filter(|p| !p.config_done || (p.data && !p.data_done)) {
            if p.started {
                loose = true;
            } else if !p.config_done {
                // nothing of the waiting set was written: they are still the version's before it
                holds = p.holds.unwrap_or(holds);
            }
        }
        let Some((batch, set)) = store::latest(dirs, after, &to) else { continue };
        if !data_only && holds == to && !loose {
            continue; // the folders hold them already
        }
        let asked = data_from_before.contains(&super::key(to.kind, &to.id)) || (!data_only && set.data_swapped);
        let swap = asked && set.data_state == store::DataState::Copied;
        if asked && !swap {
            out.notes.push(format!("{}: there is no copy of its data from before, so today's data stays.", to.id));
        }
        requests.push(Request { version: holds.clone(), data: if swap { Data::All } else { Data::UpToLimit },
            note: if loose { Note::Loose } else { Note::SetAside }, settings_from: None, data_from: None, carry_beside: carry });
        let beside_done = beside_done.unwrap_or_else(|| {
            if settings_stay { store::games_of_set(&set).into_iter().cloned().collect() } else { Vec::new() }
        });
        coming.push(Coming { set, batch, swap, holds, settings_stay, beside_done });
    }
    if coming.is_empty() {
        // [`Follow::commit`] drops what waited for the version that goes
        out.was = stale.then_some(was);
        return Ok(());
    }
    let named: Vec<PathBuf> = coming.iter().flat_map(|c| c.set.games()).collect();
    let games = scope::games(dirs, &after.id, &named);
    let made = store::capture(dirs, after, &games, &requests)?;
    out.captured = Some(made.batch.clone());
    out.notes.extend(made.notes);
    let held = store::load(dirs, &made.batch).map(|b| b.sets).unwrap_or_default();
    for c in coming {
        let v = c.set.version.clone();
        let Some(mine) = held.iter().find(|s| s.version.kind == v.kind && s.version.id == v.id) else {
            return Err(Error::new(ErrorCode::Io, format!("The copy of {} did not read back.", v.id)));
        };
        if c.swap {
            // (for data alone the copy is of the same version: nothing pairs its data with a later return)
            if c.holds != v {
                store::update(dirs, &made.batch, mine.n, |s| s.data_swapped = true)?;
            }
        } else if data_differs(dirs, after, &games, &c.set) {
            store::update(dirs, &c.batch, c.set.n, |s| s.data_unused = true)?;
        }
        let seen = seen_of(dirs, &after.id, &games, &made.batch, mine, &v);
        waiting.retain(|p| !(p.profile == after.id && p.version == v));
        waiting.push(Pending { profile: after.id.clone(), version: v, batch: c.batch, n: c.set.n, data: c.swap, config_done: c.settings_stay,
            data_done: false, beside_done: c.beside_done, seen, holds: Some(c.holds), started: false });
    }
    save(dirs, waiting)?;
    out.was = Some(was);
    Ok(())
}

fn config_key(rel: &str) -> String {
    format!("c:{}", rel.to_ascii_lowercase())
}

fn beside_key(game: &str, rel: &str) -> String {
    format!("b:{game}|{rel}")
}

fn data_key(place: &scope::Place, rel: &str) -> String {
    format!("d:{}|{}", serde_json::to_string(place).unwrap_or_default(), rel.to_ascii_lowercase())
}

fn value_hash(v: &serde_json::Value) -> String {
    crate::hash::sha256_hex(&serde_json::to_vec(v).unwrap_or_default())
}

fn image(path: &Path) -> Option<String> {
    store::sha(path).ok()
}

/// The data folders as they are differ from the copy in `set`.
pub(super) fn data_differs(dirs: &DataDirs, profile: &Profile, games: &[PathBuf], set: &Set) -> bool {
    if set.data_state != store::DataState::Copied {
        return false;
    }
    set.data.iter().any(|d| {
        let (root, at) = d.place.path(dirs, &profile.id, &d.folder);
        let now: BTreeMap<String, Option<String>> = scope::data_files(&root, &at, &mut Vec::new()).into_iter()
            .map(|(rel, p)| (rel, image(&p))).collect();
        let then: BTreeMap<String, Option<String>> = d.files.iter().map(|f| (f.path.clone(), Some(f.sha256.clone()))).collect();
        now != then
    }) || scope::data_folders(dirs, profile, games, &set.version.id).iter()
        .any(|f| !set.data.iter().any(|d| d.place == f.place && d.folder == f.folder))
}

/// What putting `v` back may replace or remove: the contents the copy `held` (just made of the folders) has, and in a
/// game what Kiln itself last wrote there.
fn seen_of(dirs: &DataDirs, profile: &str, games: &[PathBuf], batch: &str, held: &Set, v: &Version) -> BTreeMap<String, BTreeSet<String>> {
    let mut seen: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut see = |key: String, hash: String| {
        seen.entry(key).or_default().insert(hash);
    };
    let at = store::set_dir(dirs, batch, held.n);
    for f in &held.config {
        see(config_key(&f.path), f.sha256.clone());
    }
    for (i, rel) in held.other.iter().enumerate() {
        if let Some(h) = image(&at.join("other").join(i.to_string()).join(rel)) {
            see(config_key(rel), h);
        }
    }
    if let Some(e) = &held.entry {
        see("e:".into(), value_hash(&e.value));
    }
    for b in &held.beside {
        see(beside_key(&b.game, &b.file.path), b.file.sha256.clone());
    }
    for d in &held.data {
        for f in &d.files {
            see(data_key(&d.place, &f.path), f.sha256.clone());
        }
    }
    let owners = Owners::read(dirs, profile, games).with(v.kind, &v.id);
    for game in games {
        let Some(record) = store::sync_record(dirs, profile, game) else { continue };
        for (rel, hash) in &record {
            if owners.owns(v.kind, &v.id, rel) {
                see(config_key(rel), hash.clone());
            }
        }
        // a side of Shroudtopia's shared file that is still as Kiln wrote it
        let shared = scope::copy_config(game, profile).join(SHARED);
        if v.kind == ModKind::Shroudtopia
            && record.get(SHARED).is_some_and(|h| image(&shared).as_ref() == Some(h))
            && let Some((_, value)) = shared_value(&shared, &v.id)
        {
            see("e:".into(), value_hash(&value));
        }
    }
    seen
}

// ------------------------------------------------------------------------------------------------ apply

#[derive(Default)]
struct Outcome {
    written: u32,
    removed: u32,
    kept: Vec<String>,
    failed: Vec<String>,
}

/// Writes the set's copy `source` over `target`, unless what is there changed since it was queued.
fn put(root: &Path, target: &Path, source: &Path, want: &str, seen: Option<&BTreeSet<String>>, shipped: Option<&str>, out: &mut Outcome) {
    let written = (|| -> Result<()> {
        crate::engine_mods::refuse_symlink_path(root, target)?;
        let now = match std::fs::symlink_metadata(target) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
            Err(e) => return Err(store::io_error(target, e)),
            Ok(_) => Some(store::sha(target)?),
        };
        if now.as_deref() == Some(want) {
            return Ok(());
        }
        if let Some(now) = now.as_deref()
            && !seen.is_some_and(|s| s.contains(now))
            && shipped != Some(now)
        {
            out.kept.push(target.display().to_string());
            return Ok(());
        }
        crate::util::copy_atomic_exclusive(source, target)?;
        out.written += 1;
        store::crash_point(Step::Restored);
        Ok(())
    })();
    if let Err(e) = written {
        out.failed.push(e.message);
    }
}

/// Removes a file the set does not have, when it is still what it was when the set was queued.
fn take_away(root: &Path, target: &Path, seen: &BTreeSet<String>, out: &mut Outcome) {
    if crate::engine_mods::refuse_symlink_path(root, target).is_err() || !image(target).is_some_and(|h| seen.contains(&h)) {
        return;
    }
    match std::fs::remove_file(target) {
        Ok(()) => out.removed += 1,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => out.failed.push(store::io_error(target, e).message),
    }
}

fn shared_value(file: &Path, id: &str) -> Option<(serde_json::Value, serde_json::Value)> {
    let doc: serde_json::Value = serde_json::from_str(&crate::manifest::decode_text(&std::fs::read(file).ok()?)).ok()?;
    let value = doc.get("mods")?.as_object()?.iter().find(|(k, _)| k.eq_ignore_ascii_case(id))?.1.clone();
    Some((doc, value))
}

fn put_entry(root: &ConfigRoot, entry: &store::SharedEntry, seen: Option<&BTreeSet<String>>, out: &mut Outcome) {
    let file = root.path.join(SHARED);
    let written = (|| -> Result<()> {
        crate::engine_mods::refuse_symlink_path(&root.root, &file)?;
        let mut doc: serde_json::Value = match std::fs::read(&file) {
            Ok(b) => serde_json::from_str(&crate::manifest::decode_text(&b))
                .map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", file.display())))?,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => serde_json::json!({}),
            Err(e) => return Err(store::io_error(&file, e)),
        };
        let Some(mods) = doc.as_object_mut().map(|d| d.entry("mods").or_insert_with(|| serde_json::json!({})))
            .and_then(serde_json::Value::as_object_mut) else {
            return Err(Error::new(ErrorCode::Schema, format!("{}: it has no list of mods", file.display())));
        };
        let key = mods.keys().find(|k| k.eq_ignore_ascii_case(&entry.key)).cloned().unwrap_or_else(|| entry.key.clone());
        match mods.get(&key) {
            Some(now) if *now == entry.value => return Ok(()),
            Some(now) if !seen.is_some_and(|s| s.contains(&value_hash(now))) => {
                out.kept.push(format!("{} ({key})", file.display()));
                return Ok(());
            }
            _ => {}
        }
        mods.insert(key, entry.value.clone());
        let mut text = serde_json::to_vec_pretty(&doc)?;
        text.push(b'\n');
        crate::util::write_atomic_durable_exclusive(&file, &text)?;
        out.written += 1;
        Ok(())
    })();
    if let Err(e) = written {
        out.failed.push(e.message);
    }
}

fn put_config(dirs: &DataDirs, p: &Pending, set: &Set, games: &[PathBuf], out: &mut Outcome) {
    let at = store::set_dir(dirs, &p.batch, p.n).join("config");
    let have: BTreeSet<String> = set.config.iter().map(|f| config_key(&f.path)).collect();
    for root in scope::config_roots(dirs, &p.profile, games) {
        for (rel, path) in scope::config_files(&root, &mut Vec::new()) {
            let key = config_key(&rel);
            if let Some(seen) = p.seen.get(&key).filter(|_| !have.contains(&key)) {
                take_away(&root.root, &path, seen, out);
            }
        }
        for f in &set.config {
            put(&root.root, &root.path.join(&f.path), &at.join(&f.path), &f.sha256, p.seen.get(&config_key(&f.path)), None, out);
        }
        if let Some(entry) = &set.entry {
            put_entry(&root, entry, p.seen.get("e:"), out);
        }
    }
}

/// -> false: a game folder is not there (a drive that is not connected), so its part still waits.
fn put_data(dirs: &DataDirs, p: &Pending, set: &Set, out: &mut Outcome) -> bool {
    let mut all = true;
    for (i, d) in set.data.iter().enumerate() {
        let (root, folder) = d.place.path(dirs, &p.profile, &d.folder);
        if d.place.game().is_some_and(|g| !g.is_dir()) {
            all = false;
            continue;
        }
        let at = store::set_dir(dirs, &p.batch, p.n).join("data").join(i.to_string());
        let have: BTreeSet<String> = d.files.iter().map(|f| f.path.to_ascii_lowercase()).collect();
        for (rel, path) in scope::data_files(&root, &folder, &mut Vec::new()) {
            if !have.contains(&rel.to_ascii_lowercase())
                && let Some(seen) = p.seen.get(&data_key(&d.place, &rel))
            {
                take_away(&root, &path, seen, out);
            }
        }
        for f in &d.files {
            put(&root, &folder.join(&f.path), &at.join(&f.path), &f.sha256, p.seen.get(&data_key(&d.place, &f.path)), None, out);
        }
    }
    all
}

/// The files beside the mod in `game`, into the copy of its version there. -> false: that copy is not there (yet).
fn put_beside(dirs: &DataDirs, p: &Pending, set: &Set, game: &Path, out: &mut Outcome) -> bool {
    let here: Vec<&store::Beside> = set.beside.iter().filter(|b| scope::same(Path::new(&b.game), game)).collect();
    if here.is_empty() {
        return true;
    }
    let v = &p.version;
    let placed: Vec<String> = crate::kept::copies_of(game, v.kind, &v.id, &v.version, &v.hash).into_iter().map(|(_, rel)| rel).collect();
    let shipped: BTreeMap<String, String> = crate::library::path_of(dirs, &v.library()).ok().filter(|d| d.is_dir())
        .and_then(|d| crate::hash::dir_records(&d).ok())
        .map(|r| r.into_iter().map(|f| (f.path, f.sha256)).collect()).unwrap_or_default();
    let mut all = true;
    for b in here {
        if crate::bundle::safe_rel_path(&b.file.path).is_err() {
            continue;
        }
        // the folder of the mod's copy the file belongs in: a placed one, or copy mode's kiln/profiles/<pid>/<kind>/<name>
        let copy = placed.iter().find(|c| b.file.path.starts_with(&format!("{c}/"))).cloned().or_else(|| {
            let parts: Vec<&str> = b.file.path.split('/').collect();
            (parts.len() > 5 && parts[..2] == ["kiln", "profiles"]).then(|| parts[..5].join("/"))
        });
        let Some(copy) = copy.filter(|c| game.join(c).is_dir()) else {
            all = false;
            continue;
        };
        let rel = &b.file.path[copy.len() + 1..];
        put(game, &game.join(&b.file.path), &store::beside_at(dirs, &p.batch, set, b), &b.file.sha256,
            p.seen.get(&beside_key(&b.game, &b.file.path)), shipped.get(rel).map(String::as_str), out);
    }
    all
}

/// Puts back what waits for `profile`. `placed`: the game an activation just wrote it into (the files beside its mods
/// can go back there). `running`: does a game run in that folder. -> sentences for the player.
pub(super) fn apply(dirs: &DataDirs, profile: &str, placed: Option<&Path>, running: &dyn Fn(&Path) -> bool) -> Vec<String> {
    if !path(dirs).is_file() {
        return Vec::new();
    }
    match apply_locked(dirs, profile, placed, running) {
        Ok(notes) => notes,
        Err(e) => vec![format!("Kiln could not put the earlier settings back yet: {} It tries again at the next Play.", e.message)],
    }
}

fn apply_locked(dirs: &DataDirs, profile_id: &str, placed: Option<&Path>, running: &dyn Fn(&Path) -> bool) -> Result<Vec<String>> {
    let _lock = store::lock(dirs)?;
    let mut all = load(dirs)?;
    let had = all.clone();
    let profile = match crate::profile::get(dirs, profile_id) {
        Ok(p) => p,
        Err(e) if e.code == ErrorCode::NotFound => {
            all.retain(|p| p.profile != profile_id);
            save(dirs, all)?;
            return Ok(Vec::new());
        }
        Err(e) => return Err(e),
    };
    let sets: Vec<Option<Set>> = all.iter()
        .map(|p| if p.profile == profile_id && lists(&profile, &p.version) { store::set(dirs, &profile, &p.batch, p.n) } else { None }).collect();
    let given: Vec<PathBuf> = placed.iter().map(|p| p.to_path_buf()).chain(sets.iter().flatten().flat_map(Set::games)).collect();
    let games = scope::games(dirs, profile_id, &given);
    // a launcher's config folder is live for a running game too: nothing of it is written then
    let busy = games.iter().any(|g| running(g));
    if !busy && all.iter().any(|p| p.profile == profile_id && !p.started && lists(&profile, &p.version)) {
        // said before the first write: a change of version meanwhile then knows the folders may hold a mix
        for p in all.iter_mut().filter(|p| p.profile == profile_id && lists(&profile, &p.version)) {
            p.started = true;
        }
        save(dirs, all.clone())?;
    }
    let mut notes = Vec::new();
    let mut left = Vec::new();
    for (mut p, set) in all.into_iter().zip(sets) {
        if p.profile != profile_id {
            left.push(p);
            continue;
        }
        if !lists(&profile, &p.version) {
            continue; // the profile moved on
        }
        let Some(set) = set else {
            notes.push(format!("{}: the copy of its settings from before is gone, so it keeps the settings it has.", p.version.id));
            continue;
        };
        let mut out = Outcome::default();
        if !busy && !p.config_done {
            put_config(dirs, &p, &set, &games, &mut out);
            p.config_done = out.failed.is_empty();
        }
        let settings = out.written + out.removed;
        if !busy && p.data && !p.data_done {
            let failed = out.failed.len();
            p.data_done = put_data(dirs, &p, &set, &mut out) && out.failed.len() == failed;
        }
        if let Some(game) = placed
            && !p.beside_done.iter().any(|g| scope::same(Path::new(g), game))
        {
            let failed = out.failed.len();
            if put_beside(dirs, &p, &set, game, &mut out) && out.failed.len() == failed {
                p.beside_done.push(game.display().to_string());
            }
        }
        let (id, version) = (&p.version.id, &p.version.version);
        if out.written + out.removed > 0 {
            notes.push(match (settings > 0, p.data_done) {
                (true, true) => format!("{id} {version} has its own settings and data again."),
                (false, true) => format!("{id} {version} has its data from before again."),
                _ => format!("{id} {version} has its own settings again."),
            });
        }
        if !out.kept.is_empty() {
            notes.push(format!("{id}: Kiln kept your later change in {}.", out.kept.join(", ")));
        }
        notes.extend(out.failed.iter().map(|f| format!("{id}: not everything is back yet. {f} Kiln tries again at the next Play.")));
        let beside_left = store::games_of_set(&set).iter().any(|g| Path::new(g).is_dir()
            && !p.beside_done.iter().any(|d| scope::same(Path::new(d), Path::new(g))));
        if !p.config_done || (p.data && !p.data_done) || beside_left {
            left.push(p);
        }
    }
    if left != had {
        save(dirs, left)?;
    }
    Ok(notes)
}

/// After an activation placed `profile` in `game` ([`crate::kept::restore_after_place`]): what waits for it goes back.
pub(crate) fn after_place(dirs: &DataDirs, profile: &Profile, game: &Path) -> Vec<String> {
    apply(dirs, &profile.id, Some(game), &|g| !scope::same(g, game) && scope::runs(dirs, g))
}
