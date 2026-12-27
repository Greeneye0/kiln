//! Which files are a mod's, and where they are.
//!
//! A profile's config folder holds the settings of every mod side by side, so a name decides: `<id>.<ext>`,
//! `<id>-<anything>.<ext>`, the folder `<id>/`, and an engine's `<kind>/<id>.<ext>`, with their snapshots under
//! `.schema/`. **The longest mod id that fits wins** (`kiln-auto` never takes `kiln-auto-loot`'s files), among every mod
//! Kiln knows of: installed or not, here or in another profile. A snapshot that names its mod decides for its file.
//! Kiln's own files are nobody's. Names are compared without case, as the game reads them on Windows and under Proton.
//!
//! Links are never followed: a link inside a config or data folder is left alone, whatever it points at.

use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{DataDirMode, Profile};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

/// The unpacked content of a `.kiln` package inside a mod's data folder (Kiln.Host's cache): made again from the
/// package, so never copied, counted or removed.
pub(super) const CONTENT_CACHE: &str = ".kiln-content";

/// Folders of `kiln/data` that are Kiln's own, whatever a mod is called: worlds, characters, and what its services keep.
const DATA_RESERVED: [&str; 26] = ["kiln", "worlds", "worldtables", "characters", "saves", "savegame", "content", "boot-gamedata",
    "kiln-admin", "kiln-network", "kiln-players", "kiln-bases", "kiln-quests", "kiln-rules", "kiln-ui", "assets", "registry", "abilities",
    "skills", "spawn", "surfaces", "playeranim", "gamedata", "shroudlink", "blocks", "vfx"];

pub(super) fn data_reserved(id: &str) -> bool {
    let low = id.to_ascii_lowercase();
    DATA_RESERVED.contains(&low.as_str()) || low.starts_with("kiln.")
}

/// The kinds whose mods write Kiln's config files (`<configDir>/<id>.json` and beside it).
const CONFIG_KINDS: [ModKind; 4] = [ModKind::Kiln, ModKind::Native, ModKind::Plugin, ModKind::Shroudtopia];

// ------------------------------------------------------------------------------------------------ games

/// The game folders a profile's files can be in: those given and those it is loaded on, each once.
pub(super) fn games(dirs: &DataDirs, profile: &str, given: &[PathBuf]) -> Vec<PathBuf> {
    let mut out: Vec<PathBuf> = Vec::new();
    let loaded = crate::modpack::pack::games_of(dirs, profile).unwrap_or_default().into_iter().map(|g| g.path);
    for g in given.iter().cloned().chain(loaded) {
        if !out.iter().any(|o| same(o, &g)) {
            out.push(g);
        }
    }
    out
}

pub(super) fn same(a: &Path, b: &Path) -> bool {
    crate::steam::same_path(&crate::steam::canon(a), &crate::steam::canon(b))
}

/// Does a game run in this folder?
pub(super) fn runs(dirs: &DataDirs, game: &Path) -> bool {
    let known = crate::game::known(dirs).unwrap_or_default();
    let exe = known.iter().find(|g| same(&g.path, game)).map(|g| g.exe.clone()).unwrap_or_else(|| crate::game::CLIENT_EXE.into());
    let mut finder = crate::proc::Finder::default();
    crate::profile::running_process_with(game, &exe, |dir, exe| finder.check(dir, exe)).map_or_else(|e| crate::proc::table_unavailable(&e) || e.code == crate::ErrorCode::Canceled, |p| p.is_some())
}

// ------------------------------------------------------------------------------------------------ config folders

/// `<data>/profiles/<pid>/config`
pub(super) fn data_config(dirs: &DataDirs, profile: &str) -> PathBuf {
    dirs.profile(profile).join("config")
}

/// Copy mode's config folder in a game: `<game>/kiln/profiles/<pid>/config`.
pub(super) fn copy_config(game: &Path, profile: &str) -> PathBuf {
    game.join(crate::paths::game::COPY_PROFILES).join(profile).join("config")
}

/// One config folder of a profile. `root`: links are refused from here down.
pub(super) struct ConfigRoot {
    pub path: PathBuf,
    pub root: PathBuf,
    /// The game it is in (None: the data folder's own).
    pub game: Option<PathBuf>,
}

/// The data folder's config folder first, then each game's copy of it that is this profile's.
pub(super) fn config_roots(dirs: &DataDirs, profile: &str, games: &[PathBuf]) -> Vec<ConfigRoot> {
    let mut out = vec![ConfigRoot { path: data_config(dirs, profile), root: dirs.root.clone(), game: None }];
    for g in games {
        let path = copy_config(g, profile);
        if path.is_dir() && crate::engine_mods::refuse_symlink_path(g, &path).is_ok() && !foreign(dirs, profile, g) {
            out.push(ConfigRoot { path, root: g.clone(), game: Some(g.clone()) });
        }
    }
    out
}

/// Is the game's profile file of this id another data folder's? Its copy folder is then not ours.
fn foreign(dirs: &DataDirs, profile: &str, game: &Path) -> bool {
    let Some(install) = crate::game::known(dirs).unwrap_or_default().into_iter().find(|g| same(&g.path, game)) else { return false };
    matches!(crate::profile::game_profile_owner(dirs, &install), Ok(crate::profile::GameProfileOwner::Elsewhere { id, .. }) if id == profile)
}

/// A copy, a temporary file or a conflict's other side: never a mod's settings.
fn passing(name: &str) -> bool {
    let low = name.to_ascii_lowercase();
    low.ends_with(".tmp") || low.ends_with(".kiln-tmp") || low.contains(".conflict-")
}

/// The regular files below `dir` by their '/'-separated path. Links are not followed; what cannot be listed or named
/// is said in `left`. `skip(rel)` leaves a folder or a file out.
pub(super) fn files(root: &Path, dir: &Path, skip: &dyn Fn(&str) -> bool, left: &mut Vec<String>) -> Vec<(String, PathBuf)> {
    fn walk(dir: &Path, prefix: &str, depth: u32, skip: &dyn Fn(&str) -> bool, left: &mut Vec<String>, out: &mut Vec<(String, PathBuf)>) {
        let entries = match std::fs::read_dir(dir) {
            Ok(e) => e,
            Err(e) => {
                if e.kind() != std::io::ErrorKind::NotFound {
                    left.push(format!("{} could not be read ({e}).", dir.display()));
                }
                return;
            }
        };
        for e in entries.flatten() {
            let path = e.path();
            let Some(name) = e.file_name().to_str().map(str::to_string) else {
                left.push(format!("{} has a name Kiln cannot write down: it is left as it is.", path.display()));
                continue;
            };
            let rel = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            if skip(&rel) {
                continue;
            }
            let Ok(meta) = std::fs::symlink_metadata(&path) else { continue };
            if crate::quick::import_is_link(&meta) {
                left.push(format!("{} is a link: Kiln leaves it, and what it points to, alone.", path.display()));
            } else if crate::bundle::safe_rel_path(&rel).is_err() {
                left.push(format!("{} has a name Windows cannot write: it is left as it is.", path.display()));
            } else if meta.is_dir() {
                if depth < 32 {
                    walk(&path, &rel, depth + 1, skip, left, out);
                }
            } else if meta.is_file() {
                out.push((rel, path));
            }
        }
    }
    let mut out = Vec::new();
    match crate::engine_mods::refuse_symlink_path(root, dir) {
        Ok(()) if dir.is_dir() => walk(dir, "", 0, skip, left, &mut out),
        Ok(()) => {}
        Err(_) => left.push(format!("{} is a link: Kiln leaves it, and what it points to, alone.", dir.display())),
    }
    out.sort();
    out
}

/// The files of a config folder that could be a mod's (the same for every mod; [`Owners::owns`] says whose).
pub(super) fn config_files(root: &ConfigRoot, left: &mut Vec<String>) -> Vec<(String, PathBuf)> {
    files(&root.root, &root.path, &|rel| passing(rel.rsplit('/').next().unwrap_or(rel)), left)
}

// ------------------------------------------------------------------------------------------------ whose

/// Every mod id Kiln knows of, with the kinds it is known as, and the snapshots that name their file's mod.
#[derive(Default)]
pub(super) struct Owners {
    ids: BTreeMap<String, BTreeSet<Option<ModKind>>>,
    /// A values file without its extension (lower case) → the mod its snapshot names.
    schema: BTreeMap<String, String>,
}

fn stem(name: &str) -> &str {
    name.rsplit_once('.').filter(|(s, _)| !s.is_empty()).map_or(name, |(s, _)| s)
}

/// An engine's folder in a config folder (`emf/`, `eml/`, ...).
fn engine_folder(name: &str) -> Option<ModKind> {
    ModKind::parse(name).filter(|k| !matches!(k, ModKind::Kiln | ModKind::Native | ModKind::Plugin))
}

fn kiln_own(stem: &str) -> bool {
    crate::mod_settings::KILN_OWN.contains(&stem)
}

impl Owners {
    fn add(&mut self, id: &str, kind: Option<ModKind>) {
        let id = id.to_ascii_lowercase();
        if crate::manifest::is_mod_id(&id) {
            self.ids.entry(id).or_default().insert(kind);
        }
    }

    /// Everything that names a mod: the profiles, the Library, what has data or is dropped into a game, and the
    /// snapshots in the profile's config folders (a removed mod's settings stay, and so does who owns them).
    pub(super) fn read(dirs: &DataDirs, profile: &str, games: &[PathBuf]) -> Owners {
        let mut out = Owners::default();
        for p in crate::profile::list(dirs).unwrap_or_default() {
            let Ok(p) = crate::profile::get(dirs, &p.id) else { continue };
            for k in ModKind::ALL {
                for m in p.mods.list(k) {
                    out.add(&m.id, Some(k));
                }
            }
        }
        for k in ModKind::ALL {
            for (_, r) in crate::library::records(dirs, k) {
                out.add(&r.id, Some(k));
            }
        }
        let mut data_parents = vec![dirs.profile(profile).join("data")];
        for g in games {
            data_parents.push(g.join(crate::paths::game::DATA));
            data_parents.push(g.join(crate::paths::game::COPY_PROFILES).join(profile).join("data"));
            for (dir, kind) in [(crate::paths::game::DROPIN_KILN, ModKind::Kiln), (crate::paths::game::DROPIN_NATIVE, ModKind::Native),
                (crate::paths::game::DROPIN_PLUGIN, ModKind::Plugin)] {
                for e in std::fs::read_dir(g.join(dir)).into_iter().flatten().flatten() {
                    let name = e.file_name().to_string_lossy().into_owned();
                    let name = if name.to_ascii_lowercase().ends_with(".dll") || name.to_ascii_lowercase().ends_with(".kiln") { stem(&name) } else { &name };
                    out.add(name, Some(kind));
                }
            }
        }
        for parent in data_parents {
            for e in std::fs::read_dir(parent).into_iter().flatten().flatten() {
                let name = e.file_name().to_string_lossy().into_owned();
                if !data_reserved(&name) && e.path().is_dir() {
                    out.add(&name, None);
                }
            }
        }
        for root in config_roots(dirs, profile, games) {
            let mut left = Vec::new();
            for (rel, path) in config_files(&root, &mut left) {
                let low = rel.to_ascii_lowercase();
                if let Some((folder, _)) = low.split_once('/')
                    && !folder.starts_with('.') && engine_folder(folder).is_none()
                {
                    out.add(folder, None);
                }
                let Some(inner) = low.strip_prefix(".schema/") else { continue };
                let Some(m) = snapshot_mod(&path) else { continue };
                out.schema.insert(stem(inner).to_string(), m.clone());
                out.add(&m, None);
            }
        }
        out
    }

    /// Adds mods named elsewhere (the changes themselves).
    pub(super) fn with(mut self, kind: ModKind, id: &str) -> Owners {
        self.add(id, Some(kind));
        self
    }

    fn known_as(&self, id: &str, kinds: &[ModKind]) -> bool {
        self.ids.get(id).is_some_and(|k| k.iter().any(|k| k.is_none_or(|k| kinds.contains(&k))))
    }

    /// Is the config file `rel` the mod `kind`/`id`'s?
    pub(super) fn owns(&self, kind: ModKind, id: &str, rel: &str) -> bool {
        let id = id.to_ascii_lowercase();
        let low = rel.to_ascii_lowercase();
        let (snapshot, inner) = match low.strip_prefix(".schema/") {
            Some(inner) => (true, inner),
            None => (false, low.as_str()),
        };
        if !snapshot && !crate::settings_files::is_settings_extension(inner) && !inner.contains('/') {
            return false;
        }
        let parts: Vec<&str> = inner.split('/').collect();
        let file_stem = stem(parts.last().copied().unwrap_or_default());
        if parts.len() == 1 && kiln_own(file_stem) {
            return false;
        }
        if let Some(named) = self.schema.get(stem(inner)) {
            return *named == id && named != "kiln";
        }
        match parts.as_slice() {
            [_] => CONFIG_KINDS.contains(&kind) && !kiln_own(&id) && self.longest(file_stem) == Some(id.as_str()),
            [folder, rest @ ..] => match engine_folder(folder) {
                Some(engine) => engine == kind && rest.len() == 1 && file_stem == id
                    && !(engine == ModKind::Emf && ["emf_core", "lua"].contains(&file_stem))
                    && !(engine == ModKind::Shroudtopia && file_stem == "shroudtopia"),
                None => *folder == id && CONFIG_KINDS.contains(&kind),
            },
            [] => false,
        }
    }

    /// The longest known mod id a top-level file's stem belongs to: the stem itself, or a part of it before a `-`.
    fn longest(&self, stem: &str) -> Option<&str> {
        self.ids.keys()
            .filter(|i| self.known_as(i, &CONFIG_KINDS))
            .filter(|i| stem == i.as_str() || stem.strip_prefix(i.as_str()).is_some_and(|rest| rest.starts_with('-')))
            .max_by_key(|i| i.len())
            .map(String::as_str)
    }
}

/// The `mod` a config snapshot names.
fn snapshot_mod(path: &Path) -> Option<String> {
    if std::fs::metadata(path).ok()?.len() > 1024 * 1024 {
        return None;
    }
    let v: serde_json::Value = serde_json::from_str(&crate::manifest::decode_text(&std::fs::read(path).ok()?)).ok()?;
    Some(v.get("mod")?.as_str()?.to_ascii_lowercase())
}

// ------------------------------------------------------------------------------------------------ data

/// Where one data folder of a mod is.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(tag = "in", rename_all = "camelCase")]
pub(super) enum Place {
    /// `<data>/profiles/<pid>/data/<folder>`
    Profile,
    /// `<game>/kiln/profiles/<pid>/data/<folder>` (copy mode)
    Copy { game: String },
    /// `<game>/kiln/data/<folder>`
    Shared { game: String },
}

impl Place {
    /// (the folder that links are refused below, the data folder itself)
    pub(super) fn path(&self, dirs: &DataDirs, profile: &str, folder: &str) -> (PathBuf, PathBuf) {
        match self {
            Place::Profile => (dirs.root.clone(), dirs.profile(profile).join("data").join(folder)),
            Place::Copy { game } => (PathBuf::from(game), Path::new(game).join(crate::paths::game::COPY_PROFILES).join(profile).join("data").join(folder)),
            Place::Shared { game } => (PathBuf::from(game), Path::new(game).join(crate::paths::game::DATA).join(folder)),
        }
    }

    pub(super) fn game(&self) -> Option<&Path> {
        match self {
            Place::Profile => None,
            Place::Copy { game } | Place::Shared { game } => Some(Path::new(game)),
        }
    }
}

pub(super) struct DataFolder {
    pub place: Place,
    /// The folder's name as it is on disk.
    pub folder: String,
    pub root: PathBuf,
    pub path: PathBuf,
}

/// The data folders mod `id` has for this profile (those that are there).
pub(super) fn data_folders(dirs: &DataDirs, profile: &Profile, games: &[PathBuf], id: &str) -> Vec<DataFolder> {
    if data_reserved(id) || !crate::manifest::is_mod_id(id) {
        return Vec::new();
    }
    let mut places = Vec::new();
    match profile.data_dir {
        DataDirMode::Profile => {
            places.push(Place::Profile);
            places.extend(games.iter().map(|g| Place::Copy { game: g.display().to_string() }));
        }
        DataDirMode::Shared => places.extend(games.iter().map(|g| Place::Shared { game: g.display().to_string() })),
    }
    let mut out = Vec::new();
    for place in places {
        let (root, wanted) = place.path(dirs, &profile.id, id);
        let Some(parent) = wanted.parent() else { continue };
        for e in std::fs::read_dir(parent).into_iter().flatten().flatten() {
            let Some(folder) = e.file_name().to_str().map(str::to_string) else { continue };
            if folder.eq_ignore_ascii_case(id) && e.path().is_dir() {
                out.push(DataFolder { place: place.clone(), path: e.path(), folder, root: root.clone() });
            }
        }
    }
    out
}

/// The files of one data folder: everything but the package cache.
pub(super) fn data_files(root: &Path, path: &Path, left: &mut Vec<String>) -> Vec<(String, PathBuf)> {
    files(root, path, &|rel| rel.eq_ignore_ascii_case(CONTENT_CACHE) || rel.to_ascii_lowercase().ends_with(".kiln-tmp"), left)
}

pub(super) fn over_limit(path: &Path, limit: u64) -> bool {
    let mut left = limit;
    for (_, file) in data_files(path, path, &mut Vec::new()) {
        match left.checked_sub(std::fs::metadata(&file).map_or(0, |m| m.len())) {
            Some(rest) => left = rest,
            None => return true,
        }
    }
    false
}

#[cfg(test)]
mod tests {
    use super::*;

    fn owners(ids: &[(&str, ModKind)]) -> Owners {
        ids.iter().fold(Owners::default(), |o, (id, kind)| o.with(*kind, id))
    }

    #[test]
    fn the_longest_mod_id_that_fits_wins() {
        let o = owners(&[("kiln-auto", ModKind::Kiln), ("kiln-auto-loot", ModKind::Kiln), ("auto", ModKind::Kiln)]);
        let owner = |rel: &str| ["kiln-auto", "kiln-auto-loot", "auto"].iter().filter(|id| o.owns(ModKind::Kiln, id, rel)).copied().collect::<Vec<_>>();
        for (rel, want) in [("kiln-auto.json", "kiln-auto"), ("kiln-auto-server.json", "kiln-auto"), ("kiln-auto-loot.json", "kiln-auto-loot"),
            ("kiln-auto-loot-client.json", "kiln-auto-loot"), ("Kiln-Auto-Loot.JSON", "kiln-auto-loot"), ("kiln-auto/deep/er.json", "kiln-auto"),
            ("kiln-auto-loot/x.json", "kiln-auto-loot"), (".schema/kiln-auto-loot.json", "kiln-auto-loot"), ("auto-x.ini", "auto")] {
            assert_eq!(owner(rel), [want], "{rel}");
        }
        for rel in ["kiln-autofarm.json", "kiln-aut.json", "my-kiln-auto.json", "kiln-auto (copy).json", "kiln-auto.json.bak", "kiln-auto.dll",
            "kiln-auto_old.json", "kiln.json", "native.json", "chat.json", "other/kiln-auto.json"] {
            assert_eq!(owner(rel), Vec::<&str>::new(), "{rel}");
        }
    }

    #[test]
    fn engines_keep_to_their_folder_and_kiln_to_its_own() {
        let o = owners(&[("lua", ModKind::Emf), ("mage", ModKind::Emf), ("mage", ModKind::Kiln), ("chat", ModKind::Kiln), ("emf", ModKind::Kiln)]);
        assert!(o.owns(ModKind::Emf, "mage", "emf/mage.ini") && o.owns(ModKind::Emf, "mage", ".schema/emf/mage.json"));
        assert!(!o.owns(ModKind::Emf, "mage", "mage.json"), "the Kiln mod's");
        assert!(!o.owns(ModKind::Kiln, "mage", "emf/mage.ini") && o.owns(ModKind::Kiln, "mage", "mage.json"));
        assert!(!o.owns(ModKind::Emf, "lua", "emf/lua.ini"), "EMF's own");
        assert!(!o.owns(ModKind::Kiln, "chat", "chat.json"), "Kiln's own");
        assert!(!o.owns(ModKind::Kiln, "emf", "emf/mage.ini"), "a mod called like an engine's folder does not own the folder");
    }

    #[test]
    fn a_snapshot_that_names_its_mod_decides() {
        let mut o = owners(&[("sky", ModKind::Kiln), ("sky-moons", ModKind::Kiln)]);
        o.schema.insert("sky-moons".into(), "sky".into());
        assert!(o.owns(ModKind::Kiln, "sky", "sky-moons.json") && !o.owns(ModKind::Kiln, "sky-moons", "sky-moons.json"));
    }

    #[test]
    fn kilns_own_data_folders_are_no_mods() {
        for id in ["worlds", "Characters", "worldtables", "content", "boot-gamedata", "kiln-admin", "kiln-quests", "skills", "kiln.build", "kiln.terrain"] {
            assert!(data_reserved(id), "{id}");
        }
        for id in ["kiln-auto-loot", "kilnwarden", "chat-plus"] {
            assert!(!data_reserved(id), "{id}");
        }
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_defers_data_restore() {
    crate::proc::without_table(|g| assert!(runs(&DataDirs::at(&g.path), &g.path)));
}
