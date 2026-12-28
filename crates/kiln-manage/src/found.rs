//! Mods in the game folder that Kiln did not put there (docs/kiln/profiles.md "Mods in the game folder"). Players
//! extract mods into the game folder, as every mod page says; whether such a mod loads depends on the profile and on
//! each engine plugin's own rule. [`scan`] lists them for one game and one profile, each with a state the launcher can
//! say in plain words, and the engines' own loaders found next to the game. [`add`] takes one into the Library and the
//! profile. Nothing here moves or deletes the player's files.
//!
//! What counts: the entries of each engine's own folder (EML's `mods/` and `kiln/eml/mods/`, ShroudForge's mods folder,
//! `shrouded_engine_tweaks/mods/`, `greeneye/`, `mods/` for Flame, Shroudtopia and Enshwick, `shroudlink_mods/`,
//! `ember/mods/`) and Kiln's own drop-in folders (`kiln/mods`, `kiln/native`, `kiln/plugins`, `emf/mods`). Skipped:
//! copies Kiln placed (`.kiln-library.json`), synced (`.kiln-source.json`) or that kiln-enshwick manages
//! (`.kiln-managed`), Kiln's own plugin DLLs (the install receipt, `kiln-*.dll`), Enshwick's loader folder
//! `mods/enshwick/`, hidden entries, and helper/documentation-only folders with no mod, manifest or DLL inside.
//!
//! The scan runs when a page opens, so it stays cheap: one listing per folder (at most [`MAX_ENTRIES`] entries), the
//! Library's own detection per entry (`library::detect`: manifests, and the DLLs directly in a mod folder), no hashing,
//! no zip reading, no DLL over [`MAX_DLL`] read. A missing folder is empty; an unreadable folder or entry is listed in
//! `unreadable`, never an error.

use crate::engines::Engine;
use crate::game::GameInstall;
use crate::library::{DetectKind, Detected, LibraryRef};
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::quick::{AddReport, AddedMod};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::cell::OnceCell;
use std::path::{Component, Path, PathBuf};

/// Entries read per folder; more are left out and `truncated` says so.
pub const MAX_ENTRIES: usize = 512;
/// A DLL larger than this is not read to tell what it is.
pub const MAX_DLL: u64 = 64 * 1024 * 1024;
/// chain.ini `[chain]` entries looked at for engines' loaders.
const MAX_CHAIN: usize = 16;
/// kiln-enshwick's marker in the copies it manages in `<game>/mods/<id>/` (docs/kiln/engines/enshwick.md).
const ENSHWICK_MANAGED: &str = ".kiln-managed";

/// Whether a mod in the game folder loads with the profile.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FoundState {
    /// Loads at the next start with this profile (`via` says through what).
    Loads,
    /// Does not load with this profile; `reason` says why, `fix` what helps.
    Off,
    /// The profile has the same mod: the profile's copy wins.
    InProfile,
    /// Nothing Kiln can run (`reason` is the Library detection's).
    CannotRun,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FoundVia {
    /// Kiln's plugin for the kind reads the folder.
    Kiln,
    /// The engine's own loader is in the game folder and runs its folder itself (Kiln's plugin steps aside).
    OwnLoader,
}

/// The one action that helps a mod that does not load.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FoundFix {
    /// Switch on the profile's drop-in folder of the mod's kind (`kind`).
    Dropins,
    /// Import the mod into the Library and add it to the profile ([`add`]).
    Add,
}

/// One entry of an engine's folder.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FoundMod {
    /// The Library kind it was detected as (None: no mod kind, or a folder holding several mods).
    pub kind: Option<ModKind>,
    /// The name a player sees (the manifest's name, else the file or folder name).
    pub name: String,
    pub id: Option<String>,
    pub version: Option<String>,
    /// Relative to the game folder, with `/` (absolute only for a ShroudForge mods folder outside the game).
    pub path: String,
    pub state: FoundState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub via: Option<FoundVia>,
    /// One plain sentence: why it loads or not.
    pub reason: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fix: Option<FoundFix>,
    /// InProfile: the profile entry's id.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub profile_mod: Option<String>,
    /// (0.2.0-dev.32.37) A Kiln mod folder that a part of the game's runtime installs (`admin`: `kiln/mods/kiln-admin`),
    /// here although the game's install receipt does not have that part: a copy put in by hand or left by another Kiln.
    /// Updates and Repair do not touch it (the runtime owns only what its receipt lists), so it may be from an older
    /// Kiln; installing the part replaces it with this Kiln's and keeps it in the install's backup. The part's name.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub part_copy: Option<String>,
    /// (0.2.0-dev.33.12, kiln#317) A Kiln mod's validated `settingsFor` (its `kiln.mod.json`, read by the Library's own
    /// reader with the Library's rules: one declaration naming one other mod by engine and id, else none and
    /// [`crate::manifest::SETTINGS_WARNING`]). The launcher shows it inside its gameplay mod's row when exactly one of
    /// each is in the game folder or the profile; never matched by name.
    #[serde(default, skip_serializing_if = "Option::is_none", rename = "settingsFor")]
    pub settings_for: Option<crate::manifest::SettingsFor>,
    /// It changes the game outside Kiln ([`crate::outside_mods`]): the name the launcher's warning says, as
    /// [`crate::library::LibraryVersion::outside`]. A warning only.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub outside: Option<String>,
}

impl FoundMod {
    /// True when this is a hand-placed EML folder in ShroudForge's `mods/` folder that ShroudForge keeps switched off
    /// while ShroudForge runs EML mods (KR-2SXV): Play has no Add button for it (`fix == None`), and EML drop-ins do
    /// not enable it.
    pub fn is_shroudforge_switched_off(&self) -> bool {
        self.kind == Some(ModKind::Eml)
            && self.state == FoundState::Off
            && self.fix.is_none()
            && self.reason.starts_with(crate::shroudforge::HAND_EML_OFF)
    }
}

/// An engine's own loader found next to the game.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OwnLoader {
    pub engine: Engine,
    /// The engine's name ("EML (Enshrouded Mod Loader)").
    pub name: String,
    /// The Kiln mod kinds whose game-folder mods it runs itself. Empty for EML-R, whose mods Kiln does not manage.
    pub kinds: Vec<ModKind>,
    /// Its file, relative to the game (`dbghelp.dll`, `kiln/chain/eml-dinput8.dll`).
    pub file: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Unreadable {
    pub path: String,
    pub reason: String,
}

/// [`scan`]'s answer.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FoundReport {
    pub game_id: String,
    pub profile_id: String,
    /// Kiln's runtime is in this game (its receipt or its dinput8.dll). Without it only the engines' own loaders run.
    pub kiln_installed: bool,
    pub mods: Vec<FoundMod>,
    pub loaders: Vec<OwnLoader>,
    pub unreadable: Vec<Unreadable>,
    /// A folder had more than [`MAX_ENTRIES`] entries.
    pub truncated: bool,
}

impl FoundReport {
    /// The mods that do not load with this profile (what Play counts).
    pub fn off(&self) -> usize {
        self.mods.iter().filter(|m| m.state == FoundState::Off).count()
    }
}

// ---- where each kind's plugin looks ----

/// Which files of a folder are entries (folders always are).
#[derive(Clone, Copy, PartialEq, Eq)]
struct Files {
    dll: bool,
    zip: bool,
}

struct Root {
    /// As shown (relative to the game, `/`).
    rel: String,
    abs: PathBuf,
    /// The kinds whose plugin reads this folder.
    kinds: Vec<ModKind>,
    files: Files,
    /// Folders are entries (kiln/plugins: only DLLs).
    folders: bool,
}

fn rel_of(game: &Path, p: &Path) -> String {
    match p.strip_prefix(game) {
        Ok(r) => r.to_string_lossy().replace('\\', "/"),
        Err(_) => p.display().to_string(),
    }
}

// (route: where ShroudForge's mods folder is, [`crate::sfi_routing`])
fn roots(game: &Path, route: &crate::sfi_routing::Route) -> Vec<Root> {
    use ModKind as K;
    let none = Files { dll: false, zip: false };
    let mut v = vec![
        Root { rel: String::new(), abs: game.join(crate::paths::game::DROPIN_KILN), kinds: vec![K::Kiln], files: none, folders: true },
        Root { rel: String::new(), abs: game.join(crate::paths::game::DROPIN_NATIVE), kinds: vec![K::Native], files: none, folders: true },
        Root { rel: String::new(), abs: game.join(crate::paths::game::DROPIN_PLUGIN), kinds: vec![K::Plugin], files: Files { dll: true, zip: false }, folders: false },
        Root { rel: String::new(), abs: game.join(crate::paths::game::DROPIN_EMF), kinds: vec![K::Emf], files: Files { dll: true, zip: false }, folders: true },
        Root { rel: String::new(), abs: game.join("kiln/eml/mods"), kinds: vec![K::Eml], files: Files { dll: false, zip: true }, folders: true },
        Root { rel: String::new(), abs: game.join("mods"), kinds: vec![K::Eml, K::Xhl, K::Flame, K::Shroudtopia, K::Enshwick],
            files: Files { dll: true, zip: true }, folders: true },
        Root { rel: String::new(), abs: game.join(crate::engine_mods::SET_MODS), kinds: vec![K::Set], files: none, folders: true },
        Root { rel: String::new(), abs: game.join("greeneye"), kinds: vec![K::Greeneye], files: none, folders: true },
        Root { rel: String::new(), abs: game.join(crate::engine_mods::SHROUDLINK_MODS), kinds: vec![K::Shroudlink],
            files: Files { dll: true, zip: false }, folders: true },
        Root { rel: String::new(), abs: game.join(crate::engine_mods::EMBER_MODS), kinds: vec![K::Ember], files: none, folders: true },
        // packages for Enshrouded ModLoader: package folders, and DLL + .dll.mod pairs directly in it
        Root { rel: String::new(), abs: game.join(crate::dllmod::RUN_FOLDER), kinds: vec![K::Dllmod], files: Files { dll: true, zip: false },
            folders: true },
    ];
    // ShroudForge's mods folder is `mods` unless its config names another
    // (under Kiln's interpreter always `<game>/mods`: ShroudForge's config is not read)
    let sf = route.sf_mods(game);
    let same = |a: &Path, b: &Path| a == b || (a.canonicalize().ok().is_some() && a.canonicalize().ok() == b.canonicalize().ok());
    match v.iter_mut().find(|r| same(&r.abs, &sf)) {
        Some(r) => r.kinds.push(K::ShroudForge),
        None => v.push(Root { rel: String::new(), abs: sf, kinds: vec![K::ShroudForge], files: none, folders: true }),
    }
    for r in &mut v {
        r.rel = rel_of(game, &r.abs);
    }
    v
}

/// The folders a kind's plugin reads, for a sentence.
fn folders_of(kind: ModKind) -> &'static str {
    match kind {
        ModKind::Kiln => "kiln/mods",
        ModKind::Native => "kiln/native",
        ModKind::Plugin => "kiln/plugins",
        ModKind::Emf => "emf/mods",
        ModKind::Eml => "mods and kiln/eml/mods",
        ModKind::Xhl => "mods (only the separately installed XHL-Core reads these companions)",
        ModKind::ShroudForge => "ShroudForge's mods folder",
        ModKind::Set => "shrouded_engine_tweaks/mods",
        ModKind::Greeneye => "greeneye",
        ModKind::Flame | ModKind::Shroudtopia | ModKind::Enshwick => "mods",
        ModKind::Shroudlink => "shroudlink_mods",
        ModKind::Ember => "ember/mods",
        ModKind::Dllmod => crate::dllmod::RUN_FOLDER,
    }
}

/// The kind's short name, for a sentence ("EML", "SET"; launcher/src/api/kinds.ts KIND_SHORT).
fn short(kind: ModKind) -> &'static str {
    match kind {
        ModKind::Eml => "EML",
        ModKind::Set => "SET",
        ModKind::Greeneye => "Greeneye",
        ModKind::Ember => "Ember",
        k => k.label(),
    }
}

// ---- the engines' own loaders ----

/// The kinds an engine's own loader runs from the game folder. ShroudForge's loader also runs EML packages (and carries
/// EML's marker, so kiln-eml steps aside for it too).
fn loader_kinds(e: Engine) -> Vec<ModKind> {
    use ModKind as K;
    match e {
        Engine::Eml => vec![K::Eml],
        Engine::ShroudForge => vec![K::ShroudForge, K::Eml],
        Engine::Emf => vec![], // Kiln always hosts EMF mods; its loader is not chained.
        Engine::Set => vec![K::Set],
        Engine::Enshwick => vec![K::Enshwick],
        Engine::Greeneye => vec![K::Greeneye],
        Engine::Shroudtopia => vec![K::Shroudtopia],
        Engine::Flame => vec![K::Flame],
        Engine::Shroudlink => vec![K::Shroudlink],
        Engine::Ember => vec![K::Ember],
        Engine::Dllmod => vec![K::Dllmod],
        _ => vec![],
    }
}

/// The engines' loaders under a proxy name next to the game (`engines::scan_proxies`) and the ones Kiln's proxy chains
/// from `kiln/chain.ini [chain]`. Also: is Kiln's own proxy there.
fn own_loaders(game: &Path) -> (Vec<OwnLoader>, bool) {
    let mut out: Vec<OwnLoader> = Vec::new();
    let mut kiln = false;
    let mut push = |e: Engine, file: String| {
        let kinds = loader_kinds(e);
        if (e == Engine::EmlR || !kinds.is_empty()) && !out.iter().any(|l| l.engine == e && l.file.eq_ignore_ascii_case(&file)) {
            out.push(OwnLoader { engine: e, name: e.name().to_string(), kinds, file });
        }
    };
    // shroudlink's client addon alone (no shroudlink_core.dll for it to start) runs no shroudlink mods
    let addon_only = |e: Engine, file: &Path| e == Engine::Shroudlink && crate::engines::shroudlink_addon_at(file)
        && !game.join("shroudlink_core.dll").is_file();
    for slot in crate::engines::scan_proxies(game) {
        match Engine::of_proxy(slot.class.kind) {
            Some(Engine::Kiln) => kiln = true,
            Some(e) if addon_only(e, &game.join(&slot.name)) => {}
            Some(e) => push(e, slot.name),
            None => {}
        }
    }
    if let Ok(ini) = crate::chain::read(game) {
        for c in ini.chain.iter().filter(|c| c.relative && c.status == crate::chain::EntryStatus::Ok).take(MAX_CHAIN) {
            let rel = c.path.replace('\\', "/");
            if Path::new(&rel).components().any(|x| !matches!(x, Component::Normal(_))) {
                continue;
            }
            let file = game.join(crate::paths::game::KILN).join(&rel);
            if let Ok(class) = crate::pe::classify_proxy(&file)
                && let Some(e) = Engine::of_proxy(class.kind).filter(|e| *e != Engine::Kiln)
                && !addon_only(e, &file)
            {
                push(e, format!("kiln/{rel}"));
            }
        }
    }
    (out, kiln)
}

// ---- each plugin's rule ----

/// Does the kind's plugin read its own folder with this profile, and why (a sentence without the "Loads"/"Does not
/// load" lead). The rules of [`crate::profile::Dropins`].
fn folder_read(kind: ModKind, p: &Profile) -> (bool, String) {
    let file = p.dropins_file();
    let label = short(kind);
    let on = || (true, format!("{label} drop-ins are on in this profile."));
    let off = || (false, format!("{label} drop-ins are off in this profile."));
    match kind {
        ModKind::Set => (true, "kiln-set always reads shrouded_engine_tweaks/mods.".to_string()),
        _ if file.names(kind) => on(),
        // kiln-shroudforge hosts ShroudForge, which runs its whole mods folder, for an enabled profile entry too
        ModKind::ShroudForge if p.mods.shroudforge.iter().any(|m| m.enabled) =>
            (true, "This profile has a ShroudForge mod, so ShroudForge runs its whole mods folder.".to_string()),
        // kiln-enshwick starts Enshwick's loader for an enabled profile entry; the loader then runs every folder
        ModKind::Enshwick if p.mods.enshwick.iter().any(|m| m.enabled) =>
            (true, "This profile has an Enshwick mod, so Enshwick's loader runs every folder in mods.".to_string()),
        _ => off(),
    }
}

/// The profile with `kind`'s drop-in folder switched on (what the launcher's switch saves).
pub fn with_dropin(p: &Profile, kind: ModKind) -> Profile {
    let mut q = p.clone();
    let mut kinds = p.dropin_kinds();
    if !kinds.contains(&kind) {
        kinds.push(kind);
    }
    q.dropins = ModKind::ALL.into_iter().filter(|k| *k != ModKind::Xhl && kinds.contains(k)).collect();
    q.dropins_engines = true;
    q
}

// ---- the profile's own copy ----

/// The profile entry of `kind` that is the same mod as the folder at `abs` (detected id `id`): the same id (case
/// ignored, or as the Library would name it), or a Library copy imported from that very path.
fn profile_entry<'a>(dirs: &DataDirs, p: &'a Profile, kind: ModKind, id: Option<&str>, abs: &Path) -> Option<&'a ProfileMod> {
    let list = p.mods.list(kind);
    if let Some(id) = id {
        let lib_id = crate::library::id_from_name(id);
        if let Some(m) = list.iter().find(|m| m.id.eq_ignore_ascii_case(id) || m.id == lib_id) {
            return Some(m);
        }
    }
    let from = abs.display().to_string();
    list.iter().find(|m| {
        let r = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        crate::library::record(dirs, &r).ok().and_then(|rec| rec.source).is_some_and(|s| s.from == from)
    })
}

// ---- one entry ----

/// A mod in the game folder that the profile has too, as `pm`.
fn in_profile(mut m: FoundMod, pm: &ProfileMod) -> FoundMod {
    m.state = FoundState::InProfile;
    m.reason = if pm.enabled {
        "This profile has this mod too. The profile's copy loads.".into()
    } else {
        "This profile has this mod too, switched off. The profile's copy wins.".into()
    };
    m.profile_mod = Some(pm.id.clone());
    m
}

fn kiln_owned(dir: &Path) -> bool {
    [crate::engine_mods::MARKER, crate::paths::game::SOURCE_MARKER, ENSHWICK_MANAGED, crate::paths::game::DISABLED_MARKER]
        .iter()
        .any(|m| std::fs::symlink_metadata(dir.join(m)).is_ok())
}

/// A DLL directly in `dir` (or `dir` itself) too large to read for detection.
fn too_large(path: &Path) -> bool {
    let big = |p: &Path| std::fs::metadata(p).is_ok_and(|m| m.len() > MAX_DLL);
    if path.is_file() {
        return big(path);
    }
    std::fs::read_dir(path).into_iter().flatten().flatten().take(MAX_ENTRIES).any(|e| {
        let p = e.path();
        p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll")) && big(&p)
    })
}

struct Ctx<'a> {
    dirs: &'a DataDirs,
    game: &'a Path,
    profile: &'a Profile,
    loaders: &'a [OwnLoader],
    kiln: bool,
    /// Wine or Proton: a loader under a proxy name next to the game runs only with a DLL override for that name.
    wine: bool,
    /// ShroudForge runs the EML mods of its mods folder this start ([`crate::own_loaders::sf_eml_folder`]): Some(its own
    /// loader does; false: Kiln hosts it for the profile).
    sf_eml: Option<bool>,
    /// A dedicated server's folder.
    server: bool,
    /// Read EMF dependency candidates once, if this scan actually has an EMF Lua row to explain.
    emf_mods: OnceCell<Vec<crate::emf_deps::EmfMod>>,
}

fn found(name: String, path: String, state: FoundState, reason: String) -> FoundMod {
    FoundMod { kind: None, name, id: None, version: None, path, state, via: None, reason, fix: None, profile_mod: None, part_copy: None, settings_for: None, outside: None }
}

/// A found Kiln mod's `settingsFor` (kiln#317), as the Library reads it for its own copies (`library::list`): a folder's
/// `kiln.mod.json` re-read by [`crate::manifest::read_kiln`] only when it names the key (most mods do not, and the scan
/// stays cheap), a `.kiln` package's manifest. Only for the id detection gave it, and only a valid declaration.
fn settings_for(abs: &Path, id: Option<&str>) -> Option<crate::manifest::SettingsFor> {
    let id = id?;
    let man = if abs.is_dir() {
        let text = std::fs::read_to_string(abs.join(crate::manifest::KILN_MANIFEST)).ok()?;
        if !text.contains("settingsFor") {
            return None;
        }
        crate::manifest::read_kiln(abs).ok()?
    } else if crate::mod_package::is_package(abs) {
        crate::mod_package::manifest(abs).ok()?
    } else {
        return None;
    };
    man.settings_for.filter(|_| man.id == id)
}

fn entry(cx: &Ctx, root: &Root, abs: &Path, file_name: &str, is_dir: bool, is_zip: bool) -> Option<FoundMod> {
    let path = rel_of(cx.game, abs);
    let shown = file_name.to_string();
    let d: Detected = if is_zip {
        // the zip is not opened here: EML's runner takes a zip in its folders as one mod
        let stem = Path::new(file_name).file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_else(|| shown.clone());
        Detected { kind: DetectKind::Eml, path: path.clone(), id: None, version: None, name: Some(stem),
            reason: "a .zip in EML's folder".into(), items: vec![], asi_omit: vec![], engine: Some(Engine::Eml), inventory: None }
    } else if !crate::mod_package::is_package(abs) && too_large(abs) {
        return Some(found(shown, path, FoundState::CannotRun, format!("A DLL here is larger than {} MiB, too large to inspect.", MAX_DLL >> 20)));
    } else {
        match crate::library::detect(abs) {
            Ok(d) => d,
            Err(e) => return Some(found(shown, path, FoundState::CannotRun, e.message)),
        }
    };
    let kind = ModKind::of_detect(d.kind);
    let name = d.name.clone().filter(|n| !n.trim().is_empty()).or_else(|| d.id.clone()).unwrap_or_else(|| shown.clone());
    let version = d.version.clone().filter(|v| !v.is_empty() && v != "0.0.0");
    let mut m = FoundMod { kind, name, id: d.id.clone(), version, path, state: FoundState::Off, via: None, reason: String::new(), fix: None, profile_mod: None, part_copy: None,
        settings_for: if kind == Some(ModKind::Kiln) { settings_for(abs, d.id.as_deref()) } else { None },
        outside: kind.and_then(|k| crate::outside_mods::recognise(k, &d.id.as_deref().into_iter().collect::<Vec<_>>(), Some(abs), None)).map(str::to_string) };
    let Some(kind) = kind else {
        let importable = d.items.iter().filter(|i| i.kind.importable()).count();
        if d.kind == DetectKind::Unknown && importable > 0 {
            m.reason = format!("A folder holding {importable} mod{}. No loader looks inside it.", if importable == 1 { "" } else { "s" });
            m.fix = Some(FoundFix::Add);
            return Some(m);
        }
        // Documentation/example-only helper folders (e.g. `greeneye/linux/` with `LINUX.txt` and
        // `dinput8-chain.ini.example`) stay on disk without posing as broken mods. Empty folders and folders with
        // broken manifests, DLLs, Lua, add-on data, symlinks, unreadable entries or nested mods still appear.
        if is_dir && d.kind == DetectKind::Unknown && d.items.is_empty() && crate::library::is_helper_only_dir(abs) {
            return None;
        }
        m.state = FoundState::CannotRun;
        m.reason = sentence(&d.reason);
        return Some(m);
    };
    if !crate::engine_mods::runs_yet(kind) {
        m.state = FoundState::CannotRun;
        m.reason = "Kiln finds Ember mods but cannot run them yet: Ember has not published its mod ABI.".into();
        return Some(m);
    }
    // ShroudForge runs the EML mods of its own folder this start (its own loader, or Kiln hosting it for the profile's
    // ShroudForge mods), each only while its switch is on: neither EML's drop-ins nor kiln-eml decide it
    if kind == ModKind::Eml && cx.kiln && cx.sf_eml.is_some() && root.kinds.contains(&ModKind::ShroudForge) && abs.is_dir()
        && profile_entry(cx.dirs, cx.profile, kind, d.id.as_deref(), abs).is_none()
    {
        return Some(sf_eml_entry(cx, m, abs));
    }
    if !root.kinds.contains(&kind) {
        // no loader reads this copy, but the mod is not left out: the profile has its own
        if let Some(pm) = profile_entry(cx.dirs, cx.profile, kind, d.id.as_deref(), abs) {
            return Some(in_profile(m, pm));
        }
        m.reason = format!("Nothing loads {} mods from {}: Kiln looks for them in {}.", short(kind), root.rel, folders_of(kind));
        m.fix = Some(FoundFix::Add);
        return Some(m);
    }
    if kind == ModKind::Xhl {
        let host = crate::engine_mods::xhl_host(cx.game);
        m.reason = format!("{} This is a manually installed companion: XHL-Core may run it independently of profile and drop-in switches; Kiln does not execute it.", host.text);
        if host.available {
            m.state = FoundState::Loads;
            m.via = Some(FoundVia::OwnLoader);
        }
        return Some(m);
    }
    if let Some(pm) = profile_entry(cx.dirs, cx.profile, kind, d.id.as_deref(), abs) {
        if kind == ModKind::Kiln && root.kinds.contains(&kind) && cx.profile.dropins_file().names(kind) {
            let r = LibraryRef { kind, id: pm.id.clone(), version: pm.version.clone(), hash: pm.hash.clone() };
            if let Ok(rec) = crate::library::record(cx.dirs, &r) {
                let package = crate::mod_package::payload(&rec).is_some();
                if package && abs.is_dir() {
                    let mut m = found_loads(cx, kind, m);
                    m.reason = "package-folder-conflict".into();
                    m.profile_mod = Some(pm.id.clone());
                    return Some(m);
                } else if !package && abs.is_file() && crate::mod_package::is_package(abs) {
                    m.reason = "package-folder-conflict".into();
                    return Some(m);
                }
            }
        }
        return Some(in_profile(m, pm));
    }
    // An EMF Lua mod needs both a reader for its folder and a Lua host. Only kiln-emf can use the private bundle;
    // the real EMF still reads its own folder and switches, as before.
    let lua = kind == ModKind::Emf && abs.is_dir() && crate::library::is_emf_lua(abs);
    let mut m = found_loads(cx, kind, m);
    if lua && m.state == FoundState::Loads {
        let problem = if m.via == Some(FoundVia::OwnLoader) {
            match emf_lua_host(cx) {
                Some(true) => None,
                Some(false) => Some((crate::emf_deps::DepState::Off, String::new())),
                None => Some((crate::emf_deps::DepState::Missing, String::new())),
            }
        } else {
            emf_lua_problem(cx, abs, &m.path)
        };
        if let Some((state, reason)) = problem {
            m.state = FoundState::Off;
            m.via = None;
            m.reason = match state {
                crate::emf_deps::DepState::Off => "An EMF Lua mod. EMF's lua mod runs Lua mods, and this profile has it switched off.".into(),
                crate::emf_deps::DepState::Missing => format!("An EMF Lua mod. EMF's lua mod runs Lua mods, and it is not in {} or in this profile. Add EMF's lua mod \
                    (game/emf/mods/lua in EMF's download) to run it.", folders_of(kind)),
                _ => format!("An EMF Lua mod. {}", sentence(&reason)),
            };
            return Some(m);
        }
        m.reason.push_str(" EMF's lua mod runs its Lua.");
    }
    Some(m)
}

/// A loose Lua script's host dependency, using the same candidates, first-ID and version rules as the profile preview.
/// Other dependencies remain outside Found's existing Lua-host check. A script without a declared lua dependency still
/// needs a host to run it, but imposes no version floor.
fn emf_lua_problem(cx: &Ctx, folder: &Path, row: &str) -> Option<(crate::emf_deps::DepState, String)> {
    use crate::emf_deps::{Dep, check, read_folder};
    let mut script = read_folder(folder, Some(row), true)?;
    script.deps.retain(|d| d.id == EMF_LUA_HOST);
    for d in &mut script.deps { d.optional = false; } // a script always needs its host, even if its manifest calls it optional
    if script.deps.is_empty() {
        script.deps.push(Dep { id: EMF_LUA_HOST.into(), range: String::new(), optional: false, url: None });
    }
    let mut mods = vec![script];
    let candidates = cx.emf_mods.get_or_init(|| crate::emf_deps::preview_mods(cx.dirs, cx.profile, Some(cx.game)));
    mods.extend(candidates.iter().cloned());
    let side = if cx.server { crate::manifest::RunSide::Server } else { crate::manifest::RunSide::Client };
    check(&mods, side).into_iter().find(|p| p.id == row).map(|p| (p.state, p.reason))
}

/// [`entry`] from the own loader on: who loads the mod of `kind` with this profile, and why.
fn found_loads(cx: &Ctx, kind: ModKind, mut m: FoundMod) -> FoundMod {
    let loader = cx.loaders.iter().find(|l| l.kinds.contains(&kind));
    // A chained loader always runs. One under a proxy name always runs on Windows (the game imports those names);
    // under Wine and Proton only with a DLL override, which the launcher cannot see.
    let maybe = loader.filter(|l| cx.wine && !l.file.contains('/'));
    if let Some(l) = loader.filter(|_| maybe.is_none()) {
        m.state = FoundState::Loads;
        m.via = Some(FoundVia::OwnLoader);
        m.reason = format!("{}'s own loader ({}) is in the game folder and loads it itself.", short_engine(l), l.file);
        return m;
    }
    if !cx.kiln {
        m.reason = match maybe {
            Some(l) => format!("Kiln is not installed in this game. {}'s own loader ({}) loads it only when the game starts with a DLL override for that file.",
                short_engine(l), l.file),
            None => "Kiln is not installed in this game.".into(),
        };
        return m;
    }
    let (reads, why) = folder_read(kind, cx.profile);
    m.reason = match maybe {
        Some(l) if reads => format!("{why} {}'s own loader ({}) loads it instead when the game starts with a DLL override for that file.",
            short_engine(l), l.file),
        Some(l) => format!("{why} {}'s own loader ({}) is in the game folder, but on Linux it runs only when the game starts with a DLL override for that file.",
            short_engine(l), l.file),
        None => why,
    };
    if reads {
        m.state = FoundState::Loads;
        m.via = Some(FoundVia::Kiln);
    } else if folder_read(kind, &with_dropin(cx.profile, kind)).0 {
        m.fix = Some(FoundFix::Dropins);
    } else {
        m.fix = Some(FoundFix::Add);
    }
    m
}

/// Is EMF's `lua` mod, the host of EMF's Lua mods, there for this profile: Some(on) when the profile lists it (kiln-emf
/// takes the profile's entry first, and a copy in emf/mods is then ignored); else Some(true) for a folder in emf/mods
/// whose mod.json gives the id `lua` beside its DLL, or a loose emf/mods/lua.dll; None when there is none. While EMF's
/// own loader runs (as [`found_loads`] tells it), that folder counts first: EMF reads emf/mods itself, whatever the
/// profile says, and Kiln copies the profile's entry there when it is on.
fn emf_lua_host(cx: &Ctx) -> Option<bool> {
    let own = cx.loaders.iter().any(|l| l.kinds.contains(&ModKind::Emf) && !(cx.wine && !l.file.contains('/')));
    let listed = cx.profile.mods.emf.iter().find(|m| m.id == EMF_LUA_HOST).map(|m| m.enabled);
    if !own && listed.is_some() {
        return listed;
    }
    let dir = cx.game.join(crate::paths::game::DROPIN_EMF);
    let folder = || std::fs::read_dir(&dir).into_iter().flatten().flatten().take(MAX_ENTRIES)
        .any(|e| e.path().is_dir() && crate::library::emf_dll_mod_id(&e.path()).as_deref() == Some(EMF_LUA_HOST));
    if dir.join(format!("{EMF_LUA_HOST}.dll")).is_file() || folder() { Some(true) } else { listed }
}

/// The id of EMF's `lua` mod (EMF's mods/lua/mod.json).
const EMF_LUA_HOST: &str = "lua";

/// [`entry`] for an EML folder in ShroudForge's mods folder while ShroudForge runs the EML mods ([`Ctx::sf_eml`]): its
/// switch decides. One the player copied there by hand that ShroudForge keeps off gets the words promised on Nexus
/// ([`crate::shroudforge::hand_eml_off`]); "Add it" is no fix for it (activation never places a copy beside the
/// player's folder), so the words name the ways out.
fn sf_eml_entry(cx: &Ctx, mut m: FoundMod, abs: &Path) -> FoundMod {
    use crate::shroudforge::SfOff;
    let own = cx.sf_eml == Some(true);
    match crate::shroudforge::switched_off(abs, cx.server) {
        None => {
            m.state = FoundState::Loads;
            m.via = Some(if own { FoundVia::OwnLoader } else { FoundVia::Kiln });
            m.reason = "ShroudForge runs it: its ShroudForge switch is on.".into();
        }
        Some(SfOff::Switch(_)) => m.reason = crate::shroudforge::hand_eml_off(cx.server, false),
        Some(SfOff::Side(_)) => m.reason = format!("ShroudForge runs it on the {} only, not {}.",
            if cx.server { "client" } else { "server" }, if cx.server { "on this server" } else { "in this game" }),
        Some(SfOff::Unreadable(why)) => m.reason = format!("ShroudForge cannot read it ({why}), so it does not run, and no switch changes that."),
    }
    m
}

fn short_engine(l: &OwnLoader) -> &'static str {
    match l.engine {
        Engine::Eml => "EML",
        e => crate::engines::info(e).name,
    }
}

/// The detection's reason as a sentence (capital, final period).
fn sentence(s: &str) -> String {
    let s = s.trim();
    let mut c = s.chars();
    let mut out = match c.next() {
        Some(f) => f.to_uppercase().collect::<String>() + c.as_str(),
        None => return "Not a mod Kiln knows.".into(),
    };
    if !out.ends_with('.') {
        out.push('.');
    }
    out
}

// ---- the scan ----

/// Every mod in the game folder that Kiln did not put there, and whether it loads with `profile`.
pub fn scan(dirs: &DataDirs, install: &GameInstall, profile: &Profile) -> FoundReport {
    let game = install.path.as_path();
    let (loaders, kiln_proxy) = own_loaders(game);
    let receipt = crate::install::read_receipt(game).ok().flatten();
    let kiln_installed = kiln_proxy || receipt.is_some();
    // Kiln's own files in kiln/plugins (kiln-*.dll, and anything its receipt lists)
    let shipped: Vec<String> = receipt.iter().flat_map(|r| r.files.iter().map(|f| f.path.replace('\\', "/").to_ascii_lowercase())).collect();
    // who runs the EML mods of ShroudForge's folder, as activation decides it (own_loaders), only when that folder is there
    // (the route decided once for the scan; Kiln's interpreter carries EML as Kiln's hosted ShroudForge
    // does: Kiln runs them, not a loader of their own)
    let route = crate::sfi_routing::route_of(game);
    let sf_eml = route.sf_mods(game).is_dir().then(|| {
        let view = crate::own_loaders::ProfileView::of_profile(profile);
        let mine = crate::own_loaders::find_routed(game, Some(&view), &route);
        crate::own_loaders::sf_eml_folder(game, &mine).map(|_| crate::own_loaders::of_kind(&mine, ModKind::Eml)
            .is_some_and(|l| l.engine == Engine::ShroudForge
                && !matches!(l.via, crate::own_loaders::Via::HostedShroudForge | crate::own_loaders::Via::Interpreter)))
    }).flatten();
    let cx = Ctx { dirs, game, profile, loaders: &loaders, kiln: kiln_installed, wine: install.platform != crate::game::Platform::Windows,
        sf_eml, server: install.kind == crate::game::GameKind::Server,
        emf_mods: OnceCell::new() };
    let mut rep = FoundReport {
        game_id: install.id.clone(),
        profile_id: profile.id.clone(),
        kiln_installed,
        mods: Vec::new(),
        loaders: loaders.clone(),
        unreadable: Vec::new(),
        truncated: false,
    };
    let mut seen: Vec<PathBuf> = Vec::new();
    // the Kiln mod folders of the installed runtime's parts, read once, only when a Kiln mod folder is found
    let part_folders: OnceCell<Vec<crate::runtime_parts::GamePart>> = OnceCell::new();
    // the receipt's own Kiln mod folders (a part's, kiln/mods/kiln-admin): Kiln put them there, so they are no found mod
    let owned_mods = receipt.as_ref().map(crate::runtime_parts::owned_in).unwrap_or_default();
    for root in roots(game, &route) {
        let rd = match std::fs::read_dir(&root.abs) {
            Ok(rd) => rd,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound || e.kind() == std::io::ErrorKind::NotADirectory => continue,
            Err(e) => {
                rep.unreadable.push(Unreadable { path: root.rel.clone(), reason: e.to_string() });
                continue;
            }
        };
        let mut names: Vec<(String, PathBuf, std::fs::FileType)> = Vec::new();
        for e in rd {
            if names.len() >= MAX_ENTRIES {
                rep.truncated = true;
                break;
            }
            let e = match e {
                Ok(e) => e,
                Err(err) => {
                    rep.unreadable.push(Unreadable { path: root.rel.clone(), reason: err.to_string() });
                    continue;
                }
            };
            let name = e.file_name().to_string_lossy().into_owned();
            match e.file_type() {
                Ok(t) => names.push((name, e.path(), t)),
                Err(err) => rep.unreadable.push(Unreadable { path: format!("{}/{name}", root.rel), reason: err.to_string() }),
            }
        }
        names.sort_by(|a, b| a.0.to_lowercase().cmp(&b.0.to_lowercase()));
        for (name, abs, t) in names {
            if name.starts_with('.') || name.eq_ignore_ascii_case("__MACOSX") || seen.contains(&abs) {
                continue;
            }
            let lower = name.to_ascii_lowercase();
            let rel = rel_of(game, &abs);
            if t.is_symlink() {
                if root.folders || lower.ends_with(".dll") {
                    rep.mods.push(found(name, rel, FoundState::CannotRun, "A link. The loaders do not follow links in the game folder.".into()));
                }
                continue;
            }
            let is_zip = t.is_file() && lower.ends_with(".zip");
            if t.is_dir() {
                if !root.folders || kiln_owned(&abs) {
                    continue;
                }
                if root.kinds.contains(&ModKind::Kiln) && rel.to_ascii_lowercase().strip_prefix("kiln/mods/").is_some_and(|f| owned_mods.contains(f)) {
                    continue;
                }
                // Enshwick's loader keeps its own files in mods/enshwick/: never a mod
                if root.kinds.contains(&ModKind::Enshwick) && lower == crate::engine_mods::ENSHWICK_LOADER_FOLDER {
                    continue;
                }
                // mods/EnshroudedModLoader is Mods/EnshroudedModLoader on Windows: its packages are that root's entries
                if root.kinds.contains(&ModKind::Eml) && lower == "enshroudedmodloader" {
                    continue;
                }
            } else if t.is_file() {
                let dll = lower.ends_with(".dll");
                if !((dll && root.files.dll) || (is_zip && root.files.zip)
                    || (root.kinds.contains(&ModKind::Kiln) && crate::mod_package::is_package(&abs))) {
                    continue;
                }
                if root.kinds.contains(&ModKind::Plugin)
                    && (lower.starts_with("kiln-") || shipped.iter().any(|s| *s == rel.to_ascii_lowercase()))
                {
                    continue;
                }
            } else {
                continue;
            }
            seen.push(abs.clone());
            let Some(mut m) = entry(&cx, &root, &abs, &name, t.is_dir(), is_zip) else {
                continue;
            };
            if t.is_dir() && m.kind == Some(ModKind::Kiln) {
                // a copy of the part's own mod: the folder and the id both match (another mod in that folder is not one)
                let parts = part_folders.get_or_init(|| crate::runtime_parts::of_game(dirs, game));
                m.part_copy = parts.iter()
                    .find(|p| !p.installed && p.folder.folder.eq_ignore_ascii_case(&rel) && p.id.is_some() && p.id == m.id)
                    .map(|p| p.folder.part.clone());
            }
            rep.mods.push(m);
        }
    }
    if profile.dropins_file().names(ModKind::Kiln) { crate::mod_package::mark_folder_conflicts(game, &mut rep.mods); }
    rep
}

/// [`scan`] by ids (the launcher's command).
pub fn scan_ids(dirs: &DataDirs, install: &GameInstall, profile_id: &str) -> Result<FoundReport> {
    let p = crate::profile::get(dirs, profile_id)?;
    Ok(scan(dirs, install, &p))
}

/// The launcher's art of each mod folder a fresh [`scan`] lists, by its path (mod_icons::read_found: launcher-icon.png
/// first, no links). Kept out of the regularly polled scan report; the batch holds at most 16 MiB of PNG bytes even when a
/// game has hundreds of mods: an icon larger than what is left is left out, and smaller ones after it still fit.
pub fn launcher_icons(dirs: &DataDirs, install: &GameInstall, profile: &Profile) -> std::collections::BTreeMap<String, Vec<u8>> {
    let mut remaining = 16 * 1024 * 1024usize;
    let mut icons = std::collections::BTreeMap::new();
    for m in scan(dirs, install, profile).mods {
        let Some(kind) = m.kind else { continue };
        let folder = install.path.join(&m.path);
        if !folder.is_dir() { continue; }
        if let Some(png) = crate::mod_icons::read_found(kind.as_str(), &folder) {
            if png.len() > remaining { continue; }
            remaining -= png.len();
            icons.insert(m.path, png);
        }
    }
    icons
}

// ---- add ----

/// The found entry's host path; refuses a path that is not one [`scan`] lists now.
fn found_path(dirs: &DataDirs, install: &GameInstall, profile: &Profile, rel: &str) -> Result<PathBuf> {
    let rep = scan(dirs, install, profile);
    if !rep.mods.iter().any(|m| m.path == rel) {
        return Err(Error::not_found(format!("{rel} is not a mod in the game folder (any more)")));
    }
    let p = Path::new(rel);
    if p.is_absolute() {
        return Ok(p.to_path_buf()); // ShroudForge's mods folder outside the game: scan listed it
    }
    if p.components().any(|c| !matches!(c, Component::Normal(_))) {
        return Err(Error::invalid(format!("{rel}: not a path inside the game folder")));
    }
    Ok(install.path.join(p))
}

/// "Add to this profile": imports the found mod at `rel` (a [`FoundMod::path`]) into the Library and adds it to the
/// profile, enabled. When the profile is the one active in this game, this is `quick::add` (which also writes the
/// game's profile.json); otherwise the Library import and a profile save. The player's folder stays where it is. What
/// the Library refused is in `import.skipped` with its reason.
pub fn add(dirs: &DataDirs, install: &GameInstall, profile_id: &str, rel: &str, progress: &mut dyn Progress) -> Result<AddReport> {
    let profile = crate::profile::get(dirs, profile_id)?;
    let path = found_path(dirs, install, &profile, rel)?;
    let active = crate::profile::read_game_profile(&install.path).ok().flatten().is_some_and(|f| f.id == profile.id);
    if active {
        return crate::quick::add(dirs, install, &[path], progress);
    }
    let mut report = AddReport { import: crate::library::import(dirs, &[path], progress)?, ..AddReport::default() };
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "canceled"));
    }
    let mut refs: Vec<LibraryRef> = Vec::new();
    for r in report.import.imported.iter().chain(&report.import.existing) {
        match refs.iter().position(|o| o.kind == r.kind && o.id == r.id) {
            Some(i) if crate::bundle::compare_versions(&r.version, &refs[i].version).is_gt() => refs[i] = r.clone(),
            Some(_) => {}
            None => refs.push(r.clone()),
        }
    }
    report.profile_id = Some(profile.id.clone());
    report.profile_name = Some(profile.name.clone());
    if refs.is_empty() {
        return Ok(report);
    }
    let mut p = crate::profile::get(dirs, profile_id)?; // the import may take a while: the current generation
    let named = |r: &LibraryRef| -> AddedMod {
        let name = crate::library::record(dirs, r).ok().and_then(|x| x.name).filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone());
        AddedMod { kind: r.kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), name }
    };
    // the rules quick::add puts mods into a profile with (one copy of a proxy DLL, XHL-Core builds, notices, opt-outs)
    let before_opt_outs = p.companion_opt_outs.clone();
    let (changes, already, notices) = crate::quick::merge_with_opt_outs(dirs, &mut p.mods, &mut p.companion_opt_outs, &refs);
    report.already = already.iter().map(named).collect();
    report.added = changes.iter().filter(|c| c.after.enabled)
        .map(|c| named(&LibraryRef { kind: c.kind, id: c.after.id.clone(), version: c.after.version.clone(), hash: c.after.hash.clone() })).collect();
    report.changes = changes;
    report.notices = notices;
    if !report.changes.is_empty() || p.companion_opt_outs != before_opt_outs {
        crate::profile::save(dirs, &p)?;
    }
    progress.report(Some(1.0), &format!("{} added to {}", report.added.len(), profile.name));
    Ok(report)
}

#[cfg(test)]
mod tests;
