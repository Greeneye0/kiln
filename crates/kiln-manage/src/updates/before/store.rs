//! The sets on disk, `<data>/updates/before/<batch>/`: `batch.json` and, per set `<n>/`, `config/`, `beside/<game>/`
//! and `data/<folder>/` with each file at its own path (a player can read them by hand), and `other/` with the losing
//! side of a settings file that differed between the launcher's copy and the game's.
//!
//! A batch is made in a staging folder and renamed into place when it is whole: it is there completely or not at all.

use super::scope::{self, Place};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::Profile;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::path::{Path, PathBuf};

const FORMAT: u32 = 1;
const BATCH_FILE: &str = "batch.json";
const LOCK_FILE: &str = ".lock";
const STAGE: &str = ".stage-";
const TRASH: &str = ".trash-";
/// The largest settings file copied, and the most settings one mod's set holds.
const MAX_SETTING: u64 = 16 * 1024 * 1024;
const MAX_SETTINGS: u64 = 64 * 1024 * 1024;

/// The points a copy or an Undo can be cut off at, for the tests that stop them there.
#[doc(hidden)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Step {
    /// A copy's files are in its staging folder, which has no final name yet.
    Copied,
    /// Undo wrote its journal; the profile is not saved.
    Journaled,
    /// The profile is saved; nothing is put back yet.
    Saved,
    /// One file is back.
    Restored,
    /// Everything is back; the history does not say so yet.
    PutBack,
}

thread_local! {
    static STOP: std::cell::Cell<Option<Step>> = const { std::cell::Cell::new(None) };
}

/// The next copy or Undo on this thread panics at `step`, as a crash would cut it off there.
#[doc(hidden)]
pub fn stop_for_tests(step: Option<Step>) {
    STOP.with(|s| s.set(step));
}

pub(super) fn crash_point(step: Step) {
    if STOP.with(|s| s.get()) == Some(step) {
        STOP.with(|s| s.set(None));
        panic!("injected crash at {step:?}");
    }
}

/// One version of one mod.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Version {
    pub kind: ModKind,
    pub id: String,
    pub version: String,
    pub hash: String,
}

impl Version {
    pub(super) fn of(kind: ModKind, r: &LibraryRef) -> Version {
        Version { kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone() }
    }

    pub(super) fn library(&self) -> LibraryRef {
        LibraryRef { kind: self.kind, id: self.id.clone(), version: self.version.clone(), hash: self.hash.clone() }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct FileRec {
    /// '/' separated, below the folder it is from.
    pub path: String,
    pub sha256: String,
    pub size: u64,
}

/// A file beside the mod: `path` is below the game folder `game`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Beside {
    pub game: String,
    #[serde(flatten)]
    pub file: FileRec,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct DataCopy {
    #[serde(flatten)]
    pub place: Place,
    pub folder: String,
    pub files: Vec<FileRec>,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum DataState {
    /// The mod had no data folder.
    #[default]
    None,
    Copied,
    /// Over [`super::DATA_COPY_LIMIT`]: no copy.
    TooBig,
}

/// The `settings` entry `mods.<key>` of Shroudtopia's shared file.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct SharedEntry {
    pub key: String,
    pub value: serde_json::Value,
}

/// The copy of one version's settings, files and data.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Set {
    pub n: u32,
    #[serde(flatten)]
    pub version: Version,
    /// Copied when the player went back from this version, or came back to another: the set that was in use until then.
    #[serde(default)]
    pub set_aside: bool,
    /// What the folders held while a set was only partly put back: kept, and never put back by itself.
    #[serde(default)]
    pub loose: bool,
    /// The player went back and kept today's data: this set's data was not put back, and stays here.
    #[serde(default)]
    pub data_unused: bool,
    /// The data was exchanged along with this set: when its version comes back, its data does too.
    #[serde(default)]
    pub data_swapped: bool,
    #[serde(default)]
    pub config: Vec<FileRec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entry: Option<SharedEntry>,
    #[serde(default)]
    pub beside: Vec<Beside>,
    #[serde(default)]
    pub data_state: DataState,
    #[serde(default)]
    pub data: Vec<DataCopy>,
    #[serde(default)]
    pub other: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Batch {
    pub format: u32,
    pub profile: String,
    /// When that profile was made: another one may get its id once it is deleted.
    #[serde(default)]
    pub created: String,
    pub at: String,
    pub sets: Vec<Set>,
}

/// What of a mod's data a set takes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Data {
    UpToLimit,
    All,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Note {
    Before,
    SetAside,
    /// [`Set::loose`]
    Loose,
}

pub(super) struct Request {
    pub version: Version,
    pub data: Data,
    pub note: Note,
    /// Take the settings and files beside the mod from this set (batch, n) instead of what the folders hold: it
    /// still waits to be put back.
    pub settings_from: Option<(String, u32)>,
    /// The same for the data.
    pub data_from: Option<(String, u32)>,
    /// Add this set's files beside the mod that are not there: they wait for the mod's copy in a game.
    pub carry_beside: Option<(String, u32)>,
}

impl Batch {
    pub(super) fn is_of(&self, profile: &Profile) -> bool {
        self.profile == profile.id && self.created == profile.created
    }
}

impl Set {
    /// The game folders the set has files of. The profile need not be loaded there any more.
    pub(super) fn games(&self) -> Vec<PathBuf> {
        games_of_set(self).into_iter().map(PathBuf::from).chain(self.data.iter().filter_map(|d| d.place.game().map(Path::to_path_buf)))
            .filter(|g| g.is_dir()).collect()
    }
}

pub(super) struct Made {
    pub batch: String,
    pub too_big: Vec<String>,
    pub notes: Vec<String>,
}

pub(super) fn dir(dirs: &DataDirs) -> PathBuf {
    crate::updates::root_of(dirs).join("before")
}

pub(super) fn set_dir(dirs: &DataDirs, batch: &str, n: u32) -> PathBuf {
    dir(dirs).join(batch).join(n.to_string())
}

/// Serializes changes of the sets and of what waits, between threads and launcher processes.
pub(super) fn lock(dirs: &DataDirs) -> Result<crate::util::LockedFile> {
    let root = dir(dirs);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &root)?;
    std::fs::create_dir_all(&root).map_err(|e| io_error(&root, e))?;
    let path = root.join(LOCK_FILE);
    let f = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(&path).map_err(|e| io_error(&path, e))?;
    f.lock().map_err(|e| io_error(&path, e))?;
    Ok(crate::util::LockedFile(f))
}

/// A file error as a sentence a player can act on.
pub(super) fn io_error(path: &Path, e: std::io::Error) -> Error {
    let code = e.raw_os_error();
    let full = if cfg!(windows) { matches!(code, Some(39 | 112)) } else { code == Some(28) };
    let held = cfg!(windows) && matches!(code, Some(32 | 33));
    let message = if held {
        format!("{} is open in another program, such as the game or an editor. Close that program, then try again.", path.display())
    } else if full {
        format!("The disk that holds {} is full. Free some space, then try again.", path.display())
    } else if e.kind() == std::io::ErrorKind::PermissionDenied {
        format!("Kiln is not allowed to open {} (is it read-only, or open in another program?).", path.display())
    } else {
        format!("{}: {e}", path.display())
    };
    Error::new(if e.kind() == std::io::ErrorKind::PermissionDenied { ErrorCode::Permission } else { ErrorCode::Io }, message)
}

fn mib(bytes: u64) -> String {
    format!("{:.0} MB", bytes as f64 / (1024.0 * 1024.0))
}

pub(super) fn sha(path: &Path) -> Result<String> {
    crate::hash::sha256_file(path).map(|(h, _)| h).map_err(|e| Error::new(e.code, format!("{}: {}", path.display(), e.message)))
}

// ------------------------------------------------------------------------------------------------ reading

/// Every batch that reads, the oldest first.
pub(super) fn batches(dirs: &DataDirs) -> Vec<(String, Batch)> {
    let mut names: Vec<String> = std::fs::read_dir(dir(dirs)).into_iter().flatten().flatten()
        .filter_map(|e| e.file_name().to_str().map(str::to_string))
        .filter(|n| !n.starts_with('.'))
        .collect();
    names.sort();
    names.into_iter().filter_map(|n| load(dirs, &n).map(|b| (n, b))).collect()
}

/// A batch by its name (None: gone, unreadable, or of another Kiln's format: left as it is).
pub(super) fn load(dirs: &DataDirs, batch: &str) -> Option<Batch> {
    if batch.is_empty() || batch.starts_with('.') || batch.contains(['/', '\\', ':']) {
        return None;
    }
    crate::util::read_json::<Batch>(&dir(dirs).join(batch).join(BATCH_FILE)).ok().flatten().filter(|b| b.format == FORMAT)
}

pub(super) fn set(dirs: &DataDirs, profile: &Profile, batch: &str, n: u32) -> Option<Set> {
    load(dirs, batch).filter(|b| b.is_of(profile))?.sets.into_iter().find(|s| s.n == n)
}

/// The newest set of a version in a profile that can be put back.
pub(super) fn latest(dirs: &DataDirs, profile: &Profile, v: &Version) -> Option<(String, Set)> {
    batches(dirs).into_iter().rev().filter(|(_, b)| b.is_of(profile))
        .find_map(|(name, b)| b.sets.into_iter().find(|s| !s.loose && s.version == *v).map(|s| (name, s)))
}

/// Writes a change of a batch's record.
pub(super) fn update(dirs: &DataDirs, batch: &str, n: u32, f: impl FnOnce(&mut Set)) -> Result<()> {
    let Some(mut b) = load(dirs, batch) else { return Ok(()) };
    let Some(s) = b.sets.iter_mut().find(|s| s.n == n) else { return Ok(()) };
    f(s);
    write_batch(&dir(dirs).join(batch), &b)
}

fn write_batch(folder: &Path, batch: &Batch) -> Result<()> {
    let mut text = serde_json::to_vec_pretty(batch)?;
    text.push(b'\n');
    crate::util::write_atomic_durable(&folder.join(BATCH_FILE), &text)
}

pub(super) fn remove(dirs: &DataDirs, batch: &str) -> Result<()> {
    if load(dirs, batch).is_none() && !dir(dirs).join(batch).is_dir() {
        return Ok(());
    }
    // renamed first: a stop leaves either the whole batch or a folder the next clean up removes
    let trash = dir(dirs).join(format!("{TRASH}{batch}"));
    let at = dir(dirs).join(batch);
    crate::durable::rename_dir(&at, &trash)?;
    std::fs::remove_dir_all(&trash).map_err(|e| io_error(&trash, e))
}

/// The sets beyond what Settings keeps go. Per mod and profile they are: the newest set of each of the newest earlier
/// versions ("Earlier versions to keep", one at least), the newest of the version in use, the newest one set aside, the
/// newest with data the player did not take, and what still waits to be put back. Also what a stop left half made. The
/// caller holds [`lock`].
pub(super) fn prune_locked(dirs: &DataDirs, referenced: &HashSet<(String, u32)>) -> Result<()> {
    for e in std::fs::read_dir(dir(dirs)).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with(STAGE) || name.starts_with(TRASH) {
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
    type Of = (String, String, ModKind, String);
    let keep = crate::kept::keep_count(dirs).max(1) as usize;
    let mut profiles: BTreeMap<String, Option<Profile>> = BTreeMap::new();
    let mut earlier: BTreeMap<Of, BTreeSet<(String, String)>> = BTreeMap::new();
    let mut in_use: BTreeSet<Of> = BTreeSet::new();
    let mut aside: BTreeSet<Of> = BTreeSet::new();
    let mut unused: BTreeSet<Of> = BTreeSet::new();
    let mut loose: BTreeSet<Of> = BTreeSet::new();
    for (name, mut batch) in batches(dirs).into_iter().rev() {
        let profile = profiles.entry(batch.profile.clone()).or_insert_with(|| crate::profile::get(dirs, &batch.profile).ok())
            .as_ref().filter(|p| batch.is_of(p));
        let mut gone = Vec::new();
        for s in &batch.sets {
            let k = (batch.profile.clone(), batch.created.clone(), s.version.kind, s.version.id.clone());
            let stays = if s.loose {
                // beside the count: it must not push out a set that can be put back
                loose.insert(k)
            } else {
                let used = profile.is_some_and(|p| p.mods.list(s.version.kind).iter()
                    .any(|m| m.id == s.version.id && m.version == s.version.version && m.hash == s.version.hash));
                let within = if used {
                    in_use.insert(k.clone())
                } else {
                    let versions = earlier.entry(k.clone()).or_default();
                    versions.insert((s.version.version.clone(), s.version.hash.clone())) && versions.len() <= keep
                };
                let first_aside = s.set_aside && aside.insert(k.clone());
                let first_unused = s.data_unused && unused.insert(k);
                within || first_aside || first_unused
            };
            if !stays && !referenced.contains(&(name.clone(), s.n)) {
                gone.push(s.n);
            }
        }
        if gone.is_empty() {
            continue;
        }
        batch.sets.retain(|s| !gone.contains(&s.n));
        if batch.sets.is_empty() {
            remove(dirs, &name)?;
            continue;
        }
        write_batch(&dir(dirs).join(&name), &batch)?;
        for n in gone {
            let _ = std::fs::remove_dir_all(set_dir(dirs, &name, n));
        }
    }
    Ok(())
}

// ------------------------------------------------------------------------------------------------ copying

/// Where a set's files come from, decided before anything is written.
#[derive(Default)]
struct Sources {
    config: Vec<(String, PathBuf)>,
    other: Vec<(String, PathBuf)>,
    beside: Vec<(String, String, PathBuf)>,
    data: Vec<(Place, String, Vec<(String, PathBuf)>)>,
    data_state: DataState,
    entry: Option<SharedEntry>,
}

/// A config file as the game would find it at its next start, and the other side of one the launcher and a game both
/// changed: what [`crate::profile::copy_back`] does, without writing anything.
pub(super) fn effective_config(dirs: &DataDirs, profile: &str, games: &[PathBuf], left: &mut Vec<String>)
                               -> (BTreeMap<String, PathBuf>, Vec<(String, PathBuf)>) {
    let roots = scope::config_roots(dirs, profile, games);
    let mut current: BTreeMap<String, PathBuf> = BTreeMap::new();
    let mut lost = Vec::new();
    for root in &roots {
        let files = scope::config_files(root, left);
        let Some(game) = &root.game else {
            current.extend(files);
            continue;
        };
        let record = sync_record(dirs, profile, game);
        for (rel, path) in files {
            let Some(mine) = current.get(&rel).cloned() else {
                // only the game has it: new there, or removed in the launcher while the game's copy stayed
                let removed = record.as_ref().is_some_and(|r| r.get(&rel).is_some_and(|b| sha(&path).is_ok_and(|h| h == *b)));
                if !removed {
                    current.insert(rel, path);
                }
                continue;
            };
            let (Ok(d), Ok(g)) = (sha(&mine), sha(&path)) else { continue };
            if d == g {
                continue;
            }
            let base = record.as_ref().map(|r| r.get(&rel));
            let game_changed = base.is_none_or(|b| b != Some(&g));
            let data_changed = base.is_none_or(|b| b != Some(&d));
            if !game_changed {
                continue;
            }
            if !data_changed {
                current.insert(rel, path);
                continue;
            }
            let time = |p: &Path| std::fs::metadata(p).and_then(|m| m.modified()).ok();
            if time(&path) > time(&mine) {
                lost.push((rel.clone(), mine));
                current.insert(rel, path);
            } else {
                lost.push((rel, path));
            }
        }
    }
    (current, lost)
}

/// What the game's config copy held when Kiln last copied it, by path.
pub(super) fn sync_record(dirs: &DataDirs, profile: &str, game: &Path) -> Option<BTreeMap<String, String>> {
    let id = crate::game::known(dirs).ok()?.into_iter().find(|g| scope::same(&g.path, game))?.id;
    let v: serde_json::Value = crate::util::read_json(&crate::profile::config_sync_record(dirs, profile, &id)).ok().flatten()?;
    Some(v.get("files")?.as_object()?.iter().filter_map(|(k, f)| Some((k.clone(), f.get("sha256")?.as_str()?.to_string()))).collect())
}

/// Where copy mode keeps a mod's copy in a game (`<game>/kiln/profiles/<pid>/<kind>/<name>`): the folder the game's
/// profile file names, else the one of its id.
fn profile_copy(game: &Path, profile: &str, v: &Version) -> PathBuf {
    let named = crate::profile::read_game_profile(game).ok().flatten().filter(|f| f.id == profile)
        .and_then(|f| f.mods.folders(v.kind).and_then(|l| l.iter().find(|m| m.id == v.id).map(|m| m.path.clone())))
        .filter(|p| p.starts_with("profiles/") && crate::bundle::safe_rel_path(p).is_ok());
    match named {
        Some(rel) => game.join(crate::paths::game::KILN).join(rel),
        None => game.join(crate::paths::game::COPY_PROFILES).join(profile).join(v.kind.as_str()).join(&v.id),
    }
}

/// The files beside a mod in its copies in the games: settings and logs that are not as the version shipped them.
fn beside_files(dirs: &DataDirs, profile: &str, games: &[PathBuf], v: &Version, left: &mut Vec<String>) -> Vec<(String, String, PathBuf)> {
    let mut out: Vec<(String, String, PathBuf)> = Vec::new();
    let below = |game: &Path, p: &Path| p.strip_prefix(game).ok().and_then(|r| r.to_str()).map(|r| r.replace('\\', "/"))
        .filter(|r| !r.is_empty() && crate::bundle::safe_rel_path(r).is_ok());
    for game in games {
        let mut copies: Vec<(PathBuf, BTreeMap<String, String>)> =
            crate::kept::copies_of(game, v.kind, &v.id, &v.version, &v.hash).into_iter().map(|(c, _)| (c.path, c.files)).collect();
        let copy = profile_copy(game, profile, v);
        if copy.is_dir() && !copies.iter().any(|(p, _)| *p == copy) {
            // what the version shipped there: the Library entry's own files
            let shipped = crate::library::path_of(dirs, &v.library()).ok().filter(|p| p.is_dir())
                .and_then(|p| crate::hash::dir_records(&p).ok())
                .map(|r| r.into_iter().map(|f| (f.path, f.sha256)).collect()).unwrap_or_default();
            copies.push((copy, shipped));
        }
        for (copy, shipped) in copies {
            let Some(rel_copy) = below(game, &copy) else { continue };
            for (rel, path) in scope::files(game, &copy, &|_| false, left) {
                if crate::kept::not_settings(&rel) || shipped.get(&rel).is_some_and(|h| sha(&path).is_ok_and(|now| now == *h)) {
                    continue;
                }
                let at = format!("{rel_copy}/{rel}");
                if !out.iter().any(|(g, r, _)| *g == game.display().to_string() && *r == at) {
                    out.push((game.display().to_string(), at, path));
                }
            }
        }
    }
    out
}

fn shared_entry(current: &BTreeMap<String, PathBuf>, id: &str) -> Option<SharedEntry> {
    let path = current.get("shroudtopia/shroudtopia.json")?;
    let v: serde_json::Value = serde_json::from_str(&crate::manifest::decode_text(&std::fs::read(path).ok()?)).ok()?;
    let (key, value) = v.get("mods")?.as_object()?.iter().find(|(k, _)| k.eq_ignore_ascii_case(id))?;
    Some(SharedEntry { key: key.clone(), value: value.clone() })
}

/// The files of a set that waits, as a new copy's sources.
fn from_set(dirs: &DataDirs, batch: &str, set: &Set) -> Sources {
    let at = set_dir(dirs, batch, set.n);
    let data = set.data.iter().enumerate().map(|(i, d)| (d.place.clone(), d.folder.clone(),
        d.files.iter().map(|f| (f.path.clone(), at.join("data").join(i.to_string()).join(&f.path))).collect())).collect();
    let games: Vec<&String> = games_of_set(set);
    Sources {
        config: set.config.iter().map(|f| (f.path.clone(), at.join("config").join(&f.path))).collect(),
        other: Vec::new(),
        beside: set.beside.iter().map(|b| {
            let g = games.iter().position(|g| **g == b.game).unwrap_or(0);
            (b.game.clone(), b.file.path.clone(), at.join("beside").join(g.to_string()).join(&b.file.path))
        }).collect(),
        data,
        data_state: set.data_state,
        entry: set.entry.clone(),
    }
}

/// The games of a set's files beside the mod, in the order their folders are numbered.
pub(super) fn games_of_set(set: &Set) -> Vec<&String> {
    let mut out: Vec<&String> = Vec::new();
    for b in &set.beside {
        if !out.contains(&&b.game) {
            out.push(&b.game);
        }
    }
    out
}

/// Where a set keeps one of its files beside the mod.
pub(super) fn beside_at(dirs: &DataDirs, batch: &str, set: &Set, b: &Beside) -> PathBuf {
    let g = games_of_set(set).iter().position(|g| **g == b.game).unwrap_or(0);
    set_dir(dirs, batch, set.n).join("beside").join(g.to_string()).join(&b.file.path)
}

fn size_of(path: &Path) -> u64 {
    std::fs::metadata(path).map_or(0, |m| m.len())
}

/// Copies one file into the staging folder; its record.
fn copy(from: &Path, to: &Path, rel: &str) -> Result<FileRec> {
    if let Some(parent) = to.parent() {
        std::fs::create_dir_all(parent).map_err(|e| io_error(parent, e))?;
    }
    let mut source = std::fs::File::open(from).map_err(|e| io_error(from, e))?;
    let mut out = std::fs::OpenOptions::new().write(true).create_new(true).open(to).map_err(|e| io_error(to, e))?;
    std::io::copy(&mut source, &mut out).map_err(|e| io_error(if e.kind() == std::io::ErrorKind::StorageFull { to } else { from }, e))?;
    drop(out);
    Ok(FileRec { path: rel.to_string(), sha256: sha(to)?, size: size_of(to) })
}

/// Makes one batch with a set per request: all of them, or nothing and an error. The caller holds [`lock`].
pub(super) fn capture(dirs: &DataDirs, profile: &Profile, games: &[PathBuf], requests: &[Request]) -> Result<Made> {
    let mut notes = Vec::new();
    let mut too_big = Vec::new();
    let mut owners = scope::Owners::read(dirs, &profile.id, games);
    for r in requests {
        owners = owners.with(r.version.kind, &r.version.id);
    }
    let mut left = Vec::new();
    let (current, lost) = effective_config(dirs, &profile.id, games, &mut left);
    let mut planned = Vec::new();
    for r in requests {
        let v = &r.version;
        let name = format!("{} {}", v.id, v.version);
        let stored = |of: &Option<(String, u32)>| of.as_ref().and_then(|(b, n)| set(dirs, profile, b, *n).map(|s| from_set(dirs, b, &s)));
        let carried = stored(&r.carry_beside).map(|s| s.beside);
        let data = stored(&r.data_from);
        let mut s = match stored(&r.settings_from) {
            Some(s) => s,
            None => {
                let mut s = Sources::default();
                let mut total = 0u64;
                for (rel, path) in &current {
                    if !owners.owns(v.kind, &v.id, rel) {
                        continue;
                    }
                    let size = size_of(path);
                    if size > MAX_SETTING || total.saturating_add(size) > MAX_SETTINGS {
                        notes.push(format!("{name}: {rel} is too large to copy ({}); it stays as it is.", mib(size)));
                        continue;
                    }
                    total += size;
                    s.config.push((rel.clone(), path.clone()));
                }
                s.other = lost.iter().filter(|(rel, _)| owners.owns(v.kind, &v.id, rel)).cloned().collect();
                if v.kind == ModKind::Shroudtopia {
                    s.entry = shared_entry(&current, &v.id);
                }
                for (game, rel, path) in beside_files(dirs, &profile.id, games, v, &mut left) {
                    if size_of(&path) > MAX_SETTING {
                        notes.push(format!("{name}: {rel} is too large to copy; it stays as it is."));
                        continue;
                    }
                    s.beside.push((game, rel, path));
                }
                s
            }
        };
        match data {
            Some(waiting) => (s.data, s.data_state) = (waiting.data, waiting.data_state),
            None => {
                let folders = scope::data_folders(dirs, profile, games, &v.id);
                s.data.clear();
                s.data_state = if folders.is_empty() {
                    DataState::None
                } else if r.data == Data::UpToLimit && folders.iter().any(|f| scope::over_limit(&f.path, super::DATA_COPY_LIMIT)) {
                    DataState::TooBig
                } else {
                    for f in &folders {
                        let files = scope::data_files(&f.root, &f.path, &mut left);
                        s.data.push((f.place.clone(), f.folder.clone(), files));
                    }
                    DataState::Copied
                };
            }
        }
        for file in carried.unwrap_or_default() {
            if !s.beside.iter().any(|(g, rel, _)| *g == file.0 && *rel == file.1) {
                s.beside.push(file);
            }
        }
        if s.data_state == DataState::TooBig {
            let key = super::key(v.kind, &v.id);
            notes.push(format!("{}: its own data is over {}, so there is no copy of it. It stays as it is.", v.id, mib(super::DATA_COPY_LIMIT)));
            too_big.push(key);
        }
        planned.push((r, s));
    }
    notes.extend(left);
    check_room(dirs, &planned)?;

    let root = dir(dirs);
    let tag = crate::hash::hex(&crate::util::random_bytes::<6>()?);
    let stage = root.join(format!("{STAGE}{tag}"));
    std::fs::create_dir(&stage).map_err(|e| io_error(&stage, e))?;
    let written = write_sets(&stage, &planned).and_then(|sets| {
        let batch = Batch { format: FORMAT, profile: profile.id.clone(), created: profile.created.clone(), at: crate::util::now_rfc3339(), sets };
        write_batch(&stage, &batch)?;
        crate::durable::flush_contents(&stage)?;
        // names sort by the time they were made
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_nanos());
        let name = format!("{nanos:024}-{tag}");
        crash_point(Step::Copied);
        crate::durable::rename_dir(&stage, &root.join(&name))?;
        Ok(name)
    });
    match written {
        Ok(batch) => Ok(Made { batch, too_big, notes }),
        Err(e) => {
            let _ = std::fs::remove_dir_all(&stage);
            Err(e)
        }
    }
}

/// Refused when the data folder's disk has no room for what is to be copied.
fn check_room(dirs: &DataDirs, planned: &[(&Request, Sources)]) -> Result<()> {
    let (mut bytes, mut files) = (0u64, 0u64);
    for (_, s) in planned {
        let paths = s.config.iter().map(|(_, p)| p).chain(s.other.iter().map(|(_, p)| p)).chain(s.beside.iter().map(|(_, _, p)| p))
            .chain(s.data.iter().flat_map(|(_, _, f)| f.iter().map(|(_, p)| p)));
        for p in paths {
            bytes = bytes.saturating_add(size_of(p));
            files += 1;
        }
    }
    if files == 0 {
        return Ok(());
    }
    let Some(space) = crate::kept::library_space(dirs) else { return Ok(()) };
    let need = crate::data_folder::needed_bytes(bytes, files, space.unit);
    if space.free < need {
        return Err(Error::new(ErrorCode::Io, format!("There is not enough free space to keep a copy of the mod's settings and data: {} free, {} needed. Free some space, then try again.",
            mib(space.free), mib(need))));
    }
    Ok(())
}

fn write_sets(stage: &Path, planned: &[(&Request, Sources)]) -> Result<Vec<Set>> {
    let mut sets = Vec::new();
    for (n, (r, s)) in planned.iter().enumerate() {
        let n = n as u32;
        let at = stage.join(n.to_string());
        std::fs::create_dir(&at).map_err(|e| io_error(&at, e))?;
        let config = s.config.iter().map(|(rel, p)| copy(p, &at.join("config").join(rel), rel)).collect::<Result<Vec<_>>>()?;
        let mut other = Vec::new();
        for (i, (rel, p)) in s.other.iter().enumerate() {
            copy(p, &at.join("other").join(i.to_string()).join(rel), rel)?;
            other.push(rel.clone());
        }
        let mut games: Vec<&String> = Vec::new();
        let mut beside = Vec::new();
        for (game, rel, p) in &s.beside {
            let g = games.iter().position(|g| *g == game).unwrap_or_else(|| {
                games.push(game);
                games.len() - 1
            });
            beside.push(Beside { game: game.clone(), file: copy(p, &at.join("beside").join(g.to_string()).join(rel), rel)? });
        }
        let mut data = Vec::new();
        for (i, (place, folder, files)) in s.data.iter().enumerate() {
            let files = files.iter().map(|(rel, p)| copy(p, &at.join("data").join(i.to_string()).join(rel), rel))
                .collect::<Result<Vec<_>>>()?;
            data.push(DataCopy { place: place.clone(), folder: folder.clone(), files });
        }
        sets.push(Set { n, version: r.version.clone(), set_aside: r.note == Note::SetAside, loose: r.note == Note::Loose, data_unused: false,
            data_swapped: false,
            config, entry: s.entry.clone(), beside, data_state: s.data_state, data, other });
    }
    Ok(sets)
}
