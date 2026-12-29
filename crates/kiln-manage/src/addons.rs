//! Add-ons: files made for another mod's own folder in the game, with no mod of their own (docs/kiln/universal-loader.md
//! "Add-ons for another mod").
//!
//! "HD Map and Mini Map - The Worst Addon" (Nexus 515) ships only `greeneye/unlock-map-markers/hdworld.pak` and
//! `hdzones.bin`: the player copies them into The Worst Map Mod's folder, where that mod reads them. Engines that key
//! their mods by folder (Greeneye's `greeneye/<id>/`, Flame's `mods/<id>/`, Enshrouded ModLoader's
//! `Mods/EnshroudedModLoader/<id>/`) make such add-ons possible.
//!
//! - Detection ([`detect`]): a folder in an archive or a dropped folder whose parent is one of those engine folders, with
//!   no manifest, code or Lua anywhere in it, and more than what a mod writes itself (settings, saves, logs)
//!   ([`crate::library::DetectKind::Addon`]).
//! - Import ([`import`]): the mod it is for must be in the Library (same kind, its Library id or its manifest's id is the
//!   folder name). The add-on then becomes a Library entry of its own, of that mod's kind, whose import record names the
//!   mod ([`AddonFor`]). It is switched on and off and removed in a profile like any mod. Without the mod the import
//!   says which mod to install first (with its Nexus page when Kiln knows it); for a folder name Kiln knows no mod of,
//!   it says what it said before add-ons and asks for that mod first, if they are its files.
//! - Name and version: a Nexus Mods install's page title and file version, a pack's recorded ones, the version in a
//!   Nexus download's file name, else the download's name and 0.0.0 ([`crate::library::ImportHints`]).
//! - Activation (engine_mods::place_run_folder): the profile's enabled add-ons go into the copy Kiln places for their
//!   mod in `<game>/<engine folder>/<id>/`, as part of that copy: its receipt lists their files and the add-ons
//!   ([`AddonMark`]). The engine plugin never sees an add-on (profile::render leaves it out of profile.json). Switching an
//!   add-on off or removing it places the mod again without it, so the copy is exactly the mod's own files again (the
//!   files the mod wrote there stay, as always, and a file of the player's an add-on's file set aside comes back).
//!   Two add-ons with the same file: the one whose Library id sorts last wins, and the activation warns
//!   ([`overlaps`]).

use crate::error::{Error, ErrorCode, Result};
use crate::library::{DetectKind, Detected, ImportRecord, ImportReport, ImportSource, LibraryRef, Skipped};
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// What an add-on is for ([`ImportRecord::addon_for`]).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AddonFor {
    /// The Library id of the mod it adds to (an entry of the same kind as the add-on).
    pub id: String,
    /// That mod's name when the add-on was imported.
    pub name: String,
    /// Where its files go, relative to the game: Kiln's copy of that mod (`greeneye/unlock-map-markers`).
    pub folder: String,
}

/// An add-on placed with its mod, in the copy's receipt (engine_mods `Placement::addons`): which Library entry.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AddonMark {
    pub id: String,
    pub version: String,
    pub hash: String,
}

/// The kinds whose mods can have add-ons: those Kiln always runs from its copy in their engine's folder of the game
/// ([`crate::engine_mods::run_folder`]: Greeneye, Flame, Enshrouded ModLoader).
pub fn kinds() -> impl Iterator<Item = ModKind> {
    ModKind::ALL.into_iter().filter(|k| crate::engine_mods::run_folder(*k).is_some())
}

/// Mods Kiln knows add-ons are made for: kind, folder name, name, where to get it.
const KNOWN: [(ModKind, &str, &str, &str); 2] = [
    (ModKind::Greeneye, "unlock-map-markers", "The Worst Map Mod", "https://www.nexusmods.com/enshrouded/mods/220"),
    (ModKind::Greeneye, "hd-map", "HD Map and Mini Map", "https://www.nexusmods.com/enshrouded/mods/515"),
];

/// The name of the folder an engine keeps its mods in (the last part of its run folder): `greeneye`, `mods`,
/// `EnshroudedModLoader`.
fn folder_name(kind: ModKind) -> Option<&'static str> {
    crate::engine_mods::run_folder(kind).and_then(|f| f.rsplit('/').next())
}

/// The kinds whose engine folder is called `parent` (`mods` is Flame's; Kiln's, EMF's and SET's `mods` folders are no
/// such folder: `grandparent` says whose it is). A pack's or modpack's mods (`mods/<kind>/<id>/`, imported exactly) are
/// in a folder named after their kind.
fn kinds_of_parent(parent: &str, grandparent: Option<&str>) -> Vec<ModKind> {
    if crate::library::importing_exact() && let Some(k) = kinds().find(|k| k.as_str().eq_ignore_ascii_case(parent)) {
        return vec![k];
    }
    if parent.eq_ignore_ascii_case("mods")
        && grandparent.is_some_and(|g| ["kiln", "emf", "shrouded_engine_tweaks", "ember"].iter().any(|x| g.eq_ignore_ascii_case(x)))
    {
        return Vec::new();
    }
    // what Kiln keeps of a mod while it is off (`kiln/kept-mod-files/<kind>/<id>/`): files the mod wrote, no add-on
    if grandparent.is_some_and(|g| g.eq_ignore_ascii_case(crate::engine_mods::KEPT_MOD_FILES.rsplit('/').next().unwrap_or_default())) {
        return Vec::new();
    }
    kinds().filter(|k| folder_name(*k).is_some_and(|f| f.eq_ignore_ascii_case(parent))).collect()
}

/// The mod's id or the part that fit in an add-on's own Library id (`unlock-map-markers-addon-1a2b3c`: [`addon_id`]).
fn mod_of_addon_id(id: &str) -> Option<&str> {
    let (base, h) = id.rsplit_once("-addon-")?;
    (h.len() == 6 && h.bytes().all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase()) && !base.is_empty()).then_some(base)
}

/// Files that make a folder a mod (of some engine) or code: never part of an add-on.
fn is_mod_or_code(rel: &str) -> bool {
    let low = rel.to_ascii_lowercase();
    let name = low.rsplit('/').next().unwrap_or(&low);
    let ext = name.rsplit_once('.').map(|(_, x)| x).unwrap_or("");
    matches!(
        name,
        "mod.json"
            | "kiln.mod.json"
            | "native.json"
            | "flame.json"
            | "shroudtopia.json"
            | "pack.toml"
            | "init.lua"
            | "extended.mod.json"
            | "native-plugin.ini"
            | "kiln-modpack.json"
            | "kiln-runtime.json"
            | crate::engine_mods::MARKER
            | crate::paths::game::SOURCE_MARKER
            | crate::paths::game::DISABLED_MARKER
            | ".kiln-managed"
    ) || name.ends_with(".dll.mod")
        || matches!(
            ext,
            "dll" | "exe" | "asi" | "so" | "dylib" | "lua" | "luac" | "luau" | "kiln" | "kilnpack"
                | "zip" | "7z" | "rar"
        )
}

/// The files of `dir` relative to it (`/`), or None when something in it is not a plain file or folder, it is too deep
/// or too big a tree for an add-on.
fn files_of(dir: &Path) -> Option<Vec<String>> {
    fn walk(root: &Path, dir: &Path, depth: usize, out: &mut Vec<String>) -> Option<()> {
        if depth > 16 || out.len() > 4096 { return None; }
        for e in std::fs::read_dir(dir).ok()? {
            let e = e.ok()?;
            let meta = std::fs::symlink_metadata(e.path()).ok()?;
            if crate::quick::import_is_link(&meta) { return None; }
            if meta.is_dir() {
                walk(root, &e.path(), depth + 1, out)?;
            } else if meta.is_file() {
                out.push(e.path().strip_prefix(root).ok()?.to_string_lossy().replace('\\', "/"));
            } else {
                return None;
            }
        }
        Some(())
    }
    let mut out = Vec::new();
    walk(dir, dir, 0, &mut out)?;
    out.sort();
    Some(out)
}

/// `dir` is an add-on: it sits in an engine's mod folder (`greeneye/<id>/`, `mods/<id>/`
/// ...), its name is a folder name Windows can hold, and it holds files and no manifest, code, Lua or archive anywhere,
/// and not only documents. Its `id` is the folder name: the mod it adds to.
pub(crate) fn detect(dir: &Path) -> Option<Detected> {
    let name = dir.file_name()?.to_str()?;
    let parent = dir.parent()?;
    let parent_name = parent.file_name()?.to_str()?;
    let grandparent = parent.parent().and_then(Path::file_name).and_then(|n| n.to_str());
    let kinds = kinds_of_parent(parent_name, grandparent);
    if kinds.is_empty() || !crate::engine_mods::is_game_folder_name(name) { return None; }
    // Enshrouded ModLoader's own folder of per-world settings in its mods folder: never a mod's
    if kinds.contains(&ModKind::Dllmod) && name.eq_ignore_ascii_case(crate::engine_mods::DLLMOD_WORLDS) { return None; }
    let files = files_of(dir)?;
    // documents, OS metadata and logs alone are no add-on: a mod that ran from elsewhere writes its logs and notice into its folder
    let data: Vec<&String> = files.iter().filter(|f| {
        let name = f.rsplit('/').next().unwrap_or(f);
        !crate::library::is_docs_file(name)
            && !crate::library::is_os_metadata_file(name)
            && !name.to_ascii_lowercase().ends_with(".log")
    }).collect();
    if files.iter().any(|f| is_mod_or_code(f)) || data.is_empty() {
        return None;
    }
    // only what a mod of that folder writes itself (its settings, saves, caches: a backup of its folder) is no add-on:
    // as an add-on those files would be Kiln's and replace the mod's own values. Such a folder goes on as before.
    if data.iter().all(|f| kinds.iter().all(|k| crate::engine_mods::is_settings_file(*k, f))) {
        return None;
    }
    let shown = kinds.iter().map(|k| k.label()).collect::<Vec<_>>().join(" or ");
    Some(Detected {
        kind: DetectKind::Addon,
        path: dir.display().to_string(),
        id: Some(name.to_string()),
        version: None,
        name: None,
        reason: format!("files for {parent_name}/{name} and no mod of their own: an add-on for the {shown} mod in that folder"),
        items: vec![],
        engine: kinds.first().and_then(|k| k.engine()),
        asi_omit: vec![],
        inventory: None,
    })
}

/// The mod an add-on in `<parent>/<folder>` is for: the newest Library entry of one of `kinds` whose Library id or
/// manifest id is `folder` (case ignored), and that is no add-on itself.
fn target(dirs: &DataDirs, kinds: &[ModKind], folder: &str) -> Option<(ModKind, ImportRecord)> {
    let mut found: Vec<(ModKind, ImportRecord)> = kinds.iter()
        .flat_map(|k| crate::library::records(dirs, *k).into_iter().map(move |(_, r)| (*k, r)))
        .filter(|(_, r)| r.addon_for.is_none()
            && (r.id.eq_ignore_ascii_case(folder) || r.manifest_id.as_deref().is_some_and(|m| m.eq_ignore_ascii_case(folder))))
        .collect();
    found.sort_by(|a, b| b.1.imported.cmp(&a.1.imported));
    found.into_iter().next()
}

fn shown(rec: &ImportRecord) -> String {
    rec.name.clone().filter(|n| !n.trim().is_empty()).or_else(|| rec.manifest_id.clone()).unwrap_or_else(|| rec.id.clone())
}

/// What the import says when the mod an add-on in `<engine folder>/<folder>` is for is not in the Library and is one Kiln
/// knows add-ons are made for ([`KNOWN`]): which mod, and where to get it.
fn install_first(kinds: &[ModKind], folder: &str) -> Option<String> {
    let (_, id, name, url) = KNOWN.iter().find(|(k, f, _, _)| kinds.contains(k) && f.eq_ignore_ascii_case(folder))?;
    Some(format!("This is an add-on for {name} ({id}); install that first: {url}. Then add this add-on again"))
}

/// What the import says for files in `<parent>/<folder>` when the Library has no mod of that folder and Kiln knows of
/// none: they may be an add-on for a mod Kiln has never seen, or a folder of something else entirely (a mod whose code
/// is elsewhere in the download, a stray folder). It says what Kiln said of such a folder before add-ons (`before`) and
/// asks for the mod first if they are its files.
fn unknown_target(kinds: &[ModKind], parent: &str, folder: &str, before: &str) -> String {
    let what = kinds.iter().map(|k| k.label()).collect::<Vec<_>>().join(" or ");
    format!("{before}. If these files are an add-on for the {what} mod in {parent}/{folder}, add that mod to the Library first, \
        then add these files again")
}

/// The Library id of an add-on for `target` with `files`: the mod's id, `-addon-` and a short hash of the file names,
/// so the next version of the same add-on (the same files, new bytes) is the same entry, whatever its archive is called.
fn addon_id(target: &str, files: &[String]) -> String {
    let mut names = files.iter().map(|f| f.to_ascii_lowercase()).collect::<Vec<_>>();
    names.sort_unstable();
    let list = names.join("\n");
    let h = crate::hash::sha256_hex(format!("{target}\n{list}").as_bytes());
    let base: String = target.chars().take(64 - "-addon-".len() - 6).collect();
    format!("{}-addon-{}", base.trim_end_matches(['-', '.', '_']), &h[..6])
}

/// The suffix hashes the full id even when it did not fit. A pack can list the mod after its add-on, or update
/// just the add-on of a mod already in the Library. Never attach it to a different mod named like the short prefix.
fn packed_target(dirs: &DataDirs, kinds: &[ModKind], stem: &str, folder: &str, files: &[String]) -> Option<String> {
    if addon_id(stem, files) == folder {
        return Some(stem.to_string());
    }
    let matches = |id: &str| id.starts_with(stem) && addon_id(id, files) == folder;
    crate::library::import_hints().entries.into_iter()
        .find(|(r, _)| kinds.contains(&r.kind) && matches(&r.id))
        .map(|(r, _)| r.id)
        .or_else(|| kinds.iter().flat_map(|k| crate::library::records(dirs, *k))
            .find(|(_, r)| r.addon_for.is_none() && matches(&r.id))
            .map(|(_, r)| r.id))
}

/// The add-on's archive (or dropped folder) name.
fn source_stem(from: &ImportSource) -> String {
    let p = Path::new(&from.from);
    let stem = if crate::library::is_archive(p) { p.file_stem() } else { p.file_name() };
    stem.map(|s| s.to_string_lossy().into_owned()).unwrap_or_default()
}

/// The add-on's name: a Nexus Mods install's page title, else its archive's (or dropped folder's) name without version
/// and download decorations, when that is words (`HD Map and Mini Map - The Worst Addon`), else "<mod> add-on" (a
/// download named `mcSQfCNa8.zip`, or the mod's folder `unlock-map-markers` dropped on its own).
fn addon_name(from: &ImportSource, title: Option<&str>, target: &str, folder: &str) -> String {
    if let Some(t) = title.map(str::trim).filter(|t| !t.is_empty()) {
        return t.to_string();
    }
    let stem = source_stem(from);
    let stem = crate::library::package_stem(&stem).trim();
    if stem.chars().count() >= 3 && stem.contains([' ', '-', '_']) && !stem.eq_ignore_ascii_case(folder) { stem.to_string() } else { format!("{target} add-on") }
}

/// The file version in a name Nexus Mods gives a download, `<title>-<mod id>-<version, '-' for '.'>-<upload time>`
/// with an optional token after it (`HD Map and Mini Map - The Worst Addon-515-1-0-1733912345-AbC123` -> `1.0.0`).
/// None for any other name (`mcSQfCNa8`).
fn nexus_file_version(stem: &str) -> Option<String> {
    let mut parts: Vec<&str> = stem.split('-').collect();
    let stamp = |p: &str| p.len() == 10 && p.bytes().all(|b| b.is_ascii_digit());
    if parts.len() >= 2 && !stamp(parts[parts.len() - 1]) && stamp(parts[parts.len() - 2]) {
        parts.pop();
    }
    if !parts.pop().is_some_and(stamp) { return None; }
    let numeric = |p: &&str| !p.is_empty() && p.len() <= 9 && p.bytes().all(|b| b.is_ascii_digit());
    let run = parts.iter().rev().take_while(|p| numeric(p)).count();
    // the mod id, then at least one part of the version, after a title
    if run < 2 || run == parts.len() { return None; }
    let version = parts[parts.len() - run + 1..].join(".");
    crate::semver::SemVersion::try_parse(&version).map(|v| v.to_string())
}

/// The version and name an add-on entry gets: what a pack recorded for this entry (`id`, `hash`), else a Nexus Mods
/// install's file version and page title, else the version in a Nexus download's file name, else 0.0.0.
fn version_and_title(kind: ModKind, id: &str, hash: &str, from: &ImportSource) -> (String, Option<String>) {
    let hints = crate::library::import_hints();
    if let Some((r, name)) = hints.entries.iter().find(|(r, _)| r.kind == kind && r.id == id && r.hash == hash) {
        return (r.version.clone(), name.clone());
    }
    let version = hints.version.as_deref().map(str::trim).filter(|v| !v.is_empty()).map(crate::engine_mods::engine_version)
        .or_else(|| nexus_file_version(&source_stem(from)))
        .unwrap_or_else(|| crate::engine_mods::engine_version(""));
    (version, hints.title)
}

/// Imports the add-on `d` (its files at `src`) as a Library entry of its mod's kind ([`AddonFor`]); without that mod in
/// the Library it is left out with what to install first.
pub(crate) fn import(dirs: &DataDirs, d: &Detected, src: &Path, from: &ImportSource, report: &mut ImportReport) -> Result<()> {
    crate::quick::validate_import_path(src)?;
    let skip = |report: &mut ImportReport, why: String| {
        report.skipped.push(Skipped { path: d.path.clone(), reason: why });
        Ok(())
    };
    let folder = src.file_name().and_then(|n| n.to_str()).unwrap_or_default().to_string();
    let parent = src.parent().and_then(Path::file_name).and_then(|n| n.to_str()).unwrap_or_default().to_string();
    let grandparent = src.parent().and_then(Path::parent).and_then(Path::file_name).and_then(|n| n.to_str());
    let kinds = kinds_of_parent(&parent, grandparent);
    if kinds.is_empty() { return skip(report, d.reason.clone()); }
    // the folder of an add-on's own Library entry (a pack carries it as mods/<kind>/<add-on id>/): its id names its mod
    let own_id = mod_of_addon_id(&folder).filter(|_| crate::manifest::is_mod_id(&folder) && target(dirs, &kinds, &folder).is_none());
    // the folder name of the mod it is for
    let want = own_id.unwrap_or(&folder).to_string();
    if let Some(stem) = own_id {
        let files = files_of(src).ok_or_else(|| Error::new(ErrorCode::Refused, format!("{}: links or unusual files are not imported", src.display())))?;
        let Some(of) = packed_target(dirs, &kinds, stem, &folder, &files) else {
            return skip(report, format!("Could not find the mod for {folder} in this pack or your Library. Add that mod first."));
        };
        match target(dirs, &kinds, &of) {
            Some((kind, r)) => return commit(dirs, src, from, report, kind, &r.id, &shown(&r), r.side, r.clients, Some(folder.clone()), &files),
            // a pack's add-on comes in whether or not its mod came before it: the pack names both, and the profile it
            // makes lists both
            None if crate::library::importing_exact() && kinds.len() == 1 => {
                let (side, clients) = crate::engine_mods::default_side(kinds[0]);
                return commit(dirs, src, from, report, kinds[0], &of, &of, Some(side), Some(clients), Some(folder.clone()), &files);
            }
            None => {}
        }
    }
    let Some((kind, mod_rec)) = target(dirs, &kinds, &want) else {
        // the folder's mod is in the Library, but as a kind Kiln runs from elsewhere (an EML mod in mods/<id>): nothing of
        // Kiln's reads that folder for it
        let others: Vec<ModKind> = ModKind::ALL.into_iter().filter(|k| !kinds.contains(k)).collect();
        if parent.eq_ignore_ascii_case("mods") && let Some((k, r)) = target(dirs, &others, &want) {
            let can = self::kinds().map(|k| k.label()).collect::<Vec<_>>();
            let (last, first) = can.split_last().map(|(l, f)| (*l, f.join(", "))).unwrap_or_default();
            return skip(report, format!("These files are for {} ({want}), which is in your Library as a mod for {}. Kiln adds \
                files like these only to mods for {first} or {last}, which run from their own folder in the game, so they were \
                not added", shown(&r), k.label()));
        }
        let why = install_first(&kinds, &want).unwrap_or_else(|| unknown_target(&kinds, &parent, &want, &crate::shroudforge::skip_reason(src)));
        return skip(report, why);
    };
    let files = files_of(src).ok_or_else(|| Error::new(ErrorCode::Refused, format!("{}: links or unusual files are not imported", src.display())))?;
    commit(dirs, src, from, report, kind, &mod_rec.id, &shown(&mod_rec), mod_rec.side, mod_rec.clients, None, &files)
}

/// Commits the add-on at `src` for mod `mod_id` (`mod_name`) of `kind`: id `id`, else [`addon_id`] of its `files`.
#[allow(clippy::too_many_arguments)]
fn commit(dirs: &DataDirs, src: &Path, from: &ImportSource, report: &mut ImportReport, kind: ModKind, mod_id: &str, mod_name: &str,
          side: Option<crate::manifest::Side>, clients: Option<crate::manifest::Clients>, id: Option<String>, files: &[String]) -> Result<()> {
    let folder = src.file_name().and_then(|n| n.to_str()).unwrap_or_default();
    let target_name = mod_name.to_string();
    let own_folder = id.is_some();
    let id = id.unwrap_or_else(|| addon_id(mod_id, files));
    let staging = dirs.library();
    std::fs::create_dir_all(&staging).map_err(|e| Error::new(ErrorCode::Io, format!("creating {}: {e}", staging.display())))?;
    let tmp = crate::library::TempDir::new(&staging, "import")?;
    let work = tmp.path().join("m");
    let size = crate::library::copy_mod_tree(src, &work)?;
    if crate::hash::dirhash(&work)? != crate::hash::dirhash(src)? {
        return Err(Error::new(ErrorCode::HashMismatch, format!("{}: changed while it was imported", src.display())));
    }
    let run = crate::engine_mods::run_folder(kind).unwrap_or_default();
    let hash = crate::hash::dirhash(&work)?;
    let (version, title) = version_and_title(kind, &id, &hash, from);
    // the folder of an add-on's own entry (a pack's) is named by its id: no name in it
    let name = if own_folder { title.filter(|t| !t.trim().is_empty()).unwrap_or_else(|| format!("{target_name} add-on")) }
        else { addon_name(from, title.as_deref(), &target_name, folder) };
    let rec = ImportRecord {
        content_hash: None,
        format: 1,
        kind,
        id,
        version,
        hash,
        imported: crate::util::now_rfc3339(),
        source: Some(from.clone()),
        size,
        name: Some(name),
        side,
        clients,
        file: None,
        manifest_id: None,
        game_folder: None,
        loader_part: None,
        addon_for: Some(AddonFor { id: mod_id.to_string(), name: target_name, folder: format!("{run}/{mod_id}") }),
    };
    crate::library::commit_folder(dirs, &work, rec, report)
}

/// The add-on record of a profile entry of `kind` (None: a mod, or not in the Library). Only the kinds of [`kinds`]
/// have add-ons.
pub fn of(dirs: &DataDirs, kind: ModKind, m: &crate::profile::ProfileMod) -> Option<AddonFor> {
    if crate::engine_mods::run_folder(kind).is_none() { return None; }
    let r = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    crate::library::record(dirs, &r).ok()?.addon_for
}

/// The add-ons of a profile's list of one kind.
#[derive(Debug, Default)]
pub(crate) struct ListAddons {
    /// Every add-on of the list (on or off), by its id: what it is for.
    pub all: std::collections::BTreeMap<String, AddonFor>,
    /// The enabled add-ons by the Library id of their mod, each with its Library folder, sorted by id.
    pub on: std::collections::BTreeMap<String, Vec<(AddonMark, PathBuf)>>,
    /// Every add-on's name by its id (its record's, else its id).
    pub names: std::collections::BTreeMap<String, String>,
}

impl ListAddons {
    pub fn is_addon(&self, id: &str) -> bool {
        self.all.contains_key(id)
    }

    /// The enabled add-ons of mod `id`.
    pub fn of(&self, id: &str) -> &[(AddonMark, PathBuf)] {
        self.on.get(id).map(Vec::as_slice).unwrap_or(&[])
    }

    /// The add-on `id`'s name.
    pub fn name<'a>(&'a self, id: &'a str) -> &'a str {
        self.names.get(id).map(String::as_str).unwrap_or(id)
    }
}

/// The files several of `list` (one mod's enabled add-ons, in the order they go in) have: each with the add-ons that
/// have it, the last of which wins (its file goes in last). Folders are compared by name, case ignored, as Windows sees
/// them.
pub(crate) fn overlaps(list: &[(AddonMark, PathBuf)]) -> Vec<(String, Vec<String>)> {
    let mut by_file: std::collections::BTreeMap<String, (String, Vec<String>)> = std::collections::BTreeMap::new();
    for (a, folder) in list {
        for f in files_of(folder).unwrap_or_default() {
            let e = by_file.entry(f.to_ascii_lowercase()).or_insert_with(|| (f.clone(), Vec::new()));
            if !e.1.contains(&a.id) { e.1.push(a.id.clone()); }
        }
    }
    by_file.into_values().filter(|(_, ids)| ids.len() > 1).collect()
}

/// The files of the add-ons in `list` (relative, `/`), for the placement that copies them in.
pub(crate) fn files_in(list: &[(AddonMark, PathBuf)]) -> std::collections::BTreeSet<String> {
    list.iter().flat_map(|(_, folder)| files_of(folder).unwrap_or_default()).collect()
}

/// The add-ons in `list` (a profile's mods of `kind`). An enabled one whose Library folder is missing is left out (its
/// row says it is not in the Library).
pub(crate) fn in_list(dirs: &DataDirs, kind: ModKind, list: &[crate::profile::ProfileMod]) -> ListAddons {
    let mut out = ListAddons::default();
    if crate::engine_mods::run_folder(kind).is_none() { return out; }
    for m in list {
        let r = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        let Some(rec) = crate::library::record(dirs, &r).ok() else { continue };
        let Some(a) = rec.addon_for else { continue };
        out.names.insert(m.id.clone(), rec.name.filter(|n| !n.trim().is_empty()).unwrap_or_else(|| m.id.clone()));
        if m.enabled && let Ok(folder) = crate::library::path_of(dirs, &r) {
            out.on.entry(a.id.clone()).or_default().push((AddonMark { id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() }, folder));
        }
        out.all.insert(m.id.clone(), a);
    }
    for v in out.on.values_mut() {
        v.sort();
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_addon_id_is_the_mods_id_and_its_files_and_fits_a_mod_id() {
        let a = addon_id("unlock-map-markers", &["hdworld.pak".into(), "hdzones.bin".into()]);
        assert!(a.starts_with("unlock-map-markers-addon-") && crate::manifest::is_mod_id(&a), "{a}");
        assert_eq!(a, addon_id("unlock-map-markers", &["HDWORLD.pak".into(), "hdzones.BIN".into()]), "names, case ignored");
        assert_eq!(a, addon_id("unlock-map-markers", &["HDZONES.bin".into(), "hdworld.pak".into()]), "case changed the sort order");
        assert_ne!(a, addon_id("unlock-map-markers", &["other.pak".into()]));
        let long = addon_id(&"x".repeat(64), &["a".into()]);
        assert!(long.len() <= 64 && crate::manifest::is_mod_id(&long), "{long}");
    }

    #[test]
    fn a_known_mods_addon_says_where_to_get_the_mod() {
        assert_eq!(install_first(&[ModKind::Greeneye], "HD-Map").as_deref(), Some("This is an add-on for HD Map and Mini Map (hd-map); \
            install that first: https://www.nexusmods.com/enshrouded/mods/515. Then add this add-on again"));
        assert!(install_first(&[ModKind::Greeneye], "unlock-map-markers").is_some_and(|s| s.contains("/mods/220")));
        assert_eq!(install_first(&[ModKind::Greeneye], "other"), None);
        assert_eq!(install_first(&[ModKind::Flame], "hd-map"), None, "another engine's folder of that name");
    }

    #[test]
    fn an_addon_entrys_own_id_names_its_mod() {
        let a = addon_id("unlock-map-markers", &["hdworld.pak".into()]);
        assert_eq!(mod_of_addon_id(&a), Some("unlock-map-markers"));
        for no in ["unlock-map-markers", "x-addon-12345", "x-addon-ABCDEF", "-addon-abcdef", "x-addon-abcdeg"] {
            assert_eq!(mod_of_addon_id(no), None, "{no}");
        }
    }

    #[test]
    fn an_addon_is_named_after_its_download_when_that_is_words() {
        let src = |p: &str| ImportSource { kind: "file".into(), from: p.into(), packaged_for: None };
        assert_eq!(addon_name(&src("/dl/mcSQfCNa8.zip"), None, "The Worst Map Mod", "unlock-map-markers"), "The Worst Map Mod add-on");
        assert_eq!(addon_name(&src("/dl/HD Map and Mini Map - The Worst Addon-515-1-0-1733912345-AbC123.zip"), None, "W", "unlock-map-markers"),
            "HD Map and Mini Map - The Worst Addon");
        assert_eq!(addon_name(&src("/x/greeneye/unlock-map-markers"), None, "The Worst Map Mod", "unlock-map-markers"), "The Worst Map Mod add-on");
        // a Nexus Mods install: the page's title, whatever the download is called
        assert_eq!(addon_name(&src("/dl/mcSQfCNa8.zip"), Some(" HD Map and Mini Map - The Worst Addon "), "W", "unlock-map-markers"),
            "HD Map and Mini Map - The Worst Addon");
        assert_eq!(addon_name(&src("/dl/mcSQfCNa8.zip"), Some(" "), "The Worst Map Mod", "unlock-map-markers"), "The Worst Map Mod add-on");
    }

    #[test]
    fn the_version_in_a_nexus_download_name() {
        for (name, want) in [
            ("HD Map and Mini Map - The Worst Addon-515-1-0-1733912345-AbC123", Some("1.0.0")),
            ("HD Map and Mini Map - The Worst Addon-515-1-0-1733912345", Some("1.0.0")),
            ("Tiles-515-2-3-4-1733912345", Some("2.3.4")),
            ("Tiles 2-515-1-1733912345", Some("1.0.0")),
            ("mcSQfCNa8", None),
            ("Tiles-515-1733912345", None),
            ("515-1-0-1733912345", None),
            ("Tiles-515-1-0b-1733912345", None),
            ("Tiles-1-0", None),
        ] {
            assert_eq!(nexus_file_version(name).as_deref(), want, "{name}");
        }
    }

    #[test]
    fn only_folders_in_an_engines_mod_folder_with_nothing_but_data_are_addons() {
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "addon-detect").unwrap();
        let put = |rel: &str| {
            let p = t.path().join(rel);
            std::fs::create_dir_all(p.parent().unwrap()).unwrap();
            std::fs::write(p, b"x").unwrap();
        };
        put("greeneye/unlock-map-markers/hdworld.pak");
        put("greeneye/unlock-map-markers/hdzones.bin");
        put("mods/creative/sigs/extra.json");
        put("kiln/mods/thing/data.bin");
        put("greeneye/withdll/extra.dll");
        put("greeneye/docs-only/readme.txt");
        put("greeneye/linux/LINUX.txt");
        put("greeneye/linux/dinput8-chain.ini.example");
        put("greeneye/linux-macos/LINUX.txt");
        put("greeneye/linux-macos/dinput8-chain.ini.example");
        put("greeneye/linux-macos/.DS_Store");
        put("greeneye/linux-macos/.gitkeep");
        put("greeneye/meta-only/.DS_Store");
        put("greeneye/pack-file/broken.kilnpack");
        put("greeneye/unlock-map-markers-ds/hdworld.pak");
        put("greeneye/unlock-map-markers-ds/.DS_Store");
        put("mods/written/logs/creative.log");
        put("mods/written/notice.txt");
        put("greeneye/manifest/mod.json");
        put("somewhere/else/data.bin");
        // Enshrouded ModLoader's own per-world folder, what a mod wrote (a backup of its folder), Kiln's kept files
        put("Mods/EnshroudedModLoader/worlds/world1.bin");
        put("Mods/EnshroudedModLoader/pak-mod/data.pak");
        put("greeneye/written/minimap_config.ini");
        put("greeneye/written/looted_chests.ini");
        put("greeneye/written/unlock_map_markers.log");
        put("kiln/kept-mod-files/greeneye/unlock-map-markers/tiles.pak");
        let d = detect(&t.path().join("greeneye/unlock-map-markers")).expect("an add-on");
        assert_eq!((d.kind, d.id.as_deref()), (DetectKind::Addon, Some("unlock-map-markers")));
        assert_eq!(detect(&t.path().join("greeneye/unlock-map-markers-ds")).map(|d| d.kind), Some(DetectKind::Addon));
        assert_eq!(detect(&t.path().join("mods/creative")).map(|d| d.kind), Some(DetectKind::Addon), "Flame's mods/<id>");
        assert_eq!(detect(&t.path().join("Mods/EnshroudedModLoader/pak-mod")).map(|d| d.kind), Some(DetectKind::Addon));
        for no in ["kiln/mods/thing", "mods/written", "greeneye/withdll", "greeneye/docs-only", "greeneye/linux",
                   "greeneye/linux-macos", "greeneye/meta-only", "greeneye/pack-file", "greeneye/manifest", "somewhere/else",
                   "Mods/EnshroudedModLoader/worlds", "greeneye/written", "kiln/kept-mod-files/greeneye/unlock-map-markers"] {
            assert!(detect(&t.path().join(no)).is_none(), "{no}");
        }
    }

    #[test]
    fn the_message_names_a_known_mod_and_where_to_get_it() {
        assert_eq!(install_first(&[ModKind::Greeneye], "Unlock-Map-Markers").as_deref(),
            Some("This is an add-on for The Worst Map Mod (unlock-map-markers); install that first: https://www.nexusmods.com/enshrouded/mods/220. Then add this add-on again"));
        assert_eq!(install_first(&[ModKind::Flame], "unlock-map-markers"), None, "another engine's folder of that name");
        assert_eq!(install_first(&[ModKind::Greeneye], "find"), None);
    }

    #[test]
    fn a_folder_kiln_knows_no_mod_of_says_what_it_said_before_and_asks_for_the_mod() {
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "addon-unknown").unwrap();
        let dirs = DataDirs::at(t.path().join("data"));
        let src = t.path().join("drop/greeneye/foo-resources");
        std::fs::create_dir_all(&src).unwrap();
        std::fs::write(src.join("atlas.pak"), b"x").unwrap();
        let d = detect(&src).expect("shaped like an add-on");
        let from = ImportSource { kind: "folder".into(), from: t.path().join("drop").display().to_string(), packaged_for: None };
        let mut report = ImportReport::default();
        import(&dirs, &d, &src, &from, &mut report).unwrap();
        assert!(report.imported.is_empty(), "{report:?}");
        let why = &report.skipped[0].reason;
        assert!(why.starts_with(&crate::shroudforge::skip_reason(&src)), "the reason before add-ons first: {why}");
        assert!(why.contains("If these files are an add-on for the ") && why.contains("greeneye/foo-resources, add that mod to the Library first"), "{why}");
    }
}
