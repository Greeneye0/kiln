//! Items added by Kiln mods, for the save editor: an overlay next to the extracted art,
//! `<data>/editor-assets/modded/{items.json, icons/*.webp, source.json}`, that the editor merges into its item tables.
//!
//! A mod is its folder or its packaged `.kiln`, read from the package itself ([`super::mod_tree`]): the game unpacks a
//! package only when it runs, and only what it needs.
//!
//! Definitions (first source wins per GUID):
//! 1. runtime exports: `<game>/kiln/state/content-definitions.json`, written by Kiln.Content whenever its definitions
//!    change (every mod's code and data packs, `@definitions` synced from a server, placeholders), plus the files in
//!    `$KILN_CONTENT_DEFINITIONS` (a path list; tests and tools);
//! 2. data packs of the mods in the active profile, the launcher library and `<game>/kiln/mods/`: `content/*.json`
//!    `items.add`.
//!
//! The item id is FNV-1a-32 over the GUID's 16 bytes in memory order (kiln.content's `NewContent.IdOf`, the game's
//! own ItemId rule). Icons (first that exists): a mod's `assets/assets.json` `{"kind": "icon", guid, file}`; the
//! definition's PNG `icon` (relative to the mod folder in packs, `iconFile` in exports); an `item:<name>` or GUID
//! `icon` alias; the base item's extracted icon. Model or other kitbash references never change the icon (icons are
//! baked per item GUID). `assets.json` retextures of vanilla `UiTextureResource`s that are item icons become icon
//! overrides of those (vanilla) items. PNGs are fitted into 96x96 like the extracted icons.

use super::image::{self, Rgba};
use super::mod_tree::{is_content, is_package, peek, ModTree, Trees};
use super::work::write_file;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::rc::Rc;

/// Bump when the overlay's format or rules change (2: pruned unused library versions and deduplicated mod summary).
/// 3: `looks.json` and `looks/` (installed mods' character looks for the 3D preview, [`super::modded_looks`]).
/// 4: `looks.json` covers enabled mods without content too ([`ModdedInputs::looks`]) and says what the save editor's pickers
/// need (names, previews, preset looks, unlock rules, the mods whose looks Kiln has not read yet).
/// 5: packaged mods (`.kiln`) are read like folders; a mod that cannot be read is named in `problems`.
pub const MODDED_RECIPE: u32 = 5;
pub const DIR: &str = "modded";
/// guid -> icon file stem (`<debugName>`) of every extracted item icon, written by the editor extraction.
pub const ICON_INDEX: &str = ".icon-index.json";

/// The largest data file (`content/*.json`, `assets/assets.json`) and PNG icon read.
const MAX_DATA: u64 = 64 << 20;
/// The largest picture decoded (8192 x 8192 pixels of 4 bytes): a PNG of a few KB can claim many GB.
const MAX_PIXELS: usize = 256 << 20;

/// A mod to read data packs and `assets/assets.json` from.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ModSource {
    pub id: String,
    /// The mod's folder, or its packaged `.kiln`.
    pub dir: PathBuf,
    /// "profile" | "library" | "game"
    pub origin: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ModdedInputs {
    pub exports: Vec<PathBuf>,
    pub mods: Vec<ModSource>,
    /// The enabled mods (profile, `kiln/mods`) without content (no `content/`, no `assets/assets.json`; a code-only
    /// `.kiln`, as the character looks sample): only their looks are read ([`look_sources`]).
    #[serde(default)]
    pub looks: Vec<ModSource>,
    /// Enabled mods that could not be found to be read at all, in words (they go into the overlay's `problems`).
    #[serde(default)]
    pub problems: Vec<String>,
    /// The folder the game's mods keep their data in (the profile's `dataDir`, else `<game>/kiln/data`): a packaged mod's
    /// cooked files are there.
    #[serde(default)]
    pub data: Option<PathBuf>,
    /// For Windows-side paths in exports (`Z:\…` under Proton).
    #[serde(skip)]
    pub game: Option<crate::game::GameInstall>,
}

/// One item of the overlay (`modded/items.json` `items[]`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModdedItem {
    pub id: u32,
    pub guid: String,
    /// The item's internal name (`Kiln_Sample_Glacier`).
    pub debug: String,
    /// The base item's internal name: the editor copies its category, slot, stack, levels.
    pub base: Option<String>,
    /// Names by language (`en`, `pt`, ...).
    pub names: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rarity: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_stack: Option<u32>,
    /// Relative to the editor art root (`modded/icons/x.webp`, `icons/<base>_icon.webp`); None: no icon found.
    pub icon: Option<String>,
    pub mod_id: Option<String>,
    /// "runtime" | "pack"
    pub source: String,
    #[serde(default)]
    pub placeholder: bool,
}

/// A vanilla item whose icon a mod retextures.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IconOverride {
    pub id: u32,
    pub guid: String,
    pub icon: String,
    pub mod_id: Option<String>,
}

/// `modded/items.json`
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Overlay {
    pub format: u32,
    pub generated: String,
    pub fingerprint: String,
    pub items: Vec<ModdedItem>,
    #[serde(default)]
    pub icons: Vec<IconOverride>,
    #[serde(default)]
    pub problems: Vec<String>,
}

/// `modded/source.json`: what the overlay was made from.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModdedInfo {
    pub format: u32,
    pub recipe: u32,
    pub fingerprint: String,
    pub generated: String,
    pub items: usize,
    pub icons: usize,
    pub mods: Vec<String>,
    pub exports: Vec<String>,
    #[serde(default)]
    pub problems: Vec<String>,
}

pub fn read_info(editor_dest: &Path) -> Option<ModdedInfo> {
    crate::util::read_json(&editor_dest.join(DIR).join("source.json")).ok().flatten()
}

// ---------------------------------------------------------------- inputs

// `dir` below is a mod's folder or its packaged `.kiln`.

fn mod_id_of(dir: &Path) -> String {
    let package = is_package(dir);
    let manifest = if package {
        peek(dir).and_then(|p| p.1)
    } else {
        std::fs::read_to_string(dir.join("kiln.mod.json")).ok().and_then(|t| parse_jsonc(&t).ok())
    };
    manifest
        .and_then(|v| v.get("id").and_then(Value::as_str).map(str::trim).filter(|s| !s.is_empty()).map(String::from))
        .unwrap_or_else(|| {
            let name = if package { dir.file_stem() } else { dir.file_name() };
            name.unwrap_or_default().to_string_lossy().into_owned()
        })
}

fn has_content(dir: &Path) -> bool {
    if is_package(dir) {
        // one that cannot be read counts: the build opens it and says why
        return peek(dir).is_none_or(|(names, _)| names.iter().any(|n| is_content(n)));
    }
    dir.join("content").is_dir() || dir.join("assets/assets.json").is_file()
}

fn has_manifest(dir: &Path) -> bool {
    if is_package(dir) {
        peek(dir).is_some_and(|p| p.1.is_some())
    } else {
        dir.join("kiln.mod.json").is_file()
    }
}

/// What a Library version folder's mod is read from: the folder, or the package it holds (`<id>.kiln`, as its import
/// record names it; a record from before packages names none, and then the folder holds nothing else to read).
fn library_root(dir: &Path) -> PathBuf {
    let record = crate::util::read_json::<crate::library::ImportRecord>(&crate::util::with_suffix(dir, ".json")).ok().flatten();
    if let Some(name) = record.as_ref().and_then(crate::mod_package::payload) {
        return dir.join(name);
    }
    let package = dir.join(crate::mod_package::filename(&mod_id_of(dir)));
    let own_files = ["content", "assets", "blocks", "models"].iter().any(|d| dir.join(d).exists())
        || std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("dll")));
    if !own_files && package.is_file() { package } else { dir.to_path_buf() }
}

fn is_removing_aside(name: &str) -> bool {
    name.rsplit_once(".removing-")
        .is_some_and(|(_, tag)| tag.len() == 8 && tag.bytes().all(|b| b.is_ascii_hexdigit()))
}

fn is_library_host_candidate(game_path: &str) -> bool {
    let trimmed = game_path.trim();
    crate::winpath::is_absolute_game_path(trimmed) || trimmed.starts_with('/')
}

fn canon_key(path: &Path) -> Option<PathBuf> {
    let c = crate::steam::strip_verbatim(std::fs::canonicalize(path).ok()?);
    Some(if cfg!(windows) { PathBuf::from(c.to_string_lossy().to_lowercase()) } else { c })
}

fn join_key_child(parent: &Path, name: &std::ffi::OsStr) -> PathBuf {
    if cfg!(windows) { parent.join(name.to_string_lossy().to_lowercase()) } else { parent.join(name) }
}

fn path_key(path: &Path) -> PathBuf {
    let c = crate::steam::canon(path);
    if cfg!(windows) { PathBuf::from(c.to_string_lossy().to_lowercase()) } else { c }
}

fn is_library_version_dir(host_dir: &Path, host_key: &Path, lib_kiln_key: &Path) -> bool {
    if host_dir.file_name().is_some_and(|n| {
        let s = n.to_string_lossy();
        s.starts_with('.') || is_removing_aside(&s)
    }) {
        return false;
    }
    if host_key.strip_prefix(lib_kiln_key).is_ok_and(|rel| rel.components().count() == 2) {
        return true;
    }
    if host_dir.components().any(|c| matches!(c, std::path::Component::ParentDir | std::path::Component::CurDir)) {
        return false;
    }
    host_dir
        .parent()
        .and_then(Path::parent)
        .and_then(canon_key)
        .is_some_and(|gp| gp == lib_kiln_key)
}

fn resolve_moved_hash<'a>(moved: &'a [crate::library::MigratedEntry], id: &str, version: &str, hash: &'a str) -> &'a str {
    let mut cur = hash;
    for _ in 0..moved.len() {
        match moved.iter().find(|m| m.id == id && m.version == version && m.from == cur) {
            Some(m) => cur = m.to.as_str(),
            None => break,
        }
    }
    cur
}

fn safe_library_entry(dirs: &crate::paths::DataDirs, id: &str, version: &str, hash: &str) -> Option<PathBuf> {
    if !crate::manifest::is_mod_id(id)
        || id.chars().any(char::is_control)
        || version.is_empty()
        || version != version.trim()
        || version == "."
        || version == ".."
        || version.contains(['/', '\\', ':'])
        || version.chars().any(char::is_control)
    {
        return None;
    }
    dirs.library_entry(crate::manifest::ModKind::Kiln, id, version, hash).ok()
}

/// Resolves library references `(id, version, hash)` (including `kiln-moved.json` migrations) to their
/// `(dir, canonical_key)` once per unique ref, avoiding per-ref `canonicalize()` calls for plain directories.
struct LibraryLookup<'a> {
    dirs: &'a crate::paths::DataDirs,
    moved: Vec<crate::library::MigratedEntry>,
    lib_kiln: PathBuf,
    lib_kiln_canon: Option<PathBuf>,
    lib_kiln_key: PathBuf,
    mod_dir_keys: HashMap<String, Option<PathBuf>>,
    entries: HashMap<(String, String, String), Option<(PathBuf, PathBuf)>>,
}

impl<'a> LibraryLookup<'a> {
    fn new(dirs: &'a crate::paths::DataDirs, lib_kiln: PathBuf) -> Self {
        let lib_kiln_canon = canon_key(&lib_kiln);
        let lib_kiln_key = lib_kiln_canon.clone().unwrap_or_else(|| path_key(&lib_kiln));
        let moved = crate::library::moved(dirs);
        Self {
            dirs,
            moved,
            lib_kiln,
            lib_kiln_canon,
            lib_kiln_key,
            mod_dir_keys: HashMap::new(),
            entries: HashMap::new(),
        }
    }

    fn plain_mod_key(&mut self, id: &str) -> Option<&PathBuf> {
        let base = self.lib_kiln_canon.as_ref()?;
        if !self.mod_dir_keys.contains_key(id) {
            let is_plain_dir = std::fs::symlink_metadata(self.lib_kiln.join(id))
                .is_ok_and(|m| m.file_type().is_dir() && !crate::hash::is_reparse_point(&m));
            let key = is_plain_dir.then(|| join_key_child(base, std::ffi::OsStr::new(id)));
            self.mod_dir_keys.insert(id.to_string(), key);
        }
        self.mod_dir_keys.get(id).and_then(Option::as_ref)
    }

    /// The version folder of the package whose logical identity is `hash`: what the game's profile file names a packaged
    /// mod by (the Library's folders and the launcher's profiles go by the folder's hash).
    fn resolve_package(&mut self, id: &str, version: &str, hash: &str) -> Option<(PathBuf, PathBuf)> {
        safe_library_entry(self.dirs, id, version, hash)?;
        let prefix = format!("{version}+");
        let found = std::fs::read_dir(self.lib_kiln.join(id)).ok()?.flatten().map(|e| e.path()).find(|dir| {
            dir.file_name().is_some_and(|n| n.to_string_lossy().starts_with(&prefix))
                && dir.is_dir()
                && crate::util::read_json::<crate::library::ImportRecord>(&crate::util::with_suffix(dir, ".json"))
                    .ok()
                    .flatten()
                    .is_some_and(|r| r.content_hash.as_deref() == Some(hash))
        })?;
        let key = path_key(&found);
        Some((found, key))
    }

    fn resolve_single(&mut self, id: &str, version: &str, hash: &str) -> Option<(PathBuf, PathBuf)> {
        let dir = safe_library_entry(self.dirs, id, version, hash)?;
        let meta = std::fs::symlink_metadata(&dir).ok()?;
        let ft = meta.file_type();
        if ft.is_dir() && !crate::hash::is_reparse_point(&meta) {
            let key = if let (Some(mod_key), Some(ver_name)) = (self.plain_mod_key(id), dir.file_name()) {
                join_key_child(mod_key, ver_name)
            } else {
                path_key(&dir)
            };
            return Some((dir, key));
        }
        if (ft.is_symlink() || crate::hash::is_reparse_point(&meta)) && dir.is_dir() {
            let key = path_key(&dir);
            return Some((dir, key));
        }
        None
    }

    fn resolve(&mut self, id: &str, version: &str, hash: &str) -> Option<(PathBuf, PathBuf)> {
        let cache_key = (id.to_string(), version.to_string(), hash.to_string());
        if let Some(cached) = self.entries.get(&cache_key) {
            return cached.clone();
        }
        let found = self.resolve_single(id, version, hash).or_else(|| {
            let resolved = resolve_moved_hash(&self.moved, id, version, hash);
            if resolved != hash {
                let resolved = resolved.to_string();
                self.resolve_single(id, version, &resolved)
            } else {
                None
            }
        });
        let found = found.or_else(|| self.resolve_package(id, version, hash));
        self.entries.insert(cache_key, found.clone());
        found
    }
}

fn parse_version_dir_name(name: &str) -> Option<crate::semver::SemVersion> {
    // Standard library folders are `<version>+<hash8>` (where `<version>` itself may carry `+build`).
    if let Some((ver, hash)) = name.rsplit_once('+')
        && hash.len() == 8
        && hash.bytes().all(|b| b.is_ascii_hexdigit())
        && let Some(v) = crate::semver::SemVersion::try_parse(ver)
    {
        return Some(v);
    }
    if let Some((ver, _)) = name.rsplit_once('+')
        && let Some(v) = crate::semver::SemVersion::try_parse(ver)
    {
        return Some(v);
    }
    crate::semver::SemVersion::try_parse(name)
}

fn library_dir_version(dir: &Path) -> Option<crate::semver::SemVersion> {
    let name = dir.file_name().and_then(|n| n.to_str()).unwrap_or_default();
    if let Some(v) = parse_version_dir_name(name) {
        return Some(v);
    }
    std::fs::read_to_string(dir.join("kiln.mod.json"))
        .ok()
        .and_then(|t| parse_jsonc(&t).ok())
        .and_then(|v| v.get("version").and_then(Value::as_str).and_then(crate::semver::SemVersion::try_parse))
}

fn version_stem(name: &str) -> &str {
    name.rsplit_once('+').map_or(name, |(v, _)| v)
}

/// Compare strings with ASCII digit runs ordered by numeric value (strict total order).
fn compare_natural(a: &str, b: &str) -> Ordering {
    let (mut ia, mut ib) = (0usize, 0usize);
    let (ba, bb) = (a.as_bytes(), b.as_bytes());
    while ia < ba.len() && ib < bb.len() {
        let (da, db) = (ba[ia].is_ascii_digit(), bb[ib].is_ascii_digit());
        if da && db {
            let (sa, sb) = (ia, ib);
            while ia < ba.len() && ba[ia].is_ascii_digit() { ia += 1; }
            while ib < bb.len() && bb[ib].is_ascii_digit() { ib += 1; }
            let na = a[sa..ia].trim_start_matches('0');
            let nb = b[sb..ib].trim_start_matches('0');
            let c = na.len().cmp(&nb.len()).then_with(|| na.as_bytes().cmp(nb.as_bytes()));
            if c != Ordering::Equal {
                return c;
            }
        } else if da != db {
            return if da { Ordering::Less } else { Ordering::Greater };
        } else {
            let c = ba[ia].cmp(&bb[ib]);
            if c != Ordering::Equal {
                return c;
            }
            ia += 1;
            ib += 1;
        }
    }
    (ba.len() - ia).cmp(&(bb.len() - ib)).then_with(|| a.cmp(b))
}

fn import_timestamp(dir: &Path) -> Option<String> {
    let rec = crate::util::with_suffix(dir, ".json");
    let v: Value = crate::util::read_json(&rec).ok().flatten()?;
    v.get("imported").and_then(Value::as_str).map(String::from)
}

/// Sort library version folders newest-first using semver precedence, natural numeric fallback,
/// import timestamp on version ties, and deterministic folder-name tie-breaking.
fn sort_library_dirs_newest_first(dirs: &mut Vec<(PathBuf, PathBuf)>) {
    if dirs.len() <= 1 {
        return;
    }
    struct Entry {
        dir: PathBuf,
        key: PathBuf,
        name: String,
        ver: Option<crate::semver::SemVersion>,
        imported: std::cell::OnceCell<Option<String>>,
    }
    let mut entries: Vec<Entry> = dirs
        .drain(..)
        .map(|(dir, key)| {
            let name = dir.file_name().unwrap_or_default().to_string_lossy().into_owned();
            let ver = library_dir_version(&dir);
            Entry { dir, key, name, ver, imported: std::cell::OnceCell::new() }
        })
        .collect();
    entries.sort_by(|a, b| {
        let primary = match (&a.ver, &b.ver) {
            (Some(va), Some(vb)) => va.compare(vb),
            (Some(_), None) => Ordering::Greater,
            (None, Some(_)) => Ordering::Less,
            (None, None) => compare_natural(version_stem(&a.name), version_stem(&b.name)),
        };
        let ord = primary
            .then_with(|| {
                let ta = a.imported.get_or_init(|| import_timestamp(&a.dir));
                let tb = b.imported.get_or_init(|| import_timestamp(&b.dir));
                ta.cmp(tb)
            })
            .then_with(|| a.name.cmp(&b.name))
            .then_with(|| a.dir.cmp(&b.dir));
        ord.reverse()
    });
    dirs.extend(entries.into_iter().map(|e| (e.dir, e.key)));
}

/// Unique mod IDs from `mods`, deduplicated case-insensitively while preserving first-seen priority order.
pub fn unique_mod_ids(mods: &[ModSource]) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for m in mods {
        let id = m.id.trim();
        if id.is_empty() {
            continue;
        }
        if seen.insert(id.to_lowercase()) {
            out.push(id.to_string());
        }
    }
    out
}

/// Unique mod summary entries for `ModdedInfo.mods`, deduplicated case-insensitively by mod ID while preserving
/// first-seen priority order.
fn summarize_mods(mods: &[ModSource]) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for m in mods {
        let id = m.id.trim();
        if id.is_empty() {
            continue;
        }
        if seen.insert(id.to_lowercase()) {
            out.push(format!("{id} ({})", m.origin));
        }
    }
    out
}

/// An enabled mod without content ([`ModdedInputs::looks`]): one with a `kiln.mod.json`, once per folder or package.
fn push_looks(looks: &mut Vec<ModSource>, seen_dirs: &mut HashSet<PathBuf>, dir: &Path, key: PathBuf, origin: &str) -> Option<String> {
    if has_content(dir) || !has_manifest(dir) || !seen_dirs.insert(key) {
        return None;
    }
    let id = mod_id_of(dir);
    looks.push(ModSource { id: id.clone(), dir: dir.to_path_buf(), origin: origin.into() });
    Some(id)
}

/// The mods whose looks `looks.json` lists, the first of an id winning: the enabled ones (with content, then without),
/// then the library's (looks a character may still carry from a mod that is off now).
pub fn look_sources(inp: &ModdedInputs) -> Vec<ModSource> {
    let (lib, on): (Vec<&ModSource>, Vec<&ModSource>) = inp.mods.iter().partition(|m| m.origin == "library");
    on.into_iter().chain(inp.looks.iter()).chain(lib).cloned().collect()
}

fn push_mod_with_key(
    mods: &mut Vec<ModSource>,
    seen_dirs: &mut HashSet<PathBuf>,
    dir: PathBuf,
    key: PathBuf,
    origin: &str,
) -> Option<String> {
    if !seen_dirs.insert(key) {
        return None;
    }
    let id = mod_id_of(&dir);
    mods.push(ModSource { id: id.clone(), dir, origin: origin.into() });
    Some(id)
}

#[derive(Deserialize)]
struct ProfileKilnFile {
    #[serde(default)]
    mods: ProfileKilnMods,
}

#[derive(Default, Deserialize)]
struct ProfileKilnMods {
    #[serde(default)]
    kiln: Vec<crate::profile::ProfileMod>,
}

#[derive(Deserialize)]
struct GameProfileKilnFile {
    /// `true` or a list of kinds ([`crate::profile::Dropins`]), which may name one a later Kiln knows.
    #[serde(default)]
    dropins: Value,
    #[serde(default, rename = "dataDir")]
    data_dir: Value,
    #[serde(default)]
    mods: GameProfileKilnMods,
}

#[derive(Default, Deserialize)]
struct GameProfileKilnMods {
    #[serde(default)]
    kiln: Vec<crate::profile::FolderMod>,
}

fn read_game_profile_kiln(game_dir: &Path) -> Option<GameProfileKilnFile> {
    crate::util::read_json::<GameProfileKilnFile>(&game_dir.join(crate::paths::game::PROFILE)).ok().flatten()
}

/// The Library version folder a profile's path is in: the folder itself, or the one that holds the package it names.
fn profile_folder(host: &Path) -> PathBuf {
    match host.parent() {
        Some(dir) if is_package(host) => dir.to_path_buf(),
        _ => host.to_path_buf(),
    }
}

/// A mod Kiln finds but cannot tell the id of, in words.
fn no_manifest(dir: &Path) -> String {
    format!("{}: Kiln finds no kiln.mod.json it can read in this mod, so the Editor shows nothing from it. Install the mod again.", dir.display())
}

struct LibModGroup {
    has_referenced: bool,
    referenced: Vec<(PathBuf, PathBuf)>,
    unreferenced: Vec<(PathBuf, PathBuf)>,
}

/// The inputs for a client: its runtime export and mods (active profile, `kiln/mods`), plus profile-referenced
/// library versions and only the newest version of each unreferenced library mod.
pub fn collect_inputs(dirs: &crate::paths::DataDirs, game: Option<&crate::game::GameInstall>) -> ModdedInputs {
    let mut inp = ModdedInputs { game: game.cloned(), ..Default::default() };
    if let Some(g) = game {
        let exp = g.path.join("kiln/state/content-definitions.json");
        if exp.is_file() {
            inp.exports.push(exp);
        }
    }
    if let Some(list) = std::env::var_os("KILN_CONTENT_DEFINITIONS") {
        inp.exports.extend(std::env::split_paths(&list).filter(|p| p.is_file()));
    }
    let lib_kiln = dirs.library().join("kiln");
    let mut lib_lookup = lib_kiln.is_dir().then(|| LibraryLookup::new(dirs, lib_kiln));
    let mut seen_dirs: HashSet<PathBuf> = HashSet::new();
    let mut ref_dirs: HashSet<PathBuf> = HashSet::new();
    let mut ref_mod_ids: HashSet<String> = HashSet::new();
    if let Some(g) = game {
        let profile = read_game_profile_kiln(&g.path);
        // as crate::cook's data_dir, which cooks a package's files there
        inp.data = match profile.as_ref().and_then(|p| p.data_dir.as_str()).filter(|d| !d.is_empty()) {
            Some(d) => crate::launch::game_path(g, d),
            None => Some(g.path.join(crate::paths::game::DATA)),
        };
        let (mut folders, mut packages): (Vec<PathBuf>, Vec<PathBuf>) =
            std::fs::read_dir(g.path.join("kiln/mods")).into_iter().flatten().flatten().map(|e| e.path()).partition(|p| p.is_dir());
        packages.retain(|p| is_package(p) && p.is_file());
        folders.sort();
        packages.sort();
        // as Kiln.Host: a folder wins over a package of its id, also one the profile lists, switched off or not
        let folder_ids: HashSet<String> =
            folders.iter().filter(|d| has_manifest(d)).map(|d| mod_id_of(d).to_ascii_lowercase()).collect();
        if let Some(p) = profile {
            let dropins = p.dropins == Value::Bool(true) || p.dropins.as_array().is_some_and(|kinds| kinds.iter().any(|k| k == "kiln"));
            for m in &p.mods.kiln {
                let host = crate::winpath::to_host(&m.path, g).ok();
                let lib = lib_lookup.as_mut().and_then(|lk| {
                    m.version.as_deref().zip(m.hash.as_deref()).and_then(|(v, h)| lk.resolve(&m.id, v, h))
                });
                if m.enabled && dropins && host.as_deref().is_some_and(is_package) && folder_ids.contains(&m.id.to_ascii_lowercase()) {
                    ref_mod_ids.insert(m.id.to_ascii_lowercase());
                } else if m.enabled {
                    let mut active_exists = false;
                    let mut pushed = None;
                    if let Some(host_dir) = &host {
                        if let Some((lib_dir, lib_key)) = &lib
                            && host_dir == lib_dir
                        {
                            active_exists = true;
                            ref_dirs.insert(lib_key.clone());
                            let root = library_root(host_dir);
                            if has_content(&root) {
                                pushed = push_mod_with_key(&mut inp.mods, &mut seen_dirs, root, lib_key.clone(), "profile");
                            } else {
                                pushed = push_looks(&mut inp.looks, &mut seen_dirs, &root, lib_key.clone(), "profile");
                            }
                        } else if host_dir.is_dir() || (is_package(host_dir) && host_dir.is_file()) {
                            active_exists = true;
                            let hk = path_key(host_dir);
                            ref_dirs.insert(hk.clone());
                            if has_content(host_dir) {
                                pushed = push_mod_with_key(&mut inp.mods, &mut seen_dirs, host_dir.clone(), hk, "profile");
                            } else {
                                pushed = push_looks(&mut inp.looks, &mut seen_dirs, host_dir, hk, "profile");
                            }
                        }
                    }
                    if let Some(id) = &pushed {
                        ref_mod_ids.insert(id.to_ascii_lowercase());
                    }
                    if let Some((_, lib_key)) = lib {
                        active_exists = true;
                        ref_dirs.insert(lib_key.clone());
                        // In copy mode the active game copy already covers this exact library entry.
                        if pushed.is_some() {
                            seen_dirs.insert(lib_key);
                        }
                    }
                    if active_exists {
                        ref_mod_ids.insert(m.id.to_ascii_lowercase());
                        if pushed.is_none()
                            && let Some(dir) = host.as_deref().filter(|d| d.exists()).map(|d| if d.is_dir() { library_root(d) } else { d.to_path_buf() })
                            && !has_content(&dir)
                            && !has_manifest(&dir)
                        {
                            inp.problems.push(no_manifest(&dir));
                        }
                    } else {
                        inp.problems.push(format!(
                            "{}: the active profile lists this mod, but Kiln finds none of its files ({}). Install the mod again.",
                            m.id, m.path
                        ));
                    }
                } else if let Some(lk) = lib_lookup.as_ref() {
                    let mut matched = false;
                    let same_as_lib = if let Some((lib_dir, lib_key)) = &lib {
                        ref_dirs.insert(lib_key.clone());
                        matched = true;
                        host.as_ref() == Some(lib_dir)
                    } else {
                        false
                    };
                    if !same_as_lib
                        && is_library_host_candidate(&m.path)
                        && let Some(host_dir) = host.as_deref().map(profile_folder)
                        && host_dir.is_dir()
                    {
                        let host_key = path_key(&host_dir);
                        if is_library_version_dir(&host_dir, &host_key, &lk.lib_kiln_key) {
                            ref_dirs.insert(host_key);
                            matched = true;
                        }
                    }
                    if matched {
                        ref_mod_ids.insert(m.id.to_ascii_lowercase());
                    }
                }
            }
        }
        for d in folders.into_iter().filter(|d| !d.join(".disabled").exists()) {
            let key = path_key(&d);
            if seen_dirs.contains(&key) {
                continue;
            }
            if has_content(&d) {
                if let Some(id) = push_mod_with_key(&mut inp.mods, &mut seen_dirs, d, key, "game") {
                    ref_mod_ids.insert(id.to_ascii_lowercase());
                }
            } else if d.join("kiln.mod.json").is_file() {
                ref_mod_ids.insert(mod_id_of(&d).to_ascii_lowercase());
                push_looks(&mut inp.looks, &mut seen_dirs, &d, key, "game");
            }
        }
        // and the profile's entry of an id wins over a drop-in package: each mod once
        for p in packages {
            let id = mod_id_of(&p).to_ascii_lowercase();
            if folder_ids.contains(&id) || ref_mod_ids.contains(&id) {
                continue;
            }
            let key = path_key(&p);
            if has_content(&p) {
                if push_mod_with_key(&mut inp.mods, &mut seen_dirs, p, key, "game").is_some() {
                    ref_mod_ids.insert(id);
                }
            } else if push_looks(&mut inp.looks, &mut seen_dirs, &p, key, "game").is_some() {
                ref_mod_ids.insert(id);
            } else if !has_manifest(&p) {
                inp.problems.push(no_manifest(&p));
            }
        }
    }
    if let Some(mut lk) = lib_lookup {
        // Collect versions referenced by any launcher profile so saves from older pinned profiles keep their art.
        if let Ok(rd) = std::fs::read_dir(dirs.profiles()) {
            for e in rd.flatten() {
                let pdir = e.path();
                let ft = e.file_type().ok();
                let is_dir = ft.as_ref().is_some_and(|t| t.is_dir())
                    || (ft.as_ref().is_none_or(|t| t.is_symlink()) && pdir.is_dir());
                if !is_dir {
                    continue;
                }
                let Ok(Some(p)) = crate::util::read_json::<ProfileKilnFile>(&pdir.join("meta.json")) else { continue };
                for m in p.mods.kiln {
                    if let Some((_, key)) = lk.resolve(&m.id, &m.version, &m.hash) {
                        ref_dirs.insert(key);
                        ref_mod_ids.insert(m.id.to_ascii_lowercase());
                    }
                }
            }
        }
        // Also honor library versions pinned in other known game installs' active profile.json.
        let mut current_game_key: Option<PathBuf> = None;
        for install in crate::game::known(dirs).unwrap_or_default() {
            if let Some(g) = game {
                if g.path == install.path {
                    continue;
                }
                let cur = current_game_key.get_or_insert_with(|| path_key(&g.path));
                if cur.as_path() == path_key(&install.path).as_path() {
                    continue;
                }
            }
            let Some(p) = read_game_profile_kiln(&install.path) else { continue };
            for m in &p.mods.kiln {
                let mut matched = false;
                let lib = m.version.as_deref().zip(m.hash.as_deref()).and_then(|(v, h)| lk.resolve(&m.id, v, h));
                let lib_dir = if let Some((dir, key)) = lib {
                    ref_dirs.insert(key);
                    matched = true;
                    Some(dir)
                } else {
                    None
                };
                if is_library_host_candidate(&m.path)
                    && let Ok(host) = crate::winpath::to_host(&m.path, &install).map(|h| profile_folder(&h))
                    && lib_dir.as_ref() != Some(&host)
                    && host.is_dir()
                {
                    let hk = path_key(&host);
                    if is_library_version_dir(&host, &hk, &lk.lib_kiln_key) {
                        ref_dirs.insert(hk);
                        matched = true;
                    }
                }
                if matched {
                    ref_mod_ids.insert(m.id.to_ascii_lowercase());
                }
            }
        }
        // library: library/kiln/<id>/<version>+<hash8>/
        if let Ok(rd) = std::fs::read_dir(&lk.lib_kiln) {
            let mut by_mod: BTreeMap<String, LibModGroup> = BTreeMap::new();
            for e in rd.flatten() {
                let mod_name = e.file_name();
                if mod_name.to_string_lossy().starts_with('.') {
                    continue;
                }
                let mod_dir = e.path();
                let mod_ft = e.file_type().ok();
                let mod_is_symlink = mod_ft.as_ref().is_none_or(|ft| ft.is_symlink());
                let mod_is_dir = mod_ft.as_ref().is_some_and(|ft| ft.is_dir()) || (mod_is_symlink && mod_dir.is_dir());
                if !mod_is_dir {
                    continue;
                }
                let mod_key_path = (!mod_is_symlink)
                    .then(|| lk.lib_kiln_canon.as_ref().map(|base| join_key_child(base, &mod_name)))
                    .flatten();
                let mod_key = mod_name.to_string_lossy().to_ascii_lowercase();
                let mod_already_ref = ref_mod_ids.contains(&mod_key);
                let group = by_mod.entry(mod_key).or_insert_with(|| LibModGroup {
                    has_referenced: false,
                    referenced: Vec::new(),
                    unreferenced: Vec::new(),
                });
                for x in std::fs::read_dir(&mod_dir).into_iter().flatten().flatten() {
                    let ver_name = x.file_name();
                    let ver_name_lossy = ver_name.to_string_lossy();
                    if ver_name_lossy.starts_with('.') || is_removing_aside(&ver_name_lossy) {
                        continue;
                    }
                    let ver_dir = x.path();
                    let ver_ft = x.file_type().ok();
                    let ver_is_symlink = ver_ft.as_ref().is_none_or(|ft| ft.is_symlink());
                    let ver_is_dir = ver_ft.as_ref().is_some_and(|ft| ft.is_dir()) || (ver_is_symlink && ver_dir.is_dir());
                    if !ver_is_dir {
                        continue;
                    }
                    let ver_key = match (&mod_key_path, ver_is_symlink) {
                        (Some(mp), false) => join_key_child(mp, &ver_name),
                        _ => path_key(&ver_dir),
                    };
                    if ref_dirs.contains(&ver_key) {
                        group.has_referenced = true;
                        if !seen_dirs.contains(&ver_key) && has_content(&library_root(&ver_dir)) {
                            group.referenced.push((ver_dir, ver_key));
                        }
                    } else if !mod_already_ref && !group.has_referenced {
                        group.unreferenced.push((ver_dir, ver_key));
                    }
                }
            }
            for (mod_key, mut group) in by_mod {
                if group.has_referenced || ref_mod_ids.contains(&mod_key) {
                    sort_library_dirs_newest_first(&mut group.referenced);
                    for (d, key) in group.referenced {
                        push_mod_with_key(&mut inp.mods, &mut seen_dirs, library_root(&d), key, "profile");
                    }
                } else if !group.unreferenced.is_empty() {
                    sort_library_dirs_newest_first(&mut group.unreferenced);
                    for (cand, key) in group.unreferenced {
                        let root = library_root(&cand);
                        if !has_content(&root) {
                            continue;
                        }
                        let id = mod_id_of(&cand);
                        if !ref_mod_ids.contains(&id.to_ascii_lowercase()) && seen_dirs.insert(key) {
                            inp.mods.push(ModSource { id, dir: root, origin: "library".into() });
                        }
                        break;
                    }
                }
            }
        }
    }
    inp
}

fn stat_line(p: &Path) -> Option<String> {
    let m = std::fs::metadata(p).ok()?;
    let t = m.modified().ok().map(crate::util::unix).unwrap_or(0);
    Some(format!("{}|{}|{}\n", p.display(), m.len(), t))
}

/// What a package's directory says of its entries: another package of the same size and time is another line.
fn package_line(p: &Path) -> String {
    crate::mod_package::directory_hash(p).map(|h| format!("package {h}\n")).unwrap_or_default()
}

fn files_of(dir: &Path, sub: &str, ext: &str) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = std::fs::read_dir(dir.join(sub))
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case(ext)))
        .collect();
    v.sort();
    v
}

/// A cheap fingerprint of everything the overlay depends on (paths, sizes, mtimes; the editor art's build).
pub fn fingerprint(inp: &ModdedInputs, editor_dest: &Path) -> String {
    fingerprint_with_source(inp, super::read_source(editor_dest).as_ref())
}

/// [`fingerprint`] using an already-read `editor-assets/source.json` so periodic status polls do not re-read it.
pub fn fingerprint_with_source(inp: &ModdedInputs, art_source: Option<&super::SourceInfo>) -> String {
    let mut s = format!("modded {MODDED_RECIPE}\n");
    if let Some(src) = art_source {
        s.push_str(&format!("art {} {}\n", src.extracted, src.game.as_ref().map(|g| g.kfc_version.as_str()).unwrap_or_default()));
    }
    for e in &inp.exports {
        s.push_str(&stat_line(e).unwrap_or_default());
    }
    for f in super::modded_looks::fingerprint_lines(&look_sources(inp), inp.game.as_ref().map(|g| g.path.as_path()), inp.data.as_deref()) {
        s.push_str(&stat_line(&f).unwrap_or_default());
    }
    for p in &inp.problems {
        s.push_str(&format!("problem {p}\n"));
    }
    for m in &inp.looks {
        s.push_str(&format!("looks {} {}\n", m.id, m.dir.display()));
        let f = if is_package(&m.dir) { m.dir.clone() } else { m.dir.join("kiln.mod.json") };
        s.push_str(&stat_line(&f).unwrap_or_default());
        if is_package(&m.dir) {
            s.push_str(&package_line(&m.dir));
        }
    }
    for m in &inp.mods {
        s.push_str(&format!("mod {} {}\n", m.id, m.dir.display()));
        if is_package(&m.dir) {
            // whatever is in it, a package changes as one file
            s.push_str(&stat_line(&m.dir).unwrap_or_default());
            s.push_str(&package_line(&m.dir));
            continue;
        }
        for f in files_of(&m.dir, "content", "json") {
            s.push_str(&stat_line(&f).unwrap_or_default());
        }
        for f in [m.dir.join("assets/assets.json"), m.dir.join("kiln.mod.json")] {
            s.push_str(&stat_line(&f).unwrap_or_default());
        }
        for sub in ["icons", "assets", "content"] {
            for f in files_of(&m.dir, sub, "png") {
                s.push_str(&stat_line(&f).unwrap_or_default());
            }
        }
    }
    format!("mdf1:{}", crate::hash::sha256_hex(s.as_bytes()))
}

// ---------------------------------------------------------------- parsing

/// Kiln's JSON: `//` and `/* */` comments, trailing commas.
pub fn parse_jsonc(text: &str) -> Result<Value> {
    let b = text.as_bytes();
    let mut out: Vec<u8> = Vec::with_capacity(b.len());
    let (mut i, mut in_str) = (0, false);
    while i < b.len() {
        let c = b[i];
        if in_str {
            out.push(c);
            if c == b'\\' && i + 1 < b.len() {
                out.push(b[i + 1]);
                i += 2;
                continue;
            }
            if c == b'"' {
                in_str = false;
            }
            i += 1;
            continue;
        }
        if c == b'"' {
            in_str = true;
        } else if c == b'/' && b.get(i + 1) == Some(&b'/') {
            while i < b.len() && b[i] != b'\n' {
                i += 1;
            }
            continue;
        } else if c == b'/' && b.get(i + 1) == Some(&b'*') {
            i += 2;
            while i + 1 < b.len() && !(b[i] == b'*' && b[i + 1] == b'/') {
                i += 1;
            }
            i += 2;
            continue;
        } else if c == b',' {
            let mut j = i + 1;
            while j < b.len() && b[j].is_ascii_whitespace() {
                j += 1;
            }
            if j < b.len() && (b[j] == b'}' || b[j] == b']') {
                i += 1;
                continue;
            }
        }
        out.push(c);
        i += 1;
    }
    serde_json::from_slice(&out).map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))
}

/// GUID text -> its 16 bytes in memory order (Windows `{u32, u16, u16, u8[8]}` little-endian), as kiln.content hashes.
pub fn guid_bytes(text: &str) -> Option<[u8; 16]> {
    let h: String = text.trim().trim_matches(['{', '}']).chars().filter(|c| *c != '-').collect();
    if h.len() != 32 || !h.chars().all(|c| c.is_ascii_hexdigit()) {
        return None;
    }
    let byte = |i: usize| u8::from_str_radix(&h[2 * i..2 * i + 2], 16).unwrap();
    let mut g = [0u8; 16];
    for (dst, src) in [(0, 3), (1, 2), (2, 1), (3, 0), (4, 5), (5, 4), (6, 7), (7, 6)] {
        g[dst] = byte(src);
    }
    for i in 8..16 {
        g[i] = byte(i);
    }
    Some(g)
}

/// The item id of a GUID (kiln.content `NewContent.IdOf`).
pub fn item_id(guid: &str) -> Option<u32> {
    guid_bytes(guid).map(|g| super::kfc::fnv1a32(&g))
}

#[derive(Debug, Clone)]
enum IconRef {
    Png(PathBuf),
    Alias(String),
}

#[derive(Debug, Clone)]
struct Def {
    guid: String,
    name: String,
    base: Option<String>,
    names: BTreeMap<String, String>,
    rarity: Option<String>,
    max_stack: Option<u32>,
    icon: Option<IconRef>,
    mod_id: Option<String>,
    mod_dir: Option<PathBuf>,
    source: &'static str,
    placeholder: bool,
}

fn str_of<'a>(v: &'a Value, k: &str) -> Option<&'a str> {
    v.get(k).and_then(Value::as_str).filter(|s| !s.is_empty())
}

/// The editor's name fields from a definition: `texts.<lang>.name`, else `displayName`, else the internal name.
fn names_of(def: &Value, display: Option<&str>, name: &str) -> BTreeMap<String, String> {
    let mut m = BTreeMap::new();
    if let Some(t) = def.get("texts").and_then(Value::as_object) {
        for (lang, x) in t {
            if let Some(n) = str_of(x, "name") {
                let key = lang.to_ascii_lowercase().replace('_', "-");
                let key = if key.starts_with("pt") { "pt".to_string() } else { key.split('-').next().unwrap_or(&key).to_string() };
                m.entry(key).or_insert_with(|| n.to_string());
            }
        }
    }
    let en = m.get("en").cloned().or_else(|| display.map(String::from)).unwrap_or_else(|| name.to_string());
    m.insert("en".into(), en);
    m
}

fn def_from(def: &Value, guid: &str, name: &str, source: &'static str) -> Def {
    let fields = def.get("fields");
    let display = str_of(def, "displayName");
    Def {
        guid: guid.to_ascii_lowercase(),
        name: name.to_string(),
        base: str_of(def, "base").map(String::from),
        names: names_of(def, display, name),
        rarity: fields.and_then(|f| str_of(f, "rarity")).map(String::from),
        max_stack: fields.and_then(|f| f.get("maxStackSize")).and_then(Value::as_u64).map(|v| v.min(u32::MAX as u64) as u32),
        icon: str_of(def, "icon").map(|i| if i.to_ascii_lowercase().ends_with(".png") { IconRef::Png(PathBuf::from(i)) } else { IconRef::Alias(i.to_string()) }),
        mod_id: None,
        mod_dir: None,
        source,
        placeholder: false,
    }
}

/// A path from the game's side (`Z:\home\…` under Proton) as a host path.
fn host_path(p: &str, game: Option<&crate::game::GameInstall>) -> PathBuf {
    if let Some(g) = game
        && let Ok(h) = crate::winpath::to_host(p, g)
    {
        return h;
    }
    crate::winpath::z_to_unix(p).unwrap_or_else(|| PathBuf::from(p))
}

fn read_exports(inp: &ModdedInputs, problems: &mut Vec<String>) -> Vec<Def> {
    let mut out = Vec::new();
    for f in &inp.exports {
        let v = match std::fs::read_to_string(f).map_err(Error::from).and_then(|t| parse_jsonc(&t)) {
            Ok(v) => v,
            Err(e) => {
                problems.push(format!("{}: {}", f.display(), e.message));
                continue;
            }
        };
        let list = v.get("definitions").or(Some(&v)).and_then(Value::as_array).cloned().unwrap_or_default();
        for e in list {
            if str_of(&e, "kind") != Some("item") {
                continue;
            }
            let (Some(guid), Some(name)) = (str_of(&e, "guid"), str_of(&e, "name")) else { continue };
            let body = e.get("definition").cloned().unwrap_or(Value::Null);
            let mut d = def_from(&body, guid, name, "runtime");
            if d.base.is_none() {
                d.base = str_of(&e, "base").map(String::from);
            }
            if let Some(disp) = str_of(&e, "displayName")
                && !body.get("texts").is_some_and(|t| t.get("en").is_some())
            {
                d.names.insert("en".into(), disp.to_string());
            }
            if let Some(icon) = str_of(&e, "iconFile") {
                d.icon = Some(IconRef::Png(host_path(icon, inp.game.as_ref())));
            } else if let Some(IconRef::Png(p)) = &d.icon {
                d.icon = Some(IconRef::Png(host_path(&p.to_string_lossy(), inp.game.as_ref())));
            }
            d.mod_id = str_of(&e, "mod").map(String::from);
            d.placeholder = e.get("placeholder").and_then(Value::as_bool).unwrap_or(false);
            out.push(d);
        }
    }
    out
}

fn read_packs(m: &ModSource, tree: &ModTree, problems: &mut Vec<String>) -> Vec<Def> {
    let mut out = Vec::new();
    for f in tree.list("content", "json") {
        let read = tree
            .read(Path::new(&f), MAX_DATA)
            .and_then(|b| String::from_utf8(b).map_err(|_| "not UTF-8 text".to_string()))
            .and_then(|t| parse_jsonc(&t).map_err(|e| e.message));
        let v = match read {
            Ok(v) => v,
            Err(e) => {
                problems.push(format!("{}: {e}", tree.shown(&f)));
                continue;
            }
        };
        for e in v.pointer("/items/add").and_then(Value::as_array).cloned().unwrap_or_default() {
            let (Some(guid), Some(name)) = (str_of(&e, "guid"), str_of(&e, "name")) else { continue };
            let mut d = def_from(&e, guid, name, "pack");
            d.mod_id = Some(m.id.clone());
            d.mod_dir = Some(m.dir.clone());
            out.push(d);
        }
    }
    out
}

/// `assets/assets.json` entries: (kind, guid, PNG path in the mod).
fn read_assets(tree: &ModTree, problems: &mut Vec<String>) -> Vec<(String, String, PathBuf)> {
    const LIST: &str = "assets/assets.json";
    if !tree.has(Path::new(LIST)) {
        return Vec::new();
    }
    let read = tree
        .read(Path::new(LIST), MAX_DATA)
        .and_then(|b| String::from_utf8(b).map_err(|_| "not UTF-8 text".to_string()))
        .and_then(|t| parse_jsonc(&t).map_err(|e| e.message));
    let v = match read {
        Ok(v) => v,
        Err(e) => {
            problems.push(format!("{}: {e}", tree.shown(LIST)));
            return Vec::new();
        }
    };
    let mut out = Vec::new();
    for e in v.get("entries").and_then(Value::as_array).cloned().unwrap_or_default() {
        let (Some(kind), Some(guid), Some(file)) = (str_of(&e, "kind"), str_of(&e, "guid"), str_of(&e, "file")) else { continue };
        if kind == "texture" && str_of(&e, "type").is_some_and(|t| t != super::res::UI_TEXTURE) {
            continue;
        }
        if !file.to_ascii_lowercase().ends_with(".png") {
            continue;
        }
        let p = [Path::new("assets").join(file), PathBuf::from(file)].into_iter().find(|p| tree.has(p));
        if let Some(p) = p {
            out.push((kind.to_string(), guid.to_ascii_lowercase(), p));
        }
    }
    out
}

/// Decodes a PNG into RGBA8.
pub fn decode_png(path: &Path) -> Result<Rgba> {
    let bytes = std::fs::read(path).map_err(crate::util::io_at(path, "reading"))?;
    decode_png_bytes(&bytes).map_err(|e| Error::new(e.code, format!("{}: {}", path.display(), e.message)))
}

fn decode_png_bytes(bytes: &[u8]) -> Result<Rgba> {
    let mut d = png::Decoder::new(std::io::Cursor::new(bytes));
    d.set_transformations(png::Transformations::normalize_to_color8());
    let mut r = d.read_info().map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?;
    let size = r.output_buffer_size().filter(|n| *n <= MAX_PIXELS).ok_or_else(|| Error::new(ErrorCode::Parse, "png: too large"))?;
    let mut buf = vec![0; size];
    let info = r.next_frame(&mut buf).map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?;
    let (w, h) = (info.width, info.height);
    let px: Vec<u8> = match info.color_type {
        png::ColorType::Rgba => buf[..(w * h * 4) as usize].to_vec(),
        png::ColorType::Rgb => buf.chunks_exact(3).take((w * h) as usize).flat_map(|p| [p[0], p[1], p[2], 255]).collect(),
        png::ColorType::GrayscaleAlpha => buf.chunks_exact(2).take((w * h) as usize).flat_map(|p| [p[0], p[0], p[0], p[1]]).collect(),
        png::ColorType::Grayscale => buf.iter().take((w * h) as usize).flat_map(|&g| [g, g, g, 255]).collect(),
        png::ColorType::Indexed => return Err(Error::new(ErrorCode::Unsupported, "indexed PNG not expanded")),
    };
    Ok(Rgba { w, h, px })
}

fn safe_file(name: &str) -> String {
    name.chars().map(|c| if c.is_ascii_alphanumeric() || c == '_' || c == '-' { c } else { '_' }).collect()
}

/// Builds `<editor_dest>/modded/` (replaced as a whole). `editor_dest` must hold the extracted art (base icons).
pub fn build(inp: &ModdedInputs, editor_dest: &Path, p: &mut dyn Progress) -> Result<ModdedInfo> {
    // taken before anything is read: a mod that changes while this runs leaves the overlay out of date
    let fp = fingerprint(inp, editor_dest);
    // every mod is opened once; a packaged one is read all through by the install's checks
    let mut trees = Trees::default();
    let mut problems = inp.problems.clone();
    let mut unread = HashSet::new();
    for m in inp.mods.iter().chain(&inp.looks) {
        if p.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "Canceled."));
        }
        p.report(None, "Reading mods");
        if let Err(e) = trees.get(&m.dir, &|| p.canceled())
            && unread.insert(m.dir.clone())
        {
            problems.push(e);
        }
    }
    if p.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "Canceled."));
    }
    p.report(None, "Reading mod items");
    let index: HashMap<String, String> = crate::util::read_json(&editor_dest.join(ICON_INDEX)).ok().flatten().unwrap_or_default();
    let base_icon = |name: &str| -> Option<String> {
        let rel = format!("icons/{name}_icon.webp");
        editor_dest.join(&rel).is_file().then_some(rel)
    };
    // definitions, first source per GUID wins: exports, then packs (profile, game, library order)
    let mut defs: Vec<Def> = read_exports(inp, &mut problems);
    let mut mods_by_id: HashMap<&str, &ModSource> = HashMap::new();
    for m in &inp.mods {
        mods_by_id.entry(m.id.as_str()).or_insert(m);
        if let Ok(tree) = trees.get(&m.dir, &|| false) {
            defs.extend(read_packs(m, &tree, &mut problems));
        }
    }
    let mut seen = HashSet::new();
    defs.retain(|d| seen.insert(d.guid.clone()));
    // icons from assets.json (by GUID)
    let mut asset_icons: HashMap<String, (Rc<ModTree>, PathBuf)> = HashMap::new();
    let mut retex: Vec<(String, Rc<ModTree>, PathBuf, String)> = Vec::new();
    let mut retex_seen = HashSet::new();
    for m in &inp.mods {
        let Ok(tree) = trees.get(&m.dir, &|| false) else { continue };
        for (kind, guid, file) in read_assets(&tree, &mut problems) {
            match kind.as_str() {
                "icon" => {
                    asset_icons.entry(guid).or_insert_with(|| (tree.clone(), file));
                }
                "texture" if index.contains_key(&guid) && retex_seen.insert(guid.clone()) => {
                    retex.push((guid, tree.clone(), file, m.id.clone()));
                }
                _ => {}
            }
        }
    }
    let tmp = editor_dest.join(format!(".{DIR}-{}-{:x}", std::process::id(), crate::util::now_unix()));
    let result = (|| {
        let icons_dir = tmp.join("icons");
        let mut n_icons = 0usize;
        let mut png_icon = |png: Result<Rgba>, stem: &str, problems: &mut Vec<String>| -> Option<String> {
            let rel = format!("{DIR}/icons/{}.webp", safe_file(stem));
            match png.and_then(|img| {
                let (w, h) = image::fit_within(img.w, img.h, super::editor::ICON_SIZE, super::editor::ICON_SIZE);
                image::encode_webp(&image::resize(&img, w, h))
            }) {
                Ok(b) => match write_file(&icons_dir.join(format!("{}.webp", safe_file(stem))), &b) {
                    Ok(_) => {
                        n_icons += 1;
                        Some(rel)
                    }
                    Err(e) => {
                        problems.push(e.message);
                        None
                    }
                },
                Err(e) => {
                    problems.push(e.message);
                    None
                }
            }
        };
        // a PNG of a mod (`rel` in its folder or package), or one on disk (a runtime export's absolute path)
        let in_mod = |tree: &ModTree, rel: &Path| -> Result<Rgba> {
            let shown = tree.shown(&rel.to_string_lossy());
            tree.read(rel, MAX_DATA)
                .map_err(|e| Error::new(ErrorCode::Parse, e))
                .and_then(|b| decode_png_bytes(&b))
                .map_err(|e| Error::new(e.code, format!("{shown}: {}", e.message)))
        };
        let mut items = Vec::new();
        for (i, d) in defs.iter().enumerate() {
            if p.canceled() {
                return Err(Error::new(ErrorCode::Canceled, "Canceled."));
            }
            p.report(Some(i as f32 / defs.len().max(1) as f32), "Preparing mod items");
            let Some(id) = item_id(&d.guid) else {
                problems.push(format!("{}: bad GUID {}", d.name, d.guid));
                continue;
            };
            let mod_id = d.mod_id.clone();
            let mod_dir = d.mod_dir.clone().or_else(|| mod_id.as_deref().and_then(|m| mods_by_id.get(m)).map(|m| m.dir.clone()));
            let mut icon = None;
            if let Some((tree, f)) = asset_icons.get(&d.guid) {
                icon = png_icon(in_mod(tree, f), &d.name, &mut problems);
            }
            if icon.is_none() {
                icon = match &d.icon {
                    Some(IconRef::Png(f)) => {
                        // relative: a file of the definition's mod
                        match mod_dir.as_ref().filter(|_| f.is_relative()) {
                            Some(m) => trees.get(m, &|| false).ok().filter(|t| t.has(f)).and_then(|t| png_icon(in_mod(&t, f), &d.name, &mut problems)),
                            None => f.is_file().then(|| png_icon(decode_png(f), &d.name, &mut problems)).flatten(),
                        }
                    }
                    Some(IconRef::Alias(a)) => {
                        let a = a.strip_prefix("item:").unwrap_or(a);
                        base_icon(a).or_else(|| index.get(&a.to_ascii_lowercase()).and_then(|n| base_icon(n)))
                    }
                    None => None,
                };
            }
            if icon.is_none() {
                icon = d.base.as_deref().and_then(base_icon);
            }
            items.push(ModdedItem {
                id,
                guid: d.guid.clone(),
                debug: d.name.clone(),
                base: d.base.clone(),
                names: d.names.clone(),
                rarity: d.rarity.clone(),
                max_stack: d.max_stack,
                icon,
                mod_id,
                source: d.source.into(),
                placeholder: d.placeholder,
            });
        }
        let mut overrides = Vec::new();
        for (guid, tree, file, mod_id) in &retex {
            let (Some(id), Some(stem)) = (item_id(guid), index.get(guid)) else { continue };
            if let Some(icon) = png_icon(in_mod(tree, file), &format!("vanilla_{stem}"), &mut problems) {
                overrides.push(IconOverride { id, guid: guid.clone(), icon, mod_id: Some(mod_id.clone()) });
            }
        }
        problems.truncate(50);
        let generated = crate::util::now_rfc3339();
        let overlay = Overlay { format: 1, generated: generated.clone(), fingerprint: fp.clone(), items, icons: overrides, problems: problems.clone() };
        std::fs::create_dir_all(&tmp).map_err(crate::util::io_at(&tmp, "creating"))?;
        crate::util::write_json_atomic(&tmp.join("items.json"), &overlay)?;
        p.report(None, "Reading mod character looks");
        let game = inp.game.as_ref().map(|g| g.path.as_path());
        let looks = super::modded_looks::write(&look_sources(inp), game, inp.data.as_deref(), &tmp, &mut trees, &inp.problems)?;
        // a mod whose looks could not be read or copied is skipped there; say why with the rest
        let mut problems = problems;
        let said: HashSet<String> = problems.iter().cloned().collect();
        problems.extend(looks["problems"].as_array().into_iter().flatten().filter_map(Value::as_str)
            .filter(|p| !said.contains(*p)).map(|p| format!("looks: {p}")));
        let info = ModdedInfo {
            format: 1,
            recipe: MODDED_RECIPE,
            fingerprint: fp,
            generated,
            items: overlay.items.len(),
            icons: n_icons,
            mods: summarize_mods(&inp.mods),
            exports: inp.exports.iter().map(|e| e.display().to_string()).collect(),
            problems,
        };
        crate::util::write_json_atomic(&tmp.join("source.json"), &info)?;
        // swap in
        let cur = editor_dest.join(DIR);
        let old = editor_dest.join(format!(".old-{DIR}-{}", std::process::id()));
        if cur.exists() {
            std::fs::rename(&cur, &old).map_err(crate::util::io_at(&cur, "moving"))?;
        }
        if let Err(e) = std::fs::rename(&tmp, &cur) {
            let _ = std::fs::rename(&old, &cur);
            return Err(crate::util::io_at(&cur, "replacing")(e));
        }
        let _ = std::fs::remove_dir_all(&old);
        Ok(info)
    })();
    let _ = std::fs::remove_dir_all(&tmp);
    result
}

/// true when `<editor_dest>/modded/` was made from exactly these inputs.
pub fn current(inp: &ModdedInputs, editor_dest: &Path) -> bool {
    let info = read_info(editor_dest);
    let Some(info) = info.as_ref() else { return false };
    info.recipe == MODDED_RECIPE && info.fingerprint == fingerprint(inp, editor_dest)
}

/// [`current`] using already-read `modded/source.json` and `editor-assets/source.json` metadata.
pub fn current_with(inp: &ModdedInputs, info: Option<&ModdedInfo>, art_source: Option<&super::SourceInfo>) -> bool {
    info.is_some_and(|i| i.recipe == MODDED_RECIPE && i.fingerprint == fingerprint_with_source(inp, art_source))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tmp(tag: &str) -> PathBuf {
        let p = std::env::temp_dir().join(format!("kiln-modded-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p).unwrap();
        p
    }

    fn png(path: &Path, w: u32, h: u32, rgba: [u8; 4]) {
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let mut out = Vec::new();
        {
            let mut e = png::Encoder::new(&mut out, w, h);
            e.set_color(png::ColorType::Rgba);
            e.set_depth(png::BitDepth::Eight);
            e.write_header().unwrap().write_image_data(&(0..w * h).flat_map(|_| rgba).collect::<Vec<u8>>()).unwrap();
        }
        std::fs::write(path, out).unwrap();
    }

    #[test]
    fn ids_guids_and_jsonc() {
        // kiln.content's rule (NewContent.IdOf), checked against the lab export: Kiln_Kitbash_Sword = 0x68338301
        assert_eq!(item_id("0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4"), Some(0x6833_8301));
        assert_eq!(guid_bytes("00000001-0002-0003-0405-060708090a0b").unwrap(), [1, 0, 0, 0, 2, 0, 3, 0, 4, 5, 6, 7, 8, 9, 10, 11]);
        assert!(guid_bytes("nope").is_none());
        let v = parse_jsonc("{ // c\n \"a\": [1, 2,], /* x */ \"s\": \"a // not a comment, é\", }").unwrap();
        assert_eq!(v["a"].as_array().unwrap().len(), 2);
        assert_eq!(v["s"], "a // not a comment, é");
    }

    #[test]
    fn overlay_from_export_packs_and_assets() {
        let root = tmp("overlay");
        let art = root.join("editor-assets");
        std::fs::create_dir_all(art.join("icons")).unwrap();
        for n in ["Material_T1_Resin", "Weapon_T1_1H_SwordEpic_01", "Weapon_T4_1H_SwordEpic_02"] {
            std::fs::write(art.join(format!("icons/{n}_icon.webp")), b"x").unwrap();
        }
        // the vanilla Powder Ball icon's GUID, for a retexture
        std::fs::write(art.join(ICON_INDEX), r#"{"010932d7-557d-4dd5-9960-e538ff6e1c9e": "Consumable_Grenade"}"#).unwrap();
        // a mod with a data pack (JSONC), a pack icon, an assets.json icon and a retexture
        let m = root.join("mods/sample");
        std::fs::create_dir_all(m.join("content")).unwrap();
        std::fs::write(m.join("kiln.mod.json"), r#"{"id": "sample", "version": "1.0.0"}"#).unwrap();
        std::fs::write(m.join("content/items.json"), r#"{
            // a comment
            "items": {"add": [
                {"guid": "7b7c5f14-2a9c-4b7e-9a3f-10e2bb6e12c9", "name": "Kiln_Ember", "base": "Material_T1_Resin",
                 "displayName": "Emberseal", "fields": {"maxStackSize": 50, "rarity": "Rare"}},
                {"guid": "11111111-2222-3333-4444-555555555555", "name": "Kiln_PackIcon", "base": "Material_T1_Resin",
                 "icon": "icons/pack.png", "texts": {"en": {"name": "Pack Icon"}, "pt-br": {"name": "Ícone"}}},
                {"guid": "22222222-2222-3333-4444-555555555555", "name": "Kiln_Alias", "base": "Material_T1_Resin",
                 "icon": "item:Weapon_T4_1H_SwordEpic_02"},
            ]}
        }"#).unwrap();
        png(&m.join("icons/pack.png"), 200, 100, [10, 20, 30, 255]);
        std::fs::create_dir_all(m.join("assets")).unwrap();
        png(&m.join("assets/ember.png"), 64, 64, [200, 10, 10, 255]);
        png(&m.join("assets/retex.png"), 32, 32, [1, 2, 3, 255]);
        std::fs::write(m.join("assets/assets.json"), r#"{"entries": [
            {"kind": "icon", "guid": "7b7c5f14-2a9c-4b7e-9a3f-10e2bb6e12c9", "file": "ember.png"},
            {"kind": "texture", "guid": "010932d7-557d-4dd5-9960-e538ff6e1c9e", "type": "keen::UiTextureResource", "file": "retex.png"}]}"#).unwrap();
        // a runtime export: a code-defined item with an absolute PNG icon (Z: path under Proton), and one also in the pack
        png(&root.join("glacier.png"), 96, 96, [0, 0, 255, 255]);
        // the game's view of the file: Z:\… under Proton, the path as it is on Windows
        let z = if cfg!(windows) {
            root.join("glacier.png").display().to_string()
        } else {
            format!("Z:{}", root.join("glacier.png").display()).replace('/', "\\")
        };
        let export = root.join("content-definitions.json");
        std::fs::write(&export, serde_json::json!({"format": 1, "definitions": [
            {"kind": "item", "guid": "7d3e9b52-1c84-4f0a-a6d7-5e2b8c9f1a03", "id": "0x0", "name": "Kiln_Sample_Glacier",
             "base": "Weapon_T1_1H_SwordEpic_01", "mod": "newitems", "iconFile": z,
             "definition": {"name": "Kiln_Sample_Glacier", "base": "Weapon_T1_1H_SwordEpic_01", "model": "item:Weapon_T4_1H_SwordEpic_02",
                            "texts": {"en": {"name": "Glacier"}, "de": {"name": "Gletscher"}}, "fields": {"rarity": "Epic"}}},
            {"kind": "item", "guid": "b84f2c6e-9a17-4d3b-8e50-c1f7a2d6e9b4", "name": "Kiln_Sample_FrostMail", "base": "Armor_T1_Warrior_DPS_Chest",
             "mod": "newitems", "definition": {"model": "item:Armor_T2_Warrior_Tank_Chest", "texts": {"en": {"name": "Frost Mail"}}}},
            {"kind": "recipe", "guid": "e2a6c8f4-3b19-4d75-9c02-7f5e1a8b4d36", "name": "Kiln_Sample_Glacier_Recipe"},
            {"kind": "item", "guid": "7b7c5f14-2a9c-4b7e-9a3f-10e2bb6e12c9", "name": "Kiln_Ember", "base": "Material_T1_Resin",
             "mod": "sample", "displayName": "Emberseal", "definition": {"base": "Material_T1_Resin", "fields": {"rarity": "Rare", "maxStackSize": 50}}}]}).to_string()).unwrap();
        let inp = ModdedInputs {
            exports: vec![export.clone()],
            mods: vec![ModSource { id: "sample".into(), dir: m.clone(), origin: "library".into() }],
            looks: vec![],
            game: None,
            ..Default::default()
        };
        assert!(!current(&inp, &art));
        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        assert_eq!(info.items, 5, "{:?}", info.problems);
        assert!(current(&inp, &art));
        let ov: Overlay = crate::util::read_json(&art.join("modded/items.json")).unwrap().unwrap();
        let by = |n: &str| ov.items.iter().find(|i| i.debug == n).unwrap().clone();
        let g = by("Kiln_Sample_Glacier");
        assert_eq!(g.id, item_id("7d3e9b52-1c84-4f0a-a6d7-5e2b8c9f1a03").unwrap());
        assert_eq!((g.names["en"].as_str(), g.rarity.as_deref(), g.source.as_str()), ("Glacier", Some("Epic"), "runtime"));
        assert_eq!(g.icon.as_deref(), Some("modded/icons/Kiln_Sample_Glacier.webp"), "the export's PNG, not the model");
        // kitbash model ref, no icon of its own: the base item's icon (none extracted here)
        assert_eq!(by("Kiln_Sample_FrostMail").icon, None);
        let e = by("Kiln_Ember");
        assert_eq!((e.source.as_str(), e.max_stack, e.names["en"].as_str()), ("runtime", Some(50), "Emberseal"));
        assert_eq!(e.icon.as_deref(), Some("modded/icons/Kiln_Ember.webp"), "assets.json icon");
        let pk = by("Kiln_PackIcon");
        assert_eq!((pk.names["pt"].as_str(), pk.mod_id.as_deref()), ("Ícone", Some("sample")));
        let pi = image::decode_webp(&std::fs::read(art.join(pk.icon.unwrap())).unwrap()).unwrap();
        assert_eq!((pi.w, pi.h), (96, 48));
        assert_eq!(by("Kiln_Alias").icon.as_deref(), Some("icons/Weapon_T4_1H_SwordEpic_02_icon.webp"));
        assert_eq!(ov.icons.len(), 1);
        assert_eq!(ov.icons[0].id, item_id("010932d7-557d-4dd5-9960-e538ff6e1c9e").unwrap());
        // a changed pack makes it stale
        std::thread::sleep(std::time::Duration::from_millis(1100));
        std::fs::write(m.join("content/more.json"), r#"{"items": {"add": []}}"#).unwrap();
        assert!(!current(&inp, &art));
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn looks_are_built_with_the_overlay_and_say_their_problems() {
        let root = tmp("looks");
        let art = root.join("editor-assets");
        std::fs::create_dir_all(&art).unwrap();
        let m = root.join("mods/looks");
        std::fs::create_dir_all(&m).unwrap();
        std::fs::write(m.join("kiln.mod.json"), r#"{"id": "looks", "version": "1.0.0"}"#).unwrap();
        let game = root.join("game");
        let report = super::super::modded_looks::report_path(&game, "looks");
        let write_report = |extra: &str| {
            std::fs::create_dir_all(report.parent().unwrap()).unwrap();
            std::fs::write(&report, serde_json::json!({"format": 1, "note": extra, "blocks": {"braids": {"items": [{"guid":
                "0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4", "name": "Kiln_Braids"}], "bodyLook": "hair",
                "worn": {"model": "11111111-2222-5333-8444-555555555555"}}}}).to_string()).unwrap();
        };
        write_report("");
        let install = crate::game::GameInstall {
            id: "client".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let inp = ModdedInputs { exports: vec![], mods: vec![ModSource { id: "looks".into(), dir: m.clone(), origin: "library".into() }],
            looks: vec![], game: Some(install), ..Default::default() };
        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        let looks: Value = crate::util::read_json(&art.join("modded/looks.json")).unwrap().unwrap();
        assert_eq!(looks["items"][0]["key"], "looks:braids");
        assert_eq!(looks["items"][0]["model"], Value::Null);
        // the look whose model was not found is in the build's problems, with the rest
        assert!(info.problems.iter().any(|p| p.starts_with("looks: looks: braids.model: no glTF file")), "{:?}", info.problems);
        assert!(current(&inp, &art));
        // the game writing the report again (it loaded the mods) makes the looks stale
        write_report("loaded again");
        assert!(!current(&inp, &art));
        build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        assert!(current(&inp, &art));
        // a folder made by the recipe before the looks (2) is not current: the next run rebuilds it, looks and all
        let src = art.join("modded/source.json");
        let mut old: Value = crate::util::read_json(&src).unwrap().unwrap();
        old["recipe"] = 2.into();
        old["fingerprint"] = old["fingerprint"].as_str().unwrap().replacen("modded 5\n", "modded 3\n", 1).into();
        crate::util::write_json_atomic(&src, &old).unwrap();
        assert!(!current(&inp, &art));
        std::fs::remove_dir_all(&root).unwrap();
    }

    fn write_pack_mod(dir: &Path, id: &str, version: &str, items: serde_json::Value) {
        std::fs::create_dir_all(dir.join("content")).unwrap();
        std::fs::write(
            dir.join("kiln.mod.json"),
            serde_json::json!({"id": id, "version": version}).to_string(),
        )
        .unwrap();
        std::fs::write(
            dir.join("content/items.json"),
            serde_json::json!({"items": {"add": items}}).to_string(),
        )
        .unwrap();
    }

    fn fake_hash(n: u32) -> String {
        format!("kdh1:{n:064x}")
    }

    fn write_profile_meta(dirs: &crate::paths::DataDirs, pid: &str, kiln_mods: Vec<crate::profile::ProfileMod>) {
        let mut p = crate::profile::create(dirs, pid, None).unwrap();
        p.mods.kiln = kiln_mods;
        crate::profile::save(dirs, &p).unwrap();
    }

    #[test]
    fn library_prunes_32_archived_versions_to_newest_and_dedups_summary() {
        let root = tmp("prune-32");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let art = root.join("editor-assets");
        std::fs::create_dir_all(art.join("icons")).unwrap();
        for n in 1u32..=32 {
            let ver = format!("0.{n}.0");
            let hash = fake_hash(n);
            let dir = dirs.library_entry(crate::manifest::ModKind::Kiln, "kiln-auto-loot", &ver, &hash).unwrap();
            let guid = format!("00000000-0000-4000-8000-{n:012x}");
            write_pack_mod(
                &dir,
                "kiln-auto-loot",
                &ver,
                serde_json::json!([{"guid": guid, "name": format!("AutoLoot_V{n}"), "displayName": format!("Auto Loot {n}")}]),
            );
        }

        let inp = collect_inputs(&dirs, None);
        assert_eq!(inp.mods.len(), 1, "only the single newest unreferenced version is scanned: {:?}", inp.mods);
        assert_eq!(inp.mods[0].id, "kiln-auto-loot");
        assert_eq!(inp.mods[0].origin, "library");
        assert!(
            inp.mods[0].dir.file_name().unwrap().to_string_lossy().starts_with("0.32.0+"),
            "expected newest version 0.32.0, got {}",
            inp.mods[0].dir.display()
        );

        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        assert_eq!(info.items, 1);
        assert_eq!(info.mods, vec!["kiln-auto-loot (library)"]);
        assert!(current(&inp, &art));
        let ov: Overlay = crate::util::read_json(&art.join("modded/items.json")).unwrap().unwrap();
        assert_eq!(ov.items.len(), 1);
        assert_eq!(ov.items[0].debug, "AutoLoot_V32");

        // Editing an archived pruned old version does not invalidate the overlay fingerprint.
        let old_dir = dirs.library_entry(crate::manifest::ModKind::Kiln, "kiln-auto-loot", "0.1.0", &fake_hash(1)).unwrap();
        std::fs::write(old_dir.join("content/extra.json"), r#"{"items":{"add":[]}}"#).unwrap();
        assert!(current(&inp, &art));

        // Legacy recipe-1 metadata on disk with repeated mod names is treated as stale so it rebuilds cleanly.
        let stale = ModdedInfo {
            recipe: 1,
            mods: vec!["kiln-auto-loot (library)".into(); 32],
            ..info.clone()
        };
        crate::util::write_json_atomic(&art.join("modded/source.json"), &stale).unwrap();
        assert!(!current(&inp, &art));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn numeric_semver_ordering_and_deterministic_tie_breaking() {
        let root = tmp("semver-order");
        let dirs = crate::paths::DataDirs::at(root.join("data"));

        // Numeric order: 0.10.0 > 0.9.0 even though "0.9.0+ffffffff" > "0.10.0+00000001" lexicographically.
        let d9 = dirs.library().join("kiln/order-mod/0.9.0+ffffffff");
        let d10 = dirs.library().join("kiln/order-mod/0.10.0+00000001");
        write_pack_mod(&d9, "order-mod", "0.9.0", serde_json::json!([]));
        write_pack_mod(&d10, "order-mod", "0.10.0", serde_json::json!([]));

        // Prerelease precedence: 1.0.0 > 1.0.0-beta.10 > 1.0.0-beta.2.
        for (folder, ver) in [
            ("1.0.0-beta.2+ffffffff", "1.0.0-beta.2"),
            ("1.0.0-beta.10+00000002", "1.0.0-beta.10"),
            ("1.0.0+00000001", "1.0.0"),
        ] {
            write_pack_mod(&dirs.library().join("kiln/pre-mod").join(folder), "pre-mod", ver, serde_json::json!([]));
        }

        // Equal semver tie-breaking without import records: deterministic by folder name.
        let ta = dirs.library().join("kiln/tie-mod/1.0.0+aaaa1111");
        let tb = dirs.library().join("kiln/tie-mod/1.0.0+bbbb2222");
        write_pack_mod(&ta, "tie-mod", "1.0.0", serde_json::json!([]));
        write_pack_mod(&tb, "tie-mod", "1.0.0", serde_json::json!([]));

        // Equal semver tie-breaking with import records: newer `imported` timestamp wins over folder name.
        let older_imp = dirs.library().join("kiln/imp-mod/1.0.0+ffff9999");
        let newer_imp = dirs.library().join("kiln/imp-mod/1.0.0+00001111");
        write_pack_mod(&older_imp, "imp-mod", "1.0.0", serde_json::json!([]));
        write_pack_mod(&newer_imp, "imp-mod", "1.0.0", serde_json::json!([]));
        std::fs::write(crate::util::with_suffix(&older_imp, ".json"), r#"{"imported":"2026-12-01T00:00:00Z"}"#).unwrap();
        std::fs::write(crate::util::with_suffix(&newer_imp, ".json"), r#"{"imported":"2026-12-10T00:00:00Z"}"#).unwrap();

        // Non-semver 4-part numeric fallback: 1.2.3.10 > 1.2.3.9.
        let n9 = dirs.library().join("kiln/four-mod/1.2.3.9+ffffffff");
        let n10 = dirs.library().join("kiln/four-mod/1.2.3.10+00000001");
        write_pack_mod(&n9, "four-mod", "1.2.3.9", serde_json::json!([]));
        write_pack_mod(&n10, "four-mod", "1.2.3.10", serde_json::json!([]));

        let inp = collect_inputs(&dirs, None);
        let picked = |id: &str| {
            inp.mods
                .iter()
                .find(|m| m.id == id)
                .unwrap()
                .dir
                .file_name()
                .unwrap()
                .to_string_lossy()
                .into_owned()
        };
        assert_eq!(inp.mods.len(), 5);
        assert_eq!(picked("order-mod"), "0.10.0+00000001");
        assert_eq!(picked("pre-mod"), "1.0.0+00000001");
        assert_eq!(picked("tie-mod"), "1.0.0+bbbb2222");
        assert_eq!(picked("imp-mod"), "1.0.0+00001111");
        assert_eq!(picked("four-mod"), "1.2.3.10+00000001");

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn two_profiles_pinning_different_versions_scan_both_and_name_mod_once() {
        let root = tmp("two-profiles");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let art = root.join("editor-assets");
        std::fs::create_dir_all(art.join("icons")).unwrap();

        let shared_guid = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        let versions = [
            ("0.1.0", fake_hash(1), "11111111-1111-4111-8111-111111111101", "Item_V01"),
            ("0.9.0", fake_hash(9), "11111111-1111-4111-8111-111111111109", "Item_V09"),
            ("0.10.0", fake_hash(10), "11111111-1111-4111-8111-111111111110", "Item_V10"),
            ("0.11.0", fake_hash(11), "11111111-1111-4111-8111-111111111111", "Item_V11"),
        ];
        for (ver, hash, uniq_guid, uniq_name) in &versions {
            let dir = dirs.library_entry(crate::manifest::ModKind::Kiln, "multi-ver", ver, hash).unwrap();
            write_pack_mod(
                &dir,
                "multi-ver",
                ver,
                serde_json::json!([
                    {"guid": shared_guid, "name": "Shared_Item", "displayName": format!("Shared {ver}")},
                    {"guid": uniq_guid, "name": uniq_name, "displayName": uniq_name}
                ]),
            );
        }

        write_profile_meta(
            &dirs,
            "profile-old",
            vec![crate::profile::ProfileMod { id: "multi-ver".into(), version: "0.9.0".into(), hash: fake_hash(9), enabled: true }],
        );
        write_profile_meta(
            &dirs,
            "profile-new",
            vec![crate::profile::ProfileMod { id: "multi-ver".into(), version: "0.10.0".into(), hash: fake_hash(10), enabled: true }],
        );

        let inp = collect_inputs(&dirs, None);
        assert_eq!(inp.mods.len(), 2, "both pinned versions scanned, unreferenced 0.1.0 and 0.11.0 pruned: {:?}", inp.mods);
        let names: Vec<String> = inp.mods.iter().map(|m| m.dir.file_name().unwrap().to_string_lossy().into_owned()).collect();
        assert!(names[0].starts_with("0.10.0+"), "newest pinned version first: {names:?}");
        assert!(names[1].starts_with("0.9.0+"), "older pinned version second: {names:?}");

        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        assert_eq!(info.mods, vec!["multi-ver (profile)"], "mod named once even when 2 versions are pinned");
        let ov: Overlay = crate::util::read_json(&art.join("modded/items.json")).unwrap().unwrap();
        let debugs: Vec<&str> = ov.items.iter().map(|i| i.debug.as_str()).collect();
        assert!(debugs.contains(&"Item_V09"), "older pinned profile item kept: {debugs:?}");
        assert!(debugs.contains(&"Item_V10"), "newer pinned profile item kept: {debugs:?}");
        assert!(!debugs.contains(&"Item_V01"), "unreferenced old version pruned");
        assert!(!debugs.contains(&"Item_V11"), "unreferenced unused version pruned");
        let shared = ov.items.iter().find(|i| i.debug == "Shared_Item").unwrap();
        assert_eq!(shared.names["en"], "Shared 0.10.0");

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn active_copy_mode_profile_wins_without_duplicating_library_or_archived_versions() {
        let root = tmp("active-copy");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let game_dir = root.join("game");
        let art = root.join("editor-assets");
        std::fs::create_dir_all(art.join("icons")).unwrap();
        std::fs::create_dir_all(game_dir.join("kiln")).unwrap();

        let shared_guid = "bbbbbbbb-cccc-4ddd-8eee-ffffffffffff";
        for n in 1u32..=5 {
            let ver = format!("0.{n}.0");
            let hash = fake_hash(n);
            let dir = dirs.library_entry(crate::manifest::ModKind::Kiln, "active-mod", &ver, &hash).unwrap();
            let uniq_guid = format!("22222222-2222-4222-8222-{n:012x}");
            write_pack_mod(
                &dir,
                "active-mod",
                &ver,
                serde_json::json!([
                    {"guid": shared_guid, "name": "Shared_Active", "displayName": format!("Lib {ver}")},
                    {"guid": uniq_guid, "name": format!("Active_V{n}")}
                ]),
            );
        }
        // Active game profile uses Copy mode for 0.4.0; another launcher profile pins 0.2.0.
        let copy_dir = game_dir.join("kiln/profiles/p-active/kiln/active-mod");
        write_pack_mod(
            &copy_dir,
            "active-mod",
            "0.4.0",
            serde_json::json!([
                {"guid": shared_guid, "name": "Shared_Active", "displayName": "Active Copy 0.4.0"},
                {"guid": "22222222-2222-4222-8222-000000000004", "name": "Active_V4"}
            ]),
        );
        let profile_file = serde_json::json!({
            "format": 1,
            "id": "p-active",
            "name": "Active",
            "generation": 1,
            "written": "2026-12-16T00:00:00Z",
            "mods": {
                "kiln": [{
                    "id": "active-mod",
                    "version": "0.4.0",
                    "path": "profiles/p-active/kiln/active-mod",
                    "hash": fake_hash(4),
                    "enabled": true
                }]
            }
        });
        std::fs::write(game_dir.join("kiln/profile.json"), profile_file.to_string()).unwrap();
        assert!(crate::profile::read_game_profile(&game_dir).unwrap().is_some());
        write_profile_meta(
            &dirs,
            "p-active",
            vec![crate::profile::ProfileMod { id: "active-mod".into(), version: "0.4.0".into(), hash: fake_hash(4), enabled: true }],
        );
        write_profile_meta(
            &dirs,
            "p-older",
            vec![crate::profile::ProfileMod { id: "active-mod".into(), version: "0.2.0".into(), hash: fake_hash(2), enabled: true }],
        );

        let game = crate::game::GameInstall {
            id: "test-game".into(),
            kind: crate::game::GameKind::Client,
            app_id: 1203620,
            path: game_dir.clone(),
            exe: "enshrouded.exe".into(),
            library: None,
            build_id: None,
            exe_sha256: None,
            platform: if cfg!(windows) { crate::game::Platform::Windows } else { crate::game::Platform::Proton },
            prefix: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Copy,
            source: "manual".into(),
        };

        let inp = collect_inputs(&dirs, Some(&game));
        assert_eq!(inp.mods.len(), 2, "copy-mode active 0.4.0 + pinned 0.2.0, no duplicate library 0.4.0 or archived versions: {:?}", inp.mods);
        assert_eq!(path_key(&inp.mods[0].dir), path_key(&copy_dir));
        assert!(inp.mods[1].dir.file_name().unwrap().to_string_lossy().starts_with("0.2.0+"));

        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        assert_eq!(info.mods, vec!["active-mod (profile)"]);
        let ov: Overlay = crate::util::read_json(&art.join("modded/items.json")).unwrap().unwrap();
        assert_eq!(ov.items.iter().find(|i| i.debug == "Shared_Active").unwrap().names["en"], "Active Copy 0.4.0");
        assert!(ov.items.iter().any(|i| i.debug == "Active_V2"));
        assert!(!ov.items.iter().any(|i| i.debug == "Active_V5"));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn enabled_mods_without_content_are_read_for_their_looks() {
        let root = tmp("looks-only");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let game_dir = root.join("game");
        let mods = game_dir.join("kiln/mods");
        // a code-only mod (the character looks sample as a .kiln: a DLL, blocks/ and kiln.mod.json), one switched off,
        // one with a data pack
        std::fs::create_dir_all(mods.join("code-only/blocks")).unwrap();
        std::fs::write(mods.join("code-only/kiln.mod.json"), r#"{"id": "character-looks", "name": "Character looks sample"}"#).unwrap();
        std::fs::write(mods.join("code-only/blocks/races.json"), r#"{"characterColors": {"ember": {"name": "Ember"}}}"#).unwrap();
        std::fs::create_dir_all(mods.join("off")).unwrap();
        std::fs::write(mods.join("off/kiln.mod.json"), r#"{"id": "off"}"#).unwrap();
        std::fs::write(mods.join("off/.disabled"), "").unwrap();
        write_pack_mod(&mods.join("pack"), "pack", "1.0.0", serde_json::json!([]));
        let game = crate::game::GameInstall {
            id: "test-game".into(), kind: crate::game::GameKind::Client, app_id: 1203620, path: game_dir.clone(), exe: "enshrouded.exe".into(),
            library: None, build_id: None, exe_sha256: None,
            platform: if cfg!(windows) { crate::game::Platform::Windows } else { crate::game::Platform::Proton },
            prefix: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let inp = collect_inputs(&dirs, Some(&game));
        assert_eq!(inp.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["pack"]);
        assert_eq!(inp.looks, vec![ModSource { id: "character-looks".into(), dir: mods.join("code-only"), origin: "game".into() }]);
        assert_eq!(look_sources(&inp).iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["pack", "character-looks"]);
        // its looks before the game has read them: pending; the report the game writes changes the fingerprint
        let art = root.join("editor-assets");
        std::fs::create_dir_all(&art).unwrap();
        build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        let looks: Value = crate::util::read_json(&art.join("modded/looks.json")).unwrap().unwrap();
        let entry = looks["mods"].as_array().unwrap().iter().find(|m| m["id"] == "character-looks").cloned().unwrap();
        assert_eq!((entry["pending"].clone(), entry["name"].clone()), (Value::Bool(true), Value::from("Character looks sample")));
        assert!(current(&inp, &art));
        let report = super::super::modded_looks::report_path(&game_dir, "character-looks");
        std::fs::create_dir_all(report.parent().unwrap()).unwrap();
        std::fs::write(&report, r##"{"format": 1, "blocks": {"ember": {"characterColor": {"id": "0x7f00c001", "kind": "Skin",
            "color": "#b8452c", "tips": "#b8452c", "base": null, "unlock": "Always"}}}}"##).unwrap();
        assert!(!current(&inp, &art));
        build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        let looks: Value = crate::util::read_json(&art.join("modded/looks.json")).unwrap().unwrap();
        assert_eq!(looks["colors"][0]["name"], "Ember");
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn summarize_mods_and_unique_mod_ids_deduplicate_case_insensitively() {
        let mods = vec![
            ModSource { id: "Kiln-Auto-Loot".into(), dir: PathBuf::from("/a"), origin: "profile".into() },
            ModSource { id: "kiln-auto-loot".into(), dir: PathBuf::from("/b"), origin: "library".into() },
            ModSource { id: "more-spells".into(), dir: PathBuf::from("/c"), origin: "game".into() },
            ModSource { id: "MORE-SPELLS".into(), dir: PathBuf::from("/d"), origin: "library".into() },
            ModSource { id: "more-spells-dnd".into(), dir: PathBuf::from("/e"), origin: "library".into() },
        ];
        assert_eq!(
            summarize_mods(&mods),
            vec!["Kiln-Auto-Loot (profile)", "more-spells (game)", "more-spells-dnd (library)"]
        );
        assert_eq!(unique_mod_ids(&mods), vec!["Kiln-Auto-Loot", "more-spells", "more-spells-dnd"]);
    }

    #[test]
    fn dangling_migrated_and_future_profile_refs_preserve_existing_library_mods() {
        let root = tmp("dangling-moved");
        let dirs = crate::paths::DataDirs::at(root.join("data"));

        // 1. Dangling profile reference: profile pins deleted 0.1.0, library only has 0.2.0.
        let dangling_v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "dangling-mod", "0.2.0", &fake_hash(2)).unwrap();
        write_pack_mod(&dangling_v2, "dangling-mod", "0.2.0", serde_json::json!([]));
        write_profile_meta(
            &dirs,
            "p-dangling",
            vec![crate::profile::ProfileMod { id: "dangling-mod".into(), version: "0.1.0".into(), hash: fake_hash(1), enabled: true }],
        );

        // 2. Migrated pre-dev.27 library identity via library/kiln-moved.json: profile pins old hash of 1.0.0;
        //    library holds migrated 1.0.0 and unreferenced 2.0.0. Pinned migrated 1.0.0 wins and 2.0.0 is pruned.
        let old_hash = fake_hash(10);
        let new_hash = fake_hash(11);
        let moved_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "moved-mod", "1.0.0", &new_hash).unwrap();
        let moved_v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "moved-mod", "2.0.0", &fake_hash(12)).unwrap();
        write_pack_mod(&moved_v1, "moved-mod", "1.0.0", serde_json::json!([]));
        write_pack_mod(&moved_v2, "moved-mod", "2.0.0", serde_json::json!([]));
        std::fs::write(
            dirs.library().join("kiln-moved.json"),
            serde_json::json!([{"id": "moved-mod", "version": "1.0.0", "from": old_hash, "to": new_hash}]).to_string(),
        )
        .unwrap();
        write_profile_meta(
            &dirs,
            "p-moved",
            vec![crate::profile::ProfileMod { id: "moved-mod".into(), version: "1.0.0".into(), hash: old_hash, enabled: true }],
        );

        // 3. Profile meta.json with an unknown future dropins value still honors its mods.kiln pins.
        let fut_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "future-mod", "0.1.0", &fake_hash(21)).unwrap();
        let fut_v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "future-mod", "0.2.0", &fake_hash(22)).unwrap();
        write_pack_mod(&fut_v1, "future-mod", "0.1.0", serde_json::json!([]));
        write_pack_mod(&fut_v2, "future-mod", "0.2.0", serde_json::json!([]));
        let fut_pdir = dirs.profile("p-future");
        std::fs::create_dir_all(&fut_pdir).unwrap();
        std::fs::write(
            fut_pdir.join("meta.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-future",
                "name": "Future",
                "dropins": ["some_future_engine"],
                "mods": {
                    "kiln": [{"id": "future-mod", "version": "0.1.0", "hash": fake_hash(21), "enabled": true}]
                }
            })
            .to_string(),
        )
        .unwrap();

        // 4. Existing code-only pinned version (no content/) still suppresses archived older version with content/.
        let code_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "codeonly-mod", "0.1.0", &fake_hash(31)).unwrap();
        let code_v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "codeonly-mod", "0.2.0", &fake_hash(32)).unwrap();
        write_pack_mod(&code_v1, "codeonly-mod", "0.1.0", serde_json::json!([]));
        std::fs::create_dir_all(&code_v2).unwrap();
        std::fs::write(code_v2.join("kiln.mod.json"), r#"{"id":"codeonly-mod","version":"0.2.0"}"#).unwrap();
        write_profile_meta(
            &dirs,
            "p-codeonly",
            vec![crate::profile::ProfileMod { id: "codeonly-mod".into(), version: "0.2.0".into(), hash: fake_hash(32), enabled: true }],
        );

        // 5. Active game profile with empty/traversal paths or deleted folders does not suppress existing library mods.
        let badpath_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "badpath-mod", "0.1.0", &fake_hash(41)).unwrap();
        write_pack_mod(&badpath_v1, "badpath-mod", "0.1.0", serde_json::json!([]));
        let game_dir = root.join("game");
        std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
        std::fs::write(
            game_dir.join("kiln/profile.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-bad",
                "name": "Bad",
                "generation": 1,
                "written": "2026-12-16T00:00:00Z",
                "mods": {
                    "kiln": [
                        {"id": "badpath-mod", "version": "0.9.0", "path": "", "hash": fake_hash(99), "enabled": true},
                        {"id": "badpath-mod", "version": "0.8.0", "path": "../../escape", "hash": fake_hash(98), "enabled": true}
                    ]
                }
            })
            .to_string(),
        )
        .unwrap();
        let game = crate::game::GameInstall {
            id: "test-bad".into(),
            kind: crate::game::GameKind::Client,
            app_id: 1203620,
            path: game_dir,
            exe: "enshrouded.exe".into(),
            library: None,
            build_id: None,
            exe_sha256: None,
            platform: if cfg!(windows) { crate::game::Platform::Windows } else { crate::game::Platform::Proton },
            prefix: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Copy,
            source: "manual".into(),
        };

        let inp = collect_inputs(&dirs, Some(&game));
        let picked = |id: &str| {
            inp.mods
                .iter()
                .find(|m| m.id == id)
                .map(|m| (m.origin.clone(), m.dir.file_name().unwrap().to_string_lossy().into_owned()))
        };
        assert_eq!(picked("dangling-mod"), Some(("library".into(), format!("0.2.0+{}", &fake_hash(2)[5..13]))));
        assert_eq!(picked("moved-mod"), Some(("profile".into(), format!("1.0.0+{}", &new_hash[5..13]))));
        assert_eq!(picked("future-mod"), Some(("profile".into(), format!("0.1.0+{}", &fake_hash(21)[5..13]))));
        assert_eq!(picked("badpath-mod"), Some(("library".into(), format!("0.1.0+{}", &fake_hash(41)[5..13]))));
        assert_eq!(picked("codeonly-mod"), None, "existing pinned code-only version suppresses archived content version");
        assert_eq!(inp.mods.len(), 4, "unexpected inputs: {:?}", inp.mods);

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn symlinked_library_root_and_version_dir_match_profile_refs_without_duplicates() {
        use std::os::unix::fs::symlink;

        let root = tmp("symlinks");
        let real_data = root.join("real-data");
        let link_data = root.join("link-data");
        std::fs::create_dir_all(&real_data).unwrap();
        symlink(&real_data, &link_data).unwrap();

        let dirs = crate::paths::DataDirs::at(&link_data);
        let ext_v1 = root.join("external-v1");
        write_pack_mod(&ext_v1, "sym-mod", "0.1.0", serde_json::json!([]));
        let v1_link = dirs.library_entry(crate::manifest::ModKind::Kiln, "sym-mod", "0.1.0", &fake_hash(1)).unwrap();
        std::fs::create_dir_all(v1_link.parent().unwrap()).unwrap();
        symlink(&ext_v1, &v1_link).unwrap();
        let v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "sym-mod", "0.2.0", &fake_hash(2)).unwrap();
        write_pack_mod(&v2, "sym-mod", "0.2.0", serde_json::json!([]));

        // Active game profile points through the symlinked data root to v1 via Z: path.
        let game_dir = root.join("game");
        std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
        let z_path = format!("Z:{}", v1_link.display()).replace('/', "\\");
        std::fs::write(
            game_dir.join("kiln/profile.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-sym",
                "name": "Sym",
                "generation": 1,
                "written": "2026-12-16T00:00:00Z",
                "mods": {
                    "kiln": [{
                        "id": "sym-mod",
                        "version": "0.1.0",
                        "path": z_path,
                        "hash": fake_hash(1),
                        "enabled": true
                    }]
                }
            })
            .to_string(),
        )
        .unwrap();
        write_profile_meta(
            &dirs,
            "p-sym",
            vec![crate::profile::ProfileMod { id: "sym-mod".into(), version: "0.1.0".into(), hash: fake_hash(1), enabled: true }],
        );
        let game = crate::game::GameInstall {
            id: "test-sym".into(),
            kind: crate::game::GameKind::Client,
            app_id: 1203620,
            path: game_dir,
            exe: "enshrouded.exe".into(),
            library: None,
            build_id: None,
            exe_sha256: None,
            platform: crate::game::Platform::Proton,
            prefix: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Z,
            source: "manual".into(),
        };

        let inp = collect_inputs(&dirs, Some(&game));
        assert_eq!(inp.mods.len(), 1, "symlinked active v1 deduplicated against library and unreferenced v2 pruned: {:?}", inp.mods);
        assert_eq!(path_key(&inp.mods[0].dir), path_key(&ext_v1));

        // Also test a symlinked mod parent directory (library/kiln/sym-parent -> ext_parent) and a disabled
        // path-only reference (no version/hash) to a symlinked version directory.
        let ext_parent = root.join("external-parent");
        let ext_p_v1 = ext_parent.join(format!("0.1.0+{}", &fake_hash(5)[5..13]));
        let ext_p_v2 = ext_parent.join(format!("0.2.0+{}", &fake_hash(6)[5..13]));
        write_pack_mod(&ext_p_v1, "sym-parent", "0.1.0", serde_json::json!([]));
        write_pack_mod(&ext_p_v2, "sym-parent", "0.2.0", serde_json::json!([]));
        symlink(&ext_parent, dirs.library().join("kiln/sym-parent")).unwrap();
        write_profile_meta(
            &dirs,
            "p-sym-parent",
            vec![crate::profile::ProfileMod { id: "sym-parent".into(), version: "0.1.0".into(), hash: fake_hash(5), enabled: true }],
        );
        let z_v1_link = format!("Z:{}", v1_link.display()).replace('/', "\\");
        std::fs::write(
            game.path.join("kiln/profile.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-sym",
                "name": "Sym",
                "generation": 2,
                "mods": {
                    "kiln": [{
                        "id": "sym-mod",
                        "path": z_v1_link,
                        "enabled": false
                    }]
                }
            })
            .to_string(),
        )
        .unwrap();
        // Remove meta.json for p-sym so only the path-only disabled ref pins sym-mod v1.
        std::fs::remove_dir_all(dirs.profile("p-sym")).unwrap();

        let inp2 = collect_inputs(&dirs, Some(&game));
        let keys: Vec<PathBuf> = inp2.mods.iter().map(|m| path_key(&m.dir)).collect();
        assert_eq!(inp2.mods.len(), 2, "expected symlinked v1 and symlinked parent v1 only: {:?}", inp2.mods);
        assert!(keys.contains(&path_key(&ext_v1)));
        assert!(keys.contains(&path_key(&ext_p_v1)));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn windows_junctioned_library_mod_and_version_match_profile_refs_without_duplicates() {
        let root = tmp("win-junctions");
        let dirs = crate::paths::DataDirs::at(root.join("data"));

        let ext_v1 = root.join("external-v1");
        write_pack_mod(&ext_v1, "junc-mod", "0.1.0", serde_json::json!([]));
        let v1_junc = dirs.library_entry(crate::manifest::ModKind::Kiln, "junc-mod", "0.1.0", &fake_hash(1)).unwrap();
        std::fs::create_dir_all(v1_junc.parent().unwrap()).unwrap();
        crate::util::test_junction(&v1_junc, &ext_v1);
        let v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "junc-mod", "0.2.0", &fake_hash(2)).unwrap();
        write_pack_mod(&v2, "junc-mod", "0.2.0", serde_json::json!([]));

        let ext_parent = root.join("external-parent");
        let ext_p_v1 = ext_parent.join(format!("0.1.0+{}", &fake_hash(3)[5..13]));
        let ext_p_v2 = ext_parent.join(format!("0.2.0+{}", &fake_hash(4)[5..13]));
        write_pack_mod(&ext_p_v1, "junc-parent", "0.1.0", serde_json::json!([]));
        write_pack_mod(&ext_p_v2, "junc-parent", "0.2.0", serde_json::json!([]));
        crate::util::test_junction(&dirs.library().join("kiln/junc-parent"), &ext_parent);

        let game_dir = root.join("game");
        std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
        std::fs::write(
            game_dir.join("kiln/profile.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-junc",
                "name": "Junc",
                "generation": 1,
                "mods": {
                    "kiln": [{
                        "id": "junc-mod",
                        "version": "0.1.0",
                        "path": v1_junc.display().to_string(),
                        "hash": fake_hash(1),
                        "enabled": true
                    }]
                }
            })
            .to_string(),
        )
        .unwrap();
        write_profile_meta(
            &dirs,
            "p-junc",
            vec![
                crate::profile::ProfileMod { id: "junc-mod".into(), version: "0.1.0".into(), hash: fake_hash(1), enabled: true },
                crate::profile::ProfileMod { id: "junc-parent".into(), version: "0.1.0".into(), hash: fake_hash(3), enabled: true },
            ],
        );
        let game = crate::game::GameInstall {
            id: "test-junc".into(),
            kind: crate::game::GameKind::Client,
            app_id: 1203620,
            path: game_dir,
            exe: "enshrouded.exe".into(),
            library: None,
            build_id: None,
            exe_sha256: None,
            platform: crate::game::Platform::Windows,
            prefix: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Native,
            source: "manual".into(),
        };

        let inp = collect_inputs(&dirs, Some(&game));
        assert_eq!(inp.mods.len(), 2, "junctioned entries deduplicated and unreferenced versions pruned: {:?}", inp.mods);
        assert_eq!(path_key(&inp.mods[0].dir), path_key(&ext_v1));
        assert_eq!(path_key(&inp.mods[1].dir), path_key(&ext_p_v1));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn removing_asides_future_game_profile_and_corrupt_paths_handled_safely() {
        let root = tmp("round2-edge");
        let dirs = crate::paths::DataDirs::at(root.join("data"));

        // 1. `.removing-<8hex>` aside folder from an interrupted removal must be ignored even if its version is newer.
        let keep_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "rem-mod", "1.0.0", &fake_hash(1)).unwrap();
        write_pack_mod(&keep_v1, "rem-mod", "1.0.0", serde_json::json!([]));
        let removing_v2 = dirs.library().join("kiln/rem-mod/2.0.0+deadbeef.removing-a1b2c3d4");
        write_pack_mod(&removing_v2, "rem-mod", "2.0.0", serde_json::json!([]));
        let removing_only = dirs.library().join("kiln/gone-mod/1.0.0+deadbeef.removing-01234567");
        write_pack_mod(&removing_only, "gone-mod", "1.0.0", serde_json::json!([]));

        // 2. Active game profile.json with unknown future `dropins` still honors active Copy-mode priority
        //    and ignores corrupt file / parent-dir paths so valid library mods are not suppressed.
        let fut_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "fut-game-mod", "0.1.0", &fake_hash(11)).unwrap();
        let fut_v2 = dirs.library_entry(crate::manifest::ModKind::Kiln, "fut-game-mod", "0.2.0", &fake_hash(12)).unwrap();
        write_pack_mod(&fut_v1, "fut-game-mod", "0.1.0", serde_json::json!([]));
        write_pack_mod(&fut_v2, "fut-game-mod", "0.2.0", serde_json::json!([]));
        let parent_bug_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "parent-bug", "0.1.0", &fake_hash(21)).unwrap();
        write_pack_mod(&parent_bug_v1, "parent-bug", "0.1.0", serde_json::json!([]));
        let file_bug_v1 = dirs.library_entry(crate::manifest::ModKind::Kiln, "file-bug", "0.1.0", &fake_hash(31)).unwrap();
        write_pack_mod(&file_bug_v1, "file-bug", "0.1.0", serde_json::json!([]));

        let game_dir = root.join("game");
        std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
        let copy_v1 = game_dir.join("kiln/profiles/p-fut/kiln/fut-game-mod");
        write_pack_mod(&copy_v1, "fut-game-mod", "0.1.0", serde_json::json!([]));
        let stray_file = game_dir.join("kiln/not-a-dir");
        std::fs::write(&stray_file, "x").unwrap();

        let parent_path = if cfg!(windows) {
            dirs.library().join("kiln/parent-bug").display().to_string()
        } else {
            format!("Z:{}", dirs.library().join("kiln/parent-bug").display()).replace('/', "\\")
        };
        std::fs::write(
            game_dir.join("kiln/profile.json"),
            serde_json::json!({
                "format": 1,
                "id": "p-fut",
                "name": "Future",
                "generation": 1,
                "dropins": ["some_future_engine"],
                "mods": {
                    "kiln": [
                        {
                            "id": "fut-game-mod",
                            "version": "0.1.0",
                            "path": "profiles/p-fut/kiln/fut-game-mod",
                            "hash": fake_hash(11),
                            "enabled": true
                        },
                        {
                            "id": "parent-bug",
                            "path": parent_path,
                            "enabled": false
                        },
                        {
                            "id": "file-bug",
                            "path": "not-a-dir",
                            "enabled": true
                        }
                    ]
                }
            })
            .to_string(),
        )
        .unwrap();
        let game = crate::game::GameInstall {
            id: "test-r2".into(),
            kind: crate::game::GameKind::Client,
            app_id: 1203620,
            path: game_dir,
            exe: "enshrouded.exe".into(),
            library: None,
            build_id: None,
            exe_sha256: None,
            platform: if cfg!(windows) { crate::game::Platform::Windows } else { crate::game::Platform::Proton },
            prefix: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Copy,
            source: "manual".into(),
        };

        let inp = collect_inputs(&dirs, Some(&game));
        let picked = |id: &str| {
            inp.mods
                .iter()
                .find(|m| m.id == id)
                .map(|m| (m.origin.clone(), m.dir.file_name().unwrap().to_string_lossy().into_owned()))
        };
        assert_eq!(picked("rem-mod"), Some(("library".into(), format!("1.0.0+{}", &fake_hash(1)[5..13]))));
        assert_eq!(picked("gone-mod"), None, "removing-aside-only mod must be ignored");
        assert_eq!(picked("fut-game-mod"), Some(("profile".into(), "fut-game-mod".into())));
        assert_eq!(picked("parent-bug"), Some(("library".into(), format!("0.1.0+{}", &fake_hash(21)[5..13]))));
        assert_eq!(picked("file-bug"), Some(("library".into(), format!("0.1.0+{}", &fake_hash(31)[5..13]))));
        assert_eq!(inp.mods.len(), 4, "unexpected inputs: {:?}", inp.mods);

        // 3. `unique_mod_ids` and `summarize_mods` trim whitespace and drop empty entries consistently with UI.
        let messy = vec![
            ModSource { id: "  ".into(), dir: PathBuf::from("/x"), origin: "library".into() },
            ModSource { id: " Foo ".into(), dir: PathBuf::from("/a"), origin: "profile".into() },
            ModSource { id: "foo".into(), dir: PathBuf::from("/b"), origin: "library".into() },
        ];
        assert_eq!(unique_mod_ids(&messy), vec!["Foo"]);
        assert_eq!(summarize_mods(&messy), vec!["Foo (profile)"]);

        // 4. `current_with` matches `current`.
        let art = root.join("editor-assets");
        std::fs::create_dir_all(art.join("icons")).unwrap();
        let info = build(&inp, &art, &mut crate::task::NoProgress).unwrap();
        let art_src = crate::gameart::read_source(&art);
        assert!(current(&inp, &art));
        assert!(current_with(&inp, Some(&info), art_src.as_ref()));
        assert!(!current_with(&inp, None, art_src.as_ref()));

        std::fs::remove_dir_all(&root).unwrap();
    }
}
