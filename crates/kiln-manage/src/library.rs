//! The mod library: `<data>/library/<kind>/<id>/<version>+<hash8>/`, immutable and content-addressed (hash8 from
//! the folder's kdh1; a plugin DLL's from its sha256). Import detects what a file or folder is: a Kiln mod
//! (kiln.mod.json), a native mod (native.json), an EMF mod (mod.json of EMF), a Kiln plugin DLL (exports
//! kiln_plugin_main), a modpack (kiln-modpack.json), a runtime bundle (kiln-runtime.json), a bare DLL (wrapped into a
//! native mod with a generated native.json), or nothing usable. Zips are unpacked first.

use crate::manifest::{Clients, ModKind, RunSide, Side};
use crate::paths::DataDirs;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryRef {
    pub kind: ModKind,
    pub id: String,
    pub version: String,
    /// kdh1 (sha256 for a plugin DLL).
    pub hash: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportSource {
    /// "file" | "folder" | "modpack" | "replaced-dll" (from: JSON of the original release LibraryRef)
    #[serde(rename = "type")]
    pub kind: String,
    pub from: String,
    /// The side the drop packed this copy for, by a `client` or `server` folder around it in the archive or folder
    /// ([`packaged_for`]): one download can hold a game copy and a dedicated-server copy of one mod with the same id
    /// and version (Town Portals 2.0.3). None: no such folder (or the same files came in both).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub packaged_for: Option<RunSide>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryVersion {
    /// Validated declaration on this exact version. Never infer a match from a package or a name.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub settings_for: Option<crate::manifest::SettingsFor>,
    /// In an all-kinds list, the eligible other half of a first add. Never replaces a profile choice.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub companion: Option<LibraryRef>,
    pub version: String,
    pub hash: String,
    /// Packaged mods: the logical identity advertised by the runtime, not the Library storage hash.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub content_hash: Option<String>,
    pub folder: PathBuf,
    pub imported: String,
    pub side: Option<Side>,
    pub clients: Option<Clients>,
    pub size: u64,
    pub source: Option<ImportSource>,
    /// The id the mod's own manifest gives, when the library id is not that (an engine mod whose id is not a Kiln
    /// id: `Hoarders Helper` is `hoarders-helper` here). Engine plugins report the manifest's id in their state files.
    pub manifest_id: Option<String>,
    /// The manifest as JSON (kiln.mod.json / native.json / EMF mod.json).
    pub manifest: Option<serde_json::Value>,
    /// Its files were changed in its folder since Kiln imported them (a player edited its manifest): Play refuses it as
    /// it is until [`take_over`] makes the changed files a Library entry of their own. Looked at cheaply
    /// ([`changed_on_disk`]).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub changed: bool,
    /// (dev.29) An earlier version an update replaced, kept for a roll back ([`crate::kept`]): when, by which version,
    /// and the settings kept with it. Kept versions come after the others in [`LibraryEntry::versions`].
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kept: Option<crate::kept::KeptInfo>,
    /// EML mods: the part of the mod Kiln does not run, in a modified EML loader of its package ([`ImportRecord::loader_part`]).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub loader_part: Option<String>,
    /// An add-on: the mod it adds to and the folder its files go into ([`ImportRecord::addon_for`]).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub addon_for: Option<crate::addons::AddonFor>,
    /// It changes the game outside Kiln ([`crate::outside_mods`]): which of the known mods it is, by the name the
    /// launcher's warning says. A warning only.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub outside: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryEntry {
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    pub versions: Vec<LibraryVersion>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum DetectKind {
    Kiln,
    Native,
    Plugin,
    Emf,
    Modpack,
    Runtime,
    BareDll,
    Unknown,
    // Mods made for other engines, and other things players drop (engines.rs detects them). Each is imported only
    // through a loader registered for it (engines::register_loader); without one it is skipped with its reason.
    /// An EML mod (`mod.json` + `src/mod.lua`).
    Eml,
    /// A native-plugin.ini companion for the separately installed XHL-Core, never executed by Kiln.
    Xhl,
    /// A ShroudForge package (SF-specific extension or schema; capabilities are shared with EML).
    #[serde(rename = "shroudforge")]
    ShroudForge,
    /// A Shrouded Engine Tweaks mod (`init.lua`).
    Set,
    /// An Enshwick mod (a DLL with `enshwick_mod_*` exports, or a `pack.toml` data/Luau pack).
    Enshwick,
    /// A Greeneye Loader mod (`mod.json` + a DLL exporting `GreeneyeModStart`).
    Greeneye,
    /// A Shroudtopia/Shroudweave mod (a DLL exporting `CreateModInstance`, or `shroudtopia.json`).
    Shroudtopia,
    /// A Flame mod (`flame.json`, a DLL exporting `FlameStartRuntime`): Creative Mode.
    Flame,
    /// A shroudlink mod.
    Shroudlink,
    /// An Ember server mod.
    Ember,
    /// A package for Enshrouded ModLoader: a DLL with a `<file>.dll.mod` manifest beside it (`ENSHROUDED_PACKAGE_V1`).
    Dllmod,
    /// Another engine's loader or a tool under a proxy name (`engine` says which): never a mod to import.
    Proxy,
    /// Patched game data files (`.kfc`).
    Data,
    /// A save file (`*.ksd`, `characters`, a world save).
    Save,
    /// A ReShade preset.
    Reshade,
    /// A Cheat Engine table (`.ct`, `.cetrainer`).
    CheatTable,
    /// An `.asi` plugin (Ultimate ASI Loader).
    Asi,
    /// Files for another mod's own folder in the game and no mod of their own (`greeneye/<id>/hdworld.pak`): an add-on
    /// for the mod in that folder (crate::addons). `id` is the folder name.
    Addon,
}

impl DetectKind {
    /// A kind made for another engine or tool (detected by engines.rs).
    pub fn is_engine(self) -> bool {
        !matches!(self, DetectKind::Kiln | DetectKind::Native | DetectKind::Plugin | DetectKind::Emf | DetectKind::Modpack
            | DetectKind::Runtime | DetectKind::BareDll | DetectKind::Unknown | DetectKind::Addon)
    }

    /// Can the library import it now: Kiln's own kinds, and engine kinds with a registered loader.
    pub fn importable(self) -> bool {
        match self {
            DetectKind::Kiln | DetectKind::Native | DetectKind::Plugin | DetectKind::Emf | DetectKind::Modpack | DetectKind::BareDll
                | DetectKind::Addon => true,
            DetectKind::Runtime | DetectKind::Unknown => false,
            k => crate::engines::loader_for(k).is_some(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Detected {
    pub kind: DetectKind,
    pub path: String,
    pub id: Option<String>,
    pub version: Option<String>,
    pub name: Option<String>,
    /// Why it was classified so (or why it is unknown).
    pub reason: String,
    /// A zip or folder holding several mods.
    #[serde(default)]
    pub items: Vec<Detected>,
    /// The engine it was made for (other engines' kinds, and loaders under proxy names).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub engine: Option<crate::engines::Engine>,
    /// An `.asi` package only: its `.asi` files that are the same mod as a Kiln native mod in the same import
    /// (drop_asi_copies_of_native_mods). The import leaves them out and names each in `skipped`.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub asi_omit: Vec<AsiOmit>,
    /// Unified component inventory shared with Kiln Doctor (`crate::mixed_inventory`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub inventory: Option<crate::mixed_inventory::ComponentInventory>,
}

/// An `.asi` file an `.asi` package leaves out because the package's Kiln native mod `native_id` is the same mod.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AsiOmit {
    /// Shown as [`Detected::path`] is: the real path, or `<archive>/<entry>` for a file inside an archive.
    pub path: String,
    pub native_id: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Skipped {
    pub path: String,
    pub reason: String,
}

/// Something left out on purpose that needs nothing from the player: a loader the package carries, which Kiln does
/// not need ("EML's own loader is in this package: not needed, Kiln runs EML mods").
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportNote {
    pub path: String,
    pub text: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportReport {
    pub imported: Vec<LibraryRef>,
    /// Already in the library (same kind, id, version and hash).
    pub existing: Vec<LibraryRef>,
    /// Left out, with the reason: what happened and, when the player has to do something, what.
    pub skipped: Vec<Skipped>,
    /// Left out because it is not needed; each text once per import.
    #[serde(default)]
    pub notes: Vec<ImportNote>,
    /// The display name of every mod in `imported` and `existing`, by `<kind>/<id>`.
    #[serde(default)]
    pub names: std::collections::BTreeMap<String, String>,
    /// Which of `imported` and `existing` change the game outside Kiln ([`crate::outside_mods`]), by the names the
    /// launcher's warning says, each once. They are added all the same.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub outside: Vec<String>,
    /// Every entry of `imported` and `existing` in the order the drop holds them (folders sorted by name): a repeated
    /// drop has the same order, however it divides into the two lists. Not sent to the launcher.
    #[serde(skip)]
    pub order: Vec<LibraryRef>,
}

impl ImportReport {
    /// An information line, once per distinct text.
    pub(crate) fn note(&mut self, path: &str, text: String) {
        if !self.notes.iter().any(|n| n.text == text) {
            self.notes.push(ImportNote { path: path.to_string(), text });
        }
    }
}

/// `<version>+<hash8>.json` next to a library folder (contracts.md 3).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportRecord {
    /// Packaged mods: kdh1 of the logical files, with the runtime's dot/cook exclusions.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub content_hash: Option<String>,
    pub format: u32,
    pub kind: ModKind,
    pub id: String,
    pub version: String,
    pub hash: String,
    pub imported: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<ImportSource>,
    pub size: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub side: Option<Side>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub clients: Option<Clients>,
    /// Plugins: the DLL's file name. Packaged Kiln mods: <id>.kiln, inside the Library metadata folder.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file: Option<String>,
    /// Engine mods: the id the mod's own manifest gives, when `id` (a Kiln id made from it) is not that. The files
    /// stay as the author made them: the engine plugin reads the manifest's id and reports its rows under it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub manifest_id: Option<String>,
    /// EML mods a native DLL reads in the game's `mods` folder (a DLL of its package next to that folder, as Auto Loot
    /// Plus's dinput8.dll, or a DLL in the mod's own folder, as the XHL-Core plugins): the folder name under
    /// `<game>/mods/`. Activation places the mod there and kiln-eml runs that copy (engine_mods::place).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub game_folder: Option<String>,
    /// EML mods imported with a modified EML loader beside them in their package (a dbghelp.dll with code of its own,
    /// which Kiln does not run): what of the mod runs under Kiln and what does not (`engines::eml_partial_note`). The
    /// launcher shows it on the mod's row, and the game's profile hands it to kiln-eml (`emlPartial`) for kiln.log.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub loader_part: Option<String>,
    /// An add-on (crate::addons): files for another mod's folder in the game, with no mod of their own. Activation puts
    /// them into Kiln's copy of that mod; no engine plugin is handed the entry.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub addon_for: Option<crate::addons::AddonFor>,
}

const EMF_MANIFEST: &str = "mod.json";
const MODPACK_MANIFEST: &str = "kiln-modpack.json";

fn io(path: &Path, what: &str) -> impl FnOnce(std::io::Error) -> Error {
    crate::util::io_at(path, what)
}

/// What a bare DLL is, by its exports (`library::detect`).
fn detect_dll(path: &Path) -> Detected {
    detect_dll_with_game(path, None, false)
}

fn detect_dll_with_game(
    path: &Path,
    game: Option<(&Path, Option<&crate::install::InstallReceipt>)>,
    standalone: bool,
) -> Detected {
    let p = path.display().to_string();
    let stem_id = id_from_name(path.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default().as_str());
    let bytes = match crate::quick::read_in_memory(path) {
        Ok(b) => b,
        Err(e) => return Detected { kind: DetectKind::Unknown, path: p, id: None, version: None, name: None, reason: e.to_string(), items: vec![], asi_omit: vec![], engine: None, inventory: None },
    };
    if let Some(inv) = crate::mixed_inventory::inspect_dll_file(path, game)
        && inv.blocks_ready
        && (standalone
            || inv
                .issues
                .iter()
                .any(|i| i.kind == crate::mixed_inventory::InventoryIssueKind::UnresolvedProxyName))
    {
        let reason = inv
            .issues
            .first()
            .map(|i| i.explanation.clone())
            .unwrap_or_else(|| "unresolved or incomplete DLL component".into());
        return Detected {
            kind: DetectKind::Unknown,
            path: p,
            id: None,
            version: None,
            name: None,
            reason,
            items: vec![],
            asi_omit: vec![],
            engine: None,
            inventory: Some(inv),
        };
    }
    if !crate::pe::is_pe64_dll(&bytes) {
        return Detected { kind: DetectKind::Unknown, path: p, id: None, version: None, name: None, reason: "not a 64-bit Windows DLL".into(), items: vec![], asi_omit: vec![], engine: None, inventory: None };
    }
    let exports = crate::pe::parse(&bytes).map(|i| i.exports).unwrap_or_default();
    let has = |e: &str| exports.iter().any(|x| x == e);
    let d = |kind, reason: &str| Detected {
        kind,
        path: p.clone(),
        id: Some(stem_id.clone()),
        version: Some("0.0.0".into()),
        name: path.file_name().map(|n| n.to_string_lossy().into_owned()),
        reason: reason.into(),
        items: vec![], asi_omit: vec![],
        engine: None,
        inventory: None,
    };
    // A DLL under a proxy name says nothing about what mod it is (`winmm.dll`, `dinput8.dll`): two of them must not
    // become one library entry, so its id carries a few characters of its content.
    // XHL-Core is one mod whatever copy of it this is: its builds replace each other (package_dll_identity).
    let plain = |mut x: Detected| {
        if is_xhl_core(&bytes) {
            x.id = Some(XHL_CORE_ID.into());
        } else if crate::engines::is_proxy_name(&file_name(path)) {
            x.id = Some(format!("{stem_id}-{}", &crate::hash::sha256_hex(&bytes)[..6]));
        }
        x
    };
    if crate::pe::classify_bytes(&bytes).kind == crate::pe::ProxyKind::Kiln {
        return d(DetectKind::Unknown, &crate::engines::loader_reason(crate::engines::Engine::Kiln, &file_name(path)));
    }
    let dll_name = file_name(path);
    let dll_low = dll_name.to_ascii_lowercase();
    if dll_low == "kiln-core.dll" || crate::pe::core_version_bytes(&bytes).is_some() {
        return d(DetectKind::Unknown, &format!("{dll_name} is part of Kiln's runtime, not a mod: install or update Kiln on the Runtime page"));
    }
    if is_dotnet_runtime_dll_name(&dll_low) {
        return d(DetectKind::Unknown, &format!("{dll_name} is part of the .NET runtime, not a mod"));
    }
    if has(crate::pe::KILN_PLUGIN_EXPORT) {
        if is_kiln_builtin_runtime_plugin(&dll_low) || has(KILN_BUILD_STAMP_EXPORT) {
            return d(DetectKind::Unknown, &format!("{dll_name} is part of Kiln's built-in runtime, not a mod: install or update Kiln on the Runtime page"));
        }
        return d(DetectKind::Plugin, "a Kiln plugin (exports kiln_plugin_main)");
    }
    if has(crate::pe::EMF_MOD_EXPORT) {
        return d(DetectKind::Emf, "an EMF mod DLL (exports emf_mod_load); a mod.json is generated");
    }
    // a package for Enshrouded ModLoader (AndyPimms' loader): never a plain DLL (its EnshroudedModInitialize must run
    // at a world's start, and that loader refuses a world whose mod's DLL is already loaded). With its .dll.mod beside it,
    // a Library entry kiln-dllmod runs; without it there is nothing to run it by.
    if crate::dllmod::has_header(path) {
        let mut x = d(DetectKind::Dllmod, &crate::engines::mod_reason(crate::engines::Engine::Dllmod, &file_name(path)));
        x.engine = Some(crate::engines::Engine::Dllmod);
        match crate::dllmod::read(path) {
            Ok(m) => x.version = Some(m.version),
            Err(e) => {
                x.kind = DetectKind::Unknown;
                x.reason = format!("{}: a package for Enshrouded ModLoader that Kiln cannot run: {e}", file_name(path));
            }
        }
        return x;
    }
    if is_modloader_package(path, &exports) {
        return d(DetectKind::Unknown, &format!(
            "{}: a mod for Enshrouded ModLoader (AndyPimms' loader) without its manifest ({}.mod) beside it. Add the mod's \
             folder, or the DLL together with its .dll.mod",
            file_name(path), file_name(path)));
    }
    // another engine's mod DLL or loader: never imported as a plain DLL. A DLL that reads dinput8-chain.ini is not only
    // a chain loader: Auto Loot Plus's dinput8.dll is the mod itself (its looting, its F8 menu), XHL-Core's is the host
    // of the XHL mods. Kiln chain-loads it like any dinput8 mod; the DLLs it chains are the same files Kiln reads from
    // dinput8-chain.ini, so nothing loads twice.
    let mut chains = false;
    if let Some(e) = crate::engines::detect_dll(path, &bytes, &exports) {
        // Ultimate ASI Loader on its own (its download is a dinput8.dll): a native mod Kiln places next to the game as
        // xinput9_1_0.dll (game_files), one Library entry whatever the file is called
        if e.engine == Some(crate::engines::Engine::UltimateAsiLoader) {
            return Detected { kind: DetectKind::Asi, id: Some(crate::game_files::UAL_ID.into()), version: Some("0.0.0".into()),
                name: Some("Ultimate ASI Loader".into()), reason: crate::game_files::ASI_REASON.into(), ..e };
        }
        if !(e.kind == DetectKind::Proxy && e.engine == Some(crate::engines::Engine::ChainLoader)) {
            return Detected { id: Some(stem_id.clone()), version: Some("0.0.0".into()), ..e };
        }
        chains = true;
    }
    if chains {
        return plain(d(DetectKind::BareDll, "a DLL mod that also loads the DLLs named in dinput8-chain.ini (Auto Loot Plus, XHL-Core): \
            a native mod, phase dllmain (chain-loaded)"));
    }
    if has(crate::pe::DINPUT8_EXPORT) {
        let c = crate::pe::classify_bytes(&bytes);
        return match c.kind {
            crate::pe::ProxyKind::Kiln => Detected {
                kind: DetectKind::Unknown,
                reason: crate::engines::loader_reason(crate::engines::Engine::Kiln, &file_name(path)),
                ..d(DetectKind::Unknown, "")
            },
            crate::pe::ProxyKind::ShroudForge => Detected {
                kind: DetectKind::Unknown,
                reason: "ShroudForge's mod loader can't run next to Kiln: Kiln runs ShroudForge mods itself".into(),
                ..d(DetectKind::Unknown, "")
            },
            _ => plain(d(DetectKind::BareDll, "a DLL mod that loads as a DirectInput8 proxy: a native mod, phase dllmain (chain-loaded)")),
        };
    }
    if is_bundled_engine_runtime_dll_name(&dll_low) {
        return d(DetectKind::Unknown, &format!("{dll_name} is part of Kiln's bundled engine runtime, not a mod: install or update Kiln on the Runtime page"));
    }
    if is_managed_runtime_dll_name(&dll_low) && crate::pe::code_facts(&bytes).is_ok_and(|f| f.managed) {
        return d(DetectKind::Unknown, &format!("{dll_name} is a managed runtime assembly, not a native mod"));
    }
    plain(d(DetectKind::BareDll, "a plain DLL: added as a native mod, loaded early"))
}

/// Private build-stamp export compiled exclusively into Kiln's own `kiln_service` and `kiln_plugin` DLLs
/// (`native/cmake/kiln_build_stamp.cpp`, `crates/sfi/kiln-sfi`). Community native plugins never export it.
const KILN_BUILD_STAMP_EXPORT: &str = "kiln_build_stamp";

/// Kiln's own built-in native service and engine-adapter plugin DLLs (staged into `kiln/services/` and `kiln/plugins/`).
/// Never third-party mods; matched by exact lower-case filename so legitimate third-party `kiln_plugin_main` DLLs keep working.
const KILN_BUILTIN_RUNTIME_PLUGINS: &[&str] = &[
    // native/services/*
    "kiln-abilities.dll",
    "kiln-assets.dll",
    "kiln-audio.dll",
    "kiln-build.dll",
    "kiln-camera.dll",
    "kiln-characters.dll",
    "kiln-chat.dll",
    "kiln-combat.dll",
    "kiln-content.dll",
    "kiln-creature-control.dll",
    "kiln-creatures.dll",
    "kiln-decisions.dll",
    "kiln-engine.dll",
    "kiln-example.dll",
    "kiln-gameplay.dll",
    "kiln-items.dll",
    "kiln-labbot.dll",
    "kiln-markers.dll",
    "kiln-net.dll",
    "kiln-nightlight.dll",
    "kiln-npcai.dll",
    "kiln-npcspeech.dll",
    "kiln-pacing.dll",
    "kiln-playeranim.dll",
    "kiln-players.dll",
    "kiln-queries.dll",
    "kiln-questmark.dll",
    "kiln-quests.dll",
    "kiln-repl.dll",
    "kiln-routines.dll",
    "kiln-rules.dll",
    "kiln-saves.dll",
    "kiln-screen.dll",
    "kiln-settings.dll",
    "kiln-skills.dll",
    "kiln-spawn.dll",
    "kiln-steamguard.dll",
    "kiln-surfaces.dll",
    "kiln-time.dll",
    "kiln-tools.dll",
    "kiln-types.dll",
    "kiln-ui.dll",
    "kiln-vfx.dll",
    "kiln-visuals.dll",
    "kiln-world.dll",
    "kiln-worldtables.dll",
    // native/plugins/*
    "kiln-compat.dll",
    "kiln-dllmod.dll",
    "kiln-ember.dll",
    "kiln-emf.dll",
    "kiln-eml.dll",
    "kiln-enshwick.dll",
    "kiln-flame.dll",
    "kiln-greeneye.dll",
    "kiln-set.dll",
    "kiln-sfi.dll",
    "kiln-shroudforge.dll",
    "kiln-shroudlink.dll",
    "kiln-shroudtopia.dll",
];

/// CoreCLR / .NET host native runtime DLLs shipped in `kiln/dotnet/`. Never mods.
const DOTNET_RUNTIME_DLLS: &[&str] = &[
    "coreclr.dll",
    "clrjit.dll",
    "clrgc.dll",
    "clrgcexp.dll",
    "clretwrc.dll",
    "hostfxr.dll",
    "hostpolicy.dll",
    "mscordaccore.dll",
    "mscordbi.dll",
    "mscorrc.dll",
    "msquic.dll",
    "microsoft.diasymreader.native.amd64.dll",
    "system.io.compression.native.dll",
    "system.globalization.native.dll",
    "system.native.dll",
    "system.net.security.native.dll",
    "system.security.cryptography.native.openssl.dll",
    "system.private.corelib.dll",
];

/// Bundled third-party engine runtime/loader DLLs shipped inside `kiln/plugins/{shroudforge,enshwick}/`. Never mods.
const BUNDLED_ENGINE_RUNTIME_DLLS: &[&str] = &[
    "shroudforge-runtime.dll",
    "kfc-runtime.dll",
    "enshwick.dll",
];

/// Subdirectories owned by Kiln's runtime inside a `kiln/` folder (never scanned for user mods when recursing through
/// a mixed folder that contains user mods in `kiln/mods/` or `kiln/native/`).
const KILN_RUNTIME_ONLY_SUBDIRS: &[&str] = &[
    "dotnet",
    "host",
    "services",
    "sigdb",
    "regmap",
    "locales",
    "assets",
    "backups",
    "tools",
    "logs",
    "state",
    "data",
    "config",
    "control",
    "kept-mod-files",
    "chain",
    "doctor",
    "eml",
    "buildpacks",
];

/// Bundled runtime components that may appear under `kiln/mods/` in a Kiln server pack or unpacked runtime bundle.
pub(crate) const KILN_BUNDLED_MOD_DIRS: &[&str] = &["kiln-admin", "hello"];

/// Bundled engine helper subfolders inside `kiln/plugins/`.
const KILN_BUNDLED_PLUGIN_SUBDIRS: &[&str] = &["shroudforge", "emf-lua", "enshwick"];

fn is_kiln_builtin_runtime_plugin(low: &str) -> bool {
    KILN_BUILTIN_RUNTIME_PLUGINS.contains(&low)
}

fn is_kiln_builtin_plugin_file(path: &Path) -> bool {
    if path.is_symlink() {
        return false;
    }
    let low = file_name(path).to_ascii_lowercase();
    if !low.ends_with(".dll") {
        return false;
    }
    let Ok(bytes) = crate::quick::read_in_memory(path) else {
        return false;
    };
    let Ok(info) = crate::pe::parse(&bytes) else {
        return false;
    };
    if !info.exports.iter().any(|e| e == crate::pe::KILN_PLUGIN_EXPORT) {
        return false;
    }
    is_kiln_builtin_runtime_plugin(&low) || info.exports.iter().any(|e| e == KILN_BUILD_STAMP_EXPORT)
}

fn is_dotnet_runtime_dll_name(low: &str) -> bool {
    DOTNET_RUNTIME_DLLS.contains(&low)
        || (low.starts_with("mscordaccore_") && low.ends_with(".dll"))
}

fn is_bundled_engine_runtime_dll_name(low: &str) -> bool {
    BUNDLED_ENGINE_RUNTIME_DLLS.contains(&low)
}

/// Managed .NET BCL / Kiln host DLL names; checked only together with a PE CLR header (`code_facts.managed`).
fn is_managed_runtime_dll_name(low: &str) -> bool {
    low.ends_with(".dll")
        && (low.starts_with("system.")
            || low.starts_with("microsoft.")
            || low.starts_with("kiln.")
            || matches!(low, "mscorlib.dll" | "netstandard.dll" | "windowsbase.dll"))
}

fn is_kiln_runtime_only_subdir(name: &str) -> bool {
    KILN_RUNTIME_ONLY_SUBDIRS.contains(&name.to_ascii_lowercase().as_str())
}

fn has_file_ignoring_case(dir: &Path, name: &str) -> bool {
    crate::mixed_inventory::file_ignoring_case(dir, name).is_some()
}

fn is_dotnet_runtime_dir(dir: &Path) -> bool {
    if has_mod_manifest(dir) || has_mod_subfolder(dir) {
        return false;
    }
    if child_dir_ignoring_case(dir, "host").and_then(|h| child_dir_ignoring_case(&h, "fxr")).is_some()
        || child_dir_ignoring_case(dir, "shared").and_then(|s| child_dir_ignoring_case(&s, "Microsoft.NETCore.App")).is_some()
        || has_file_ignoring_case(dir, "coreclr.dll")
    {
        return true;
    }
    file_name(dir).eq_ignore_ascii_case("dotnet")
        && (has_file_ignoring_case(dir, "dotnet.exe")
            || has_file_ignoring_case(dir, "hostfxr.dll")
            || has_file_ignoring_case(dir, "clrjit.dll"))
}

fn is_kiln_host_dir(dir: &Path) -> bool {
    !has_mod_manifest(dir)
        && !has_mod_subfolder(dir)
        && (has_file_ignoring_case(dir, "Kiln.Host.dll")
            || has_file_ignoring_case(dir, "Kiln.Host.runtimeconfig.json")
            || (has_file_ignoring_case(dir, "Kiln.Api.dll") && has_file_ignoring_case(dir, "Kiln.Game.dll")))
}

fn has_kiln_builtin_plugin_dll(dir: &Path) -> bool {
    crate::engines::dlls_in(dir)
        .into_iter()
        .any(|p| is_kiln_builtin_plugin_file(&p))
}

fn is_kiln_services_dir(dir: &Path) -> bool {
    if has_mod_manifest(dir) {
        return false;
    }
    let dlls = crate::engines::dlls_in(dir);
    if dlls.is_empty() {
        return false;
    }
    let mut builtin_count = 0usize;
    for p in &dlls {
        let low = file_name(p).to_ascii_lowercase();
        if is_kiln_builtin_plugin_file(p) {
            builtin_count += 1;
        } else if low == "kiln-native-hello.dll" {
            continue;
        } else {
            // A third-party DLL sits beside built-in runtime DLLs: do not classify the whole folder as Runtime
            // so `children()` can still import the third-party DLL while rejecting the built-in ones.
            return false;
        }
    }
    let is_plugins_dir = file_name(dir).eq_ignore_ascii_case("plugins");
    let has_user_entry = std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        if p.is_symlink() {
            return false;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let low = name.to_ascii_lowercase();
        if low.starts_with('.') {
            return false;
        }
        if p.is_dir() {
            if is_plugins_dir && KILN_BUNDLED_PLUGIN_SUBDIRS.contains(&low.as_str()) {
                return false;
            }
            if has_mod_manifest(&p) {
                return true;
            }
            return !is_junk_folder(&name) && !is_helper_only_dir(&p);
        }
        crate::mod_package::is_package(&p) || low.ends_with(".asi")
    });
    if has_user_entry {
        return false;
    }
    builtin_count >= 3
        || ((file_name(dir).eq_ignore_ascii_case("services") || is_plugins_dir) && builtin_count >= 1)
}

fn is_kiln_runtime_subtree(dir: &Path) -> bool {
    dir.join(crate::bundle::MANIFEST).is_file()
        || is_kiln_runtime_dir(dir)
        || is_dotnet_runtime_dir(dir)
        || is_kiln_host_dir(dir)
        || is_kiln_services_dir(dir)
        || ((file_name(dir).eq_ignore_ascii_case("plugins")
            || file_name(dir).eq_ignore_ascii_case("services"))
            && has_kiln_builtin_plugin_dll(dir))
        || child_dir_ignoring_case(dir, "kiln").is_some_and(|k| is_kiln_runtime_dir(&k))
}

fn has_kiln_runtime_subfolder(dir: &Path) -> bool {
    std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        p.is_dir()
            && !p.is_symlink()
            && !e.file_name().to_string_lossy().starts_with('.')
            && is_kiln_runtime_subtree(&p)
    })
}

/// True when `dir` looks like a Kiln `kiln/` runtime directory even without `kiln-runtime.json`
/// (e.g. from a Kiln server pack zip or an unpacked game/server `kiln/` tree).
fn is_kiln_runtime_dir(dir: &Path) -> bool {
    if has_mod_manifest(dir) {
        return false;
    }
    if has_file_ignoring_case(dir, "kiln-core.dll")
        || child_dir_ignoring_case(dir, "host").is_some_and(|h| is_kiln_host_dir(&h))
        || child_dir_ignoring_case(dir, "dotnet").is_some_and(|d| is_dotnet_runtime_dir(&d))
        || child_dir_ignoring_case(dir, "services").is_some_and(|s| is_kiln_services_dir(&s))
    {
        return true;
    }
    let has_kiln_json = has_file_ignoring_case(dir, "kiln.json");
    let has_receipt = has_file_ignoring_case(dir, ".install.json");
    if has_kiln_json
        && (child_dir_ignoring_case(dir, "plugins").is_some_and(|p| has_kiln_builtin_plugin_dll(&p))
            || child_dir_ignoring_case(dir, "sigdb").is_some()
            || child_dir_ignoring_case(dir, "regmap").is_some()
            || has_receipt)
    {
        return true;
    }
    has_receipt
        && (child_dir_ignoring_case(dir, "plugins").is_some()
            || child_dir_ignoring_case(dir, "services").is_some()
            || child_dir_ignoring_case(dir, "host").is_some()
            || child_dir_ignoring_case(dir, "dotnet").is_some()
            || child_dir_ignoring_case(dir, "sigdb").is_some())
}

fn plugins_dir_has_third_party_dll(plugins_dir: &Path) -> bool {
    std::fs::read_dir(plugins_dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        if p.is_symlink() {
            return false;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let low = name.to_ascii_lowercase();
        if low.starts_with('.') || is_os_metadata_file(&low) || (p.is_file() && is_docs_file(&name)) {
            return false;
        }
        if p.is_dir() {
            if KILN_BUNDLED_PLUGIN_SUBDIRS.contains(&low.as_str()) {
                return false;
            }
            return has_mod_manifest(&p) || (!is_junk_folder(&name) && !is_helper_only_dir(&p));
        }
        crate::mod_package::is_package(&p)
            || low.ends_with(".asi")
            || (low.ends_with(".dll") && !is_kiln_builtin_plugin_file(&p) && low != "kiln-native-hello.dll")
    })
}

fn kiln_mods_dir_has_user_mods(mods_dir: &Path) -> bool {
    std::fs::read_dir(mods_dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        if p.is_symlink() {
            return false;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let low = name.to_ascii_lowercase();
        if low.starts_with('.') || is_os_metadata_file(&low) || (p.is_file() && is_docs_file(&name)) {
            return false;
        }
        if p.is_dir()
            && (KILN_BUNDLED_MOD_DIRS.contains(&low.as_str())
                || is_junk_folder(&name)
                || is_helper_only_dir(&p))
        {
            return false;
        }
        true
    })
}

fn kiln_native_dir_has_user_mods(native_dir: &Path) -> bool {
    std::fs::read_dir(native_dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        if p.is_symlink() {
            return false;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let low = name.to_ascii_lowercase();
        if low.starts_with('.') || is_os_metadata_file(&low) || (p.is_file() && is_docs_file(&name)) {
            return false;
        }
        if p.is_dir() && (is_junk_folder(&name) || is_helper_only_dir(&p)) {
            return false;
        }
        true
    })
}

/// True when a `kiln/` runtime directory also carries non-bundled user mods (in `mods/`, `native/`, third-party
/// `plugins/`, or an extra non-runtime subfolder), so callers recurse into user mods while skipping runtime subtrees.
fn kiln_dir_has_user_mods(kiln_dir: &Path) -> bool {
    if child_dir_ignoring_case(kiln_dir, "mods").is_some_and(|m| kiln_mods_dir_has_user_mods(&m)) {
        return true;
    }
    if child_dir_ignoring_case(kiln_dir, "native").is_some_and(|n| kiln_native_dir_has_user_mods(&n)) {
        return true;
    }
    if child_dir_ignoring_case(kiln_dir, "plugins").is_some_and(|p| plugins_dir_has_third_party_dll(&p)) {
        return true;
    }
    std::fs::read_dir(kiln_dir).into_iter().flatten().flatten().any(|e| {
        let p = e.path();
        if p.is_symlink() {
            return false;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let low = name.to_ascii_lowercase();
        if low.starts_with('.') {
            return false;
        }
        if p.is_dir() {
            return !matches!(low.as_str(), "mods" | "native" | "plugins")
                && !is_kiln_runtime_only_subdir(&low)
                && !is_junk_folder(&name)
                && !is_helper_only_dir(&p);
        }
        if crate::mod_package::is_package(&p) || low.ends_with(".asi") {
            return true;
        }
        low.ends_with(".dll")
            && low != "kiln-core.dll"
            && !is_dotnet_runtime_dll_name(&low)
            && !is_bundled_engine_runtime_dll_name(&low)
            && !is_kiln_builtin_plugin_file(&p)
    })
}

/// Detects a Kiln server pack, unpacked `kiln/` runtime tree, or Kiln `.NET`/`host`/`services` subtree even without
/// `kiln-runtime.json`. Returns `None` when a parent folder holds real mods alongside `kiln/` so those mods still import.
fn detect_kiln_runtime_folder(dir: &Path) -> Option<String> {
    if let Some(kiln_dir) = child_dir_ignoring_case(dir, "kiln")
        && is_kiln_runtime_dir(&kiln_dir)
        && !kiln_dir_has_user_mods(&kiln_dir)
    {
        let only_runtime_siblings = std::fs::read_dir(dir).into_iter().flatten().flatten().all(|e| {
            let p = e.path();
            if p == kiln_dir {
                return true;
            }
            let name = e.file_name().to_string_lossy().into_owned();
            if name.starts_with('.') || is_os_metadata_file(&name) {
                return true;
            }
            if p.is_symlink() {
                return false;
            }
            if p.is_dir() {
                return is_junk_folder(&name);
            }
            if is_docs_file(&name) {
                return true;
            }
            name.eq_ignore_ascii_case("dinput8.dll")
                && crate::quick::read_in_memory(&p).ok().is_some_and(|b| crate::pe::classify_bytes(&b).kind == crate::pe::ProxyKind::Kiln)
        });
        if only_runtime_siblings {
            return Some(if has_file_ignoring_case(dir, "KILN-SERVER-README.txt") {
                "a Kiln server pack (Kiln runtime)".into()
            } else {
                "an unpacked Kiln runtime (kiln/)".into()
            });
        }
    }
    if is_kiln_runtime_dir(dir) && !kiln_dir_has_user_mods(dir) {
        return Some("an unpacked Kiln runtime (kiln/)".into());
    }
    if is_dotnet_runtime_dir(dir) {
        return Some("a .NET runtime folder (part of Kiln's runtime, not a mod)".into());
    }
    if is_kiln_host_dir(dir) {
        return Some("Kiln's managed host folder (part of Kiln's runtime, not a mod)".into());
    }
    if is_kiln_services_dir(dir) {
        return Some(if file_name(dir).eq_ignore_ascii_case("plugins") {
            "Kiln's built-in plugins folder (part of Kiln's runtime, not a mod)".into()
        } else {
            "Kiln's built-in services folder (part of Kiln's runtime, not a mod)".into()
        });
    }
    None
}

/// Library entries that are Kiln runtime or .NET runtime DLLs mistakenly imported as Native/Plugin mods (KR-ZY7P).
/// Conservative by design: matches only `Plugin` entries whose file is a built-in Kiln runtime plugin/service DLL, and
/// `Native` entries whose Kiln-generated `native.json` wraps a single `kiln-core.dll`, `.NET` CoreCLR runtime DLL, or
/// managed `System.*`/`Microsoft.*`/`Kiln.*` runtime assembly. Never flags authored `native.json` mods or third-party plugins.
pub fn runtime_dll_entries(dirs: &DataDirs) -> Vec<(LibraryRef, String)> {
    let mut out = Vec::new();
    for (folder, rec) in records(dirs, ModKind::Plugin) {
        if taken_over_leftover(&folder, &rec) {
            continue;
        }
        let Some(file) = rec.file.as_deref() else { continue };
        if file.contains('/') || file.contains('\\') {
            continue;
        }
        let low = file.to_ascii_lowercase();
        let matched = is_kiln_builtin_runtime_plugin(&low)
            || (low.starts_with("kiln-") && is_kiln_builtin_plugin_file(&folder.join(file)));
        if matched {
            out.push((
                LibraryRef { kind: rec.kind, id: rec.id, version: rec.version, hash: rec.hash },
                file.to_string(),
            ));
        }
    }
    for (folder, rec) in records(dirs, ModKind::Native) {
        if taken_over_leftover(&folder, &rec) {
            continue;
        }
        let Ok(text) = crate::manifest::read_text(&folder.join(crate::manifest::NATIVE_MANIFEST)) else { continue };
        let Ok(val) = crate::jsonc::parse(&text) else { continue };
        let Some(desc) = val.get("description").and_then(|v| v.as_str()) else { continue };
        if !desc.starts_with("Generated by Kiln from ") {
            continue;
        }
        let Some(dlls) = val.get("dlls").and_then(|v| v.as_array()) else { continue };
        let [only] = dlls.as_slice() else { continue };
        let Some(dll) = only.as_str() else { continue };
        if dll.contains('/') || dll.contains('\\') {
            continue;
        }
        let low = dll.to_ascii_lowercase();
        let dll_path = folder.join(dll);
        let matched = low == "kiln-core.dll"
            || is_dotnet_runtime_dll_name(&low)
            || is_bundled_engine_runtime_dll_name(&low)
            || (is_managed_runtime_dll_name(&low)
                && !dll_path.is_symlink()
                && crate::quick::read_in_memory(&dll_path)
                    .ok()
                    .is_some_and(|b| crate::pe::code_facts(&b).is_ok_and(|f| f.managed)));
        if matched {
            out.push((
                LibraryRef { kind: rec.kind, id: rec.id, version: rec.version, hash: rec.hash },
                dll.to_string(),
            ));
        }
    }
    out.sort_by(|a, b| {
        a.1.to_ascii_lowercase()
            .cmp(&b.1.to_ascii_lowercase())
            .then_with(|| a.0.id.cmp(&b.0.id))
            .then_with(|| a.0.version.cmp(&b.0.version))
            .then_with(|| a.0.hash.cmp(&b.0.hash))
    });
    out
}

fn file_name(path: &Path) -> String {
    path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

/// The last `n` components of `path` joined with '/'.
fn tail_of(path: &Path, n: usize) -> String {
    let mut parts: Vec<String> = path.components().rev().take(n).map(|c| c.as_os_str().to_string_lossy().into_owned()).collect();
    parts.reverse();
    parts.join("/")
}

/// A mod DLL of Enshrouded ModLoader (github.com/aebischer/Enshrouded-ModLoader, SDK ABI 1) by its exports alone: a
/// `kind=mod` DLL exports `EnshroudedModInitialize` (and `EnshroudedModConfigure` when it has settings). With its
/// `<file>.dll.mod` manifest beside it (`crate::dllmod::has_header`) it is a Library entry kiln-dllmod runs at a world's
/// start; never a plain DLL, whose Initialize would never run (and that loader refuses to start a world with a mod whose
/// DLL is already in the process, `err.dll_external`).
const MODLOADER_EXPORTS: [&str; 2] = [crate::dllmod::INITIALIZE, crate::dllmod::CONFIGURE];

fn is_modloader_package(path: &Path, exports: &[String]) -> bool {
    MODLOADER_EXPORTS.iter().any(|e| exports.iter().any(|x| x == e)) || crate::dllmod::has_header(path)
}

/// A mod id from a file or folder name: lower case, other characters as '-', at most 64.
pub fn id_from_name(name: &str) -> String {
    let mut s: String = name.to_lowercase().chars().map(|c| if c.is_ascii_alphanumeric() || "._-".contains(c) { c } else { '-' }).collect();
    while s.contains("--") {
        s = s.replace("--", "-");
    }
    let s = s.trim_matches(|c| c == '-' || c == '.' || c == '_').to_string();
    let s: String = s.chars().take(64).collect();
    if s.is_empty() { "mod".into() } else { s }
}

/// A browser's or an unpacker's copy suffix gone: `Name (1)`, `Name(2)` -> `Name`.
pub(crate) fn strip_copy_suffix(name: &str) -> &str {
    let t = name.trim_end();
    if let Some(open) = t.strip_suffix(')').and_then(|s| s.rfind('('))
        && t[open + 1..t.len() - 1].bytes().all(|b| b.is_ascii_digit()) && t.len() - open > 2 && open > 0
    {
        return t[..open].trim_end();
    }
    t
}

/// What a package is called without its version and download decorations: the words before the trailing run of
/// words that are numbers or versions (`AutoLootPlus 1.1.8 170 1.1.8 2026-10-23T21-27Z 2FzbANfp1` -> `AutoLootPlus`,
/// Nexus' `Auto-Loot-Plus-170-1-1-8-1731234567-AbC123` -> `Auto-Loot-Plus`), after a copy suffix. A number followed by a word
/// is part of the name (`Enshrouded 60 FPS`, `Enshrouded 2x Stamina 1.0` -> `Enshrouded 2x Stamina`); a name that is
/// all numbers stays as it is.
pub(crate) fn package_stem(name: &str) -> &str {
    let mut name = strip_copy_suffix(name);
    // A random download token need not begin with a digit. Recognize it only directly after a Unix upload timestamp,
    // not after an ordinary number in a title such as "Enshrouded 60 FPS".
    if let Some((before, token)) = name.rsplit_once([' ', '-', '_']) {
        let stamp = before.rsplit([' ', '-', '_']).next().unwrap_or_default();
        if stamp.len() == 10 && stamp.bytes().all(|b| b.is_ascii_digit())
            && token.len() >= 4 && token.bytes().all(|b| b.is_ascii_alphanumeric())
        {
            name = before;
        }
    }
    let numeric = |w: &str| {
        let digit = |s: &str| s.bytes().next().is_some_and(|b| b.is_ascii_digit());
        digit(w) || (w.starts_with(['v', 'V']) && digit(&w[1..]))
    };
    let mut cut = None;
    let mut start = 0;
    for (i, c) in name.char_indices().chain(std::iter::once((name.len(), ' '))) {
        if matches!(c, ' ' | '-' | '_') {
            if i > start {
                if numeric(&name[start..i]) { cut.get_or_insert(start); } else { cut = None; }
            }
            start = i + c.len_utf8();
        }
    }
    match cut.map(|i| name[..i].trim_end_matches([' ', '-', '_', '.'])) {
        Some(stem) if !stem.is_empty() => stem,
        _ => name,
    }
}

/// A mod id for a name, kept apart from every other name: `id_from_name` keeps only ASCII letters and digits, so a
/// name with other letters (`自动拾取`, `Ümlaut`) or none gets a few characters of the name's hash, and `fallback` (a
/// DLL's file stem) when nothing of it is left.
fn distinct_id(name: &str, fallback: &str) -> String {
    let lossy = name.chars().any(|c| !c.is_ascii() && c.is_alphanumeric()) || !name.chars().any(|c| c.is_ascii_alphanumeric());
    if !lossy {
        return id_from_name(name);
    }
    let base = if name.chars().any(|c| c.is_ascii_alphanumeric()) { id_from_name(name) } else { id_from_name(fallback) };
    let base: String = base.chars().take(55).collect();
    format!("{}-{}", base.trim_end_matches(['-', '.', '_']), &crate::hash::sha256_hex(name.as_bytes())[..8])
}

/// The file version in a DLL's VS_VERSION_INFO resource (`a.b.c`; the fourth number is left out), when it has one.
pub(crate) fn dll_file_version(bytes: &[u8]) -> Option<String> {
    let key: Vec<u8> = "VS_VERSION_INFO\0".encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let at = bytes.windows(key.len()).position(|w| w == key.as_slice())? + key.len();
    let sig = (0..4).map(|pad| at + pad).find(|&i| bytes.get(i..i + 4) == Some(&0xFEEF_04BDu32.to_le_bytes()[..]))?;
    let word = |i: usize| bytes.get(i..i + 4).map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]));
    let (ms, ls) = (word(sig + 8)?, word(sig + 12)?);
    (ms != 0 || ls != 0).then(|| format!("{}.{}.{}", ms >> 16, ms & 0xFFFF, ls >> 16))
}

/// A text of a DLL's version resource ("CompanyName", "FileDescription"), when it has one: printable ASCII only and at most
/// 80 characters, since it is somebody's file and goes into a line.
pub(crate) fn dll_version_text(bytes: &[u8], key: &str) -> Option<String> {
    let wide = |s: &str| -> Vec<u8> { s.encode_utf16().flat_map(|u| u.to_le_bytes()).collect() };
    let info = wide("VS_VERSION_INFO\0");
    // the resource itself: the key can be a text of the program's own too. An entry's texts start on 4 bytes from there,
    // 6 bytes (its three numbers) before the first key.
    let from = bytes.windows(info.len()).position(|w| w == info.as_slice())?.checked_sub(6)?;
    let resource = &bytes[from..bytes.len().min(from + 64 * 1024)];
    let key = wide(&format!("{key}\0"));
    let at = resource.windows(key.len()).position(|w| w == key.as_slice())? + key.len();
    let text: String = resource.get(at.next_multiple_of(4)..)?.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]]))
        .take_while(|u| *u != 0).take(80).map(|u| if (0x20..0x7F).contains(&u) { u as u8 as char } else { '?' }).collect();
    let text = text.trim();
    (!text.is_empty()).then(|| text.to_string())
}

/// XHL-Core's DLL, by the markers engine_mods::xhl_host recognises it with on the game's load paths.
pub(crate) fn is_xhl_core(bytes: &[u8]) -> bool {
    crate::pe::is_pe64_dll(bytes) && crate::pe::parse(bytes).is_ok_and(|p| p.exports.iter().any(|s| s == crate::pe::DINPUT8_EXPORT))
        && ["XHL-Native-Plugin-Host.log", "native-plugin.ini"].iter().all(|s| crate::pe::contains_text(bytes, s))
}

pub(crate) const XHL_CORE_ID: &str = "xhl-core";

/// The id and name of a package's own DLL under a proxy name (Auto Loot Plus's dinput8.dll, an XHL-Core bundled with an
/// XHL mod): what stays the same across versions and downloads, so that a new version or a second copy replaces the
/// one in the profile (quick::merge goes by id) instead of being chain-loaded next to it. XHL-Core is "xhl-core"; a DLL
/// that reads its package's `mods/<folder>` (Auto Loot Plus and Auto Loot Plus Lite: `mods/auto-loot-plus`, a folder
/// name the DLL itself names) takes that folder's name; any other the package's name without its version.
/// `package`: the folder holding the DLL; `package_name`: what the package is called (an archive's file name).
fn package_dll_identity(dll: &Path, package: &Path, package_name: &str) -> (String, String) {
    if crate::quick::read_in_memory(dll).is_ok_and(|b| is_xhl_core(&b)) {
        return (XHL_CORE_ID.into(), "XHL-Core".into());
    }
    let mut folders: Vec<PathBuf> = std::fs::read_dir(package).into_iter().flatten().flatten().map(|e| e.path())
        .filter(|p| file_name(p).eq_ignore_ascii_case("mods") && p.is_dir() && !p.is_symlink())
        .flat_map(|p| std::fs::read_dir(p).into_iter().flatten().flatten().map(|e| e.path()))
        .filter(|p| p.is_dir() && !p.is_symlink() && crate::engine_mods::is_game_folder_name(&file_name(p)))
        .collect();
    folders.sort();
    let dll_stem = dll.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    if folders.is_empty() {
        return (distinct_id(package_stem(package_name), &dll_stem), package_name.to_string());
    }
    let names: Vec<String> = folders.iter().map(|p| file_name(p)).collect();
    // named after the package (without its version), so two packages that carry the same mods/<folder> show apart
    // and quick::merge can say which one replaced which; the same for every download of one version
    (distinct_id(&names.join("-"), &dll_stem), format!("{} ({})", package_stem(package_name), file_name(dll)))
}

/// An EMF DLL mod's mod.json (`emf` a whole number, an `id`) and the DLL it names (`dll`, else `<id>.dll`), whether or
/// not that DLL is in `dir`.
fn emf_manifest_parts(dir: &Path) -> Option<(serde_json::Value, String)> {
    let text = crate::manifest::read_text(&dir.join(EMF_MANIFEST)).ok()?;
    let v = crate::jsonc::parse(&text).ok()?;
    let emf = v.get("emf")?;
    if !emf.is_i64() && !emf.is_u64() {
        return None;
    }
    let id = v.get("id")?.as_str()?.to_string();
    let dll = v.get("dll").and_then(|d| d.as_str()).map(str::to_string).unwrap_or_else(|| format!("{id}.dll"));
    Some((v, dll))
}

fn emf_manifest(dir: &Path) -> Option<(serde_json::Value, String)> {
    let (v, dll) = emf_manifest_parts(dir)?;
    dir.join(&dll).is_file().then_some((v, dll))
}

/// A folder of `dir` named `name`, ASCII case ignored, as it is spelled there (an exact spelling wins; a link is none):
/// the path another look at the same folder takes, also where the file system itself ignores case.
fn child_dir_ignoring_case(dir: &Path, name: &str) -> Option<PathBuf> {
    let mut found: Vec<PathBuf> = std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path())
        .filter(|p| p.is_dir() && !p.is_symlink() && file_name(p).eq_ignore_ascii_case(name)).collect();
    found.sort_by_key(|p| (file_name(p) != name, p.clone()));
    found.into_iter().next()
}

/// A DLL mod of EMF's download is in it twice: `mods/<id>/` holds its mod.json (beside its sources, no DLL) and
/// `game/emf/mods/<id>/` holds the built DLL, which is what EMF's installer copies. The two folders sit under one root
/// of the download (`EMF-<version>/`, any depth, any case of the names) and are the folder's manifest and its DLL.
struct EmfSplit {
    /// `<root>/mods/<name>`: the mod.json, no DLL.
    manifest_dir: PathBuf,
    /// `<root>/game/emf/mods/<name>`: the DLL.
    game_dir: PathBuf,
    /// The manifest, parsed.
    manifest: serde_json::Value,
}

/// `<root>/mods/<name>` (`manifest_dir`, below the dropped root: `depth` >= 2) when the DLL its mod.json names is in
/// `<root>/game/emf/mods/<name>` of the same download, the folder named as it is or as the manifest's id is.
fn emf_split_for_manifest(manifest_dir: &Path, depth: usize) -> Option<EmfSplit> {
    let mods = manifest_dir.parent()?;
    if depth < 2 || !file_name(mods).eq_ignore_ascii_case("mods") {
        return None;
    }
    let (manifest, dll) = emf_manifest_parts(manifest_dir)?;
    let rel = dll.replace('\\', "/");
    if crate::bundle::safe_rel_path(&rel).is_err() || rel_ignoring_case(manifest_dir, &rel).is_some() {
        return None; // the manifest's folder holds its own DLL: that is a mod on its own
    }
    let game_mods = ["game", "emf", "mods"].iter().try_fold(mods.parent()?.to_path_buf(), |at, n| child_dir_ignoring_case(&at, n))?;
    let id = manifest.get("id").and_then(|i| i.as_str()).unwrap_or_default().to_string();
    [file_name(manifest_dir), id].iter().filter(|n| !n.is_empty())
        .filter_map(|n| child_dir_ignoring_case(&game_mods, n))
        .find(|g| rel_ignoring_case(g, &rel).is_some())
        .map(|game_dir| EmfSplit { manifest_dir: manifest_dir.to_path_buf(), game_dir, manifest })
}

/// `<root>/game/emf/mods/<name>` (`game_dir`, `depth` >= 4: the root is in the dropped folder) with a DLL and no mod.json
/// of EMF's of its own, when `<root>/mods/` has the folder with the mod.json that names that DLL.
fn emf_split_for_game_dir(game_dir: &Path, depth: usize) -> Option<EmfSplit> {
    let mut up = game_dir.ancestors().skip(1);
    let (mods, emf, game) = (up.next()?, up.next()?, up.next()?);
    let root = up.next()?;
    if depth < 4 || !file_name(mods).eq_ignore_ascii_case("mods") || !file_name(emf).eq_ignore_ascii_case("emf")
        || !file_name(game).eq_ignore_ascii_case("game") {
        return None;
    }
    let sources = child_dir_ignoring_case(root, "mods")?;
    let mut folders: Vec<PathBuf> = std::fs::read_dir(&sources).ok()?.flatten().map(|e| e.path())
        .filter(|p| p.is_dir() && !p.is_symlink() && !file_name(p).starts_with('.')).collect();
    folders.sort();
    folders.into_iter().filter_map(|m| emf_split_for_manifest(&m, 2).filter(|s| s.game_dir == game_dir)).next()
}

/// The id an EMF DLL mod's mod.json gives (its DLL beside it), as [`detect`] reads it. found.rs looks for EMF's `lua`
/// mod with it.
pub(crate) fn emf_dll_mod_id(dir: &Path) -> Option<String> {
    emf_manifest(dir).and_then(|(v, _)| v.get("id").and_then(|x| x.as_str()).map(str::to_string))
}

/// An EMF Lua mod, which EMF's `lua` mod runs (EMF's core takes a `main` as a script for a script host, and its `lua`
/// mod hosts the `.lua` ones): mod.json gives an `id`, a `version` and a `main` naming a `.lua` file in the folder, and
/// no `dll` (EMF refuses both); an `emf` it gives is a whole number. The manifest and the main file as mod.json names
/// it. EMF's own release zip has nine (beastmaster, bounty, champion, grave, handover, kill_counter, life_skills,
/// minimap, necromancer) in `game/emf/mods/`.
pub(crate) fn emf_lua_manifest(dir: &Path) -> Option<(serde_json::Value, String)> {
    // another engine's folder stays that engine's, as before (SET's init.lua, Flame, Enshwick, ShroudForge, XHL-Core)
    if MOD_MANIFESTS.iter().any(|m| *m != EMF_MANIFEST && dir.join(m).is_file()) || crate::engine_mods::has_xhl_plugin_ini(dir) {
        return None;
    }
    let text = crate::manifest::read_text(&dir.join(EMF_MANIFEST)).ok()?;
    let v = crate::jsonc::parse(text.trim_start_matches('\u{feff}')).ok()?;
    if !v.is_object() || v.get("dll").is_some() {
        return None;
    }
    let s = |k: &str| v.get(k).and_then(|x| x.as_str());
    if !s("id").is_some_and(emf_id) || !s("version").is_some_and(emf_version) || v.get("emf").is_some_and(|e| !e.is_i64() && !e.is_u64()) {
        return None;
    }
    let main = v.get("main")?.as_str()?.to_string();
    let rel = main.replace('\\', "/");
    if !rel.to_ascii_lowercase().ends_with(".lua") || crate::bundle::safe_rel_path(&rel).is_err() {
        return None;
    }
    // Windows (and EMF) find the file whatever the case of its name
    rel_ignoring_case(dir, &rel).is_some().then_some((v, main))
}

/// An id EMF takes (EMF src/core/manifest.cpp `valid_mod_id`, kiln-emf the same): 1 to 48 of a-z 0-9 _ . -, and not
/// `emf`, EMF's own.
fn emf_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 48 && id != "emf" && id.bytes().all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || matches!(c, b'_' | b'.' | b'-'))
}

/// A version EMF takes (EMF `parse_version`, kiln-emf the same): "1", "1.2" or "1.2.3", numbers only.
fn emf_version(v: &str) -> bool {
    let parts: Vec<&str> = v.split('.').collect();
    parts.len() <= 3 && parts.iter().all(|p| !p.is_empty() && p.len() <= 7 && p.bytes().all(|c| c.is_ascii_digit())
        && p.parse::<u32>().is_ok_and(|n| n <= 1_000_000))
}

/// Is `dir` an EMF Lua mod ([`emf_lua_manifest`])? Its Library entry is placed in `<game>/emf/mods/<id>/`, where EMF's
/// `lua` mod reads its files (engine_mods::place).
pub fn is_emf_lua(dir: &Path) -> bool {
    emf_lua_manifest(dir).is_some()
}

/// Why a folder whose mod.json is EMF's (it gives `emf` or `main`; a `dll` alone is Greeneye's too) is no EMF mod Kiln
/// can add, in plain words. None for any other mod.json. `depth`: below the dropped folder (0 = it).
fn emf_problem(dir: &Path, depth: usize) -> Option<String> {
    let text = crate::manifest::read_text(&dir.join(EMF_MANIFEST)).ok()?;
    let v = crate::jsonc::parse(text.trim_start_matches('\u{feff}')).ok()?;
    if v.get("emf").is_none() && v.get("main").is_none() {
        return None;
    }
    let raw = |k: &str| v.get(k).and_then(|x| x.as_str());
    let s = |k: &str| raw(k).map(str::trim).filter(|x| !x.is_empty());
    let main = s("main");
    Some(if v.get("dll").is_some() && v.get("main").is_some() {
        "an EMF mod whose mod.json names both a DLL and a main file, which EMF refuses".into()
    } else if s("id").is_none() || s("version").is_none() {
        "an EMF mod whose mod.json has no id or no version, which EMF needs".into()
    } else if let Some(id) = raw("id").filter(|id| !emf_id(id)) {
        format!("an EMF mod whose id ({id}) EMF does not take: it needs 1 to 48 of a-z 0-9 _ . -")
    } else if let Some(version) = raw("version").filter(|v| !emf_version(v)) {
        format!("an EMF mod whose version ({version}) EMF does not take: it needs numbers like 1.2.3")
    } else if v.get("emf").is_some_and(|e| !e.is_i64() && !e.is_u64()) {
        "an EMF mod whose mod.json gives \"emf\" as something other than a whole number, which EMF refuses".into()
    } else if let Some(main) = main.filter(|m| !m.to_ascii_lowercase().ends_with(".lua")) {
        format!("an EMF script mod whose main file ({main}) is not Lua: Kiln knows only EMF's Lua mods, so it cannot tell whether a host runs it")
    } else if let Some(main) = main {
        format!("an EMF Lua mod without its main file ({main})")
    } else {
        let id = s("id").unwrap_or_default();
        let dll = s("dll").map(str::to_string).unwrap_or_else(|| format!("{id}.dll"));
        // EMF's download keeps the manifest in mods\<id>\ and the DLL in game\emf\mods\<id>\
        match emf_split_for_manifest(dir, depth) {
            Some(split) => format!("{EMF_NO_DLL_WORDS} ({dll}): its DLL is in game\\emf\\mods\\{}\\ of the same download, and {EMF_PAIRED_WORDS}",
                file_name(&split.game_dir)),
            None => format!("{EMF_NO_DLL_WORDS} ({dll}): the source files of an EMF mod, or a copy missing its DLL. The DLL is usually in \
                EMF's game\\emf\\mods\\{id}\\ folder in the same download: add the whole download, or that folder, instead"),
        }
    })
}

/// What an EMF mod.json without its DLL is called ([`emf_problem`]).
const EMF_NO_DLL_WORDS: &str = "an EMF mod without its DLL";
/// Said of a manifest folder whose DLL is in the same download, where Kiln adds the mod ([`emf_split_for_game_dir`]).
const EMF_PAIRED_WORDS: &str = "that folder is added as this mod";

/// Why a Kiln or native manifest can't be used, for the player: an id that is not a Kiln id gets its own sentence.
fn manifest_problem(file: &str, message: &str) -> String {
    let id = message.split_once("id '").and_then(|(_, rest)| rest.split_once("' must match")).map(|(id, _)| id);
    match id {
        Some(id) => format!("{file} gives the id {id:?}, which is not a Kiln mod id (lower case letters, digits, . _ -, at most 64): the author has to change it"),
        None => format!("{file} can't be used: {message}"),
    }
}

/// Folders that are never a mod and say nothing worth reporting beside the mods of a package.
fn is_junk_folder(name: &str) -> bool {
    matches!(name.to_ascii_lowercase().as_str(), "__macosx" | "fomod" | "docs" | "doc" | "documentation" | "screenshots"
        | "licenses" | "licences" | "images")
}

/// Files that identify a mod, executable code, script, archive, or game data: never documentation or helper files.
pub(crate) fn is_mod_or_code_name(low: &str) -> bool {
    let ext = low.rsplit_once('.').filter(|(stem, _)| !stem.is_empty()).map(|(_, e)| e).unwrap_or("");
    MOD_MANIFESTS.contains(&low)
        || matches!(
            low,
            "shroudtopia.json"
                | "kiln-modpack.json"
                | "kiln-runtime.json"
                | crate::engine_mods::MARKER
                | crate::paths::game::SOURCE_MARKER
                | crate::paths::game::DISABLED_MARKER
                | ".kiln-managed"
        )
        || low.ends_with(".dll.mod")
        || matches!(
            ext,
            "dll" | "exe" | "asi" | "so" | "dylib" | "lua" | "luac" | "luau" | "kiln" | "kilnpack"
                | "zip" | "7z" | "rar" | "pak" | "kfc" | "kfc_resources" | "ct" | "cetrainer" | "ksd"
        )
}

/// OS/repository metadata files that carry neither mod data nor documentation on their own.
pub(crate) fn is_os_metadata_file(name: &str) -> bool {
    matches!(
        name.to_ascii_lowercase().as_str(),
        ".ds_store" | "thumbs.db" | "desktop.ini" | ".gitkeep" | ".gitignore"
    )
}

/// A file that documents or installs a package (readmes, licences, example configs, scripts, a mod manager's
/// instructions): not data the mod reads.
pub(crate) fn is_docs_file(name: &str) -> bool {
    let low = name.to_ascii_lowercase();
    if low.is_empty() || low.starts_with('.') || low.ends_with('.') || is_mod_or_code_name(&low) {
        return false;
    }
    let ext = low.rsplit_once('.').filter(|(stem, _)| !stem.is_empty()).map(|(_, e)| e).unwrap_or("");
    if matches!(
        ext,
        "txt" | "md" | "markdown" | "rst" | "rtf" | "pdf" | "nfo" | "url" | "lnk" | "html" | "htm"
            | "example" | "sample"
            | "bat" | "cmd" | "ps1" | "sh"
    ) {
        return true;
    }
    if low == "vortex_override_instructions.json" {
        return true;
    }
    // Prefix-matched documentation files (e.g. `README`, `LICENSE-MIT`, `LICENSE.MIT`, `CHANGELOG`, `THIRD_PARTY`)
    // require a word boundary and either no extension or a recognized documentation/license suffix, failing closed on
    // arbitrary extensions such as `readme.jsonc`, `readme.xml`, `readme.dll.disabled` or `notice.kfc_resources`.
    let has_doc_word = [
        "readme",
        "license",
        "licence",
        "changelog",
        "credits",
        "notice",
        "permissions",
        "third_party",
        "copying",
        "uninstall",
    ]
    .iter()
    .any(|w| {
        low.strip_prefix(w)
            .is_some_and(|rest| rest.is_empty() || rest.starts_with(['-', '_', ' ', '.']))
    });
    has_doc_word
        && (ext.is_empty()
            || matches!(
                ext,
                "mit" | "apache" | "gpl" | "lgpl" | "bsd" | "isc" | "mpl" | "cc0" | "0bsd" | "unlicense"
                    | "1st" | "adoc" | "org"
            ))
}

/// A folder holding at least one documentation, example config or installer helper file (in itself and in each
/// subdirectory), and otherwise only such files or OS metadata, with no mod manifest, DLL, code, archive, symlink or
/// mod data anywhere inside it. Bounded and fail-closed: empty folders, empty subdirectories, metadata-only folders,
/// dot-directories, unreadable, linked, non-UTF-8 or oversized trees return `false`.
pub(crate) fn is_helper_only_dir(dir: &Path) -> bool {
    const MAX_DEPTH: usize = 16;
    const MAX_ENTRIES: usize = 4096;
    let Ok(meta) = std::fs::symlink_metadata(dir) else {
        return false;
    };
    if !meta.is_dir() || crate::quick::import_is_link(&meta) {
        return false;
    }
    fn walk(dir: &Path, depth: usize, seen: &mut usize) -> bool {
        if depth > MAX_DEPTH {
            return false;
        }
        let Ok(rd) = std::fs::read_dir(dir) else {
            return false;
        };
        let mut has_docs = false;
        for entry in rd {
            *seen += 1;
            if *seen > MAX_ENTRIES {
                return false;
            }
            let Ok(entry) = entry else {
                return false;
            };
            let os_name = entry.file_name();
            let Some(name) = os_name.to_str() else {
                return false;
            };
            let path = entry.path();
            let Ok(meta) = std::fs::symlink_metadata(&path) else {
                return false;
            };
            if crate::quick::import_is_link(&meta) {
                return false;
            }
            if meta.is_dir() {
                if name.starts_with('.') || !walk(&path, depth + 1, seen) {
                    return false;
                }
                has_docs = true;
            } else if meta.is_file() {
                if is_docs_file(name) {
                    has_docs = true;
                } else if !is_os_metadata_file(name) {
                    return false;
                }
            } else {
                return false;
            }
        }
        has_docs
    }
    let mut seen = 0usize;
    walk(dir, 0, &mut seen)
}

/// The manifest files that make a folder a mod of some engine.
const MOD_MANIFESTS: [&str; 8] = ["mod.json", "kiln.mod.json", "native.json", "flame.json", "pack.toml", "init.lua", "extended.mod.json", "native-plugin.ini"];

/// Is one of `dir`'s folders a mod on its own? Immediate children only. A `native.json` deeper than that is
/// [`contains_native_json`].
fn has_mod_subfolder(dir: &Path) -> bool {
    std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path())
        .any(|p| p.is_dir() && !p.file_name().is_some_and(|n| n.to_string_lossy().starts_with('.')) && has_mod_manifest(&p))
}

/// A `native.json` anywhere under `dir` (not only an immediate child). Links are not followed.
fn contains_native_json(dir: &Path) -> bool {
    fn walk(dir: &Path, depth: usize) -> bool {
        if depth > 32 {
            return false;
        }
        for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
            let p = e.path();
            if p.is_symlink() {
                continue;
            }
            let name = e.file_name();
            let name = name.to_string_lossy();
            if name.starts_with('.') {
                continue;
            }
            if p.is_file() && name.eq_ignore_ascii_case(crate::manifest::NATIVE_MANIFEST) {
                return true;
            }
            if p.is_dir() && walk(&p, depth + 1) {
                return true;
            }
        }
        false
    }
    walk(dir, 0)
}

/// Does `dir` hold one of [`MOD_MANIFESTS`]? XHL-Core's native-plugin.ini in any case, as detection finds it.
fn has_mod_manifest(dir: &Path) -> bool {
    MOD_MANIFESTS.iter().any(|m| dir.join(m).is_file()) || crate::engine_mods::has_xhl_plugin_ini(dir)
}

/// What the DLLs directly in a folder are: the ones that are no known loader or engine mod (plain DLL mods), every
/// other DLL, and a loader of a tool that runs on its own (Aldrich's mod menu, ReShade ...).
struct TopDlls {
    bare: Vec<PathBuf>,
    others: usize,
    tool: Option<(crate::engines::Engine, String)>,
}

fn survey_dlls(dir: &Path) -> TopDlls {
    let mut t = TopDlls { bare: Vec::new(), others: 0, tool: None };
    for p in crate::engines::dlls_in(dir) {
        let d = detect_dll(&p);
        match (d.kind, d.engine) {
            (DetectKind::BareDll, _) => t.bare.push(p),
            (DetectKind::Proxy, Some(e)) if crate::engines::is_standalone_tool(e) => {
                t.tool.get_or_insert((e, file_name(&p)));
                t.others += 1;
            }
            _ => t.others += 1,
        }
    }
    t
}

/// A plain DLL mod with the files it reads next to it (`dinput8.dll` + `.ini`/`.dat`, `powrprof.dll` + a folder):
/// the folder is one mod, so the files stay with the DLL. A lone DLL with only documents is the DLL alone, except a
/// DLL under a proxy name, whose id and name come from the package.
fn package_dll(dir: &Path, dlls: &TopDlls) -> Option<PathBuf> {
    let [dll] = dlls.bare.as_slice() else { return None };
    if dlls.others > 0 || has_mod_subfolder(dir) || is_kiln_runtime_subtree(dir) || has_kiln_runtime_subfolder(dir) {
        return None;
    }
    (has_package_data(dir, dll) || crate::engines::is_proxy_name(&file_name(dll))).then(|| dll.clone())
}

/// Does the folder hold files the DLL may read (anything but documents, installer scripts and other DLLs)?
fn has_package_data(dir: &Path, dll: &Path) -> bool {
    std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| {
        let name = e.file_name().to_string_lossy().into_owned();
        let is_dir = e.path().is_dir();
        !name.starts_with('.') && e.path() != *dll && !(if is_dir { is_junk_folder(&name) } else { is_docs_file(&name) })
            && !name.to_ascii_lowercase().ends_with(".dll")
    })
}

/// A package's native input proxy, as opposed to the EML loader often shipped beside it. Other bare DLLs beside a
/// single proxy are its dependencies, not independent mods to execute. Keep this rule narrow: two coupled proxies
/// or an incomplete mixed replacement archive are refused rather than silently split.
pub(crate) fn native_bundle_proxy(dir: &Path) -> Option<PathBuf> {
    if crate::mixed_inventory::inspect_package(dir, None).blocks_ready {
        return None;
    }
    let mut proxies = crate::engines::dlls_in(dir).into_iter().filter(|p| {
        crate::engines::is_proxy_name(&file_name(p)) && detect_dll(p).kind == DetectKind::BareDll
            && crate::quick::read_in_memory(p).ok().and_then(|b| crate::pe::parse(&b).ok())
                .is_some_and(|info| info.exports.iter().any(|e| e == crate::pe::DINPUT8_EXPORT))
    });
    let p = proxies.next()?;
    proxies.next().is_none().then_some(p)
}

/// The package's own DLL that runs from the game folder beside the `mods` folder of the EML mods it reads there
/// (engine_mods::eml_game_folder): its input proxy ([`native_bundle_proxy`]: Auto Loot Plus's dinput8.dll), the first
/// companion its dinput8-chain.ini names (mixed_inventory::chained_companion_primary), else its one mod DLL under another
/// name the game loads by itself (an `xinput1_4.dll` of the mod's own). A loader, a tool, the game's own DLL or a copy
/// of the system's own (Windows' or Wine's xinput1_4.dll) is none of these.
pub(crate) fn package_native_dll(dir: &Path) -> Option<PathBuf> {
    if let Some(p) = native_bundle_proxy(dir).or_else(|| crate::mixed_inventory::chained_companion_primary(dir)) {
        return Some(p);
    }
    if crate::mixed_inventory::inspect_package(dir, None).blocks_ready {
        return None;
    }
    let mut own = crate::engines::dlls_in(dir).into_iter()
        .filter(|p| !file_name(p).eq_ignore_ascii_case(crate::install::PROXY) && crate::mixed_inventory::is_mod_proxy_dll(p));
    let p = own.next()?;
    own.next().is_none().then_some(p)
}

/// The game folder an EML entry learns at activation when it was imported before Kiln knew its package's DLL reads it
/// there ([`package_native_dll`]; the record has no `gameFolder`): the Library has the native entry Kiln made of that
/// package's DLL, which [`package_dll_identity`] named after the package's `mods/<folder>` names (its id made of them,
/// its name "<package> (<file>.dll)"), and one of them is this entry's folder. The record stays as it is (the archive
/// dropped again writes it: import's re-drop learning).
pub(crate) fn learned_game_folder(dirs: &DataDirs, rec: &ImportRecord) -> Option<String> {
    if rec.kind != ModKind::Eml || rec.game_folder.is_some() || rec.addon_for.is_some() {
        return None;
    }
    let folder = rec.manifest_id.as_deref().unwrap_or(&rec.id);
    if !crate::engine_mods::is_game_folder_name(folder) {
        return None;
    }
    // one of the '-'-joined folder names of the native entry's id
    let part = id_from_name(folder);
    let names = |id: &str| id == part || id.starts_with(&format!("{part}-")) || id.ends_with(&format!("-{part}"))
        || id.contains(&format!("-{part}-"));
    let found = std::fs::read_dir(kind_dir(dirs, ModKind::Native)).ok()?.flatten()
        .filter(|e| e.file_name().to_str().is_some_and(names))
        .flat_map(|e| std::fs::read_dir(e.path()).into_iter().flatten().flatten())
        .filter(|f| f.path().extension().is_some_and(|x| x == "json") && f.path().with_extension("").is_dir())
        .filter_map(|f| crate::util::read_json::<ImportRecord>(&f.path()).ok().flatten())
        .any(|n| n.kind == ModKind::Native && names(&n.id) && n.name.as_deref().is_some_and(named_after_package_dll));
    found.then(|| folder.to_string())
}

/// "<package> (<file>.dll)": the name [`package_dll_identity`] gives a package's DLL it names after the package's
/// `mods` folders. It does so only for a DLL under a name the game loads by itself (its callers), so another file name
/// in brackets is a name the player or a package chose.
fn named_after_package_dll(name: &str) -> bool {
    name.strip_suffix(')').and_then(|n| n.rsplit_once(" (")).is_some_and(|(package, dll)| !package.trim().is_empty()
        && crate::engines::is_proxy_name(dll))
}

/// The DLLs of a mod folder made for CharosDX's dinput8.dll loader (engines::Engine::NativeFolders: Sparkworks
/// Enhanced, Cross-Base Storage, Craft From Stations), '/'-separated below `dir` in the loader's order; None for any
/// other folder. Such a folder is a mod.json that only names the mod ("EML does not run anything here") beside
/// `native/*.dll`. The loader LoadLibrary's each of those DLLs from its DllMain and calls nothing in them: each starts
/// itself and keeps its files (config.ini, debug.log) beside its own DLL, so Kiln loads them from the Library folder.
/// A folder with Lua, another manifest, or a DLL that belongs to another engine is not one.
pub(crate) fn native_folder_dlls(dir: &Path) -> Option<Vec<String>> {
    if !dir.join(EMF_MANIFEST).is_file() || MOD_MANIFESTS.iter().any(|m| *m != EMF_MANIFEST && dir.join(m).is_file())
        || crate::engine_mods::has_xhl_plugin_ini(dir) || dir.join("src").is_dir()
        || std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("lua"))) {
        return None;
    }
    let native = std::fs::read_dir(dir).ok()?.flatten().map(|e| e.path())
        .find(|p| file_name(p).eq_ignore_ascii_case("native") && p.is_dir() && !p.is_symlink())?;
    let folder = file_name(&native);
    let mut dlls = crate::engines::dlls_in(&native);
    if dlls.is_empty() || dlls.iter().any(|p| p.is_symlink() || detect_dll(p).kind != DetectKind::BareDll) {
        return None;
    }
    // FindFirstFileA's order on NTFS: by name, case ignored
    dlls.sort_by_key(|p| file_name(p).to_lowercase());
    Some(dlls.iter().map(|p| format!("{folder}/{}", file_name(p))).collect())
}

/// Files owned by the native part of a game-folder bundle. Engine mods and bundled loaders remain separate items.
fn native_companion(path: &Path, proxy: &Path) -> bool {
    if path == proxy { return true; }
    let name = file_name(path);
    if name.starts_with('.') { return false; }
    if path.is_dir() {
        return !name.eq_ignore_ascii_case("mods") && !name.eq_ignore_ascii_case(crate::engine_mods::SHROUDLINK_MODS)
            && !(crate::mixed_inventory::is_user_data_folder_name(&name) && crate::mixed_inventory::is_user_data_dir(path))
            && !crate::engines::is_container(path) && !has_mod_subfolder(path)
            && !has_mod_manifest(path)
            && !is_kiln_runtime_subtree(path)
            && !has_kiln_runtime_subfolder(path)
            && !crate::engines::dlls_in(path).iter().any(|dll| detect_dll(dll).kind != DetectKind::BareDll);
    }
    if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("dll")) {
        return detect_dll(path).kind == DetectKind::BareDll && !crate::engines::is_proxy_name(&name);
    }
    !MOD_MANIFESTS.iter().any(|m| name.eq_ignore_ascii_case(m))
}

/// Translate this package's chain into native.json's DLL list. The INI itself is retained beside the proxy, but is
/// never written over the player's game-wide chain. Helpers not listed here are resolved by Windows beside the DLL.
fn package_chain(dir: &Path, primary: &str, report: &mut ImportReport, label: &str) -> Vec<String> {
    let mut dlls = vec![primary.to_string()];
    let Some(ini) = crate::mixed_inventory::file_ignoring_case(dir, crate::paths::game::EMF_CHAIN) else { return dlls };
    let Ok(bytes) = crate::quick::read_in_memory(&ini) else { return dlls };
    if bytes.len() > crate::chain::MAX_BYTES {
        report.skipped.push(Skipped { path: label.into(), reason: "dinput8-chain.ini exceeds the chain size limit".into() });
        return dlls;
    }
    let text = crate::chain::decode(&bytes);
    for line in crate::chain::lines(&text) {
        let crate::chain::IniLine::Text(section, text) = line else { continue };
        if section.is_some_and(|s| s != "chain" && s != "emf") { continue; }
        // the proxy's own rules for this file (dinput8.cpp shared_chain_value): a comment after the name is cut,
        // "key = value" counts by its value, quotes are dropped, and a line that names no DLL is no entry
        let value = crate::chain::shared_chain_value(text);
        if !value.to_ascii_lowercase().ends_with(".dll") { continue; }
        let rel = value.replace('\\', "/");
        if crate::bundle::safe_rel_path(&rel).is_err() {
            report.skipped.push(Skipped { path: label.into(), reason: format!("dinput8-chain.ini: unsafe DLL path {value:?} was not imported") });
            continue;
        }
        // Windows finds the file whatever the case of its name: the path as it is spelled in the package
        // A redundant bundled EML proxy is deliberately not present in this native folder: kiln-eml runs those mods.
        let Some(rel) = rel_ignoring_case(dir, &rel) else {
            report.note(label, format!("dinput8-chain.ini: {value} is not in the native package (a bundled loader or a missing file); not chained"));
            continue;
        };
        if !dlls.iter().any(|p| p.eq_ignore_ascii_case(&rel)) { dlls.push(rel); }
    }
    dlls
}

/// `rel` ('/'-separated, already checked to be safe) below `dir` as the files are spelled there, ASCII case ignored;
/// None when no such file exists. An exact match wins over another spelling.
fn rel_ignoring_case(dir: &Path, rel: &str) -> Option<String> {
    let mut at = dir.to_path_buf();
    let mut out = Vec::new();
    for part in rel.split('/').filter(|p| !p.is_empty()) {
        let name = if at.join(part).symlink_metadata().is_ok() { part.to_string() } else {
            std::fs::read_dir(&at).ok()?.flatten().map(|e| e.file_name().to_string_lossy().into_owned())
                .find(|n| n.eq_ignore_ascii_case(part))?
        };
        at.push(&name);
        out.push(name);
    }
    at.is_file().then(|| out.join("/"))
}

/// The name a mod folder goes by when nothing in it names the mod: its own name; at the top of an unpacked archive (its
/// folder is Kiln's `.kiln-unpack-<random>`, [`unpack_to_temp`], so `top_name` differs from it), the archive's name
/// without its version ([`package_stem`]), as an .asi package's. Never the unpack folder's: it changes on every unpack,
/// so the same archive added twice would be two Library entries, and the player never saw that folder.
fn own_name(dir: &Path, depth: usize, top_name: Option<&str>) -> String {
    let folder = file_name(dir);
    match top_name {
        Some(n) if depth == 0 && n != folder => package_stem(n).to_string(),
        _ => folder,
    }
}

/// A mod another engine's folder rule found (`engines::detect_folder`: SET, Flame, Shroudtopia, shroudlink, Enshrouded
/// ModLoader ...) named after its folder, because no manifest gives an id: at the top of an unpacked archive, named after
/// the archive instead ([`own_name`]), in its id, its name and the reason the player reads.
fn named_after_archive(mut d: Detected, dir: &Path, depth: usize, top_name: Option<&str>) -> Detected {
    let folder = file_name(dir);
    let name = own_name(dir, depth, top_name);
    if name == folder || Path::new(&d.path) != dir {
        return d;
    }
    if d.id.as_deref() == Some(id_from_name(&folder).as_str()) {
        d.id = Some(id_from_name(&name));
    }
    if d.name.as_deref() == Some(folder.as_str()) {
        d.name = Some(name.clone());
    }
    d.reason = d.reason.replace(&folder, &name);
    d
}

/// `top_name`: what the package is called when `dir` is an unpacked archive (its file name without the extension).
fn detect_folder_at(
    dir: &Path,
    depth: usize,
    top_name: Option<&str>,
    game: Option<(&Path, Option<&crate::install::InstallReceipt>)>,
) -> Detected {
    let p = dir.display().to_string();
    let mk = |kind, id: Option<String>, version: Option<String>, name: Option<String>, reason: String| Detected {
        kind, path: p.clone(), id, version, name, reason, items: vec![], asi_omit: vec![], engine: None, inventory: None,
    };
    if dir.is_symlink() || depth > 32 {
        return mk(DetectKind::Unknown, None, None, None, "links or folders deeper than 32 levels are not mod imports".into());
    }
    if dir.join(crate::bundle::MANIFEST).is_file() {
        return mk(DetectKind::Runtime, None, None, None, "a staged Kiln runtime (kiln-runtime.json)".into());
    }
    if dir.join(MODPACK_MANIFEST).is_file() {
        let mut d = mk(DetectKind::Modpack, None, None, None, "a server modpack (kiln-modpack.json)".into());
        d.items = children(dir, depth, top_name, game).0;
        return d;
    }
    if dir.join(crate::manifest::KILN_MANIFEST).is_file() {
        return match crate::manifest::read_kiln(dir) {
            Ok(m) => mk(DetectKind::Kiln, Some(m.id), Some(m.version), Some(m.name), "a Kiln mod (kiln.mod.json)".into()),
            Err(e) => mk(DetectKind::Unknown, None, None, None, manifest_problem("kiln.mod.json", &e.message)),
        };
    }
    if dir.join(crate::manifest::NATIVE_MANIFEST).is_file() {
        return match crate::manifest::read_native(dir) {
            Ok(m) => mk(DetectKind::Native, Some(m.id.clone()), Some(m.version.clone()), m.name.clone().or(Some(m.id)), "a native mod (native.json)".into()),
            Err(e) => mk(DetectKind::Unknown, None, None, None, manifest_problem("native.json", &e.message)),
        };
    }
    if let Some(reason) = detect_kiln_runtime_folder(dir) {
        return mk(DetectKind::Runtime, None, None, None, reason);
    }
    if let Some((v, _)) = emf_manifest(dir) {
        let s = |k: &str| v.get(k).and_then(|x| x.as_str()).map(str::to_string);
        return mk(DetectKind::Emf, s("id"), s("version"), s("name"), format!("an EMF mod (mod.json, EMF API {})", v["emf"]));
    }
    // EMF's download: the DLL in game/emf/mods/<id>/ and its mod.json in mods/<id>/ beside the sources. One mod, whose
    // files are the DLL's folder and that mod.json (import_item).
    if let Some(split) = emf_split_for_game_dir(dir, depth) {
        let v = &split.manifest;
        let s = |k: &str| v.get(k).and_then(|x| x.as_str()).map(str::to_string);
        let id = s("id");
        return mk(DetectKind::Emf, id.clone(), s("version"), s("name").or(id), format!("an EMF mod (mod.json in {}, EMF API {}; its DLL in {} of the same download)",
            tail_of(&split.manifest_dir, 2), v["emf"], tail_of(&split.game_dir, 4)));
    }
    // Ultimate ASI Loader and/or .asi plugins (in the folder or a folder of it, as Smart Workshop's Scripts/): one
    // package, a native mod placed in the game folder (game_files).
    // A native.json anywhere under the package is that mod. The .asi beside it is the same mod's other build, not a
    // reason to take the whole package as only an .asi (drop_asi_copies_of_native_mods leaves the Kiln mod). Only
    // native.json does this: a folder of another manifest (kiln.mod.json, mod.json ...) beside the .asi stays part of
    // the one .asi package, as before.
    if !has_mod_manifest(dir)
        && !is_kiln_runtime_subtree(dir)
        && !has_kiln_runtime_subfolder(dir)
        && let Some(d) = crate::game_files::detect_asi_package(dir, depth, top_name)
        && !contains_native_json(dir)
    {
        return d;
    }
    if (has_mod_manifest(dir) || (!is_kiln_runtime_subtree(dir) && !has_kiln_runtime_subfolder(dir)))
        && let Some(d) = crate::engines::detect_folder(dir)
    {
        return named_after_archive(d, dir, depth, top_name);
    }
    // after every other engine's folder rule, so a folder one of them takes (its mod DLL beside a mod.json naming a
    // main file, shroudtopia.json) stays that engine's: only a folder that was left out before is an EMF Lua mod
    if let Some((v, main)) = emf_lua_manifest(dir) {
        let s = |k: &str| v.get(k).and_then(|x| x.as_str()).map(str::to_string);
        let api = v.get("emf").map(|e| format!(", EMF API {e}")).unwrap_or_default();
        return mk(DetectKind::Emf, s("id"), s("version"), s("name"), format!("an EMF Lua mod (mod.json, {main}{api}): EMF's lua mod runs it"));
    }
    let has_lua = dir.join("src/mod.lua").is_file()
        || std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("lua")));
    // An XHL mod without an EML part: a plugin XHL-Core loads from the game's mods folder, never a DLL to load on its own.
    // XHL's mods since 2026-11 also carry a mod.json that only names the mod (id, name, version, no src/mod.lua): it is
    // no EML package, and the folder is still XHL-Core's plugin.
    // (a native-plugin.ini of ShroudForge's own form is no XHL-Core plugin: engine_mods::is_xhl_plugin)
    if crate::engine_mods::is_xhl_plugin(dir) && !has_lua {
        // XHL-Core loads every folder that holds the ini: a copy suffix, or a version in an archive's name, would make
        // a second companion beside the first
        let name = match top_name.filter(|_| depth == 0) {
            Some(n) if n != file_name(dir) => package_stem(n).to_string(),
            Some(n) => strip_copy_suffix(n).to_string(),
            None => strip_copy_suffix(&file_name(dir)).to_string(),
        };
        if !crate::engine_mods::is_game_folder_name(&name) {
            return mk(DetectKind::Unknown, None, None, None, "XHL-Core's plugin folder is not a safe Windows folder name".into());
        }
        return mk(DetectKind::Xhl, Some(name.clone()), Some("0.0.0".into()), Some(name),
            "requires XHL-Core: Kiln preserves and places this native-plugin.ini companion in the game's mods folder; Kiln never loads this plugin DLL itself".into());
    }
    // A mod folder for CharosDX's dinput8.dll loader (Sparkworks Enhanced, Cross-Base Storage): mod.json names the mod,
    // native/ holds its DLLs, nothing runs from EML. Kiln loads those DLLs itself, as one native mod.
    if !has_lua && let Some(dlls) = native_folder_dlls(dir) {
        let v = crate::manifest::read_text(&dir.join(EMF_MANIFEST)).ok()
            .and_then(|t| crate::jsonc::parse(t.trim_start_matches('\u{feff}')).ok());
        let s = |k: &str| v.as_ref().and_then(|v| v.get(k)).and_then(|x| x.as_str()).map(|x| x.trim().to_string()).filter(|x| !x.is_empty());
        let shown = s("name").unwrap_or_else(|| own_name(dir, depth, top_name));
        let id = s("id").filter(|i| crate::manifest::is_mod_id(i)).unwrap_or_else(|| id_from_name(&s("id").unwrap_or_else(|| own_name(dir, depth, top_name))));
        let version = s("version").filter(|v| semverish(v)).unwrap_or_else(|| "0.0.0".into());
        let list = dlls.iter().map(String::as_str).collect::<Vec<_>>().join(", ");
        return mk(DetectKind::BareDll, Some(id), Some(version), Some(shown), format!("{list}: a DLL mod made for CharosDX's dinput8.dll \
            loader (mods\\<mod>\\native), added as one native mod; Kiln loads its DLLs itself"));
    }
    // A package with an unknown/broken manifest is one item, never a bag of helper DLLs to execute.
    if dir.join(EMF_MANIFEST).is_file() || has_lua {
        return mk(DetectKind::Unknown, None, None, None, emf_problem(dir, depth).unwrap_or_else(|| crate::shroudforge::skip_reason(dir)));
    }
    // `mods/<name>/` with nothing but settings files: the settings of a DLL that reads them in the game folder
    // (Auto Loot Plus Lite: dinput8.dll + mods/auto-loot-plus/config.txt)
    if depth > 0 && dir.parent().and_then(Path::file_name).is_some_and(|n| n.eq_ignore_ascii_case("mods")) && only_settings(dir) {
        let name = file_name(dir);
        return mk(DetectKind::Unknown, None, None, None, format!("mods/{name} {SETTINGS_WORDS}: a DLL of this package reads them in the \
            game's mods folder, and Kiln does not copy them there. To use them, copy the folder {name} into the mods folder of the \
            Enshrouded folder yourself; without them the mod starts with its own defaults or makes the file itself"));
    }
    // files for another mod's folder (greeneye/<id>/, Flame's mods/<id>/) and nothing of a mod's own: an add-on for it
    if let Some(d) = crate::addons::detect(dir) {
        return d;
    }
    let mut inv = crate::mixed_inventory::inspect_package(dir, game);
    if !crate::engines::is_container(dir) {
        let dlls = survey_dlls(dir);
        // a tool's package (Aldrich's mod menu, ReShade): left out whole, its helper DLLs are no mods
        if let Some((engine, file)) = dlls.tool {
            let mut d = mk(DetectKind::Proxy, None, None, None, crate::engines::loader_reason(engine, &file));
            d.engine = Some(engine);
            if !inv.components.is_empty() || !inv.issues.is_empty() {
                d.inventory = Some(inv);
            }
            return d;
        }
        // a plain DLL mod with the files it reads (never bypass a blocking mixed/incomplete inventory check)
        if !inv.blocks_ready
            && let Some(dll) = package_dll(dir, &dlls)
        {
            let shown = match (depth, top_name) {
                (0, Some(n)) => n.to_string(),
                _ => file_name(dir),
            };
            let reason = format!("{}: a DLL mod with its files, added as one native mod", file_name(&dll));
            // under a proxy name the DLL says nothing about the mod: the same identity as a bundle's proxy, so the next
            // version replaces this one (Auto Loot Plus Lite: dinput8.dll + mods/auto-loot-plus/config.txt)
            let (id, shown) = if crate::engines::is_proxy_name(&file_name(&dll)) {
                package_dll_identity(&dll, dir, &shown)
            } else {
                (id_from_name(&shown), shown)
            };
            let mut d = mk(DetectKind::BareDll, Some(id), Some("0.0.0".into()), Some(shown), reason);
            if !inv.components.is_empty() || !inv.issues.is_empty() {
                d.inventory = Some(inv);
            }
            return d;
        }
    }
    // a folder of mods (an unpacked zip): what is inside
    let (mut items, child_invs) = children(dir, depth, top_name, game);
    for (sub_name, child_inv) in child_invs {
        inv.merge_child(&sub_name, child_inv);
    }
    // EMF's own download (EMF-<version>.zip): EMF installs what is in game/, never the Lua examples and the Lua starter
    // beside it (its scripts/package.ps1), so they are not added either
    if dir.join("game/emf/mods").is_dir() {
        leave_out_emf_examples(dir, &mut items);
    }
    // A package shaped like the game folder whose own DLL sits under a proxy name next to its `mods` folder (Auto Loot
    // Plus: dinput8.dll + mods/auto-loot-plus): the DLL is named after the package, not "dinput8.dll".
    if let (0, Some(n)) = (depth, top_name) {
        let mut top = items.iter_mut().filter(|i| i.kind == DetectKind::BareDll && Path::new(&i.path).parent() == Some(dir)
            && crate::engines::is_proxy_name(&file_name(Path::new(&i.path))));
        if let (Some(only), None) = (top.next(), top.next()) {
            let (id, name) = package_dll_identity(Path::new(&only.path), dir, n);
            only.id = Some(id);
            only.name = Some(name);
        }
    }
    // A package that ships one mod twice (native.json and the same DLL as an .asi for Ultimate ASI Loader) keeps the
    // Kiln native mod. The .asi would also be placed in the game folder and loaded again.
    drop_asi_copies_of_native_mods(&mut items);
    // Non-mod user data folders (e.g. blueprints/) are preserved in `inventory` and noted on import rather than
    // reported as broken mod folders.
    let item_rel = |item: &Detected| -> String {
        Path::new(&item.path)
            .strip_prefix(dir)
            .ok()
            .map(|r| r.to_string_lossy().replace('\\', "/"))
            .unwrap_or_else(|| file_name(Path::new(&item.path)))
    };
    items.retain(|item| {
        if item.kind != DetectKind::Unknown {
            return true;
        }
        let rel = item_rel(item);
        !inv.components.iter().any(|c| {
            c.role == crate::mixed_inventory::ComponentRole::UserData && c.path.eq_ignore_ascii_case(&rel)
        })
    });
    if inv.blocks_ready {
        for item in &mut items {
            let rel = item_rel(item);
            if inv.component_blocked(&rel) {
                item.kind = DetectKind::Unknown;
                item.id = None;
                item.version = None;
                item.engine = None;
                if let Some(why) = inv.block_reason_for(&rel) {
                    item.reason = why;
                }
            }
        }
        let n = items.iter().filter(|i| i.kind.importable()).count();
        let lead = inv
            .issues
            .first()
            .map(|i| i.explanation.clone())
            .unwrap_or_else(|| "this archive contains conflicting or incomplete native loader components".into());
        let reason = if n > 0 {
            format!("a folder with {n} independent importable item(s); {lead}")
        } else {
            lead
        };
        let mut d = mk(DetectKind::Unknown, None, None, None, reason);
        d.items = items;
        d.inventory = Some(inv);
        return d;
    }
    if items.iter().any(|i| i.kind != DetectKind::Unknown) {
        let n = items.iter().filter(|i| i.kind.importable()).count();
        // a loader the package carries that Kiln does not need (it runs that engine's mods itself) is not something
        // "Kiln can't load yet": Find's zip brings Greeneye Loader's dbgcore.dll, and the mod beside it is all of it
        let unneeded = |i: &Detected| i.kind == DetectKind::Proxy && i.engine.is_some_and(crate::engines::loader_is_note);
        let loaders = items.iter().filter(|i| unneeded(i)).count();
        let other = items.iter().filter(|i| i.kind != DetectKind::Unknown && !i.kind.importable() && !unneeded(i)).count();
        let reason = if n == 0 {
            // nothing Kiln can add: the first item says what it is and why
            items.iter().find(|i| i.kind != DetectKind::Unknown).map(|i| i.reason.clone()).unwrap_or_default()
        } else {
            let mut text = format!("a folder with {n} importable item(s)");
            if other > 0 {
                text += &format!(" and {other} Kiln can't load yet");
            }
            if loaders > 0 {
                text += &format!("; {loaders} loader(s) in it are not needed");
            }
            text
        };
        let mut d = mk(DetectKind::Unknown, None, None, None, reason);
        d.items = items;
        if !inv.components.is_empty() || !inv.issues.is_empty() {
            d.inventory = Some(inv);
        }
        return d;
    }
    // nothing usable: an item with its own reason says it better than the package's generic one (an EMF manifest folder
    // without its DLL tells the player where the DLL is: the one that has none in the download before one that has)
    let no_dll = |i: &&Detected| i.reason.starts_with(EMF_NO_DLL_WORDS);
    if let Some(i) = items.iter().find(|i| i.reason.contains(SETTINGS_WORDS))
        .or_else(|| items.iter().find(|i| no_dll(&i) && !i.reason.contains(EMF_PAIRED_WORDS)))
        .or_else(|| items.iter().find(no_dll)) {
        return mk(DetectKind::Unknown, None, None, None, i.reason.clone());
    }
    mk(DetectKind::Unknown, None, None, None, crate::shroudforge::skip_reason(dir))
}

const SETTINGS_WORDS: &str = "holds only settings";

/// In EMF's download (`dir` holds `game/emf/mods/`), the EMF Lua mods outside `game/` are left out, each with the reason:
/// its `examples/lua/` and its starter `template_lua/`, which EMF does not install. Dropped on their own they are added.
fn leave_out_emf_examples(dir: &Path, items: &mut [Detected]) {
    let installed = dir.join("game");
    for i in items.iter_mut().filter(|i| i.kind == DetectKind::Emf) {
        let p = Path::new(&i.path);
        if !p.starts_with(&installed) && p.is_dir() && is_emf_lua(p) {
            i.kind = DetectKind::Unknown;
            i.id = None;
            i.version = None;
            i.reason = "an example in EMF's download, which EMF does not install: to use it, add its folder on its own".into();
        }
    }
}

/// A folder with files and nothing but settings files (`.txt`, `.ini`, `.cfg`, `.json`, `.toml`, `.yaml`) in it.
fn only_settings(dir: &Path) -> bool {
    let mut any = false;
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
        let low = e.file_name().to_string_lossy().to_ascii_lowercase();
        if low.starts_with('.') { continue; }
        if MOD_MANIFESTS.contains(&low.as_str()) { return false; }
        if !e.path().is_file() || !crate::settings_files::is_settings_extension(&low) { return false; }
        any = true;
    }
    any
}

/// Settings-only game folders carried by a native package (Auto Loot Plus Lite). They are not executable mods.
/// Keep the original folder spelling, but never accept a destination outside one safe Windows component.
pub(crate) fn native_settings_dirs(dir: &Path) -> Vec<PathBuf> {
    let mut out: Vec<_> = std::fs::read_dir(dir).into_iter().flatten().flatten()
        .map(|e| e.path()).filter(|p| file_name(p).eq_ignore_ascii_case("mods") && p.is_dir())
        .flat_map(|p| std::fs::read_dir(p).into_iter().flatten().flatten().map(|e| e.path()))
        .filter(|p| p.is_dir() && crate::engine_mods::is_game_folder_name(&file_name(p)) && only_settings(p))
        .collect();
    out.sort();
    out
}

/// `top_name`: what `dir` is called when it is an unpacked archive at depth 0 (detect_folder_at).
/// An `.asi` in this package is the same mod as a `native.json` sibling when the native id matches the file, or a
/// listed DLL has the same name or the same bytes. Only that file is left out. Another `.asi` in the same folder
/// is still imported.
fn drop_asi_copies_of_native_mods(items: &mut [Detected]) {
    let natives: Vec<(std::path::PathBuf, Option<String>)> = items.iter()
        .filter(|i| i.kind == DetectKind::Native)
        .map(|i| (std::path::PathBuf::from(&i.path), i.id.clone()))
        .collect();
    if natives.is_empty() {
        return;
    }
    for item in items.iter_mut() {
        if item.kind != DetectKind::Asi {
            continue;
        }
        let path = std::path::PathBuf::from(&item.path);
        let asis = asi_files_of(&path);
        let mut matching: Vec<(PathBuf, String)> = Vec::new();
        for asi in &asis {
            if let Some(id) = natives.iter().find_map(|(dir, id)| {
                asi_file_matches(dir, id.as_deref(), asi).then(|| id.clone().unwrap_or_else(|| "its native mod".into()))
            }) {
                matching.push((asi.clone(), id));
            }
        }
        if matching.is_empty() {
            continue;
        }
        if matching.len() == asis.len() {
            let shown = &matching[0].1;
            item.kind = DetectKind::Unknown;
            item.engine = None;
            item.reason = format!("the same mod is already this package's Kiln native mod ({shown}): only that one is added, so it is not also loaded as an .asi");
            continue;
        }
        item.asi_omit = matching.into_iter().map(|(file, native_id)| AsiOmit { path: file.display().to_string(), native_id }).collect();
    }
}

fn asi_file_matches(native_dir: &Path, native_id: Option<&str>, asi: &Path) -> bool {
    let stem = asi.file_stem().and_then(|s| s.to_str()).unwrap_or("");
    if native_id.is_some_and(|id| id.eq_ignore_ascii_case(stem) || id.eq_ignore_ascii_case(&id_from_name(stem))) {
        return true;
    }
    let dlls = crate::manifest::read_native(native_dir).map(|m| m.dlls).unwrap_or_default();
    let asi_hash = crate::hash::sha256_file(asi).ok().map(|h| h.0);
    for dll in dlls {
        let path = native_dir.join(dll.replace('/', std::path::MAIN_SEPARATOR_STR));
        let same_name = path.file_stem().and_then(|s| s.to_str()).is_some_and(|s| s.eq_ignore_ascii_case(stem));
        let same_bytes = asi_hash.as_ref().is_some_and(|a| crate::hash::sha256_file(&path).ok().is_some_and(|h| &h.0 == a));
        if same_name || same_bytes {
            return true;
        }
    }
    false
}

fn asi_files_of(item: &Path) -> Vec<std::path::PathBuf> {
    let is_asi = |p: &Path| p.is_file() && p.extension().is_some_and(|x| x.eq_ignore_ascii_case("asi"));
    if is_asi(item) {
        return vec![item.to_path_buf()];
    }
    if !item.is_dir() {
        return vec![];
    }
    let mut out = Vec::new();
    for e in std::fs::read_dir(item).into_iter().flatten().flatten() {
        let p = e.path();
        if is_asi(&p) {
            out.push(p);
        } else if p.is_dir() {
            for inner in std::fs::read_dir(&p).into_iter().flatten().flatten() {
                if is_asi(&inner.path()) {
                    out.push(inner.path());
                }
            }
        }
    }
    out
}

fn children(
    dir: &Path,
    depth: usize,
    top_name: Option<&str>,
    game: Option<(&Path, Option<&crate::install::InstallReceipt>)>,
) -> (Vec<Detected>, Vec<(String, crate::mixed_inventory::ComponentInventory)>) {
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).collect();
    entries.sort();
    let native = native_bundle_proxy(dir);
    let chained_bundle = if native.is_none() { crate::mixed_inventory::chained_companion_bundle(dir) } else { None };
    let chained_primary = chained_bundle.as_ref().map(|(p, _)| p.clone());
    let chained_members = chained_bundle.as_ref().map(|(_, m)| m);
    let native_entry = native.clone().or_else(|| chained_primary.clone());
    let settings = if native_entry.is_some() { native_settings_dirs(dir) } else { Vec::new() };
    // `dir` is a package's `mods` folder: its settings-only folders belong to the package's native proxy (read once,
    // not once per entry: each look reads and parses the proxy DLL)
    let parent_settings = match dir.parent() {
        Some(parent) if dir.file_name().is_some_and(|n| n.eq_ignore_ascii_case("mods"))
            && (native_bundle_proxy(parent).is_some() || crate::mixed_inventory::chained_companion_primary(parent).is_some()) =>
            native_settings_dirs(parent),
        _ => Vec::new(),
    };
    let package_name = match (depth, top_name) {
        (0, Some(n)) => n.to_string(),
        _ => file_name(dir),
    };
    let kiln_runtime_parent = is_kiln_runtime_dir(dir);
    let kiln_mods_parent = file_name(dir).eq_ignore_ascii_case("mods")
        && dir.parent().is_some_and(is_kiln_runtime_dir);
    let kiln_plugins_parent = file_name(dir).eq_ignore_ascii_case("plugins")
        && (dir.parent().is_some_and(is_kiln_runtime_dir) || has_kiln_builtin_plugin_dll(dir));
    let mut out = Vec::new();
    let mut child_invs = Vec::new();
    for e in entries {
        let name = e.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        if name.starts_with('.') {
            continue;
        }
        if e.is_symlink() {
            out.push(Detected { kind: DetectKind::Unknown, path: e.display().to_string(), id: None, version: None, name: None,
                reason: "links are not mod imports".into(), items: vec![], asi_omit: vec![], engine: None, inventory: None });
            continue;
        }
        if kiln_runtime_parent {
            if e.is_dir()
                && (is_kiln_runtime_only_subdir(&name)
                    || (name.eq_ignore_ascii_case("plugins") && !plugins_dir_has_third_party_dll(&e))
                    || (name.eq_ignore_ascii_case("mods") && !kiln_mods_dir_has_user_mods(&e))
                    || (name.eq_ignore_ascii_case("native") && !kiln_native_dir_has_user_mods(&e)))
            {
                continue;
            }
            if !e.is_dir()
                && (name.eq_ignore_ascii_case("kiln-core.dll")
                    || name.eq_ignore_ascii_case("kiln.json")
                    || name.eq_ignore_ascii_case("compat-rules.json")
                    || name.eq_ignore_ascii_case("chain.ini"))
            {
                continue;
            }
        }
        if kiln_mods_parent {
            let low = name.to_ascii_lowercase();
            if e.is_dir() && KILN_BUNDLED_MOD_DIRS.contains(&low.as_str()) {
                continue;
            }
        }
        if kiln_plugins_parent {
            let low = name.to_ascii_lowercase();
            if e.is_dir() && KILN_BUNDLED_PLUGIN_SUBDIRS.contains(&low.as_str()) {
                continue;
            }
            if !e.is_dir() && (is_kiln_builtin_plugin_file(&e) || low == "kiln-native-hello.dll") {
                continue;
            }
        }
        if native_entry.as_ref().is_some_and(|p| &e != p && (native_companion(&e, p)
            || chained_members.is_some_and(|m| m.contains(&name.to_ascii_lowercase()))
            || (name.eq_ignore_ascii_case("mods") && std::fs::read_dir(&e).is_ok_and(|mut entries| entries.all(|entry|
                entry.is_ok_and(|entry| settings.contains(&entry.path()))))))) {
            continue; // kept with the native proxy or chained companion, never imported/executed as another mod
        }
        if parent_settings.contains(&e) {
            continue;
        }
        if e.is_dir() {
            let mut d = detect_folder_at(&e, depth + 1, None, game);
            if d.kind == DetectKind::Unknown && !d.items.is_empty() {
                if let Some(child_inv) = d.inventory.take() {
                    child_invs.push((name.clone(), child_inv));
                }
                out.extend(d.items);
            } else if d.kind != DetectKind::Unknown
                || (!is_junk_folder(&name) && (d.reason.contains(SETTINGS_WORDS) || !is_helper_only_dir(&e)))
            {
                out.push(d);
            }
        } else if crate::mod_package::is_package(&e) {
            match detect(&e) {
                Ok(d) => out.push(d),
                Err(err) => out.push(Detected { kind: DetectKind::Unknown, path: e.display().to_string(), id: None,
                    version: None, name: None, reason: err.message, items: vec![], asi_omit: vec![], engine: None, inventory: None }),
            }
        } else if name.to_lowercase().ends_with(".dll") {
            let mut d = detect_dll_with_game(&e, game, false);
            if native.as_ref() == Some(&e)
                || (chained_primary.as_ref() == Some(&e) && crate::engines::is_proxy_name(&name))
            {
                let (id, name) = package_dll_identity(&e, dir, &package_name);
                d.id = Some(id);
                d.name = Some(name);
            }
            out.push(d);
        } else if let Some(d) = crate::engines::detect_file(&e) {
            out.push(d);
        }
    }
    if let Some(cp) = &chained_primary
        && cp.parent() != Some(dir)
    {
        let mut d = detect_dll_with_game(cp, game, false);
        if crate::engines::is_proxy_name(&file_name(cp)) {
            let (id, name) = package_dll_identity(cp, dir, &package_name);
            d.id = Some(id);
            d.name = Some(name);
        }
        out.push(d);
    }
    (out, child_invs)
}

/// Is this a package file Kiln opens itself or with a tool: a zip, a 7z or a rar?
pub fn is_archive(path: &Path) -> bool {
    matches!(archive_kind(path), Some(_))
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ArchiveKind {
    Zip,
    SevenZ,
    Rar,
}

fn archive_kind(path: &Path) -> Option<ArchiveKind> {
    let ext = path.extension()?.to_string_lossy().to_ascii_lowercase();
    match ext.as_str() {
        "zip" => Some(ArchiveKind::Zip),
        "7z" => Some(ArchiveKind::SevenZ),
        "rar" => Some(ArchiveKind::Rar),
        _ => None,
    }
}

/// What an archive is called: its file name without the extension.
fn archive_name(path: &Path) -> Option<String> {
    path.file_stem().map(|n| n.to_string_lossy().into_owned())
}

pub fn detect(path: &Path) -> Result<Detected> {
    detect_in(path, &std::env::temp_dir())
}

/// Preview an archive on the drive where it will be imported or was downloaded.
pub fn detect_in(path: &Path, scratch: &Path) -> Result<Detected> {
    detect_progress(path, None, scratch, &mut crate::task::NoProgress)
}

/// Preview detection enriched with installed-owner context from `game_dir` and its Kiln install receipt.
/// Never writes to `game_dir`.
pub fn detect_for_game(path: &Path, game_dir: &Path) -> Result<Detected> {
    let receipt = crate::install::read_receipt(game_dir).ok().flatten();
    detect_progress(path, Some((game_dir, receipt.as_ref())), &std::env::temp_dir(), &mut crate::task::NoProgress)
}

pub(crate) fn detect_progress(path: &Path, game: Option<(&Path, Option<&crate::install::InstallReceipt>)>, scratch: &Path, progress: &mut dyn Progress) -> Result<Detected> {
    let meta = std::fs::symlink_metadata(path).map_err(io(path, "reading"))?;
    if crate::quick::import_is_link(&meta) {
        return Ok(Detected { kind: DetectKind::Unknown, path: path.display().to_string(), id: None, version: None, name: None,
            reason: "links are not mod imports".into(), items: vec![], asi_omit: vec![], engine: None, inventory: None });
    }
    // A package's manifest reader checks the archive in the same pass.
    crate::quick::preflight(path, None, progress, false)?;
    if meta.is_dir() {
        return Ok(detect_folder_at(path, 0, path.file_name().map(|n| n.to_string_lossy().into_owned()).as_deref(), game));
    }
    let lower = path.to_string_lossy().to_lowercase();
    if lower.ends_with(".dll") {
        return Ok(detect_dll_with_game(path, game, true));
    }
    if crate::mod_package::is_package(path) {
        #[cfg(feature = "zip")]
        let m = crate::mod_package::preview_manifest(path, progress)?;
        #[cfg(not(feature = "zip"))]
        let m = crate::mod_package::manifest(path)?;
        return Ok(Detected { kind: DetectKind::Kiln, path: path.display().to_string(), id: Some(m.id), version: Some(m.version),
            name: Some(m.name), reason: "a packaged Kiln mod".into(), items: vec![], asi_omit: vec![], engine: None, inventory: None });
    }
    if is_archive(path) {
        let tmp = unpack_for(path, scratch, 1, progress)?;
        let mut d = detect_folder_at(tmp.path(), 0, archive_name(path).as_deref(), game);
        relabel(&mut d, tmp.path(), path);
        return Ok(d);
    }
    if let Some(d) = crate::engines::detect_file(path) {
        return Ok(d);
    }
    Ok(Detected {
        kind: DetectKind::Unknown,
        path: path.display().to_string(),
        id: None,
        version: None,
        name: None,
        reason: "not a folder, .zip, .7z, .rar or .dll".into(),
        items: vec![], asi_omit: vec![],
        engine: None,
        inventory: None,
    })
}

/// Paths inside an unpacked zip shown as `<zip>/<entry>`.
fn relabel(d: &mut Detected, tmp: &Path, zip: &Path) {
    if let Ok(rest) = Path::new(&d.path).strip_prefix(tmp) {
        // Path::join, not "/": a verbatim Windows path (\\?\C:\...) does not read '/' as a separator
        d.path = if rest.as_os_str().is_empty() { zip.display().to_string() } else { zip.join(rest).display().to_string() };
    }
    for o in &mut d.asi_omit {
        if let Ok(rest) = Path::new(&o.path).strip_prefix(tmp) {
            o.path = zip.join(rest).display().to_string();
        }
    }
    for i in &mut d.items {
        relabel(i, tmp, zip);
    }
}

/// A temporary folder removed on drop.
pub struct TempDir(PathBuf, Option<std::fs::File>);

const SCRATCH_MARKER: &str = ".kiln-scratch";

// Only remove a paired, explicitly marked scratch folder. A live writer holds its marker
// locked even when blocked in I/O. Never infer ownership from the folder's age or prefix.
fn reclaim_scratch(parent: &Path, tag: &str) {
    use std::io::Read;
    let Ok(entries) = std::fs::read_dir(parent) else { return };
    let prefix = format!(".{tag}-");
    for entry in entries.flatten() {
        let file = entry.file_name();
        let Some(name) = file.to_str().and_then(|n| n.strip_suffix(SCRATCH_MARKER)) else { continue };
        let Some(id) = name.strip_prefix(&prefix) else { continue };
        if id.len() != 32 || !id.bytes().all(|b| b.is_ascii_hexdigit()) { continue; }
        let marker = entry.path();
        if !std::fs::symlink_metadata(&marker).is_ok_and(|m|
            m.is_file() && !crate::quick::import_is_link(&m) && m.len() == name.len() as u64) { continue; }
        let Ok(mut lock) = std::fs::File::options().read(true).write(true).open(&marker) else { continue };
        let mut contents = vec![0; name.len()];
        if lock.try_lock().is_err() || lock.read_exact(&mut contents).is_err() || contents != name.as_bytes() { continue; }
        let dir = parent.join(name);
        match std::fs::symlink_metadata(&dir) {
            Ok(m) if m.is_dir() && !crate::quick::import_is_link(&m) => {
                if std::fs::remove_dir_all(&dir).is_err() { continue; }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            _ => continue,
        }
        drop(lock);
        let _ = std::fs::remove_file(marker);
    }
}

impl TempDir {
    pub fn new(parent: &Path, tag: &str) -> Result<TempDir> {
        let p = parent.join(format!(".{tag}-{}", crate::hash::hex(&crate::util::random_bytes::<6>()?)));
        std::fs::create_dir_all(&p).map_err(io(&p, "creating"))?;
        Ok(TempDir(p, None))
    }
    /// Large disposable payloads. Reclaim leftovers from a stopped process on the next attempt.
    #[doc(hidden)]
    pub fn scratch(parent: &Path, tag: &str) -> Result<TempDir> {
        Self::scratch_checked(parent, tag, || Ok(()))
    }

    /// Free old scratch space before measuring the drive, without creating a missing
    /// destination or any new files until the preflight succeeds.
    pub(crate) fn scratch_checked(parent: &Path, tag: &str, preflight: impl FnOnce() -> Result<()>) -> Result<TempDir> {
        use std::io::Write;
        if tag.is_empty() || !tag.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-') {
            return Err(Error::invalid("invalid scratch folder tag"));
        }
        let parent = if parent.as_os_str().is_empty() { Path::new(".") } else { parent };
        reclaim_scratch(parent, tag);
        preflight()?;
        std::fs::create_dir_all(parent).map_err(io(parent, "creating"))?;
        let name = format!(".{tag}-{}", crate::hash::hex(&crate::util::random_bytes::<16>()?));
        let path = parent.join(&name);
        let mut builder = std::fs::DirBuilder::new();
        #[cfg(unix)]
        std::os::unix::fs::DirBuilderExt::mode(&mut builder, 0o700);
        builder.create(&path).map_err(io(&path, "creating"))?;
        let mut temp = TempDir(path, None);
        let marker = crate::util::with_suffix(&temp.0, SCRATCH_MARKER);
        let mut lock = std::fs::File::create_new(&marker)?;
        if let Err(e) = lock.try_lock().map_err(std::io::Error::from)
            .and_then(|_| lock.write_all(name.as_bytes())).and_then(|_| lock.sync_data()) {
            drop(lock);
            let _ = std::fs::remove_file(marker);
            if e.kind() == std::io::ErrorKind::Unsupported { return Ok(temp); }
            return Err(e.into());
        }
        temp.1 = Some(lock);
        Ok(temp)
    }
    /// A new folder at `path`, made exclusively (never one that is there already), removed on drop.
    pub(crate) fn create_new(path: PathBuf) -> Result<TempDir> {
        std::fs::create_dir(&path).map_err(io(&path, "creating"))?;
        Ok(TempDir(path, None))
    }
    pub fn path(&self) -> &Path {
        &self.0
    }

    /// Leave this folder for its recorded cleanup.
    pub(crate) fn keep(mut self) {
        self.0.clear();
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        if !self.0.as_os_str().is_empty() {
            if let Err(e) = std::fs::remove_dir_all(&self.0)
                && e.kind() != std::io::ErrorKind::NotFound { return; } // retry on the next run
            if self.1.take().is_some() {
                let _ = std::fs::remove_file(crate::util::with_suffix(&self.0, SCRATCH_MARKER));
            }
        }
    }
}

/// The tag of the folder [`unpack_to_temp`] unpacks into: `.kiln-unpack-<random>`.
const UNPACK_TAG: &str = "kiln-unpack";

/// Is `name` the name of a folder [`unpack_to_temp`] made (`.kiln-unpack-<random>`)? Never a name the player gave: an
/// archive's top folder goes by the archive's name ([`own_name`]).
pub(crate) fn is_unpack_folder_name(name: &str) -> bool {
    name.strip_prefix('.').and_then(|n| n.strip_prefix(UNPACK_TAG)).is_some_and(|n| n.starts_with('-'))
}

/// Unpacks a package (a zip; a 7z; a rar through a tool the PC already has: [`crate::archive`]) into a temp folder
/// below `parent`: zip-slip guarded, links refused, the import limits kept.
pub fn unpack_to_temp(zip: &Path, parent: &Path) -> Result<TempDir> {
    unpack_for(zip, parent, 1, &mut crate::task::NoProgress)
}

fn unpack_for(zip: &Path, parent: &Path, copies: u64, progress: &mut dyn Progress) -> Result<TempDir> {
    // This is shared by direct Library callers and modpack installation, which do not necessarily go
    // through quick::add. Bound the central directory and expanded bytes before creating any output.
    crate::quick::preflight(zip, None, progress, false)?;
    let tmp = TempDir::scratch(parent, UNPACK_TAG)?;
    match archive_kind(zip) {
        Some(ArchiveKind::SevenZ) => crate::archive::unpack_sevenz(zip, tmp.path(), copies, progress)?,
        Some(ArchiveKind::Rar) => crate::archive::unpack_rar(zip, tmp.path(), parent, copies, progress)?,
        _ => unpack(zip, tmp.path(), copies, progress)?,
    }
    // Detection may inspect loose DLLs in memory, including those from a third-party extractor.
    crate::quick::preflight(tmp.path(), None, progress, false)?;
    Ok(tmp)
}

#[cfg(feature = "zip")]
fn unpack(zip: &Path, dest: &Path, copies: u64, progress: &mut dyn Progress) -> Result<()> {
    unpack_checked(zip, dest, copies, progress, crate::quick::checked_zip(zip)?)
}

#[cfg(feature = "zip")]
pub(crate) fn unpack_server_pack(zip: &Path, parent: &Path, progress: &mut dyn Progress) -> Result<TempDir> {
    let checked = crate::quick::checked_server_zip(zip)?;
    let tmp = TempDir::scratch(parent, UNPACK_TAG)?;
    unpack_checked(zip, tmp.path(), 2, progress, checked)?;
    crate::quick::preflight(tmp.path(), None, progress, false)?;
    Ok(tmp)
}

#[cfg(feature = "zip")]
fn unpack_checked(zip: &Path, dest: &Path, copies: u64, progress: &mut dyn Progress,
    (mut a, total): (zip::ZipArchive<std::fs::File>, u64)) -> Result<()> {
    crate::mod_size::room(dest, 0, copies * total, false, copies * a.len() as u64)?;
    for i in 0..a.len() {
        let e = a.by_index(i).map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", zip.display())))?;
        let name = e.name().map_err(|e| Error::new(ErrorCode::Parse, e.to_string()))?.replace('\\', "/");
        let rel = crate::bundle::safe_rel_path(name.trim_end_matches('/'))?;
        let target = dest.join(rel);
        if e.is_dir() {
            crate::quick::copy_zip_entry(e, std::io::sink(), 0, progress, "Unpacking")?;
            std::fs::create_dir_all(&target).map_err(io(&target, "creating"))?;
            continue;
        }
        if let Some(p) = target.parent() {
            std::fs::create_dir_all(p).map_err(io(p, "creating"))?;
        }
        let mut out = std::fs::File::create_new(&target).map_err(io(&target, "writing"))?;
        let declared = e.size();
        crate::quick::copy_zip_entry(e, &mut out, declared, progress, "Unpacking")?;
    }
    Ok(())
}

#[cfg(not(feature = "zip"))]
fn unpack(zip: &Path, _dest: &Path, _copies: u64, _progress: &mut dyn Progress) -> Result<()> {
    Err(Error::new(ErrorCode::Unsupported, format!("{}: kiln-manage was built without the zip feature", zip.display())))
}

/// Copies a mod folder without its dot entries (not part of its kdh1); symlinks are refused.
pub(crate) fn copy_mod_tree(from: &Path, to: &Path) -> Result<u64> {
    crate::quick::check_tree_copy(from, to, None, None)?;
    copy_reserved_tree(from, to)
}

/// The modpack extractor reserves both trees before unpacking and validates the whole scratch tree.
pub(crate) fn copy_reserved_tree(from: &Path, to: &Path) -> Result<u64> {
    copy_mod_tree_inner(from, to, None, &mut false)
}

/// [`copy_mod_tree`] for a Kiln mod on its way into the Library: its cook outputs (`assets/cooked`, with everything in
/// it) are not copied. They are no part of the mod (no hash covers them: `hash::mod_identity`), so whatever a mod
/// folder or archive carries there never reaches the Library: cooked files are made on this PC, by a cook. -> (bytes
/// copied, whether the source held cook outputs that were left out). A link named `assets/cooked` is refused like any.
pub(crate) fn copy_kiln_mod_tree(from: &Path, to: &Path) -> Result<(u64, bool)> {
    copy_kiln_tree(from, to, None)
}

fn copy_kiln_tree(from: &Path, to: &Path, before_unpack: Option<crate::data_folder::Space>) -> Result<(u64, bool)> {
    let cooked = crate::hash::is_kiln_mod(from).then(|| crate::hash::COOKED.split('/').fold(from.to_path_buf(), |p, part| p.join(part)));
    crate::quick::check_tree_copy(from, to, cooked.as_deref(), before_unpack)?;
    let mut left_out = false;
    let size = copy_mod_tree_inner(from, to, cooked.as_deref(), &mut left_out)?;
    Ok((size, left_out))
}

fn copy_mod_tree_inner(from: &Path, to: &Path, skip: Option<&Path>, skipped: &mut bool) -> Result<u64> {
    std::fs::create_dir_all(to).map_err(io(to, "creating"))?;
    let mut size = 0;
    for e in std::fs::read_dir(from).map_err(io(from, "reading"))? {
        let e = e?;
        let name = e.file_name();
        if name.to_string_lossy().starts_with('.') {
            continue;
        }
        let meta = std::fs::symlink_metadata(e.path())?;
        let ft = meta.file_type();
        let dst = to.join(&name);
        if crate::quick::import_is_link(&meta) {
            return Err(Error::new(ErrorCode::Refused, format!("{}: symlinks are not allowed in a mod folder", e.path().display())));
        } else if ft.is_dir() && skip == Some(e.path().as_path()) {
            // a Kiln mod's cook outputs: left out (an empty folder is nothing to tell the player about)
            *skipped |= std::fs::read_dir(e.path()).is_ok_and(|rd| rd.flatten().any(|x| !x.file_name().to_string_lossy().starts_with('.')));
        } else if ft.is_dir() {
            size += copy_mod_tree_inner(&e.path(), &dst, skip, skipped)?;
        } else if ft.is_file() {
            size += std::fs::copy(e.path(), &dst).map_err(io(&dst, "copying to"))?;
            // std::fs::copy keeps a read-only file read-only: the Library's files and the copies placed from them are
            // the player's to change (a mod saves its settings there), as a zip import's are
            crate::util::make_writable(&dst).map_err(io(&dst, "making writable"))?;
        } else {
            return Err(Error::new(ErrorCode::Refused, format!("{}: not a regular file or folder", e.path().display())));
        }
    }
    Ok(size)
}

/// The name part of a Library folder moved aside to be removed ([`Guard::remove_checked`]).
const REMOVING: &str = ".removing-";

fn record_path(folder: &Path) -> PathBuf {
    crate::util::with_suffix(folder, ".json")
}

fn kind_dir(dirs: &DataDirs, kind: ModKind) -> PathBuf {
    dirs.library().join(kind.as_str())
}

/// The manifest id of whatever holds library id `id` of `kind` now (None: nothing does). An entry without a
/// `manifestId` is its own manifest id.
pub(crate) fn id_holder(dirs: &DataDirs, kind: ModKind, id: &str) -> Option<String> {
    records(dirs, kind).into_iter().find(|(_, rec)| rec.id == id).map(|(_, rec)| rec.manifest_id.unwrap_or(rec.id))
}

/// A LibraryRef is also deserialized from callers and profiles. Validate before joining any of its fields.
pub(crate) fn checked_entry(dirs: &DataDirs, r: &LibraryRef) -> Result<PathBuf> {
    if !crate::manifest::is_mod_id(&r.id) || r.id.chars().any(char::is_control) {
        return Err(Error::invalid(format!("invalid library mod id {:?}", r.id)));
    }
    if r.version != r.version.trim() || r.version.contains(['/', '\\', ':']) || r.version.chars().any(char::is_control)
        || crate::semver::SemVersion::parse(&r.version).is_err()
    {
        return Err(Error::invalid(format!("invalid library version {:?}", r.version)));
    }
    if (r.kind == ModKind::Plugin) == r.hash.starts_with(crate::hash::KDH1_PREFIX) {
        return Err(Error::invalid(format!("{} uses {} hashes", r.kind.as_str(), if r.kind == ModKind::Plugin { "sha256" } else { "kdh1" })));
    }
    dirs.library_entry(r.kind, &r.id, &r.version, &r.hash)
}

fn plugin_file(folder: &Path, file: &str) -> Result<PathBuf> {
    crate::bundle::safe_rel_path(file)?;
    if file.contains('/') || !file.to_ascii_lowercase().ends_with(".dll") {
        return Err(Error::invalid("a library plugin must name one DLL directly in its folder"));
    }
    Ok(folder.join(file))
}

fn recorded_hash(folder: &Path, rec: &ImportRecord) -> Result<String> {
    if rec.kind == ModKind::Plugin {
        let file = rec.file.as_deref().ok_or_else(|| Error::invalid("a library plugin record must name its DLL"))?;
        Ok(crate::hash::sha256_file(&plugin_file(folder, file)?)?.0)
    } else {
        // a Kiln mod's identity: an entry the player cooked in place is still the entry that was imported
        crate::hash::of_mod(rec.kind, folder)
    }
}

/// Moves a prepared folder into the library as `<kind>/<id>/<version>+<hash8>` with its record. Existing entries
/// (same hash) are kept as they are (content addressed: same name, same bytes).
fn commit(dirs: &DataDirs, prepared: &Path, rec: ImportRecord, report: &mut ImportReport) -> Result<()> {
    commit_folder(dirs, prepared, rec, report)
}

/// For engine loaders (engines::Loader): moves a prepared folder (made in a [`TempDir`] below `dirs.library()`) into
/// the library as `<kind>/<id>/<version>+<hash8>` with its record; an entry with the same hash is kept. One whose
/// folder changed since its import gets these files back ([`restore_changed`]).
pub fn commit_folder(dirs: &DataDirs, prepared: &Path, rec: ImportRecord, report: &mut ImportReport) -> Result<()> {
    let mut finder = crate::proc::Finder::default();
    commit_folder_with(dirs, prepared, rec, report, &mut |dir, exe| finder.check(dir, exe))
}

/// [`commit_folder`] with the process lookup given (`find(game folder, exe name)`), for tests.
pub(crate) fn commit_folder_with(dirs: &DataDirs, prepared: &Path, rec: ImportRecord, report: &mut ImportReport,
                                 find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>) -> Result<()> {
    commit_progress(dirs, prepared, rec, report, find, &mut crate::task::NoProgress)
}

pub(crate) fn commit_progress(dirs: &DataDirs, prepared: &Path, rec: ImportRecord, report: &mut ImportReport,
    find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>, progress: &mut dyn Progress) -> Result<()> {
    let package = crate::mod_package::payload(&rec).map(|name| prepared.join(name));
    crate::quick::preflight(prepared, package.as_deref(), progress, true)?;
    let r = LibraryRef { kind: rec.kind, id: rec.id.clone(), version: rec.version.clone(), hash: rec.hash.clone() };
    let folder = checked_entry(dirs, &r)?;
    let actual = if package.is_some() {
        crate::hash::mod_identity_records(crate::hash::records_with(prepared, true, progress)?)?
    } else { recorded_hash(prepared, &rec)? };
    if rec.format != 1 || actual != rec.hash {
        return Err(Error::new(ErrorCode::HashMismatch, "Prepared library content does not match its import record."));
    }
    if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled.")); }
    let shown = rec.name.clone().filter(|n| !n.trim().is_empty()).or_else(|| rec.manifest_id.clone()).unwrap_or_else(|| rec.id.clone());
    report.names.insert(format!("{}/{}", rec.kind.as_str(), rec.id), shown);
    // an entry that is there may be replaced below: a background cook that writes into it stops first (give_way)
    let _asked = folder.is_dir().then(|| crate::give_way::ask(&dirs.root));
    if folder.is_dir() && record_path(&folder).is_file() {
        let old = record(dirs, &r)?;
        // the prepared files are exactly what the entry's name says (checked above); its folder no longer is (a mod
        // wrote into it while the game ran it from the Library): they are put back, the changed copy kept. What the mod
        // only added beside its files (own_output) is no change anywhere else, so neither here: the entry stays as it is.
        if recorded_hash(&folder, &old)? != r.hash && own_output(&folder, &old)?.is_none() {
            restore_changed(dirs, &r, &old, &folder, prepared, report, find)?;
        }
        // An entry imported before Kiln knew its package's DLL reads it in the game folder learns that now (the same
        // archive dropped again); the content and everything else in the record stay.
        // Likewise an EML mod imported before Kiln recognised the modified EML loader beside it learns which part runs.
        let game_folder = rec.game_folder.is_some() && old.game_folder.is_none();
        let loader_part = rec.loader_part.is_some() && old.loader_part.is_none();
        // and an entry imported before Kiln looked at the folders around it learns which side its drop packed it for
        let packaged = learned_packaged_for(old.source.as_ref(), rec.source.as_ref());
        // and a packaged mod (.kiln) an older launcher imported as a folder (KR-T6WX) learns its package: the same hash,
        // so the same files, and these are the package's (validate_tree checked it above)
        let package = crate::mod_package::payload(&rec).is_some() && crate::mod_package::payload(&old).is_none();
        if game_folder || loader_part || packaged.is_some() || package {
            crate::durable::flush_contents(&folder)?;
            let source = match (packaged, &old.source) {
                (Some(p), Some(s)) => Some(ImportSource { packaged_for: p, ..s.clone() }),
                (Some(_), None) => rec.source.clone(),
                (None, s) => s.clone(),
            };
            let learned = ImportRecord {
                game_folder: if game_folder { rec.game_folder.clone() } else { old.game_folder.clone() },
                loader_part: if loader_part { rec.loader_part.clone() } else { old.loader_part.clone() },
                file: if package { rec.file.clone() } else { old.file.clone() },
                content_hash: if package { rec.content_hash.clone() } else { old.content_hash.clone() },
                source,
                ..old
            };
            crate::durable::json(&record_path(&folder), &learned, &[folder.clone()])?;
        }
        report.order.push(r.clone());
        report.existing.push(r);
        return Ok(());
    }
    if let Some(p) = folder.parent() {
        crate::durable::ensure_dir(p)?;
    }
    let _ = std::fs::remove_dir_all(&folder); // a half import without its record
    crate::durable::flush_contents(prepared)?;
    if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled.")); }
    let record = record_path(&folder);
    crate::durable::rename_dir(prepared, &folder)
        .and_then(|_| crate::durable::json(&record, &rec, std::slice::from_ref(&folder)))
        .inspect_err(|_| {
            // A full volume can fail the record write after the move. Return the unrecorded
            // folder to its staging guard. A flush can also fail *after* the record appeared,
            // in which case the entry must stay together. Never overwrite a reused staging path.
            let unpublished = match std::fs::symlink_metadata(&record) {
                Ok(m) => m.is_dir(),
                Err(e) => e.kind() == std::io::ErrorKind::NotFound,
            };
            if unpublished && prepared.try_exists().is_ok_and(|exists| !exists) {
                let _ = crate::util::rename_no_replace(&folder, prepared);
            }
        })?;
    report.order.push(r.clone());
    report.imported.push(r);
    Ok(())
}

/// `<library>/kiln-changed/`: the changed files of an entry an import put back ([`restore_changed`]), each copy at
/// `kiln-changed/<kind>/<id>/<version>+<hash8>.<yyyymmddThhmmssZ>[-<n>]/` with the files as they were in the entry.
/// Outside the `<kind>/` folders: no entry, never listed, never offered by Clean up ([`unused`]) or read by a scan of
/// the entries; only [`restore_changed`] deletes one, past the newest [`CHANGED_COPIES`] of the same entry.
pub const CHANGED_DIR: &str = "kiln-changed";

/// How many changed copies of one entry are kept: the newest, as a game folder keeps a profile's changed copies
/// (`profile::set_aside_copy`). A mod that writes into its folder at every run leaves one more at each import over it.
const CHANGED_COPIES: usize = 3;

/// Puts the files an entry's name says back into its folder, which changed since its import (`old`: its record;
/// `prepared`: the import's copy, already checked against `r.hash`). A native mod run from its Library folder (the Z
/// and native path modes) writes its log and settings beside its DLL there: Loot Rarity Leveler's `.log` and `.ini`
/// made a Crucible pack install fail ("the library did not take native lootrarityleveler"). The record stays as it is
/// (it names exactly these files), so every profile that lists the entry lists the original again; nothing in a game
/// folder is touched (a copy placed there changes at its game's next activation, as always).
///
/// The changed folder is moved to [`CHANGED_DIR`] first, then the prepared copy is renamed into its place (both durable
/// renames inside the Library): a stop between the two leaves the record without its folder, which the next import of
/// the files puts in place as a half import (and the changed copy is already kept). A failed second rename moves the
/// changed folder back. Refused (nothing moved) while a game, or a server that may read the entry, runs; Busy while a
/// cook of a Kiln mod runs in it; and when the folder cannot be moved (a file in it is open).
fn restore_changed(dirs: &DataDirs, r: &LibraryRef, old: &ImportRecord, folder: &Path, prepared: &Path, report: &mut ImportReport,
                   find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>) -> Result<()> {
    let name = old.name.clone().filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone());
    let what = format!("{name} was changed in its Library folder ({}) and this import brings its original files", folder.display());
    // the record stays, so the files put in place must be what it names: a plugin's DLL under the file name it gives
    // (the same bytes dropped as `Hello.dll` for `hello.dll` are the same entry name, not that entry's files)
    if recorded_hash(prepared, old).ok().as_deref() != Some(r.hash.as_str()) {
        return Err(Error::new(ErrorCode::HashMismatch, format!("{}: existing library content does not match its hash, and this import's \
            files are not the ones its record names", folder.display())));
    }
    Guard::read(dirs, &mut *find)?.refuse_while_running(dirs, r)
        .map_err(|e| Error { message: format!("{what}: Kiln puts them back once nothing reads the mod. {}", e.message), ..e })?;
    // a cook of a Kiln mod in its Library folder writes there (and is one reason it reads as changed): held to the end
    let _cook = if r.kind == ModKind::Kiln {
        Some(crate::state::lock_cook_folder(folder, std::time::Duration::ZERO, &|| false,
            &format!("{what}, but Kiln is cooking it right now: wait until that is done, then try again."))?)
    } else { None };
    let entry_name = file_name(folder);
    let kept_in = dirs.library().join(CHANGED_DIR).join(r.kind.as_str()).join(&r.id);
    crate::durable::ensure_dir(&kept_in)?;
    // `<name>.<time>`, else `-<n>` after the highest n of that time: never a lower name a prune freed, which would sort
    // as the oldest copy
    let stamp = format!("{entry_name}.{}", crate::util::ts_compact(crate::util::now_unix()));
    let last = std::fs::read_dir(&kept_in).into_iter().flatten().flatten()
        .filter_map(|e| {
            let rest = e.file_name().into_string().ok()?.strip_prefix(&stamp)?.to_string();
            if rest.is_empty() { Some(1) } else { rest.strip_prefix('-')?.parse::<u32>().ok().filter(|n| *n >= 2) }
        })
        .max().unwrap_or(0);
    let aside = (last + 1..).map(|n| kept_in.join(if n == 1 { stamp.clone() } else { format!("{stamp}-{n}") }))
        .find(|p| std::fs::symlink_metadata(p).is_err()).expect("a free name");
    crate::durable::flush_contents(prepared)?;
    crate::durable::rename_dir(folder, &aside).map_err(|e| Error::new(e.code, format!(
        "{what}, but its folder could not be moved aside ({}): close what has a file of it open, then try again.", e.message)))?;
    if let Err(e) = crate::durable::rename_dir(prepared, folder) {
        let _ = std::fs::rename(&aside, folder);
        return Err(Error::new(e.code, format!("{what}, but they could not be put in place ({}): the entry is as it was.", e.message)));
    }
    // a take-over's leftover marker named the changed files: the folder holds the imported ones again
    let _ = std::fs::remove_file(taken_over_path(folder));
    prune_changed_copies(&kept_in, &entry_name, &aside);
    let text = format!("{name} was changed in its Library folder: Kiln put back its original files (the ones this import brings) and kept \
         the changed files in {}", aside.display());
    // the import's notes reach the player for a drop; a pack install keeps only its result, so each put back is also
    // one line of `kiln-changed/changes.log` (best effort)
    let log = dirs.library().join(CHANGED_DIR).join(CHANGED_LOG);
    if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(&log) {
        use std::io::Write;
        let _ = writeln!(f, "{} {}/{} {}: {text}", crate::util::now_rfc3339(), r.kind.as_str(), r.id, r.version);
    }
    report.note(&folder.display().to_string(), text);
    Ok(())
}

/// `<library>/kiln-changed/changes.log`: one line per entry an import put back, with where its changed files went.
pub const CHANGED_LOG: &str = "changes.log";

/// Deletes all but the newest [`CHANGED_COPIES`] copies of the entry `entry_name` (`<version>+<hash8>`) in `dir`, by the
/// time in their names; `keep` (the copy just made) is never one of them. Best effort: what cannot go stays.
fn prune_changed_copies(dir: &Path, entry_name: &str, keep: &Path) {
    fn stamp(rest: &str) -> Option<(String, u32)> {
        let (ts, n) = match rest.split_once('-') { Some((ts, n)) => (ts, n.parse::<u32>().ok().filter(|n| *n >= 2)?), None => (rest, 1) };
        let b = ts.as_bytes();
        (b.len() == 16 && b[8] == b'T' && b[15] == b'Z' && b[..8].iter().chain(&b[9..15]).all(u8::is_ascii_digit)).then(|| (ts.to_string(), n))
    }
    let prefix = format!("{entry_name}.");
    let mut found: Vec<((String, u32), PathBuf)> = std::fs::read_dir(dir).into_iter().flatten().flatten()
        .filter(|e| e.file_type().is_ok_and(|t| t.is_dir()))
        .filter_map(|e| { let n = e.file_name().into_string().ok()?; Some((stamp(n.strip_prefix(&prefix)?)?, e.path())) })
        .collect();
    found.sort();
    let old = found.len().saturating_sub(CHANGED_COPIES);
    for (_, p) in found.into_iter().take(old).filter(|(_, p)| p != keep) {
        let _ = std::fs::remove_dir_all(p);
    }
}

/// What an entry already in the Library learns from a drop of the same files: Some(new value) of its source's
/// `packaged_for` when it changes. A first side is taken; the other side for the same files means they are both copies
/// (Some(None)); a drop that names no side changes nothing.
fn learned_packaged_for(old: Option<&ImportSource>, new: Option<&ImportSource>) -> Option<Option<RunSide>> {
    let new = new.and_then(|s| s.packaged_for)?;
    match old.and_then(|s| s.packaged_for) {
        None => Some(Some(new)),
        Some(o) if o != new => Some(None),
        Some(_) => None,
    }
}

/// The side a drop packed a mod for, from the folders between the drop's root and the mod (`rel`, the mod's own folder
/// last): a folder named `client` means the game, `server` (or `dedicated server`) a dedicated server. Mods that ship
/// both in one download put each copy in such a folder (Town Portals 2.0.3: `client/` and `server/`). None when no
/// folder says it, or folders say both.
pub fn packaged_for(rel: &Path) -> Option<RunSide> {
    let mut found = None;
    for c in rel.components() {
        let name = c.as_os_str().to_string_lossy().trim().to_ascii_lowercase();
        let side = match name.as_str() {
            "client" => RunSide::Client,
            "server" | "dedicated" | "dedicated server" | "dedicated-server" | "dedicated_server" | "dedicatedserver" => RunSide::Server,
            _ => continue,
        };
        if found.is_some_and(|f| f != side) {
            return None;
        }
        found = Some(side);
    }
    found
}

/// How well a Library entry fits a game of `side` among entries of one mod with one version (one download's client and
/// server copies). Higher is better: first whether the mod's own manifest lets it run there (`side` both, that side, or
/// none given), then whether the drop packed it for that side (that side, no word, the other side). A copy for "both"
/// and one for exactly that side fit the same.
pub fn side_fit(side: RunSide, rec: &ImportRecord) -> (bool, u8) {
    let exact = match side { RunSide::Client => Side::Client, RunSide::Server => Side::Server };
    let runs = rec.side.is_none_or(|s| s == Side::Both || s == exact);
    let packaged = match rec.source.as_ref().and_then(|s| s.packaged_for) {
        Some(p) if p == side => 2,
        None => 1,
        Some(_) => 0,
    };
    (runs, packaged)
}

/// A Kiln entry [`migrate_identities`] moved to its identity: the hash it was recorded under, and the one it has now.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MigratedEntry {
    pub id: String,
    pub version: String,
    /// The kdh1 of the whole folder, cook outputs included: what a Kiln before 0.2.0-dev.27 recorded.
    pub from: String,
    /// Its identity (`hash::mod_identity`).
    pub to: String,
}

/// `<library>/kiln-moved.json`: every move [`migrate_identities`] made, kept, so a reference made before a move (a
/// server's list of mods, a page the launcher still shows) finds the entry it became at any later call ([`moved_to`]).
fn moved_file(dirs: &DataDirs) -> PathBuf {
    dirs.library().join("kiln-moved.json")
}

/// The moves [`migrate_identities`] made so far, oldest first (none when nothing was moved, or the file cannot be read).
pub fn moved(dirs: &DataDirs) -> Vec<MigratedEntry> {
    crate::util::read_json::<Vec<MigratedEntry>>(&moved_file(dirs)).ok().flatten().unwrap_or_default()
}

/// A reference by the hash a Kiln entry had before [`migrate_identities`] moved it: the reference it became (followed
/// through every move); any other reference as it is. A [`take_over`] is not followed: it changed the contents, and
/// whoever asked for a hash (a server's list, a modpack) is never handed other contents.
pub fn moved_to(dirs: &DataDirs, r: &LibraryRef) -> LibraryRef {
    let all = moved(dirs);
    let mut cur = r.clone();
    for _ in 0..=all.len() {
        match all.iter().find(|m| cur.kind == ModKind::Kiln && m.id == cur.id && m.version == cur.version && m.from == cur.hash) {
            Some(m) => cur.hash = m.to.clone(),
            None => break,
        }
    }
    cur
}

/// `<version>+<hash8>.taken-over` next to an entry [`take_over`] could not remove yet (something still read it): the
/// hash its files were taken over as. It lives and goes with that entry, and counts only while the entry's files are
/// still exactly those ([`taken_over_leftover`]).
fn taken_over_path(folder: &Path) -> PathBuf {
    crate::util::with_suffix(folder, ".taken-over")
}

/// An entry a take-over left behind: its marker names the hash its files became, and they still are exactly that (a
/// copy of them is the new entry). Anything else (no marker, files changed or restored since) is an entry like any.
fn taken_over_leftover(folder: &Path, rec: &ImportRecord) -> bool {
    let Ok(to) = std::fs::read_to_string(taken_over_path(folder)) else { return false };
    recorded_hash(folder, rec).is_ok_and(|h| h == to.trim())
}

/// Kiln entries imported before 0.2.0-dev.27 from a folder that held cook outputs are recorded under the kdh1 of the
/// whole folder, `assets/cooked` included. Every check compares a Kiln mod by its identity now, so such an entry would
/// read as changed: an activation in copy mode would copy it again and fail, a server sync would be refused.
///
/// Such an entry is verified against the hash it was imported with (the kdh1 of the whole folder still is the recorded
/// one: nothing changed since), then moved to its identity: a copy at `<version>+<hash8 of the identity>` with its
/// record, every profile that lists the old hash listing the new one, and the old entry removed once nothing uses it
/// (a game's profile file may still name its path until that game's next activation: then it stays until the next
/// run). Its cook outputs are left out of the copy, as an import leaves them out: nothing proves this PC made them
/// (cooked files are made on each PC by its own cook, docs/kiln/modding/cooking.md), and the launcher cooks the mod
/// before the next start. An entry at the identity that is there already is used only when its files are that
/// identity; one whose files changed is replaced by the verified copy, and the old entry is removed only after that.
/// An entry whose files changed since its import is left alone, as before. Each step can be repeated: a stop between
/// two leaves both entries, and the next run goes on. Every move is kept in `kiln-moved.json` ([`moved_to`]).
/// A damaged entry at the identity is not replaced while a game or server that may read it runs: both entries stay as
/// they are, and a later run goes on.
/// -> the entries moved by this run.
pub fn migrate_identities(dirs: &DataDirs) -> Result<Vec<MigratedEntry>> {
    let mut finder = crate::proc::Finder::default();
    migrate_identities_with(dirs, &mut |dir, exe| finder.check(dir, exe))
}

/// [`migrate_identities`] with the process lookup given (`find(game folder, exe name)`), for tests.
pub fn migrate_identities_with(dirs: &DataDirs, find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>)
                               -> Result<Vec<MigratedEntry>> {
    let mut moved = Vec::new();
    for (folder, rec) in records(dirs, ModKind::Kiln) {
        if rec.kind != ModKind::Kiln || dirs.library_entry(ModKind::Kiln, &rec.id, &rec.version, &rec.hash).ok().as_deref() != Some(folder.as_path()) {
            continue;
        }
        let Ok(identity) = crate::hash::mod_identity(&folder) else { continue };
        if identity == rec.hash || crate::hash::dirhash(&folder).ok().as_deref() != Some(rec.hash.as_str()) {
            continue; // recorded by its identity already, or changed since its import
        }
        let entry = MigratedEntry { id: rec.id.clone(), version: rec.version.clone(), from: rec.hash.clone(), to: identity.clone() };
        if move_entry(dirs, &folder, &rec, ImportRecord { hash: identity.clone(), ..rec.clone() }, Some(entry.clone()), &mut *find)?.is_some() {
            moved.push(entry);
        }
    }
    // what a removal moved aside and could not delete all the way (a file in it was open then)
    for kind in ModKind::ALL {
        for idd in std::fs::read_dir(kind_dir(dirs, kind)).into_iter().flatten().flatten() {
            for e in std::fs::read_dir(idd.path()).into_iter().flatten().flatten() {
                let name = e.file_name().to_string_lossy().into_owned();
                let aside = name.rsplit_once(REMOVING).is_some_and(|(_, tag)| tag.len() == 8 && tag.bytes().all(|b| b.is_ascii_hexdigit()));
                if aside && e.path().is_dir() && !record_path(&e.path()).exists() {
                    let _ = std::fs::remove_dir_all(e.path());
                }
            }
        }
    }
    // the entries a take-over left behind because something still read them then: gone once nothing does, and only
    // while their files are still exactly what was taken over (a copy of them is the new entry)
    for kind in ModKind::ALL {
        for (folder, rec) in records(dirs, kind) {
            if taken_over_leftover(&folder, &rec) {
                let old = LibraryRef { kind: rec.kind, id: rec.id.clone(), version: rec.version.clone(), hash: rec.hash.clone() };
                let _ = remove_with(dirs, &old, false, &mut *find);
            }
        }
    }
    Ok(moved)
}

/// Moves the Library entry at `folder` (recorded as `rec`) to the entry `to_rec` names, the step [`migrate_identities`]
/// (`migrated`: the move to keep) and [`take_over`] (`None`) share: (1) the entry at `to_rec` is used when its record
/// and files are that already, else made from a copy of `folder` checked against `to_rec.hash` (never replacing what is
/// there under a game or server that may read it, nor under a cook of it; a take-over never replaces it at all: that
/// entry's own files may be a player's edit, and it is refused); (2) a migration's move is kept in `kiln-moved.json`
/// before anything points at the new entry ([`moved_to`]); (3) every profile that lists the old entry lists the new
/// one; (4) the old entry goes unless something still reads it (a running game, a game's profile file naming its path)
/// or, for a take-over, its files changed again since they were copied: then they stay, and the answer says so.
/// A take-over also carries every file of the old folder the new entry lacks into it before the old folder goes (files
/// its hash does not count: a plugin's other files, dot files), never overwriting one, and stops when both hold a file of
/// one name with other contents ([`carry_files`]). -> None: left for a later run (busy); Some(what was left behind).
fn move_entry(dirs: &DataDirs, folder: &Path, rec: &ImportRecord, mut to_rec: ImportRecord, migrated: Option<MigratedEntry>,
              find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>) -> Result<Option<Left>> {
    let kind = rec.kind;
    let old = LibraryRef { kind, id: rec.id.clone(), version: rec.version.clone(), hash: rec.hash.clone() };
    let new = LibraryRef { kind, id: to_rec.id.clone(), version: to_rec.version.clone(), hash: to_rec.hash.clone() };
    let to = checked_entry(dirs, &new)?;
    if to == folder {
        return Err(Error::new(ErrorCode::Conflict, format!("{}: the changed files would replace their own folder", folder.display())));
    }
    // 1. the entry at the new hash (the same mod imported again may be there already): used only when its record and its
    // files are that hash, checked by its own record (a plugin's DLL may have another name there)
    let dest_rec = crate::util::read_json::<ImportRecord>(&record_path(&to)).ok().flatten();
    let mut there = to.is_dir() && dest_rec.as_ref().is_some_and(|r| r.hash == new.hash && recorded_hash(&to, r).ok().as_deref() == Some(new.hash.as_str()));
    if !there && migrated.is_none() && to.is_dir() && dest_rec.is_none() {
        // a folder without its record: a take-over stopped after its copy was put in place. When its files are the ones
        // being taken over (the same check), it is finished; else it is not Kiln's entry, and nothing of it is touched
        if recorded_hash(&to, &to_rec).ok().as_deref() != Some(new.hash.as_str()) {
            return Err(Error::new(ErrorCode::Conflict, format!(
                "A folder with no import record is where the changed files would go ({}), and its files are not these: it is not an entry of Kiln's Library. Move it out of the Library (or delete it), then try again.",
                to.display())));
        }
        to_rec.size = crate::hash::dir_records(&to)?.iter().map(|r| r.size).sum();
        crate::util::write_json_atomic(&record_path(&to), &to_rec)?;
        there = true;
    }
    if there && migrated.is_none() && let Some(rel) = carry_files(folder, &to, rec, dest_rec.as_ref().unwrap_or(&to_rec), false)? {
        return Err(clash(&rel, folder, &to));
    }
    if !there {
        if migrated.is_none() && std::fs::symlink_metadata(&to).is_ok() {
            // another entry is where the changed files would go, and its own files are not those: they may be the
            // player's edit of that entry, so nothing of it is touched
            return Err(Error::new(ErrorCode::Conflict, format!(
                "Another entry of this mod is where the changed files would go ({}), and its own files were changed too: take that one over first (or put its files back), then try again.",
                to.display())));
        }
        // what is there is replaced below: never under a game or server that may be reading it
        if std::fs::symlink_metadata(&to).is_ok() && Guard::read(dirs, &mut *find)?.refuse_while_running(dirs, &new).is_err() {
            return Ok(None);
        }
        // nor under a cook of it (a game that loads the Library entry itself cooks in it: the cook has set its last
        // good files aside there and changes the recipe, which is why it reads as changed right now): held until the
        // verified copy is in place; a cook that runs now leaves both entries to a later run
        let _cook = if std::fs::symlink_metadata(&to).is_ok() {
            match crate::state::lock_cook_folder(&to, std::time::Duration::ZERO, &|| false, "a cook of this Library entry runs") {
                Ok(held) => Some(held),
                Err(_) => return Ok(None),
            }
        } else { None };
        let tmp = TempDir::new(&dirs.library(), "migrate")?;
        let work = tmp.path().join("m");
        // a Kiln mod's cook outputs are left out, as an import leaves them out
        to_rec.size = if kind == ModKind::Kiln { copy_kiln_mod_tree(folder, &work)?.0 } else { copy_mod_tree(folder, &work)? };
        if recorded_hash(&work, &to_rec)? != new.hash {
            return Err(Error::new(ErrorCode::HashMismatch, format!("{}: changed while it was moved to its new hash", folder.display())));
        }
        // a half move without its record, or (a migration only) an entry whose files are not its hash
        if std::fs::symlink_metadata(&to).is_ok() {
            std::fs::remove_dir_all(&to).map_err(io(&to, "replacing"))?;
        }
        if let Some(p) = to.parent() {
            std::fs::create_dir_all(p).map_err(io(p, "creating"))?;
        }
        std::fs::rename(&work, &to).map_err(io(&to, "moving into the library"))?;
        crate::util::write_json_atomic(&record_path(&to), &to_rec)?;
    }
    // 2. a migration's move is kept before anything points at the new entry: a reference made before it finds that entry
    if let Some(entry) = migrated.clone() {
        let mut all = self::moved(dirs);
        if !all.contains(&entry) {
            all.push(entry);
            crate::util::write_json_atomic(&moved_file(dirs), &all)?;
        }
    }
    // 3. the profiles that list the old entry
    for summary in crate::profile::list(dirs)? {
        let mut p = crate::profile::get(dirs, &summary.id)?;
        let mut changed = false;
        for m in p.mods.list_mut(kind).iter_mut().filter(|m| m.id == old.id && m.version == old.version && m.hash == old.hash) {
            m.version = new.version.clone();
            m.hash = new.hash.clone();
            changed = true;
        }
        if changed {
            crate::profile::save(dirs, &p)?;
        }
    }
    // 4. the old entry, unless something still reads it (a running game, a game's profile file naming its path)
    if migrated.is_some() {
        let _ = remove_with(dirs, &old, false, &mut *find);
        return Ok(Some(Left::Nothing));
    }
    // a take-over removes the player's folder only while it still holds exactly what was taken: looked at again after
    // the running check, right before it goes (an editor may have saved once more meanwhile)
    let guard = Guard::read(dirs, &mut *find)?;
    if recorded_hash(folder, &to_rec).ok().as_deref() != Some(new.hash.as_str()) {
        return Ok(Some(Left::ChangedAgain));
    }
    // and only once every file of it is in the new entry with the same bytes
    let dest_rec = crate::util::read_json::<ImportRecord>(&record_path(&to)).ok().flatten().unwrap_or(to_rec);
    if let Some(rel) = carry_files(folder, &to, rec, &dest_rec, true)? {
        return Ok(Some(Left::Clash(clash(&rel, folder, &to).message)));
    }
    match guard.refuse_while_running(dirs, &old).and_then(|()| guard.remove_checked(dirs, &old, folder, &Force::No)) {
        Ok(None) => Ok(Some(Left::Nothing)),
        Ok(Some(rest)) => Ok(Some(Left::Rest(rest))),
        // something still reads it (a game's profile file names it): it stays until nothing does (migrate_identities),
        // hidden while it is this copy
        Err(e) if matches!(e.code, ErrorCode::Conflict | ErrorCode::GameRunning) => {
            let _ = crate::util::write_atomic(&taken_over_path(folder), new.hash.as_bytes());
            Ok(Some(Left::Nothing))
        }
        // it could not be moved aside (a file in it is open): it keeps its record and stays a Library entry, so a
        // later take-over finishes
        Err(e) => {
            let _ = crate::util::write_atomic(&taken_over_path(folder), new.hash.as_bytes());
            Ok(Some(Left::Stays(e.message)))
        }
    }
}

/// What a take-over left of the old folder.
enum Left {
    Nothing,
    /// It changed again while it was taken over: kept as it is.
    ChangedAgain,
    /// A file of it is in the new entry with other contents: kept (the message says which).
    Clash(String),
    /// It could not be moved aside (the reason): still the entry it was.
    Stays(String),
    /// Its record went, and this much of it could not be deleted (moved aside under this name).
    Rest(PathBuf),
}

/// The refusal for a file both folders hold with other contents.
fn clash(rel: &str, from: &Path, to: &Path) -> Error {
    Error::new(ErrorCode::Conflict, format!(
        "{rel} is in {} and in {} with different contents: Kiln keeps both and deletes nothing. Make the two files the same (or remove the one you do not want), then try again.",
        from.display(), to.display()))
}

/// Copies into `to` (an entry recorded as `to_rec`) every file of `from` (recorded as `from_rec`) that `to` lacks, never
/// overwriting one; with `write` false it only looks. A Kiln mod's cook outputs are left out (made on each PC by its
/// cook, as an import leaves them out), and so is a plugin's own DLL when the new entry has the same bytes under its own
/// name. -> the first file (relative path) both hold with other contents: nothing more is copied then.
fn carry_files(from: &Path, to: &Path, from_rec: &ImportRecord, to_rec: &ImportRecord, write: bool) -> Result<Option<String>> {
    fn walk(dir: &Path, prefix: &str, out: &mut Vec<String>) -> Result<()> {
        for e in std::fs::read_dir(dir).map_err(io(dir, "reading"))? {
            let e = e?;
            let name = e.file_name().to_string_lossy().into_owned();
            let rel = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            let meta = std::fs::symlink_metadata(e.path())?;
            if crate::quick::import_is_link(&meta) {
                return Err(Error::new(ErrorCode::Refused, format!("{}: links are not allowed in a mod folder", e.path().display())));
            } else if meta.is_dir() {
                walk(&e.path(), &rel, out)?;
            } else if meta.is_file() {
                out.push(rel);
            }
        }
        Ok(())
    }
    let mut files = Vec::new();
    walk(from, "", &mut files)?;
    let cooked = (from_rec.kind == ModKind::Kiln).then(|| format!("{}/", crate::hash::COOKED));
    let same_dll = match (from_rec.file.as_deref(), to_rec.file.as_deref()) {
        (Some(a), Some(b)) if a != b => crate::hash::sha256_file(&from.join(a)).ok().map(|x| x.0) == crate::hash::sha256_file(&to.join(b)).ok().map(|x| x.0),
        _ => false,
    };
    for rel in files {
        if cooked.as_deref().is_some_and(|c| rel.replace('\\', "/").to_ascii_lowercase().starts_with(c)) { continue; }
        if same_dll && from_rec.file.as_deref() == Some(rel.as_str()) { continue; }
        let (src, dst) = (from.join(&rel), to.join(&rel));
        if std::fs::symlink_metadata(&dst).is_ok() {
            if !dst.is_file() || crate::hash::sha256_file(&src)?.0 != crate::hash::sha256_file(&dst)?.0 {
                return Ok(Some(rel));
            }
            continue;
        }
        if write {
            if let Some(p) = dst.parent() { std::fs::create_dir_all(p).map_err(io(p, "creating"))?; }
            std::fs::copy(&src, &dst).map_err(io(&dst, "copying to"))?;
            if crate::hash::sha256_file(&dst)?.0 != crate::hash::sha256_file(&src)?.0 {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{}: changed while it was copied", src.display())));
            }
        }
    }
    Ok(None)
}

/// The record of the changed files in `folder`, the entry `rec` names, read from its manifest again (`hash`: their
/// hash). Refused when the folder is no longer a mod of its kind Kiln can read, or its manifest names another mod.
fn record_of_changed(folder: &Path, rec: &ImportRecord, hash: String) -> Result<ImportRecord> {
    let kind = rec.kind;
    let shown = rec.name.clone().unwrap_or_else(|| rec.id.clone());
    let unreadable = |why: &str| Error::new(ErrorCode::Refused, format!(
        "{shown} was changed in its folder ({}), and Kiln cannot read it as a mod of its kind ({}) any more: {why}. Put its files back as they were, or fix what is named here.",
        folder.display(), kind.label()));
    let path = if kind == ModKind::Plugin {
        plugin_file(folder, rec.file.as_deref().ok_or_else(|| Error::invalid("a library plugin record must name its DLL"))?)?
    } else { folder.to_path_buf() };
    let d = detect(&path)?;
    let readable = ModKind::of_detect(d.kind) == Some(kind) || (kind == ModKind::Ember && crate::engines::ember_library(folder).is_some());
    if !readable {
        return Err(unreadable(&d.reason));
    }
    // a name or id that only comes from the folder's name (`<version>+<hash8>`) is not the manifest's: the old ones stay
    let folder_name = file_name(folder);
    let from_folder = |v: &Option<String>| v.as_deref().is_none_or(|v| v == folder_name || v == id_from_name(&folder_name));
    let explicit_id = match kind {
        ModKind::Kiln | ModKind::Native | ModKind::Emf => d.id.clone(),
        ModKind::Plugin | ModKind::Xhl | ModKind::Ember => None,
        ModKind::ShroudForge => Some(crate::shroudforge::read_mod(folder).map_err(|e| unreadable(&e.message))?.id),
        _ => crate::engine_mods::manifest_json(folder).and_then(|m| m.get("id").and_then(|v| v.as_str()).map(str::to_owned)),
    };
    let known_id = rec.manifest_id.clone().unwrap_or_else(|| rec.id.clone());
    if let Some(id) = explicit_id.filter(|id| *id != known_id) {
        return Err(Error::new(ErrorCode::Refused, format!(
            "{shown} was changed in its folder ({}), and its manifest now gives the id {id:?} instead of {known_id:?}: to Kiln that is another mod. \
             Put the old id back to keep it as this mod, or add the folder as a new mod.", folder.display())));
    }
    let version = match kind {
        ModKind::Kiln | ModKind::Native | ModKind::Emf => {
            let v = d.version.clone().unwrap_or_default();
            if semverish(&v) { v.trim().to_string() } else { fallback_version(&v) }
        }
        ModKind::Plugin => rec.version.clone(),
        _ if kind.is_engine() && kind != ModKind::Xhl => crate::engine_mods::engine_version(d.version.as_deref().unwrap_or_default()),
        _ => rec.version.clone(),
    };
    let name = match kind {
        ModKind::ShroudForge => crate::shroudforge::read_mod(folder).ok().map(|m| m.name),
        ModKind::Plugin | ModKind::Xhl => None,
        _ => d.name.clone().filter(|_| !from_folder(&d.name)),
    }.or_else(|| rec.name.clone());
    let (side, clients) = match kind {
        ModKind::Kiln => crate::manifest::read_kiln(folder).map(|m| (Some(m.side), Some(m.clients))).map_err(|e| unreadable(&e.message))?,
        ModKind::Native => crate::manifest::read_native(folder).map(|m| (Some(m.side), Some(m.clients.unwrap_or(Clients::default_for(m.side)))))
            .map_err(|e| unreadable(&e.message))?,
        k if k.is_engine() => {
            let (s, c) = crate::engine_mods::clients_of(k, folder);
            (Some(s), Some(c))
        }
        _ => (rec.side, rec.clients),
    };
    let content_hash = crate::mod_package::payload(rec).map(|name| crate::mod_package::wrapper_content_hash(folder, name, &hash)).transpose()?;
    Ok(ImportRecord { content_hash, version, hash, imported: crate::util::now_rfc3339(), name, side, clients, ..rec.clone() })
}

/// The entry that [`take_over`] made of a changed one.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TakenOver {
    /// The entry as it was recorded.
    pub from: LibraryRef,
    /// The entry its changed files are now (`from` again when they were not changed).
    pub to: LibraryRef,
    /// Its name as its manifest gives it now.
    pub name: String,
    /// Something the player should know: the folder changed again while it was taken over, so it was kept.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
}

/// Has the entry at `folder` changed since its record was written? Cheap enough for every list: the entry is hashed only
/// when its manifest (or a plugin's DLL), or the folder itself, is newer than its record, and the answer is remembered
/// while those stay as they are. An edit of a file deeper in the folder that touches none of them is not seen here;
/// Play still refuses the entry, with the same way out ([`changed_error`]).
pub fn changed_on_disk(folder: &Path, rec: &ImportRecord) -> bool {
    use crate::filecache::FileKey;
    static SEEN: std::sync::Mutex<Option<std::collections::HashMap<PathBuf, (Vec<Option<FileKey>>, bool)>>> = std::sync::Mutex::new(None);
    let Some(recorded) = FileKey::of(&record_path(folder)) else { return false };
    let mut files: Vec<PathBuf> = vec![folder.to_path_buf()];
    match (rec.kind, rec.file.as_deref()) {
        (ModKind::Plugin, Some(f)) => files.push(folder.join(f)),
        _ => files.extend(MOD_MANIFESTS.iter().chain(&["shroudtopia.json", "src/mod.lua"]).map(|m| folder.join(m))),
    }
    if let Some(name) = crate::mod_package::payload(rec) { files.push(folder.join(name)); }
    let keys: Vec<Option<FileKey>> = std::iter::once(Some(recorded)).chain(files.iter().map(|f| FileKey::of(f))).collect();
    if !keys[1..].iter().flatten().any(|k| k.mtime > recorded.mtime) {
        return false;
    }
    if let Some((k, changed)) = SEEN.lock().ok().and_then(|s| s.as_ref().and_then(|m| m.get(folder).cloned())) && k == keys {
        return changed;
    }
    // what the mod wrote beside itself while it ran from here (a Shroudtopia mod's log) is no edit
    let differs = recorded_hash(folder, rec).is_ok_and(|h| h != rec.hash);
    let output = differs && own_output(folder, rec).is_ok_and(|o| o.is_some());
    let changed = differs && !output;
    // Output can grow, and code can change, without touching the folder or its manifest. Recheck these entries.
    if !output && let Ok(mut s) = SEEN.lock() {
        s.get_or_insert_with(Default::default).insert(folder.to_path_buf(), (keys, changed));
    }
    changed
}

/// The files an engine mod wrote into its own Library entry while it ran from there: kiln-shroudtopia runs a mod's DLL
/// in place, and Item Skill Descriptions (Nexus 350) writes `item-skill-text.log` beside it (GetModuleFileNameW), so the
/// folder no longer has its imported kdh1. They are the newest files (at most 64) whose leaving out gives exactly the
/// imported size and kdh1. Code and manifests are never output. Some(their relative paths), empty when the entry is as
/// imported; None when the entry differs in a file of the mod itself, and for a Kiln mod or a plugin DLL (those are
/// compared by identity and by the DLL alone).
pub(crate) fn own_output(folder: &Path, rec: &ImportRecord) -> Result<Option<Vec<String>>> {
    if matches!(rec.kind, ModKind::Kiln | ModKind::Plugin) { return Ok(None); }
    let records = crate::hash::dir_records(folder)?;
    if crate::hash::dirhash_records(records.clone())? == rec.hash { return Ok(Some(Vec::new())); }
    let mut files: Vec<(std::time::SystemTime, crate::hash::Record)> = records.into_iter()
        .map(|f| (std::fs::metadata(folder.join(&f.path)).and_then(|m| m.modified()).unwrap_or(std::time::UNIX_EPOCH), f))
        .collect();
    files.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.path.cmp(&b.1.path)));
    let total: u64 = files.iter().map(|(_, f)| f.size).sum();
    let Some(extra) = total.checked_sub(rec.size) else { return Ok(None) };
    let mut added = 0u64;
    for n in 1..=files.len().min(64) {
        if !crate::engine_mods::is_runtime_output(&files[n - 1].1.path) { break; }
        added += files[n - 1].1.size;
        if added > extra { break; }
        if added == extra && crate::hash::dirhash_records(files[n..].iter().map(|(_, f)| f.clone()))? == rec.hash {
            return Ok(Some(files[..n].iter().map(|(_, f)| f.path.clone()).collect()));
        }
    }
    Ok(None)
}

/// Verify a copy against the import, keeping the output paths already proved by `own_output` on its source.
/// Copying changes timestamps, so the copy must not guess those paths again. Any other new files still count.
pub(crate) fn matches_import(folder: &Path, rec: &ImportRecord, output: &[String]) -> Result<bool> {
    let hash = if output.is_empty() { recorded_hash(folder, rec)? } else {
        crate::hash::dirhash_records(crate::hash::dir_records(folder)?.into_iter().filter(|f| !output.contains(&f.path)))?
    };
    Ok(hash == rec.hash || own_output(folder, rec)?.is_some())
}

/// The error of a Library entry whose files are not the ones its record names (Play, activation, a placement): which
/// mod was changed in its folder, in words, and in `detail.libraryChanged` the entry to give [`take_over`]
/// ("Use the changed files", then try again).
pub fn changed_error(r: &LibraryRef, folder: &Path) -> Error {
    let name = crate::util::read_json::<ImportRecord>(&record_path(folder)).ok().flatten().and_then(|rec| rec.name)
        .filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone());
    let only_logs = r.kind != ModKind::Plugin && only_logs_newer(folder);
    Error::new(ErrorCode::HashMismatch, format!(
        "{name} was changed in its folder ({}): its files are not the ones Kiln imported, so Kiln does not load it as it is. \
         Use the changed files (Kiln takes them over as the mod's new files), or put the old files back.", folder.display()))
        .with_detail(serde_json::json!({ "libraryChanged": r, "name": name, "folder": folder.display().to_string(), "onlyLogs": only_logs }))
}

/// The files of the entry at `folder` written after its record are all logs (`*.log`), and there is one: the mod
/// rewrote its own log (`onlyLogs` of [`changed_error`], for the launcher's words). Only a hint: the record names no
/// files, so this cannot prove the others unchanged; the refusal and its way out stay the same.
fn only_logs_newer(folder: &Path) -> bool {
    let Ok(recorded) = std::fs::metadata(record_path(folder)).and_then(|m| m.modified()) else { return false };
    let Ok(files) = crate::hash::dir_records(folder) else { return false };
    let mut newer = files.iter().filter(|f| std::fs::metadata(folder.join(&f.path)).and_then(|m| m.modified()).is_ok_and(|t| t > recorded)).peekable();
    newer.peek().is_some() && newer.all(|f| crate::settings_files::is_log(&f.path))
}

/// Takes over a Library entry whose files were changed in its folder (a player edited its `mod.json`): the folder must
/// still be a mod of its kind Kiln can read, with the same id. Its files get their new hash and move to their own entry
/// (`<version>+<hash8>`, the version its manifest gives now) with a new record (name, version, side read from the
/// manifest again), every profile that listed the old entry lists the new one, and the move is kept as
/// [`migrate_identities`] keeps one ([`moved_to`]). Refused (GameRunning) while a game, or a server that may read the
/// entry, runs; Busy while a cook of it runs. Files that were not changed are taken over as they are (`to == from`).
/// The player's choice, never made on its own: the launcher offers it ("Use the changed files").
pub fn take_over(dirs: &DataDirs, r: &LibraryRef) -> Result<TakenOver> {
    let mut finder = crate::proc::Finder::default();
    take_over_with(dirs, r, &mut |dir, exe| finder.check(dir, exe))
}

/// [`take_over`] with the process lookup given (`find(game folder, exe name)`), for tests.
pub fn take_over_with(dirs: &DataDirs, r: &LibraryRef, find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>)
                      -> Result<TakenOver> {
    let _asked = crate::give_way::ask(&dirs.root);
    let folder = Guard::folder(dirs, r)?;
    let rec = record(dirs, r)?;
    let shown = |rec: &ImportRecord| rec.name.clone().filter(|n| !n.trim().is_empty()).unwrap_or_else(|| rec.id.clone());
    Guard::read(dirs, &mut *find)?.refuse_while_running(dirs, r)?;
    // a cook of a Kiln mod in its Library folder writes there, and is why it may read as changed right now
    let _cook = if r.kind == ModKind::Kiln {
        Some(crate::state::lock_cook_folder(&folder, std::time::Duration::ZERO, &|| false,
            &format!("Kiln is cooking {} right now: wait until that is done, then try again.", shown(&rec)))?)
    } else { None };
    let hash = recorded_hash(&folder, &rec)?;
    if hash == rec.hash {
        return Ok(TakenOver { from: r.clone(), to: r.clone(), name: shown(&rec), note: None });
    }
    let to_rec = record_of_changed(&folder, &rec, hash)?;
    let to = LibraryRef { kind: r.kind, id: to_rec.id.clone(), version: to_rec.version.clone(), hash: to_rec.hash.clone() };
    let name = shown(&to_rec);
    let Some(left) = move_entry(dirs, &folder, &rec, to_rec, None, &mut *find)? else {
        return Err(Error::new(ErrorCode::Busy, format!("{name}: its new Library entry is in use right now (a game, a server or a cook reads it). Try again when it is done.")));
    };
    let note = match left {
        Left::Nothing => None,
        Left::ChangedAgain => Some(format!("{name}'s folder changed again while Kiln took it over: the newer files stay in {}, and it reads as changed again. Use the changed files once more to take those too.",
            folder.display())),
        Left::Clash(why) => Some(format!("{name} uses the changed files now, but its old folder was kept: {why}")),
        Left::Stays(why) => Some(format!("{name} uses the changed files now, but its old folder could not be removed ({why}): it stays in {}, and Kiln removes it the next time it loads a profile into a game once nothing holds it open.",
            folder.display())),
        Left::Rest(rest) => Some(format!("{name} uses the changed files now. Kiln could not delete all of its old folder: what is left is in {}, and Kiln removes it the next time it loads a profile into a game (or delete it yourself).",
            rest.display())),
    };
    Ok(TakenOver { from: r.clone(), to, name, note })
}

fn source_of(path: &Path, kind: &str) -> ImportSource {
    ImportSource { kind: kind.into(), from: path.display().to_string(), packaged_for: None }
}

fn semverish(v: &str) -> bool {
    crate::semver::SemVersion::parse(v).is_ok()
}

/// Keep legacy fallback identities when valid; a numeric slug like "001" needs a nonnumeric prefix.
pub(crate) fn fallback_version(version: &str) -> String {
    let slug = id_from_name(version);
    let legacy = format!("0.0.0-{slug}");
    if semverish(&legacy) { legacy } else { format!("0.0.0-import-{slug}") }
}

/// Imports a mod folder made for CharosDX's dinput8.dll loader ([`native_folder_dlls`]) as one native mod.
fn import_native_folder(dirs: &DataDirs, d: &Detected, src: &Path, dlls: Vec<String>, from: &ImportSource, report: &mut ImportReport)
    -> Result<()> {
    let staging_parent = dirs.library();
    let now = crate::util::now_rfc3339();
    // a mod folder made for CharosDX's dinput8.dll loader: native/*.dll, loaded by Kiln from the Library folder
    // in the loader's order, on the game and on servers alike (the loader ran wherever it was put, and each DLL
    // decides for itself what it does on a dedicated server)
    let tmp = TempDir::scratch(&staging_parent, "import")?;
    let work = tmp.path().join("m");
    let mut size = copy_mod_tree(src, &work)?;
    if crate::hash::dirhash(&work)? != crate::hash::dirhash(src)? {
        return Err(Error::new(ErrorCode::HashMismatch, "It changed while it was imported."));
    }
    // the folder as the drop names it: an archive's top is the archive without its extension and version, as its id
    // ([`own_name`]). Never Kiln's unpack folder (`src`), whose name would change the generated native.json, and with it
    // the entry's hash, on every import; nor the archive's file name, by which the same download saved twice
    // (`Name 1.0 (1).zip`) or as a .7z would be a second entry of the same id and version.
    let label = Path::new(&d.path);
    let shown = match archive_name(label).filter(|_| label.is_file() && is_archive(label)) {
        Some(n) => package_stem(&n).to_string(),
        None => file_name(label),
    };
    let id = d.id.clone().unwrap_or_else(|| id_from_name(&shown));
    let name = d.name.clone().unwrap_or_else(|| shown.clone());
    let version = d.version.clone().filter(|v| semverish(v)).unwrap_or_else(|| "0.0.0".into());
    // its own loader would have run it from <game>\mods\<mod>\native: say where its settings and logs are now
    report.note(&d.path, format!("{name}: Kiln loads {} from the mod's folder in Kiln's Library, so the settings and logs it \
        writes beside its DLL (config.ini, debug.log) are there, not in the game's mods folder", dlls.join(", ")));
    let manifest = serde_json::json!({
        "format": 1, "id": id, "name": name, "version": version,
        "description": format!("Generated by Kiln from {}'s mod.json and its native folder (a mod made for CharosDX's \
            dinput8.dll loader, which loads mods\\<mod>\\native\\*.dll)", shown),
        "side": "both", "dlls": dlls, "phase": "early",
    });
    let mut body = serde_json::to_string_pretty(&manifest)?;
    body.push('\n');
    size += body.len() as u64;
    std::fs::write(work.join(crate::manifest::NATIVE_MANIFEST), body).map_err(io(&work, "writing"))?;
    let hash = crate::hash::dirhash(&work)?;
    let rec = ImportRecord { content_hash: None, format: 1, kind: ModKind::Native, id, version, hash, imported: now, source: Some(from.clone()), size,
        name: Some(name), side: Some(Side::Both), clients: Some(Clients::default_for(Side::Both)), file: None, manifest_id: None,
        game_folder: None, loader_part: None, addon_for: None };
    commit(dirs, &work, rec, report)
}

/// Puts the mod.json of an EMF download's `mods/<id>/` (the `split`) into `work`, the copy of its `game/emf/mods/<id>/`: the
/// DLL's folder and that mod.json are one EMF mod folder, as EMF's installer would have made it. Replaces a mod.json
/// of the DLL's folder that is no EMF manifest. -> `size` with the file's.
fn merge_emf_manifest(split: &EmfSplit, work: &Path, size: u64) -> Result<u64> {
    let from = split.manifest_dir.join(EMF_MANIFEST);
    let meta = std::fs::symlink_metadata(&from).map_err(io(&from, "reading"))?;
    if crate::quick::import_is_link(&meta) || !meta.is_file() {
        return Err(Error::new(ErrorCode::Refused, format!("{}: not a regular file", from.display())));
    }
    let mut size = size;
    for e in std::fs::read_dir(work).map_err(io(work, "reading"))?.flatten() {
        if e.file_name().to_string_lossy().eq_ignore_ascii_case(EMF_MANIFEST) && e.path().is_file() {
            size = size.saturating_sub(e.metadata().map(|m| m.len()).unwrap_or(0));
            std::fs::remove_file(e.path()).map_err(io(&e.path(), "removing"))?;
        }
    }
    let to = work.join(EMF_MANIFEST);
    let n = std::fs::copy(&from, &to).map_err(io(&to, "copying to"))?;
    crate::util::make_writable(&to).map_err(io(&to, "making writable"))?;
    Ok(size + n)
}

pub(crate) type PackageSizes = std::collections::BTreeMap<PathBuf, u64>;

struct ImportRoot<'a> {
    label: &'a Path,
    real: &'a Path,
    package_size: Option<u64>,
    before_unpack: Option<crate::data_folder::Space>,
}

/// Imports one detected item (folder or DLL) into the library.
fn import_item(dirs: &DataDirs, d: &Detected, src: &Path, root: &ImportRoot<'_>, from: &ImportSource, report: &mut ImportReport, progress: &mut dyn Progress) -> Result<()> {
    let base_real = root.real;
    let staging_parent = dirs.library();
    std::fs::create_dir_all(&staging_parent).map_err(io(&staging_parent, "creating"))?;
    if d.kind == DetectKind::Kiln && src.is_file() && crate::mod_package::is_package(src) {
        let reserved = if src == base_real { root.package_size } else { None };
        return crate::mod_package::import(dirs, src, from, report, progress, reserved);
    }
    let now = crate::util::now_rfc3339();
    let skip = |report: &mut ImportReport, why: String| report.skipped.push(Skipped { path: d.path.clone(), reason: why });
    match d.kind {
        DetectKind::Kiln | DetectKind::Native | DetectKind::Emf if src.is_dir() => {
            let kind = match d.kind {
                DetectKind::Kiln => ModKind::Kiln,
                DetectKind::Native => ModKind::Native,
                _ => ModKind::Emf,
            };
            let (id, version) = (d.id.clone().unwrap_or_default(), d.version.clone().unwrap_or_default());
            // Kiln's own kinds keep the strict id: their manifests are Kiln's contract (engine mods get a Kiln id made from
            // theirs, engine_mods::import_engine_mod)
            if !crate::manifest::is_mod_id(&id) {
                let file = match kind { ModKind::Kiln => "kiln.mod.json", ModKind::Native => "native.json", _ => "mod.json" };
                skip(report, format!("{file} gives the id {id:?}, which is not a Kiln mod id (lower case letters, digits, . _ -, at most 64): the author has to change it"));
                return Ok(());
            }
            let tmp = TempDir::scratch(&staging_parent, "import")?;
            let work = tmp.path().join("m");
            // A Kiln mod is known by its identity, which leaves its cook outputs (assets/cooked) out. No hash covers
            // them, so they are not imported either: a file there is made on this PC by a cook, never taken from a
            // folder or an archive (a modpack that carries one is refused: modpack::verify).
            let (mut size, cooked_left_out) = if kind == ModKind::Kiln {
                copy_kiln_tree(src, &work, if src == base_real { root.before_unpack } else { None })?
            } else {
                (copy_mod_tree(src, &work)?, false)
            };
            if cooked_left_out {
                report.note(&d.path, format!("{}: its cooked files (assets/cooked) were left out. They are made on each PC from its own game, never shipped: cook the mod on this one (kiln cook).",
                    d.name.clone().or_else(|| d.id.clone()).unwrap_or_else(|| d.path.clone())));
            }
            let mut hash = crate::hash::of_mod(kind, &work)?;
            let source_hash = crate::hash::of_mod(kind, src)?;
            if hash != source_hash {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{}: changed while it was imported", src.display())));
            }
            // an EMF mod whose DLL folder (game/emf/mods/<id>) has no mod.json of EMF's: the mod.json is the one of
            // mods/<id> in the same download (detect_folder_at), and the copy is EMF's own folder layout
            if d.kind == DetectKind::Emf && emf_manifest(src).is_none() && !is_emf_lua(src) && let Some(split) = emf_split_for_game_dir(src, usize::MAX) {
                size = merge_emf_manifest(&split, &work, size)?;
                hash = crate::hash::of_mod(kind, &work)?;
            }
            let (side, clients) = match kind {
                ModKind::Kiln => crate::manifest::read_kiln(&work).map(|m| (Some(m.side), Some(m.clients))).unwrap_or((None, None)),
                ModKind::Native => crate::manifest::read_native(&work)
                    .map(|m| (Some(m.side), Some(m.clients.unwrap_or(Clients::default_for(m.side)))))
                    .unwrap_or((None, None)),
                ModKind::Emf => crate::engine_mods::manifest_side(&work),
                _ => (None, None),
            };
            let version = if semverish(&version) { version.trim().to_string() } else { fallback_version(&version) };
            let mut rec = ImportRecord { content_hash: None, format: 1, kind, id, version, hash, imported: now, source: Some(from.clone()), size, name: d.name.clone(), side, clients, file: None, manifest_id: None, game_folder: None, loader_part: None, addon_for: None };
            // a packaged mod's Library folder (kiln.mod.json, its icons and <id>.kiln: what Crucible stores, unzipped) is
            // that package, as a .kiln import makes it; never a folder mod whose DLL is inside the package (KR-T6WX)
            if kind == ModKind::Kiln && let crate::mod_package::Unnamed::Package { file, content_hash } = crate::mod_package::unnamed(&work, &rec) {
                rec.file = Some(file);
                rec.content_hash = Some(content_hash);
            }
            commit(dirs, &work, rec, report)
        }
        DetectKind::Plugin => {
            let tmp = TempDir::scratch(&staging_parent, "import")?;
            let work = tmp.path().join("m");
            std::fs::create_dir_all(&work).map_err(io(&work, "creating"))?;
            let file = src.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| "plugin.dll".into());
            let size = std::fs::copy(src, work.join(&file)).map_err(io(src, "copying"))?;
            let (hash, _) = crate::hash::sha256_file(&work.join(&file))?;
            let id = d.id.clone().unwrap_or_else(|| id_from_name(&file));
            let rec = ImportRecord { content_hash: None, format: 1, kind: ModKind::Plugin, id, version: d.version.clone().unwrap_or("0.0.0".into()), hash, imported: now,
                source: Some(from.clone()), size, name: Some(file.clone()), side: None, clients: None, file: Some(file), manifest_id: None,
                game_folder: None, loader_part: None, addon_for: None };
            commit(dirs, &work, rec, report)
        }
        DetectKind::BareDll if src.is_dir() => {
            if let Some(dlls) = native_folder_dlls(src) {
                return import_native_folder(dirs, d, src, dlls, from, report);
            }
            // a plain DLL mod with the files it reads: the folder is one native mod, its DLL listed in a generated native.json
            let dlls = survey_dlls(src);
            let Some(dll) = package_dll(src, &dlls) else {
                skip(report, "no single DLL mod in this folder".into());
                return Ok(());
            };
            let file = file_name(&dll);
            let proxy = crate::quick::read_in_memory(&dll).ok().and_then(|b| crate::pe::parse(&b).ok()).is_some_and(|i| i.exports.iter().any(|x| x == crate::pe::DINPUT8_EXPORT));
            let tmp = TempDir::scratch(&staging_parent, "import")?;
            let work = tmp.path().join("m");
            let mut size = copy_mod_tree(src, &work)?;
            if crate::hash::dirhash(&work)? != crate::hash::dirhash(src)? {
                return Err(Error::new(ErrorCode::HashMismatch, "It changed while it was imported."));
            }
            let id = d.id.clone().unwrap_or_else(|| id_from_name(&file));
            let name = d.name.clone().unwrap_or_else(|| file.clone());
            if has_package_data(src, &dll) {
                // Kiln does not put the files into the game folder: say where they are, so a mod that looks for them
                // there is not a mystery
                report.note(&d.path, format!("{name} is a DLL mod with files: Kiln loads {file} from its own folder, with those files beside it"));
            }
            let dlls = package_chain(&work, &file, report, &d.path);
            // the DLL's own file version when it carries one, so the Library and quick::merge can tell builds apart
            let version = crate::quick::read_in_memory(&work.join(&file)).ok().and_then(|b| dll_file_version(&b)).unwrap_or_else(|| "0.0.0".into());
            let manifest = serde_json::json!({
                "format": 1, "id": id, "name": name, "version": version,
                "description": format!("Generated by Kiln from {file} and the files next to it{}", if proxy { " (a dinput8 proxy, chain-loaded in DllMain)" } else { "" }),
                "side": "client", "dlls": dlls, "phase": if proxy { "dllmain" } else { "early" },
            });
            let mut body = serde_json::to_string_pretty(&manifest)?;
            body.push('\n');
            size += body.len() as u64;
            std::fs::write(work.join(crate::manifest::NATIVE_MANIFEST), body).map_err(io(&work, "writing"))?;
            let hash = crate::hash::dirhash(&work)?;
            let rec = ImportRecord { content_hash: None, format: 1, kind: ModKind::Native, id, version, hash, imported: now, source: Some(from.clone()), size,
                name: Some(name), side: Some(Side::Client), clients: Some(Clients::Mod), file: None, manifest_id: None, game_folder: None, loader_part: None, addon_for: None };
            commit(dirs, &work, rec, report)
        }
        DetectKind::BareDll | DetectKind::Emf => {
            // a bare DLL becomes a mod folder: native.json (phase early, or dllmain for a proxy) or an EMF mod.json
            let tmp = TempDir::scratch(&staging_parent, "import")?;
            let work = tmp.path().join("m");
            std::fs::create_dir_all(&work).map_err(io(&work, "creating"))?;
            let file = src.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| "mod.dll".into());
            let (bundle_root, chained_members): (Option<PathBuf>, Option<std::collections::BTreeSet<String>>) =
                if d.kind == DetectKind::BareDll && base_real.is_dir() {
                    if d.name.as_deref() != Some(file.as_str())
                        && let Some(p) = src.parent()
                        && p.starts_with(base_real)
                        && native_bundle_proxy(p).as_deref() == Some(src)
                    {
                        (Some(p.to_path_buf()), None)
                    } else {
                        src.ancestors()
                            .skip(1)
                            .take(4)
                            .take_while(|p| p.starts_with(base_real))
                            .find_map(|p| {
                                let (cp, members) = crate::mixed_inventory::chained_companion_bundle(p)?;
                                (cp == src).then(|| (p.to_path_buf(), Some(members)))
                            })
                            .map(|(root, members)| (Some(root), members))
                            .unwrap_or((None, None))
                    }
                } else {
                    (None, None)
                };
            let bundled = bundle_root.is_some();
            let primary_rel = bundle_root
                .as_deref()
                .and_then(|root| src.strip_prefix(root).ok())
                .map(|r| r.to_string_lossy().replace('\\', "/"))
                .unwrap_or_else(|| file.clone());
            let mut size = if let Some(parent) = bundle_root.as_deref() {
                let mut size = 0;
                for e in std::fs::read_dir(parent).map_err(io(parent, "reading"))? {
                    let path = e?.path();
                    let in_chained_group = chained_members
                        .as_ref()
                        .is_some_and(|m| m.contains(&file_name(&path).to_ascii_lowercase()));
                    if !native_companion(&path, src) && !in_chained_group { continue; }
                    if std::fs::symlink_metadata(&path)?.file_type().is_symlink() {
                        return Err(Error::new(ErrorCode::Refused, "links are not allowed in a native package"));
                    }
                    let to = work.join(file_name(&path));
                    if path.is_dir() {
                        size += copy_mod_tree(&path, &to)?;
                        if crate::hash::dirhash(&path)? != crate::hash::dirhash(&to)? {
                            return Err(Error::new(ErrorCode::HashMismatch, "native companion changed while importing"));
                        }
                    } else if path.is_file() {
                        let before = crate::hash::sha256_file(&path)?.0;
                        size += std::fs::copy(&path, &to).map_err(io(&path, "copying"))?;
                        if crate::hash::sha256_file(&to)?.0 != before || crate::hash::sha256_file(&path)?.0 != before {
                            return Err(Error::new(ErrorCode::HashMismatch, "native companion changed while importing"));
                        }
                    } else {
                        return Err(Error::new(ErrorCode::Refused, "native companions must be regular files"));
                    }
                }
                for folder in native_settings_dirs(parent) {
                    let to = work.join("mods").join(file_name(&folder));
                    size += copy_mod_tree(&folder, &to)?;
                    if crate::hash::dirhash(&folder)? != crate::hash::dirhash(&to)? {
                        return Err(Error::new(ErrorCode::HashMismatch, "native settings changed while importing"));
                    }
                    report.note(&d.path, format!("{}: settings are placed in the game's mods/{} folder while this native mod is enabled", file_name(&folder), file_name(&folder)));
                }
                size
            } else {
                std::fs::copy(src, work.join(&file)).map_err(io(src, "copying"))?
            };
            let id = d.id.clone().unwrap_or_else(|| id_from_name(&file));
            // the file name, or the package's name for a package's own proxy DLL (detect_folder_at)
            let shown = d.name.clone().unwrap_or_else(|| file.clone());
            let primary_in_work = work.join(primary_rel.replace('/', std::path::MAIN_SEPARATOR_STR));
            let version = if d.kind == DetectKind::Emf { "0.0.0".to_string() } else {
                crate::quick::read_in_memory(&primary_in_work).ok().and_then(|b| dll_file_version(&b)).unwrap_or_else(|| "0.0.0".into())
            };
            let (kind, manifest_name, text) = if d.kind == DetectKind::Emf {
                (ModKind::Emf, EMF_MANIFEST, serde_json::json!({
                    "id": id, "name": file, "version": "0.0.0", "emf": 21, "dll": file,
                    "description": format!("Generated by Kiln from {file}"),
                }))
            } else {
                let proxy = crate::quick::read_in_memory(src).ok().and_then(|b| crate::pe::parse(&b).ok()).is_some_and(|i| i.exports.iter().any(|x| x == crate::pe::DINPUT8_EXPORT));
                let dlls = package_chain(&work, &primary_rel, report, &d.path);
                if bundled && has_package_data(&work, &primary_in_work) {
                    report.note(&d.path, format!("{shown}: native companion files stay beside {file}; DLLs from the package's dinput8-chain.ini are loaded by Kiln, without changing the game's chain file"));
                }
                (ModKind::Native, crate::manifest::NATIVE_MANIFEST, serde_json::json!({
                    "format": 1, "id": id, "name": shown, "version": version,
                    "description": format!("Generated by Kiln from {file}{}", if proxy { " (a dinput8 proxy, chain-loaded in DllMain)" } else { "" }),
                    "side": "client", "dlls": dlls, "phase": if proxy { "dllmain" } else { "early" },
                }))
            };
            let mut body = serde_json::to_string_pretty(&text)?;
            body.push('\n');
            size += body.len() as u64;
            std::fs::write(work.join(manifest_name), body).map_err(io(&work, "writing"))?;
            let hash = crate::hash::dirhash(&work)?;
            let rec = ImportRecord { content_hash: None, format: 1, kind, id, version, hash, imported: now, source: Some(from.clone()), size,
                name: Some(if kind == ModKind::Native { shown } else { file }), side: Some(Side::Client), clients: Some(Clients::Mod), file: None,
                manifest_id: None, game_folder: None, loader_part: None, addon_for: None };
            commit(dirs, &work, rec, report)
        }
        DetectKind::Addon if src.is_dir() => crate::addons::import(dirs, d, src, from, report),
        DetectKind::Runtime => {
            let why = if d.reason.contains("server pack") {
                "this is a Kiln server pack (Kiln runtime), not a mod: unzip it into your server folder (see KILN-SERVER-README.txt inside), or install Kiln from the Runtime or Servers page"
            } else {
                "this is a Kiln runtime, not a mod: add it on the Runtime page"
            };
            skip(report, why.into());
            Ok(())
        }
        // another engine's loader or a tool: information when Kiln has no use for it, else what the player does instead
        DetectKind::Proxy => {
            if d.engine.is_some_and(crate::engines::loader_is_note) {
                report.note(&d.path, d.reason.clone());
            } else {
                skip(report, d.reason.clone());
            }
            Ok(())
        }
        k if k.is_engine() => match crate::engines::loader_for(k) {
            Some(l) => (l.import)(&mut crate::engines::ImportCtx { dirs, detected: d, src, from, report }),
            None => {
                skip(report, d.reason.clone());
                Ok(())
            }
        },
        _ => {
            skip(report, d.reason.clone());
            Ok(())
        }
    }
}

fn import_detected(dirs: &DataDirs, d: &Detected, root: &ImportRoot<'_>, from: &ImportSource, report: &mut ImportReport,
                   progress: &mut dyn Progress, refusal: &mut Option<Error>) -> Result<()> {
    let (base_label, base_real) = (root.label, root.real);
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "canceled"));
    }
    // map the label (may be "<zip>/<entry>") back to the real path
    let real = match Path::new(&d.path).strip_prefix(base_label) {
        Ok(rest) if rest.as_os_str().is_empty() => base_real.to_path_buf(),
        Ok(rest) => base_real.join(rest),
        Err(_) => PathBuf::from(&d.path),
    };
    if !d.items.is_empty() {
        for i in &d.items {
            import_detected(dirs, i, root, from, report, progress, refusal)?;
        }
        return Ok(());
    }
    progress.report(None, &format!("importing {}", d.path));
    if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "canceled")); }
    // a client/ or server/ folder between the drop's root and the mod: which side the drop packed this copy for. A dropped
    // folder's own name counts too (the player dropped server/); an archive's file name does not.
    let mut rel = PathBuf::new();
    if base_label == base_real && let Some(n) = base_real.file_name() { rel.push(n); }
    if let Ok(rest) = Path::new(&d.path).strip_prefix(base_label) { rel.push(rest); }
    let from = &ImportSource { packaged_for: packaged_for(&rel), ..from.clone() };
    if let Err(e) = import_item(dirs, d, &real, root, from, report, progress) {
        if e.code == ErrorCode::Canceled { return Err(e); }
        if crate::quick::is_disk_space_error(&e) {
            if importing_exact() { return Err(e); }
            refusal.get_or_insert_with(|| e.clone());
        }
        report.skipped.push(Skipped { path: d.path.clone(), reason: e.message });
    }
    Ok(())
}

thread_local! {
    static EXACT: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

/// [`import`] of mods a pack or modpack names by kdh1 (an install, a server's mods): each folder goes in exactly as it
/// came. An engine mod's logs, which a plain import leaves out (`engine_mods::import_engine_mod`), stay: a pack made from
/// an entry that holds its log (imported by an older Kiln, or taken over) names the kdh1 that counted it.
pub(crate) fn import_exact(dirs: &DataDirs, paths: &[PathBuf], progress: &mut dyn Progress) -> Result<ImportReport> {
    import_scoped(dirs, paths, progress, true, PackageSizes::new())
}

// A plain import nested in a progress callback must not inherit the caller's exact mode.
fn import_scoped(dirs: &DataDirs, paths: &[PathBuf], progress: &mut dyn Progress, exact: bool, reserved: PackageSizes) -> Result<ImportReport> {
    struct Reset(bool);
    impl Drop for Reset {
        fn drop(&mut self) { EXACT.with(|e| e.set(self.0)); }
    }
    let _reset = Reset(EXACT.with(|e| e.replace(exact)));
    import_inner(dirs, paths, progress, reserved)
}

/// Inside [`import_exact`].
pub(crate) fn importing_exact() -> bool {
    EXACT.with(std::cell::Cell::get)
}

/// What the caller of an import knows that the imported files do not say ([`with_import_hints`]). An add-on's folder
/// (crate::addons) names no title or version of its own.
#[doc(hidden)]
#[derive(Debug, Clone, Default)]
pub struct ImportHints {
    /// A Nexus Mods install: the mod page's title.
    pub title: Option<String>,
    /// A Nexus Mods install: the file's version.
    pub version: Option<String>,
    /// A pack or modpack ([`import_exact`]): the version (in the ref) and name it recorded for each entry, by kind, id
    /// and hash, so the entry is the one its profile names.
    pub entries: Vec<(LibraryRef, Option<String>)>,
}

thread_local! {
    static HINTS: std::cell::RefCell<ImportHints> = std::cell::RefCell::new(ImportHints::default());
}

/// Runs `f` (an import) with `hints`; the ones before are back afterwards.
#[doc(hidden)]
pub fn with_import_hints<T>(hints: ImportHints, f: impl FnOnce() -> T) -> T {
    struct Reset(Option<ImportHints>);
    impl Drop for Reset {
        fn drop(&mut self) { if let Some(h) = self.0.take() { HINTS.with(|x| *x.borrow_mut() = h); } }
    }
    let _reset = Reset(Some(HINTS.with(|x| std::mem::replace(&mut *x.borrow_mut(), hints))));
    f()
}

/// The hints of the import running on this thread ([`with_import_hints`]).
pub(crate) fn import_hints() -> ImportHints {
    HINTS.with(|x| x.borrow().clone())
}

pub fn import(dirs: &DataDirs, paths: &[PathBuf], progress: &mut dyn Progress) -> Result<ImportReport> {
    import_reserved(dirs, paths, progress, PackageSizes::new())
}

pub(crate) fn import_reserved(dirs: &DataDirs, paths: &[PathBuf], progress: &mut dyn Progress, reserved: PackageSizes) -> Result<ImportReport> {
    import_scoped(dirs, paths, progress, false, reserved)
}

fn note_user_data(d: &Detected, report: &mut ImportReport) {
    if d.kind != DetectKind::Unknown {
        return;
    }
    let Some(inv) = &d.inventory else { return };
    for c in &inv.components {
        if c.role == crate::mixed_inventory::ComponentRole::UserData {
            report.note(
                &d.path,
                format!("{}: non-mod user data folder (preserved, never imported as a mod)", c.path),
            );
        }
    }
}

fn import_inner(dirs: &DataDirs, paths: &[PathBuf], progress: &mut dyn Progress, reserved: PackageSizes) -> Result<ImportReport> {
    let mut report = ImportReport::default();
    // A bad item must not hide completed imports or keep a smaller sibling from fitting.
    // Preserve the structured refusal when nothing went in, and keep exact installs strict.
    let mut refusal = None;
    let batch = paths.len() > 1 && !importing_exact();
    for p in paths {
        if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "canceled")); }
        if is_archive(p) && p.is_file() {
            if crate::quick::import_is_link(&std::fs::symlink_metadata(p)?) {
                return Err(Error::new(ErrorCode::Refused, "Links are not mod imports."));
            }
            std::fs::create_dir_all(dirs.library()).map_err(io(&dirs.library(), "creating"))?;
            progress.report(None, &format!("unpacking {}", file_name(p)));
            if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "canceled")); }
            // the archive's digest, taken before it is unpacked: what update checks compare a release with
            let digest = crate::hash::sha256_file_with(p, progress).ok().map(|x| x.0);
            if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled.")); }
            // Only selected mods need a Library copy. The staging check below accounts
            // for the scratch space that is still in use while copying a loose folder.
            let initial = crate::fetch::space(&dirs.library());
            let tmp = match unpack_for(p, &dirs.library(), 1, progress) {
                Ok(t) => t,
                // an archive Kiln can't open (a rar without a tool, a password, a damaged file) is left out with
                // its reason, and the other paths still go
                Err(e) if matches!(e.code, ErrorCode::Unsupported | ErrorCode::Parse) => {
                    report.skipped.push(Skipped { path: p.display().to_string(), reason: e.message });
                    continue;
                }
                Err(e) if batch && !matches!(e.code, ErrorCode::Canceled | ErrorCode::ConsentRequired) => {
                    refusal.get_or_insert_with(|| e.clone());
                    report.skipped.push(Skipped { path: p.display().to_string(), reason: e.message });
                    continue;
                }
                Err(e) => return Err(e),
            };
            let mut d = detect_folder_at(tmp.path(), 0, archive_name(p).as_deref(), None);
            relabel(&mut d, tmp.path(), p);
            note_user_data(&d, &mut report);
            let from = source_of(p, if d.kind == DetectKind::Modpack { "modpack" } else { "file" });
            if d.kind == DetectKind::Unknown && d.items.is_empty() {
                report.skipped.push(Skipped { path: d.path.clone(), reason: d.reason.clone() });
                continue;
            }
            let (imported, existing) = (report.imported.len(), report.existing.len());
            let root = ImportRoot { label: p, real: tmp.path(), package_size: None, before_unpack: initial };
            import_detected(dirs, &d, &root, &from, &mut report, progress, &mut refusal)?;
            // Update checks: every entry this archive gave is bound to the archive's digest (updates::receipt). A
            // modpack is not the archive a mod was released as. The import stands whether or not this can be written.
            if d.kind != DetectKind::Modpack
                && let Some(sha256) = &digest
            {
                let refs: Vec<LibraryRef> = report.imported[imported..].iter().chain(&report.existing[existing..]).cloned().collect();
                let _ = crate::updates::receipt::capture_archive(dirs, &refs, sha256);
            }
        } else {
            // Note: .kiln packages are not unpacked as archives (archive_kind excludes .kiln) and
            // record their package SHA-256 receipt inside mod_package::import.
            let d = match detect_progress(p, None, &dirs.library(), progress) {
                Ok(d) => d,
                Err(e) if batch && (crate::mod_package::is_package(p) || e.detail.as_ref().is_some_and(|d| d.get("importLimit").is_some())) && !matches!(e.code, ErrorCode::Canceled | ErrorCode::ConsentRequired) => {
                    refusal.get_or_insert_with(|| e.clone());
                    report.skipped.push(Skipped { path: p.display().to_string(), reason: e.message });
                    continue;
                }
                Err(e) => return Err(e),
            };
            note_user_data(&d, &mut report);
            let from = source_of(p, if p.is_dir() { "folder" } else { "file" });
            if d.kind == DetectKind::Unknown && d.items.is_empty() {
                report.skipped.push(Skipped { path: d.path.clone(), reason: d.reason.clone() });
                continue;
            }
            let root = ImportRoot { label: p, real: p, package_size: reserved.get(p).copied(), before_unpack: None };
            import_detected(dirs, &d, &root, &from, &mut report, progress, &mut refusal)?;
        }
    }
    if report.imported.is_empty() && report.existing.is_empty() && let Some(e) = refusal { return Err(e); }
    let taken: Vec<LibraryRef> = report.imported.iter().chain(&report.existing).cloned().collect();
    report.outside = crate::outside_mods::among(dirs, &taken);
    progress.report(Some(1.0), &format!("{} imported, {} already there, {} skipped", report.imported.len(), report.existing.len(), report.skipped.len()));
    Ok(report)
}

#[doc(hidden)]
pub fn records(dirs: &DataDirs, kind: ModKind) -> Vec<(PathBuf, ImportRecord)> {
    let mut out = Vec::new();
    for idd in std::fs::read_dir(kind_dir(dirs, kind)).into_iter().flatten().flatten() {
        for f in std::fs::read_dir(idd.path()).into_iter().flatten().flatten() {
            let p = f.path();
            if p.extension().is_some_and(|x| x == "json")
                && let Ok(Some(mut rec)) = crate::util::read_json::<ImportRecord>(&p)
            {
                let folder = p.with_extension("");
                if folder.is_dir() {
                    heal_unnamed_package(dirs, &folder, &mut rec);
                    out.push((folder, rec));
                }
            }
        }
    }
    out
}

fn read_manifest_json(kind: ModKind, folder: &Path) -> Option<serde_json::Value> {
    let file = match kind {
        ModKind::Kiln => crate::manifest::KILN_MANIFEST,
        ModKind::Native => crate::manifest::NATIVE_MANIFEST,
        ModKind::Emf => EMF_MANIFEST,
        ModKind::Plugin => return None,
        _ => return crate::engine_mods::manifest_json(folder),
    };
    crate::jsonc::parse(&crate::manifest::read_text(&folder.join(file)).ok()?).ok()
}

/// The name an entry is listed under: its record's. An entry Kiln imported from an archive's top before it named such a
/// mod after the archive (0.2.0-dev.33.18) was recorded under Kiln's unpack folder (`.kiln-unpack-<random>`, a name the
/// player never saw): it is listed under the archive's name without its version, as an import names it now. Its id
/// stays (profiles, servers and packs name it); the same archive added again is an entry under the archive's id.
fn shown_name(rec: &ImportRecord) -> Option<String> {
    let name = rec.name.clone()?;
    if !is_unpack_folder_name(&name) {
        return Some(name);
    }
    let from = rec.source.as_ref().filter(|s| s.kind == "file").map(|s| Path::new(&s.from));
    from.filter(|p| is_archive(p)).and_then(|p| archive_name(p)).map(|n| package_stem(&n).to_string())
        .filter(|n| !n.trim().is_empty()).or(Some(name))
}

pub fn list(dirs: &DataDirs, kind: Option<ModKind>) -> Result<Vec<LibraryEntry>> {
    let kinds: Vec<ModKind> = match kind {
        Some(k) => vec![k],
        None => ModKind::ALL.to_vec(),
    };
    let mut out: Vec<LibraryEntry> = Vec::new();
    // the earlier versions kept for a roll back (crate::kept): listed after the others, so nothing picks one by default
    let kept = crate::kept::info(dirs);
    let pages = crate::outside_mods::nexus_pages(dirs);
    for k in kinds {
        let mut by_id: std::collections::BTreeMap<String, Vec<(PathBuf, ImportRecord)>> = Default::default();
        for (folder, rec) in records(dirs, k) {
            // what a take-over left behind while something still read it: a copy of its files is the new entry, and it
            // goes at the next activation (migrate_identities); not a version to list
            if taken_over_leftover(&folder, &rec) {
                continue;
            }
            by_id.entry(rec.id.clone()).or_default().push((folder, rec));
        }
        for (id, mut versions) in by_id {
            let is_kept = |rec: &ImportRecord| kept.contains_key(&crate::kept::info_key(k, &id, &rec.hash));
            versions.sort_by(|a, b| is_kept(&a.1).cmp(&is_kept(&b.1))
                .then_with(|| crate::bundle::compare_versions(&b.1.version, &a.1.version)).then_with(|| b.1.imported.cmp(&a.1.imported)));
            let name = versions.first().and_then(|v| shown_name(&v.1)).unwrap_or_else(|| id.clone());
            let kept_of = |hash: &str| kept.get(&crate::kept::info_key(k, &id, hash)).cloned();
            let versions = versions
                .into_iter()
                .map(|(folder, r)| {
                    let manifest = read_manifest_json(k, &folder);
                    // Only re-open a manifest with a declaration. The reader also validates packaged library mirrors
                    // and rejects duplicate settingsFor keys that the display JSON could no longer distinguish.
                    let settings_for = if k == ModKind::Kiln && manifest.as_ref().is_some_and(|m| m.get("settingsFor").is_some()) {
                        crate::manifest::read_kiln(&folder).ok().filter(|m| m.id == id).and_then(|m| m.settings_for)
                    } else { None };
                    let outside = if r.addon_for.is_some() {
                        None
                    } else {
                        let ids: Vec<&str> = std::iter::once(id.as_str()).chain(r.manifest_id.as_deref()).collect();
                        let page = pages.get(&(k, id.clone(), r.hash.clone())).copied();
                        crate::outside_mods::recognise(k, &ids, Some(&folder), page).map(str::to_string)
                    };
                    LibraryVersion {
                        outside,
                        settings_for,
                        companion: None,
                        kept: kept_of(&r.hash),
                        changed: changed_on_disk(&folder, &r),
                        manifest,
                        manifest_id: r.manifest_id,
                        version: r.version,
                        hash: r.hash,
                        content_hash: r.content_hash,
                        folder,
                        imported: r.imported,
                        side: r.side,
                        clients: r.clients,
                        size: r.size,
                        source: r.source,
                        loader_part: r.loader_part,
                        addon_for: r.addon_for,
                    }
                })
                .collect();
            out.push(LibraryEntry { kind: k, id, name, versions });
        }
    }
    if kind.is_none() {
        crate::companions::link(&mut out);
    }
    Ok(out)
}

/// The import record of a library entry (an old one of a packaged mod healed: [`heal_unnamed_package`]).
pub fn record(dirs: &DataDirs, r: &LibraryRef) -> Result<ImportRecord> {
    let folder = checked_entry(dirs, r)?;
    let mut rec = crate::util::read_json::<ImportRecord>(&record_path(&folder))?
        .filter(|rec| rec.format == 1 && rec.kind == r.kind && rec.id == r.id && rec.version == r.version && rec.hash == r.hash)
        .ok_or_else(|| Error::not_found(format!("{} {} {} is not in the library", r.kind.as_str(), r.id, r.version)))?;
    heal_unnamed_package(dirs, &folder, &mut rec);
    Ok(rec)
}

/// The record of a packaged mod (`.kiln`) that a launcher before 0.2.0-dev.32.23 imported as a folder (KR-T6WX: no
/// `file`, no `contentHash`) names its package from now on: written back once, so every reader (a profile, a pack, a
/// server, the boot snapshot) takes the package and no profile names its metadata folder as a mod folder. Only a folder
/// that is exactly the package's Library folder is healed ([`crate::mod_package::unnamed`]); every other shape (another
/// kind, a folder with a DLL too, a missing folder, changed files) is left as it is and said once in launcher.log. When
/// the record cannot be written (a read-only data folder) the heal still holds for this run. The write replaces the
/// record whole (an exclusive temporary file renamed over it), and only while the record on disk is still the one read:
/// what another writer put there meanwhile (a re-import that learned something, another launcher's heal) is never undone.
fn heal_unnamed_package(dirs: &DataDirs, folder: &Path, rec: &mut ImportRecord) {
    use crate::filecache::FileKey;
    use crate::mod_package::Unnamed;
    type Key = (Option<FileKey>, Option<FileKey>);
    type Seen = std::collections::HashMap<PathBuf, (Key, Unnamed)>;
    // what each record was found to be, while it and its folder stay as they are: the folder is looked at once
    static SEEN: std::sync::Mutex<Option<Seen>> = std::sync::Mutex::new(None);
    let seen = || SEEN.lock().unwrap_or_else(|e| e.into_inner());
    if rec.file.is_some() || rec.kind == ModKind::Plugin {
        return;
    }
    let path = record_path(folder);
    let key = (FileKey::of(&path), FileKey::of(folder));
    let known = |s: &Option<Seen>, key: &Key| s.as_ref().and_then(|m| m.get(&path)).filter(|(k, _)| k == key).map(|(_, u)| u.clone());
    if let Some(found) = known(&*seen(), &key) {
        if let Unnamed::Package { file, content_hash } = found {
            rec.file = Some(file);
            rec.content_hash = Some(content_hash);
        }
        return;
    }
    // looked at outside the lock (it may hash and stage a package): another thread may do the same meanwhile
    let found = crate::mod_package::unnamed(folder, rec);
    let read = rec.clone();
    if let Unnamed::Package { file, content_hash } = &found {
        rec.file = Some(file.clone());
        rec.content_hash = Some(content_hash.clone());
    }
    // what is written and said, once: under the lock, and only while the record on disk is the one read
    let mut s = seen();
    if known(&*s, &key).is_some() {
        return;
    }
    let entry = format!("{} {} {}", rec.kind.as_str(), rec.id, rec.version);
    let mut key = key;
    match &found {
        Unnamed::Folder => {}
        Unnamed::Package { file, .. } => {
            if crate::util::read_json::<ImportRecord>(&path).ok().flatten().as_ref() != Some(&read) {
                // changed since it was read (another launcher healed it, an import learned something): read again next time
                return;
            }
            let written = crate::durable::json(&path, &*rec, &[folder.to_path_buf()]);
            crate::logs::launcher_event(dirs, "library", &match &written {
                Ok(()) => format!("{entry}: its import record, written by a launcher that did not know .kiln packages, now names \
                    its package {file}: profiles name the package, not its folder ({})", folder.display()),
                Err(e) => format!("{entry}: its import record names no package although its folder holds {file}; used as the \
                    package, but the record could not be written ({}): {}", e.message, folder.display()),
            });
            // healed and written: the record names the file now, its next read stops above; not written: this run uses
            // the package all the same, and says so once
            key.0 = FileKey::of(&path);
        }
        Unnamed::Unclear(why) => {
            crate::logs::launcher_event(dirs, "library", &format!("{entry}: its import record names no file and is left as it is: \
                {why} ({})", folder.display()));
        }
    }
    s.get_or_insert_with(Default::default).insert(path, (key, found));
}

/// The package an enabled profile entry of the Kiln entry at `folder` names (`<id>.kiln` in that folder), None for a
/// folder mod. A record that does not name the package of a folder that cannot run as a folder mod without it
/// ([`crate::mod_package::package_only`]: [`record`] could not heal it), or that says `contentHash` without `file`, is
/// refused: the folder would be written into the profile, and Kiln.Host would look for the mod's DLL beside the package
/// (KR-T6WX). The player is told what to do instead. A switched-off entry is never loaded: [`crate::mod_package::payload`].
pub(crate) fn profile_payload<'a>(folder: &Path, rec: &'a ImportRecord) -> Result<Option<&'a str>> {
    if let Some(name) = crate::mod_package::payload(rec) {
        return Ok(Some(name));
    }
    if rec.kind != ModKind::Kiln || !(rec.content_hash.is_some() || crate::mod_package::package_only(folder, &rec.id)) {
        return Ok(None);
    }
    let file = crate::mod_package::filename(&rec.id);
    let why = match crate::mod_package::unnamed(folder, rec) {
        crate::mod_package::Unnamed::Unclear(why) => why,
        _ => "the record does not name it".into(),
    };
    let shown = format!("{} {}", rec.name.clone().filter(|n| !n.trim().is_empty()).unwrap_or_else(|| rec.id.clone()), rec.version);
    Err(Error::new(ErrorCode::Refused, format!(
        "{shown} was not put into the game's profile: it is a packaged mod ({file}), and Kiln cannot use its Library entry as \
         that package ({why}). Remove {shown} from the Library, then install the pack again or add the mod again. ({})",
        folder.display()))
        .with_detail(serde_json::json!({ "libraryEntry": LibraryRef { kind: rec.kind, id: rec.id.clone(), version: rec.version.clone(), hash: rec.hash.clone() },
            "folder": folder.display().to_string(), "package": file })))
}

/// The real release a local DLL replacement was based on. Local builds keep the release's version line,
/// but must never acquire a provider receipt claiming these patched bytes came from that provider.
pub(crate) fn replacement_base(source: Option<&ImportSource>) -> Option<LibraryRef> {
    source.filter(|s| s.kind == "replaced-dll").and_then(|s| serde_json::from_str(&s.from).ok())
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReplacedDll {
    pub entry: LibraryRef,
    pub notices: Vec<String>,
}

/// Replace one DLL of a native Library mod, retaining its identity and profile position. `confirmed` acknowledges
/// the filename/kind warnings returned with `detail.replaceDllConfirmation`. Uses the ordinary kept transaction.
pub fn replace_dll(dirs: &DataDirs, profile_id: &str, from: &LibraryRef, file: &Path, confirmed: bool) -> Result<ReplacedDll> {
    let _one = crate::quick::lock(dirs)?;
    if from.kind != ModKind::Native {
        return Err(Error::invalid("Replace DLL is available for native DLL mods only."));
    }
    crate::quick::validate_import_path(file)?;
    if !file.is_file() || !file.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll")) {
        return Err(Error::invalid("Choose one .dll file."));
    }
    let bytes = crate::quick::read_in_memory(file)?;
    if !crate::pe::is_pe64_dll(&bytes) { return Err(Error::invalid("Choose a 64-bit Windows DLL.")); }
    let folder = path_of(dirs, from)?;
    crate::quick::validate_import_path(&folder)?;
    let mut rec = record(dirs, from)?;
    if recorded_hash(&folder, &rec)? != from.hash { return Err(changed_error(from, &folder)); }
    let mut dlls = Vec::new();
    let mut pending = vec![folder.clone()];
    while let Some(dir) = pending.pop() {
        for e in std::fs::read_dir(dir)? {
            let e = e?;
            if e.file_name().to_string_lossy().starts_with('.') { continue; }
            if e.file_type()?.is_dir() { pending.push(e.path()); }
            else if e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("dll")) { dlls.push(e.path()); }
        }
    }
    dlls.sort();
    let name = file_name(file);
    let matching: Vec<_> = dlls.iter().filter(|p| file_name(p).eq_ignore_ascii_case(&name)).collect();
    let target = match matching.as_slice() {
        [one] => (*one).clone(),
        [] if dlls.len() == 1 => dlls[0].clone(),
        _ => return Err(Error::invalid(format!("Choose a DLL matching exactly one file in this package: {}.",
            dlls.iter().map(|p| p.strip_prefix(&folder).unwrap().display().to_string()).collect::<Vec<_>>().join(", ")))),
    };
    let rel = target.strip_prefix(&folder).map_err(|_| Error::invalid("DLL escapes its package."))?;
    let mut warnings = Vec::new();
    let old_name = file_name(&target);
    if !old_name.eq_ignore_ascii_case(&name) {
        warnings.push(format!("Replace `{old_name}` with `{name}`? The file keeps the name `{old_name}`."));
    }
    // Inspect the replacement under its final name as detection also uses proxy filenames.
    let tmp = TempDir::new(&dirs.library(), "replace-dll")?;
    let size = copy_mod_tree(&folder, tmp.path())?;
    let old_size = std::fs::metadata(tmp.path().join(rel))?.len();
    std::fs::write(tmp.path().join(rel), &bytes)?;
    crate::quick::validate_import_path(tmp.path())?;
    let old = detect_dll(&target);
    let new = detect_dll(&tmp.path().join(rel));
    if old.kind != new.kind || old.engine != new.engine {
        warnings.push(format!("This DLL looks like a different kind of component: {} Previously: {} Confirm replacement?", new.reason, old.reason));
    }
    if !warnings.is_empty() && !confirmed {
        let mut e = Error::new(ErrorCode::Refused, warnings.join(" "));
        e.detail = Some(serde_json::json!({"replaceDllConfirmation": true}));
        return Err(e);
    }
    let mut p = crate::profile::get(dirs, profile_id)?;
    let i = p.mods.list(from.kind).iter().position(|m| m.id == from.id && m.version == from.version && m.hash == from.hash)
        .ok_or_else(|| Error::new(ErrorCode::Conflict, "The mod changed in this profile. Reload it first."))?;
    let before = p.mods.list(from.kind)[i].clone();
    let packaged_for = rec.source.as_ref().and_then(|s| s.packaged_for);
    rec.source = Some(ImportSource { kind: "replaced-dll".into(), from: serde_json::to_string(&replacement_base(rec.source.as_ref()).unwrap_or_else(|| from.clone()))?, packaged_for });
    rec.imported = crate::util::now_rfc3339();
    rec.hash = recorded_hash(tmp.path(), &rec)?;
    rec.size = size - old_size + bytes.len() as u64;
    if rec.hash == from.hash { return Ok(ReplacedDll { entry: from.clone(), notices: vec!["The DLL is unchanged.".into()] }); }
    let next = LibraryRef { hash: rec.hash.clone(), ..from.clone() };
    commit_folder(dirs, tmp.path(), rec, &mut ImportReport::default())?;
    let after = crate::profile::ProfileMod { hash: next.hash.clone(), ..before.clone() };
    p.mods.list_mut(from.kind)[i] = after.clone();
    let kept = crate::kept::prepare(dirs, &p, None, &[(from.kind, before, after)]);
    if let Some(why) = kept.failure() { return Err(Error::new(ErrorCode::Io, format!("DLL not replaced in profile: {why}"))); }
    if let Err(e) = crate::profile::save(dirs, &p) { kept.abort(); return Err(e); }
    let mut notices = kept.commit();
    if crate::kept::keep_count(dirs) == 0 { notices.push("No earlier versions are kept for rollback in Settings; the old build remains in the Library.".into()); }
    Ok(ReplacedDll { entry: next, notices })
}

/// The versions that updates waiting for a game to close bring (`kiln_mod_updates::apply`), as `<profile> (waiting update)`.
fn waiting_updates(dirs: &DataDirs) -> Result<Vec<(String, crate::profile::ProfileMods)>> {
    let Some(hook) = crate::updates::before_hook() else { return Ok(Vec::new()) };
    Ok(hook.needed(dirs)?.into_iter().map(|(profile, r)| {
        let mut mods = crate::profile::ProfileMods::default();
        mods.list_mut(r.kind).push(crate::profile::ProfileMod { id: r.id, version: r.version, hash: r.hash, enabled: true });
        (format!("{profile} (waiting update)"), mods)
    }).collect())
}

/// What lists library versions: the launcher's profiles, and the profile files the known games hold now (the game
/// reads those, not the profiles: `<game>/kiln/profile.json` is the active one, `profile.once.json` a queued start,
/// counted only while `kiln/play-once.ini` still asks for it: [`crate::playonce::reads_once_profile`]).
struct Usage {
    profiles: Vec<(String, crate::profile::ProfileMods)>,
    games: Vec<ActiveFile>,
}

struct ActiveFile {
    /// The game folder's name, for `<profile> (active in <game>)`.
    game: String,
    once: bool,
    /// The profile id the file was written from.
    id: String,
    entries: Vec<Listed>,
}

/// One mod entry of a game's profile file, its game-side path resolved to the host once (canonical form; lower case on
/// Windows), so `unused` does not resolve every entry again for every library version.
struct Listed {
    kind: ModKind,
    id: Option<String>,
    version: Option<String>,
    hash: Option<String>,
    host: Option<PathBuf>,
}

impl Usage {
    fn read(dirs: &DataDirs) -> Usage {
        let mut profiles = Vec::new();
        for e in std::fs::read_dir(dirs.profiles()).into_iter().flatten().flatten() {
            let Ok(Some(p)) = crate::util::read_json::<crate::profile::Profile>(&e.path().join("meta.json")) else { continue };
            profiles.push((p.id, p.mods));
            // a pack instance's undo copy (crate::modpack::pack::undo) still needs the entries it goes back to
            if let Ok(Some(u)) = crate::util::read_json::<crate::profile::Profile>(&e.path().join("pack").join("undo").join("meta.json")) {
                profiles.push((format!("{} (undo)", u.id), u.mods));
            }
        }
        // A profile offered for restoration still needs its Library packages,
        // including switched-off entries. Pin until this snapshot is replaced.
        let saved = dirs.root.join("snapshots/before-beta/profiles");
        if crate::engine_mods::refuse_symlink_path(&dirs.root, &saved).is_ok() {
            for e in std::fs::read_dir(&saved).into_iter().flatten().flatten() {
                let meta = e.path().join("meta.json");
                if !e.file_type().is_ok_and(|t| t.is_dir())
                    || crate::engine_mods::refuse_symlink_path(&dirs.root, &meta).is_err() { continue; }
                if let Ok(Some(p)) = crate::util::read_json::<crate::profile::Profile>(&meta) {
                    profiles.push((format!("{} (before beta)", p.id), p.mods));
                }
            }
        }
        profiles.extend(waiting_updates(dirs).unwrap_or_default());
        let mut games = Vec::new();
        let now = crate::util::now_unix();
        for install in crate::game::known(dirs).unwrap_or_default() {
            // the once file stays after its start: it lists nothing a start can read without a flag asking for it
            let server = install.kind == crate::game::GameKind::Server;
            let once_live = crate::playonce::reads_once_profile(&install.path, server, now);
            for (once, rel) in [(false, crate::paths::game::PROFILE), (true, crate::paths::game::PROFILE_ONCE)] {
                if once && !once_live {
                    continue;
                }
                // an unreadable file lists nothing we can name; the running check still protects a live game
                if let Ok(Some(file)) = crate::util::read_json::<crate::profile::ProfileFile>(&install.path.join(rel)) {
                    games.push(ActiveFile::of(&install, once, &file));
                }
            }
        }
        Usage { profiles, games }
    }

    /// Profiles (their ids) that list the version, then `<profile> (active in <game>)` / `(play-once in <game>)` for
    /// each game whose profile file points at it without that profile (still) listing it.
    fn users(&self, dirs: &DataDirs, r: &LibraryRef) -> Vec<String> {
        let mut out: Vec<String> = self.profiles.iter()
            .filter(|(_, mods)| mods.list(r.kind).iter().any(|m| m.id == r.id && m.version == r.version && m.hash == r.hash))
            .map(|(id, _)| id.clone())
            .collect();
        let entry = checked_entry(dirs, r).ok().map(|e| host_key(&e));
        let mut runtime_ref = r.clone();
        if let Ok(rec) = record(dirs, r) {
            if let Some(hash) = rec.content_hash { runtime_ref.hash = hash; }
        }
        for g in &self.games {
            if out.iter().any(|u| *u == g.id) || !g.lists(&runtime_ref, entry.as_deref()) {
                continue;
            }
            out.push(format!("{} ({} in {})", g.id, if g.once { "play-once" } else { "active" }, g.game));
        }
        out.sort();
        out.dedup();
        out
    }
}

/// A host path as compared here: canonical (symlinks such as `/home -> /var/home` resolved), lower case on Windows.
fn host_key(path: &Path) -> PathBuf {
    let c = crate::steam::canon(path);
    if cfg!(windows) { PathBuf::from(c.to_string_lossy().to_lowercase()) } else { c }
}

impl ActiveFile {
    fn of(install: &crate::game::GameInstall, once: bool, file: &crate::profile::ProfileFile) -> ActiveFile {
        let host = |game_path: &str| crate::winpath::to_host(game_path, install).ok().map(|h| host_key(&h));
        let mut entries = Vec::new();
        for k in ModKind::ALL {
            match file.mods.folders(k) {
                Some(list) => entries.extend(list.iter().map(|m| Listed {
                    kind: k, id: Some(m.id.clone()), version: m.version.clone(), hash: m.hash.clone(), host: host(&m.path),
                })),
                None => entries.extend(file.mods.plugin.iter().map(|m| Listed {
                    kind: k, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone(), host: host(&m.path),
                })),
            }
        }
        let game = install.path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| install.id.clone());
        ActiveFile { game, once, id: file.id.clone(), entries }
    }

    /// Does this profile file list the library version? By id + version + hash when the entry carries them (Z and
    /// native paths do too), else by its game-side path (`Z:\...` or a Windows path) mapped back to the host and
    /// compared with the entry's folder (`entry`, a [`host_key`]; a plugin DLL lies inside it).
    fn lists(&self, r: &LibraryRef, entry: Option<&Path>) -> bool {
        self.entries.iter().filter(|m| m.kind == r.kind).any(|m| {
            if let (Some(folder), Some(host)) = (entry, m.host.as_deref()) {
                if host.starts_with(folder) { return true; }
                // A Library package path identifies the selected storage version exactly, even when two ZIPs
                // advertise identical contents. A game-side copy has no such path: keep the hash fallback.
                if r.kind == ModKind::Kiln && crate::mod_package::is_package(host)
                    && folder.parent().is_some_and(|versions| host.starts_with(versions)) { return false; }
            }
            m.id.as_deref() == Some(r.id.as_str()) && m.version.as_deref() == Some(r.version.as_str()) && m.hash.as_deref() == Some(r.hash.as_str())
        })
    }
}

/// Profiles (their ids, including `<id> (before beta)` for saved profiles) that list this entry, and the games whose active or play-once profile file points at it
/// (`<profile> (active in <game folder>)`): the game reads those files, whatever the profile says now.
pub fn users(dirs: &DataDirs, r: &LibraryRef) -> Vec<String> {
    Usage::read(dirs).users(dirs, r)
}

/// Every version of the library that no live or saved pre-beta profile and no known game's profile file lists: what "Clean up" may remove.
/// An earlier version kept for a roll back ([`crate::kept`]) is not: it is removed on its own (the Library's kept list).
pub fn unused(dirs: &DataDirs) -> Result<Vec<LibraryRef>> {
    let rule = Unused::read(dirs);
    let mut out = Vec::new();
    for e in list(dirs, None)? {
        for v in e.versions {
            let r = LibraryRef { kind: e.kind, id: e.id.clone(), version: v.version, hash: v.hash };
            if rule.unused(dirs, &r) {
                out.push(r);
            }
        }
    }
    Ok(out)
}

/// Non-usage sidecar JSON suffixes written in `<data>/installs/` alongside `<id>.json` (`InstallRecord`) and
/// `<id>.active.json` (`Activation`): last launch (`launch.rs`), seen notices (`notices.rs`), save-ownership state and
/// swap journal (`saves/profile_saves.rs`), and SFI plan state (`sfi_profile.rs`). None reference Library versions or
/// game folders, and some tolerate malformed bytes on read, so `Unused::checked` skips parsing them after checking
/// symlinks and stem syntax.
const INSTALL_SIDECAR_SUFFIXES: [&str; 5] = [
    ".launch.json",
    ".notices-seen.json",
    ".saves-owner.json",
    ".saves-swap.journal.json",
    ".sfi.json",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum InstallJsonKind {
    Record,
    Activation,
    Sidecar,
}

pub(crate) fn classify_install_json(path: &Path) -> Option<InstallJsonKind> {
    let ext = path.extension()?;
    if !ext.eq_ignore_ascii_case("json") {
        return None;
    }
    if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
        let lower = name.to_ascii_lowercase();
        let valid_stem = |suffix: &str, check: fn(&str) -> bool| {
            lower.ends_with(suffix) && check(&name[..name.len() - suffix.len()])
        };
        let is_install_id = |stem: &str| crate::game::check_install_id(stem).is_ok();
        if valid_stem(".active.json", is_install_id) {
            return Some(InstallJsonKind::Activation);
        }
        if INSTALL_SIDECAR_SUFFIXES.iter().any(|&s| {
            let check = if s == ".notices-seen.json" { crate::notices::valid_game_id } else { is_install_id };
            valid_stem(s, check)
        }) {
            return Some(InstallJsonKind::Sidecar);
        }
    }
    Some(InstallJsonKind::Record)
}

/// Clean up's rule ([`unused`]), read once for any number of versions: a version no roll back keeps ([`crate::kept`])
/// and nothing lists ([`users`]). The one rule both Clean up and "Remove replaced versions" ([`remove_unused_of`]) go by.
struct Unused {
    usage: Usage,
    kept: std::collections::HashMap<String, crate::kept::KeptInfo>,
}

impl Unused {
    fn read(dirs: &DataDirs) -> Unused {
        Unused { usage: Usage::read(dirs), kept: crate::kept::info(dirs) }
    }

    /// The automatic path must not mistake an unreadable reference source for an empty one. Clean up's
    /// longstanding best-effort listing stays unchanged; both paths use exactly the same `unused` predicate.
    fn checked(dirs: &DataDirs) -> Result<Unused> {
        fn entries(root: &Path, dir: &Path) -> Result<Vec<PathBuf>> {
            crate::engine_mods::refuse_symlink_path(root, dir)?;
            match std::fs::read_dir(dir) {
                Ok(rd) => rd.map(|e| e.map(|e| e.path()).map_err(Error::from)).collect(),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(Vec::new()),
                Err(e) => Err(e.into()),
            }
        }
        fn read<T: serde::de::DeserializeOwned>(root: &Path, path: &Path) -> Result<Option<T>> {
            crate::engine_mods::refuse_symlink_path(root, path)?;
            // a folder named like a record is no record: said as such on every platform (Windows opens it as "Access is
            // denied", a permission error, where Linux says it is a directory), as for a sidecar below
            if std::fs::symlink_metadata(path).is_ok_and(|m| m.is_dir()) {
                return Err(Error::new(ErrorCode::Io, format!("{} is a directory", path.display())));
            }
            crate::util::read_json(path)
        }
        let mut usage = Usage { profiles: Vec::new(), games: Vec::new() };
        for p in entries(&dirs.root, &dirs.profiles())? {
            for (rel, suffix) in [("meta.json", ""), ("pack/undo/meta.json", " (undo)"), ("pack/undo.new/meta.json", " (pending undo)")] {
                if let Some(p) = read::<crate::profile::Profile>(&dirs.root, &p.join(rel))? {
                    usage.profiles.push((format!("{}{suffix}", p.id), p.mods));
                }
            }
        }
        for p in entries(&dirs.root, &dirs.root.join("snapshots/before-beta/profiles"))? {
            if let Some(p) = read::<crate::profile::Profile>(&dirs.root, &p.join("meta.json"))? {
                usage.profiles.push((format!("{} (before beta)", p.id), p.mods));
            }
        }
        usage.profiles.extend(waiting_updates(dirs)?);
        // Validate install and local-server records too: game::known and game_folders deliberately skip bad records.
        for p in entries(&dirs.root, &dirs.installs())? {
            match classify_install_json(&p) {
                Some(InstallJsonKind::Activation) => {
                    read::<crate::profile::Activation>(&dirs.root, &p)?;
                }
                Some(InstallJsonKind::Record) => {
                    read::<crate::game::InstallRecord>(&dirs.root, &p)?;
                }
                Some(InstallJsonKind::Sidecar) => {
                    crate::engine_mods::refuse_symlink_path(&dirs.root, &p)?;
                    match std::fs::symlink_metadata(&p) {
                        Ok(meta) if meta.is_dir() => return Err(Error::new(ErrorCode::Io, format!("{} is a directory", p.display()))),
                        Ok(_) => {}
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                        Err(e) => return Err(crate::util::io_at(&p, "inspecting")(e)),
                    }
                }
                None => {}
            }
        }
        #[derive(Deserialize)]
        struct ServerFolder { dir: Option<PathBuf>, prefix: Option<PathBuf> }
        for p in entries(&dirs.root, &dirs.root.join("servers"))?.into_iter().filter(|p| p.extension().is_some_and(|e| e.eq_ignore_ascii_case("json"))) {
            if let Some(s) = read::<ServerFolder>(&dirs.root, &p)? { let _ = (s.dir, s.prefix); }
        }
        let now = crate::util::now_unix();
        for install in game_folders(dirs)? {
            let server = install.kind == crate::game::GameKind::Server;
            for (once, rel) in [(false, crate::paths::game::PROFILE), (true, crate::paths::game::PROFILE_ONCE)] {
                if once && !crate::playonce::reads_once_profile(&install.path, server, now) { continue; }
                if let Some(file) = read::<crate::profile::ProfileFile>(&install.path, &install.path.join(rel))? {
                    usage.games.push(ActiveFile::of(&install, once, &file));
                }
            }
        }
        Ok(Unused { usage, kept: crate::kept::info(dirs) })
    }

    fn unused(&self, dirs: &DataDirs, r: &LibraryRef) -> bool {
        !self.kept.contains_key(&crate::kept::info_key(r.kind, &r.id, &r.hash)) && self.usage.users(dirs, r).is_empty()
    }
}

/// (0.2.0-dev.32.17) Removes those of `refs` Clean up would remove now ([`unused`]'s rule: [`Unused`]), as Clean up removes
/// them ([`remove_many`]: one look at the running processes, the profiles and the games' profile files; never while a
/// game, or a server that may read the version, runs): what "Remove replaced versions" does after an update
/// ([`crate::replaced`]). A version something lists, one kept for a roll back and one no longer in the Library are left
/// out (not in the report). Never fails: each version not removed is in `failed` with the reason.
pub(crate) fn remove_unused_of(
    dirs: &DataDirs,
    refs: &[LibraryRef],
    find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>,
) -> RemoveReport {
    // quick::add already holds quick.lock (profile activation, other adds and roll backs wait). Profile saves,
    // including modpack/Crucible saves, use this mutex, so none can pin a version between the read and removal.
    // Same order as a kept transaction that saves a profile: kept -> profile mutex -> references lock.
    let held: Result<_> = (|| {
        let kept = crate::kept::hold_for_removal(dirs)?;
        let profiles = crate::profile::one_at_a_time();
        let references = crate::profile::references_lock(dirs)?;
        Ok((kept, profiles, references))
    })();
    let _held = match held {
        Ok(held) => held,
        Err(error) => return RemoveReport {
            failed: refs.iter().map(|r| RemoveFailure { entry: r.clone(), error: error.clone() }).collect(),
            ..Default::default()
        },
    };
    let rule = match Unused::checked(dirs) {
        Ok(rule) => rule,
        Err(error) => return RemoveReport {
            failed: refs.iter().map(|r| RemoveFailure { entry: r.clone(), error: error.clone() }).collect(),
            ..Default::default()
        },
    };
    let refs: Vec<&LibraryRef> = refs.iter().filter(|r| checked_entry(dirs, r).is_ok_and(|f| f.is_dir()) && rule.unused(dirs, r)).collect();
    let mut report = RemoveReport::default();
    if refs.is_empty() {
        return report;
    }
    let guard = match Guard::read(dirs, find) {
        Ok(g) => g,
        Err(error) => {
            report.failed = refs.into_iter().map(|r| RemoveFailure { entry: r.clone(), error: error.clone() }).collect();
            return report;
        }
    };
    for r in refs {
        let done = guard.refuse_while_running(dirs, r)
            .and_then(|()| Guard::folder(dirs, r))
            .and_then(|folder| {
                // Clean up is explicit; an automatic update must not discard edits/settings made in the Library.
                let folder_meta = std::fs::symlink_metadata(&folder).map_err(io(&folder, "reading"))?;
                if crate::quick::import_is_link(&folder_meta) || !folder_meta.is_dir() {
                    return Err(Error::new(ErrorCode::Refused, format!("{}: links and special files are not allowed in a mod", folder.display())));
                }
                let rp = record_path(&folder);
                let rec_meta = std::fs::symlink_metadata(&rp).map_err(io(&rp, "reading"))?;
                if crate::quick::import_is_link(&rec_meta) || !rec_meta.is_file() {
                    return Err(Error::new(ErrorCode::Refused, format!("{}: links and special files are not allowed in a mod", rp.display())));
                }
                let rec = record(dirs, r)?;
                let package = crate::mod_package::payload(&rec).map(|name| folder.join(name));
                crate::quick::validate_tree(&folder, package.as_deref())?;
                // kdh1 ignores dot entries; a plugin's SHA covers only its DLL. Neither proves that
                // newly written settings/data beside the code are disposable. Imports copy no dot entries
                // and a plugin import copies only that DLL, so preserve any such additions automatically.
                let plugin = rec.file.as_ref().filter(|_| r.kind == ModKind::Plugin).map(|f| folder.join(f));
                let mut pending = vec![folder.clone()];
                while let Some(dir) = pending.pop() {
                    for entry in std::fs::read_dir(&dir)? {
                        let entry = entry?;
                        if entry.file_name().as_encoded_bytes().first() == Some(&b'.')
                            || plugin.as_ref().is_some_and(|file| entry.path() != *file)
                        {
                            return Err(Error::new(ErrorCode::Refused,
                                "Extra files were added to this Library copy. It stays in your Library."));
                        }
                        if entry.file_type()?.is_dir() { pending.push(entry.path()); }
                    }
                }
                if recorded_hash(&folder, &rec)? != r.hash {
                    return Err(changed_error(r, &folder));
                }
                guard.remove_checked_inner(dirs, r, &folder, &Force::No, false)
            });
        match done {
            Ok(_) => report.removed.push(r.clone()),
            Err(error) => report.failed.push(RemoveFailure { entry: r.clone(), error }),
        }
    }
    report
}

/// A folder whose game or server process may be reading the library: the installs the launcher knows (clients and
/// servers) and its local servers (`<data>/servers/*.json`, as a server install), with the exe to look for first.
fn game_folders(dirs: &DataDirs) -> Result<Vec<crate::game::GameInstall>> {
    #[derive(Deserialize)]
    struct ServerFolder {
        #[serde(default)]
        dir: Option<PathBuf>,
        #[serde(default)]
        prefix: Option<PathBuf>,
    }
    let mut out: Vec<crate::game::GameInstall> = Vec::new();
    let mut add = |g: crate::game::GameInstall| {
        let c = crate::steam::canon(&g.path);
        if !out.iter().any(|d| crate::steam::same_path(&crate::steam::canon(&d.path), &c)) {
            out.push(g);
        }
    };
    for g in crate::game::known(dirs)? {
        add(g);
    }
    for e in std::fs::read_dir(dirs.root.join("servers")).into_iter().flatten().flatten() {
        if e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("json"))
            && let Ok(Some(ServerFolder { dir: Some(dir), prefix })) = crate::util::read_json::<ServerFolder>(&e.path())
        {
            add(crate::game::GameInstall {
                id: format!("server:{}", dir.display()),
                kind: crate::game::GameKind::Server,
                path: dir,
                exe: crate::game::SERVER_EXE.into(),
                app_id: crate::SERVER_APP_ID,
                library: None,
                platform: if cfg!(windows) { crate::game::Platform::Windows } else { crate::game::Platform::Wine },
                prefix,
                build_id: None,
                exe_sha256: None,
                steam_flavor: None,
                path_mode: crate::game::PathMode::Copy,
                source: "server".into(),
            });
        }
    }
    Ok(out)
}

/// A game or server process running from a known folder, found once per removal (or batch of removals).
struct Running {
    folder: PathBuf,
    process: crate::proc::ProcessInfo,
    reader: Reader,
}

/// What a running process may read of the library.
enum Reader {
    /// A game client: a play-once start can point anywhere.
    Client,
    /// A dedicated server gets its mods as copies (`server::control::sync` into `<server>/kiln/mods`, engine folders
    /// via `engine_mods::place`), so it reads the library only through a profile file the launcher wrote for it
    /// (`profile::activate` works on any install): `kiln/profile.json` (chain.ini's DLL paths come from the same
    /// entries; servers ignore play-once, so never `profile.once.json`). Its entries' host paths (`None`: cannot be
    /// resolved); `None` when the file exists but cannot be read (it may point anywhere).
    Server(Option<Vec<Option<PathBuf>>>),
}

impl Running {
    /// Could this process be reading the library version whose folder is `entry` (a [`host_key`]; `None` when it is
    /// unknown)? A client always; a server when an entry of its profile file resolves into that folder, or into the
    /// library when the folder is unknown, or cannot be resolved at all.
    fn reads(&self, entry: Option<&Path>, library: &Path) -> bool {
        match &self.reader {
            Reader::Client | Reader::Server(None) => true,
            Reader::Server(Some(hosts)) => hosts.iter().any(|h| match h {
                None => true,
                Some(h) => h.starts_with(entry.unwrap_or(library)),
            }),
        }
    }
}

/// What a removal checks, read once for any number of removals: the processes running from the known game folders
/// (`profile::running_process_with`, the check activation uses) and what lists each version ([`Usage`]).
struct Guard {
    running: Vec<Running>,
    usage: Usage,
    library: PathBuf,
}

impl Guard {
    fn read(dirs: &DataDirs, find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>) -> Result<Guard> {
        let mut running = Vec::new();
        for install in game_folders(dirs)? {
            let Some(process) = crate::profile::running_process_with(&install.path, &install.exe, &mut *find)? else { continue };
            let reader = if process.name.to_ascii_lowercase().starts_with("enshrouded_serv") {
                Reader::Server(match crate::util::read_json::<crate::profile::ProfileFile>(&install.path.join(crate::paths::game::PROFILE)) {
                    Ok(Some(file)) => Some(ActiveFile::of(&install, false, &file).entries.into_iter().map(|m| m.host).collect()),
                    Ok(None) => Some(Vec::new()),
                    Err(_) => None,
                })
            } else {
                Reader::Client
            };
            running.push(Running { folder: install.path, process, reader });
        }
        Ok(Guard { running, usage: Usage::read(dirs), library: host_key(&dirs.library()) })
    }

    /// Refuses (GameRunning) while a game, or a server that may be reading this version, runs on this machine: a
    /// folder removed under it fails minutes into its start (EML reads a mod's `src/mod.lua` long after its
    /// `mod.json`). A server that runs all the time with synced copies does not block the library.
    fn refuse_while_running(&self, dirs: &DataDirs, r: &LibraryRef) -> Result<()> {
        let entry = checked_entry(dirs, r).ok().map(|e| host_key(&e));
        let Some(run) = self.running.iter().find(|run| run.reads(entry.as_deref(), &self.library)) else { return Ok(()) };
        let message = match run.reader {
            Reader::Server(_) => "Stop the Enshrouded server first: it may be reading this mod.",
            Reader::Client => "Close Enshrouded first: the game may be reading this mod.",
        };
        Err(Error::new(ErrorCode::GameRunning, message)
            .with_detail(serde_json::json!({ "pid": run.process.pid, "name": run.process.name, "folder": run.folder.display().to_string() })))
    }

    /// The version's folder, refused (NotFound) when it is not in the library.
    fn folder(dirs: &DataDirs, r: &LibraryRef) -> Result<PathBuf> {
        let folder = checked_entry(dirs, r)?;
        if !folder.is_dir() {
            return Err(Error::not_found(format!("{} {} {} is not in the library", r.kind.as_str(), r.id, r.version)));
        }
        Ok(folder)
    }

    /// Removes one version once the running check passed: refused (Conflict) while something lists it that `force`
    /// does not go past.
    /// The folder is moved aside first (a file in it that is open stops that, and nothing is changed then), its record
    /// goes next, and the moved folder last: a folder that cannot be deleted all the way is never an entry without its
    /// record. -> the moved folder when part of it is left (`*.removing-*`, removed by [`migrate_identities`]).
    fn remove_checked(&self, dirs: &DataDirs, r: &LibraryRef, folder: &Path, force: &Force) -> Result<Option<PathBuf>> {
        self.remove_checked_inner(dirs, r, folder, force, true)
    }

    fn remove_checked_inner(&self, dirs: &DataDirs, r: &LibraryRef, folder: &Path, force: &Force, forget: bool) -> Result<Option<PathBuf>> {
        let used = self.usage.users(dirs, r);
        let past = match force {
            Force::No => used.is_empty(),
            Force::All => true,
            Force::Past(shown) => used.iter().all(|u| shown.contains(u)),
        };
        if !past {
            return Err(Error::new(ErrorCode::Conflict, format!("{} {} is used by profile(s) {}", r.id, r.version, used.join(", "))).with_detail(used));
        }
        let _asked = crate::give_way::ask(&dirs.root);
        let aside = crate::util::with_suffix(folder, &format!("{REMOVING}{}", crate::hash::hex(&crate::util::random_bytes::<4>()?)));
        std::fs::rename(folder, &aside).map_err(io(folder, "moving aside to remove"))?;
        if let Err(e) = std::fs::remove_file(record_path(folder)) {
            let _ = std::fs::rename(&aside, folder);
            return Err(io(folder, "removing the record of")(e));
        }
        let _ = std::fs::remove_file(taken_over_path(folder));
        // no longer kept for a roll back: its settings copy goes too
        // Automatic removal already holds the kept lock and only removes non-kept entries. Do not re-lock it.
        if forget { crate::kept::forget(dirs, r); }
        let rest = std::fs::remove_dir_all(&aside).err().map(|_| aside);
        if let Some(parent) = folder.parent() {
            let _ = std::fs::remove_dir(parent);
        }
        Ok(rest)
    }
}

/// How far a removal may go past what lists the version ([`users`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Force {
    /// Refused (Conflict) while anything lists it.
    No,
    /// Past every user (`force = true`).
    All,
    /// Past exactly these users, as [`users`] named them (what a confirmation showed). Any other user is a Conflict.
    Past(Vec<String>),
}

impl From<bool> for Force {
    fn from(force: bool) -> Self { if force { Force::All } else { Force::No } }
}

/// Removes a version. Refuses (GameRunning) while a game runs, or a server whose `kiln/profile.json` may point at the
/// version, whatever `force` says. Refuses (Conflict) while a profile lists the version, or a known game's active
/// profile file (or a play-once file a start can still read) points at it, unless `force` goes past it (`true`: every
/// user; [`Force::Past`]: only the users named).
pub fn remove(dirs: &DataDirs, r: &LibraryRef, force: impl Into<Force>) -> Result<()> {
    let mut finder = crate::proc::Finder::default();
    remove_with(dirs, r, force, &mut |dir, exe| finder.check(dir, exe))
}

/// [`remove`] with the process lookup given (`find(game folder, exe name)`), for tests.
pub fn remove_with(
    dirs: &DataDirs,
    r: &LibraryRef,
    force: impl Into<Force>,
    find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>,
) -> Result<()> {
    let folder = Guard::folder(dirs, r)?;
    let guard = Guard::read(dirs, find)?;
    guard.refuse_while_running(dirs, r)?;
    guard.remove_checked(dirs, r, &folder, &force.into()).map(|_| ())
}

/// [`remove`], then with `settings` the mod's settings too ([`crate::mod_settings::remove`], the launcher's "Remove its
/// settings too") once this was its last version in the Library. -> what the settings removal did; None without
/// `settings`, or while other versions of the mod stay. The version is removed whatever the settings removal does: a
/// failure there is a note in its result.
pub fn remove_and_settings(dirs: &DataDirs, r: &LibraryRef, force: impl Into<Force>, settings: bool)
    -> Result<Option<crate::mod_settings::SettingsRemoval>> {
    let mut finder = crate::proc::Finder::default();
    remove_and_settings_with(dirs, r, force, settings, &mut |dir, exe| finder.check(dir, exe))
}

/// [`remove_and_settings`] with the process lookup given, for tests.
pub fn remove_and_settings_with(
    dirs: &DataDirs,
    r: &LibraryRef,
    force: impl Into<Force>,
    settings: bool,
    find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>,
) -> Result<Option<crate::mod_settings::SettingsRemoval>> {
    // a Shroudtopia mod's entry in shroudtopia.json may be under its mod.json name: read before the folder goes
    let keys: Vec<String> = match (settings, r.kind) {
        (true, ModKind::Shroudtopia) => path_of(dirs, r).ok()
            .and_then(|f| crate::util::read_json::<serde_json::Value>(&f.join("mod.json")).ok().flatten())
            .and_then(|v| v.get("name").and_then(|n| n.as_str()).map(str::to_owned)).into_iter().collect(),
        _ => Vec::new(),
    };
    remove_with(dirs, r, force, &mut *find)?;
    if !settings || list(dirs, Some(r.kind))?.iter().any(|e| e.id == r.id && !e.versions.is_empty()) {
        return Ok(None);
    }
    Ok(Some(crate::mod_settings::remove_with(dirs, r.kind, &r.id, &keys, find).unwrap_or_else(|e| crate::mod_settings::SettingsRemoval {
        notes: vec![format!("Its settings stay: {}", e.message)], ..Default::default()
    })))
}

/// What [`remove_many`] did: the versions removed, and each one that was not with the reason (`Conflict` while
/// something lists it and `force` is off, `NotFound`, I/O).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemoveReport {
    pub removed: Vec<LibraryRef>,
    pub failed: Vec<RemoveFailure>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemoveFailure {
    pub entry: LibraryRef,
    pub error: Error,
}

/// Removes several versions ("Clean up") with one look at the running processes, the profiles and the games' profile
/// files, instead of one per version. Refuses (GameRunning) the whole batch, removing nothing, while a game runs or a
/// server may read one of them. Otherwise each version goes as [`remove`] would take it; the ones that cannot are
/// reported and the others still go.
pub fn remove_many(dirs: &DataDirs, refs: &[LibraryRef], force: bool) -> Result<RemoveReport> {
    let mut finder = crate::proc::Finder::default();
    remove_many_with(dirs, refs, force, &mut |dir, exe| finder.check(dir, exe))
}

/// [`remove_many`] with the process lookup given, for tests.
pub fn remove_many_with(
    dirs: &DataDirs,
    refs: &[LibraryRef],
    force: bool,
    find: &mut dyn FnMut(&Path, &str) -> Result<Option<crate::proc::ProcessInfo>>,
) -> Result<RemoveReport> {
    let guard = Guard::read(dirs, find)?;
    for r in refs {
        guard.refuse_while_running(dirs, r)?;
    }
    let mut report = RemoveReport::default();
    let force = Force::from(force);
    for r in refs {
        match Guard::folder(dirs, r).and_then(|folder| guard.remove_checked(dirs, r, &folder, &force).map(|_| ())) {
            Ok(()) => report.removed.push(r.clone()),
            Err(error) => report.failed.push(RemoveFailure { entry: r.clone(), error }),
        }
    }
    Ok(report)
}

/// The folder (or DLL file, for a plugin) of a library entry.
pub fn path_of(dirs: &DataDirs, r: &LibraryRef) -> Result<PathBuf> {
    let dir = checked_entry(dirs, r)?;
    if r.kind == ModKind::Plugin {
        let rec = record(dirs, r)?;
        let file = rec.file.ok_or_else(|| Error::new(ErrorCode::Schema, format!("plugin {} has no file in its record", r.id)))?;
        return plugin_file(&dir, &file);
    }
    Ok(dir)
}

/// A library entry's launcher icon (crate::mod_icons: `launcher-icon.png`, then the file its manifest names, else
/// `mod-icon.png`; a `.kiln`'s `launcher-icon.png` read from the package itself) as PNG bytes; None when it has none Kiln
/// can show (the launcher then shows its engine's default emblem). A plugin, one DLL, has none.
pub fn icon_of(dirs: &DataDirs, r: &LibraryRef) -> Result<Option<Vec<u8>>> {
    if r.kind == ModKind::Plugin {
        return Ok(None);
    }
    let dir = path_of(dirs, r)?;
    if r.kind == ModKind::Kiln {
        let rec = record(dirs, r);
        if !rec.as_ref().is_ok_and(|rec| crate::mod_package::payload(rec).is_none()) {
            return Ok(crate::mod_icons::read_package(&dir, rec.as_ref().ok().and_then(crate::mod_package::payload)));
        }
    }
    Ok(crate::mod_icons::read_launcher(r.kind.as_str(), &dir))
}

#[cfg(test)]
#[path = "library_restore_tests.rs"]
mod library_restore_tests;

#[cfg(all(test, feature = "zip"))]
#[path = "library_stale_records_tests.rs"]
mod library_stale_records_tests;

#[cfg(test)]
mod unused_checked_tests {
    use super::*;
    use crate::game::{GameInstall, GameKind, PathMode, Platform};

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn tmp(tag: &str) -> Tmp {
        static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
        let seq = NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let p = std::env::temp_dir().join(format!("km-lib-sidecar-{tag}-{}-{seq}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p).unwrap();
        Tmp(p.canonicalize().unwrap())
    }

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    fn import_mod(dirs: &DataDirs, root: &Path, version: &str) -> LibraryRef {
        let src = root.join(format!("src/m-{version}"));
        put(&src, "kiln.mod.json", format!(
            r#"{{ "id": "sidecar-mod", "name": "Sidecar Mod", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#
        ).as_bytes());
        put(&src, "M.dll", format!("dll {version}").as_bytes());
        import(dirs, std::slice::from_ref(&src), &mut crate::task::NoProgress).unwrap().imported.into_iter().next().unwrap()
    }

    #[test]
    fn failed_import_record_leaves_no_orphan_folder() {
        let t = tmp("record-failure");
        let r = import_mod(&DataDirs::at(t.0.join("first")), &t.0, "1.0.0");
        let dirs = DataDirs::at(t.0.join("second"));
        let folder = checked_entry(&dirs, &r).unwrap();
        // Fail just the final record publish, after all the payload bytes have been copied.
        let occupied = record_path(&folder);
        put(&occupied, "keep", b"untouched");
        let report = import(&dirs, &[t.0.join("src/m-1.0.0")], &mut crate::task::NoProgress).unwrap();
        assert!(report.imported.is_empty());
        assert_eq!(report.skipped.len(), 1);
        assert!(!folder.exists(), "a failed record left the mod in the Library");
        assert_eq!(std::fs::read(occupied.join("keep")).unwrap(), b"untouched");
    }

    fn write_all_sidecars(dirs: &DataDirs, game_id: &str, profile_id: &str) {
        put(&dirs.root, &format!("installs/{game_id}.launch.json"), serde_json::to_string_pretty(&serde_json::json!({
            "fingerprint": "kms1:0000000000000000000000000000000000000000000000000000000000000000",
            "mode": "profile",
            "profileId": profile_id,
            "launched": "2026-12-09T17:00:00Z"
        })).unwrap().as_bytes());
        put(&dirs.root, &format!("installs/{game_id}.notices-seen.json"), serde_json::to_string_pretty(&serde_json::json!({
            "format": 1,
            "seen": ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]
        })).unwrap().as_bytes());
        put(&dirs.root, &format!("installs/{game_id}.notices-seen.lock"), b"");
        put(&dirs.root, &format!("installs/{game_id}.saves-owner.json"), serde_json::to_string_pretty(&serde_json::json!({
            "format": 1,
            "gameId": game_id,
            "active": { "kind": "shared" },
            "updated": "2026-12-09T17:00:00Z"
        })).unwrap().as_bytes());
        put(&dirs.root, &format!("installs/{game_id}.saves-swap.journal.json"), serde_json::to_string_pretty(&serde_json::json!({
            "format": 1,
            "gameId": game_id,
            "from": { "kind": "shared" },
            "to": { "kind": "profile", "profileId": profile_id },
            "fromStashDir": "/tmp/from",
            "toStashDir": "/tmp/to",
            "backupId": "20261209T170000Z",
            "phase": "swapping",
            "started": "2026-12-09T17:00:00Z"
        })).unwrap().as_bytes());
        put(&dirs.root, &format!("installs/{game_id}.sfi.json"), serde_json::to_string_pretty(&serde_json::json!({
            "format": 1,
            "active": { "profileId": profile_id, "generation": 1, "outcome": "written" }
        })).unwrap().as_bytes());
    }

    fn setup(tag: &str) -> (Tmp, DataDirs, GameInstall, LibraryRef) {
        let t = tmp(tag);
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        put(&game, "enshrouded.exe", b"MZ");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        let g = GameInstall {
            id: "g-unit".into(),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Copy,
            source: "manual".into(),
        };
        crate::game::write_record(&dirs, &g, None).unwrap();
        let v1 = import_mod(&dirs, &t.0, "1.0.0");
        let v2 = import_mod(&dirs, &t.0, "1.1.0");
        let mut p = crate::profile::create(&dirs, "Default", None).unwrap();
        p.mods.kiln.push(crate::profile::ProfileMod { id: v2.id.clone(), version: v2.version.clone(), hash: v2.hash.clone(), enabled: true });
        let p = crate::profile::save(&dirs, &p).unwrap();
        crate::profile::activate(&dirs, &p.id, &g).unwrap();
        (t, dirs, g, v1)
    }

    #[test]
    fn classify_install_json_distinguishes_records_activations_and_sidecars() {
        assert_eq!(classify_install_json(Path::new("g-1.json")), Some(InstallJsonKind::Record));
        assert_eq!(classify_install_json(Path::new("g-1.JSON")), Some(InstallJsonKind::Record));
        assert_eq!(classify_install_json(Path::new("g-1.active.json")), Some(InstallJsonKind::Activation));
        assert_eq!(classify_install_json(Path::new("g-1.Active.Json")), Some(InstallJsonKind::Activation));
        for suffix in ["launch.json", "notices-seen.json", "saves-owner.json", "saves-swap.journal.json", "sfi.json"] {
            assert_eq!(classify_install_json(Path::new(&format!("g-1.{suffix}"))), Some(InstallJsonKind::Sidecar), "{suffix}");
            assert_eq!(classify_install_json(Path::new(&format!("g-1.{}", suffix.to_uppercase()))), Some(InstallJsonKind::Sidecar), "{suffix}");
            // Dotfile with empty or invalid install id is not treated as a known sidecar.
            assert_eq!(classify_install_json(Path::new(&format!(".{suffix}"))), Some(InstallJsonKind::Record), ".{suffix}");
            assert_eq!(classify_install_json(Path::new(&format!("..{suffix}"))), Some(InstallJsonKind::Record), "..{suffix}");
            assert_eq!(classify_install_json(Path::new(&format!("bad id.{suffix}"))), Some(InstallJsonKind::Record), "bad id.{suffix}");
        }
        // Only notices-seen allows '.' and '_' in game ids (notices::valid_game_id).
        assert_eq!(classify_install_json(Path::new("foo.bar.notices-seen.json")), Some(InstallJsonKind::Sidecar));
        assert_eq!(classify_install_json(Path::new("foo_bar.notices-seen.json")), Some(InstallJsonKind::Sidecar));
        assert_eq!(classify_install_json(Path::new(".hidden.notices-seen.json")), Some(InstallJsonKind::Record));
        for suffix in ["active.json", "launch.json", "saves-owner.json", "saves-swap.journal.json", "sfi.json"] {
            assert_eq!(classify_install_json(Path::new(&format!("foo.bar.{suffix}"))), Some(InstallJsonKind::Record), "foo.bar.{suffix}");
        }
        assert_eq!(classify_install_json(Path::new(".active.json")), Some(InstallJsonKind::Record));
        assert_eq!(classify_install_json(Path::new("..active.json")), Some(InstallJsonKind::Record));
        assert_eq!(classify_install_json(Path::new("g-1.unknown.json")), Some(InstallJsonKind::Record));
        assert_eq!(classify_install_json(Path::new("g-1.notices-seen.lock")), None);
        #[cfg(unix)]
        {
            use std::ffi::OsStr;
            use std::os::unix::ffi::OsStrExt;
            for tail in [b".json".as_slice(), b".active.json", b".launch.json", b".notices-seen.json"] {
                let mut raw = vec![0xff];
                raw.extend_from_slice(tail);
                assert_eq!(classify_install_json(Path::new(OsStr::from_bytes(&raw))), Some(InstallJsonKind::Record));
            }
            assert_eq!(classify_install_json(Path::new(OsStr::from_bytes(b"\xff.lock"))), None);
        }
    }

    #[test]
    fn checked_and_remove_unused_of_allow_all_sidecars_even_when_malformed() {
        let (_t, dirs, g, v1) = setup("ok");
        write_all_sidecars(&dirs, &g.id, "default");
        for suffix in ["launch.json", "notices-seen.json", "saves-owner.json", "saves-swap.journal.json", "sfi.json"] {
            put(&dirs.root, &format!("installs/other.{suffix}"), b"{broken");
        }
        // notices.rs allows '.' and '_' in game ids while tolerating malformed bytes.
        put(&dirs.root, "installs/foo.bar.notices-seen.json", b"{broken");
        put(&dirs.root, "installs/foo_bar.notices-seen.json", b"{broken");
        // servers/rented subdir and non-JSON files in servers/ do not block removal.
        put(&dirs.root, "servers/rented/s1/connection.json", b"{broken");
        put(&dirs.root, "servers/notes.txt", b"not json");
        assert!(Unused::checked(&dirs).unwrap().unused(&dirs, &v1));
        assert_eq!(unused(&dirs).unwrap(), [v1.clone()]);
        let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
        assert_eq!(report.removed, [v1]);
        assert!(report.failed.is_empty(), "{:?}", report.failed);
    }

    #[test]
    fn checked_and_remove_unused_of_reject_corrupt_records_activations_and_unknown_json() {
        for (rel, code) in [
            ("installs/g-unit.json", ErrorCode::Parse),
            ("installs/g-unit.active.json", ErrorCode::Parse),
            ("installs/stray.unknown.json", ErrorCode::Parse),
            ("installs/.launch.json", ErrorCode::Parse),
            ("installs/..launch.json", ErrorCode::Parse),
            ("installs/foo.bar.launch.json", ErrorCode::Parse),
            ("installs/..notices-seen.json", ErrorCode::Parse),
            ("installs/foo.bar.sfi.json", ErrorCode::Parse),
            ("installs/foo.bar.saves-owner.json", ErrorCode::Parse),
            ("installs/foo.bar.saves-swap.journal.json", ErrorCode::Parse),
        ] {
            let (_t, dirs, _g, v1) = setup(&format!("bad-{}", rel.replace('/', "-")));
            put(&dirs.root, rel, b"{\"broken\":true}");
            let err = Unused::checked(&dirs).err().expect("must refuse corrupt file");
            assert_eq!(err.code, code, "{rel}: {err:?}");
            let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
            assert!(report.removed.is_empty(), "{rel}: {report:?}");
            assert_eq!(report.failed.len(), 1, "{rel}: {report:?}");
            assert!(path_of(&dirs, &v1).unwrap().is_dir(), "{rel}");
        }
    }

    #[test]
    fn checked_refuses_directories_named_as_install_or_sidecar_json() {
        for rel in ["installs/dir-record.json", "installs/dir-active.active.json", "installs/dir-sidecar.launch.json", "servers/dir-srv.json"] {
            let (_t, dirs, _g, v1) = setup(&format!("dir-{}", rel.replace('/', "-")));
            std::fs::create_dir_all(dirs.root.join(rel)).unwrap();
            let err = Unused::checked(&dirs).err().expect("must refuse directory");
            assert_eq!(err.code, ErrorCode::Io, "{rel}: {err:?}");
            let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
            assert!(report.removed.is_empty(), "{rel}: {report:?}");
            assert_eq!(report.failed.len(), 1, "{rel}: {report:?}");
            assert_eq!(report.failed[0].error.code, ErrorCode::Io, "{rel}");
        }
    }

    #[test]
    fn uppercase_json_install_and_server_records_still_pin_versions() {
        for mode in ["install", "server"] {
            let (t, dirs, g, v1) = setup(&format!("upper-{mode}"));
            let other_dir = t.0.join("other-game");
            let mut other_pf = crate::profile::read_game_profile(&g.path).unwrap().unwrap();
            other_pf.mods.kiln[0].version = Some(v1.version.clone());
            other_pf.mods.kiln[0].hash = Some(v1.hash.clone());
            other_pf.mods.kiln[0].path = path_of(&dirs, &v1).unwrap().display().to_string();
            put(&other_dir, "kiln/profile.json", &serde_json::to_vec(&other_pf).unwrap());
            if mode == "install" {
                let mut rec = crate::game::record(&dirs, &g.id).unwrap().unwrap();
                rec.install.id = "other-upper".into();
                rec.install.path = other_dir;
                put(&dirs.root, "installs/other-upper.JSON", &serde_json::to_vec(&rec).unwrap());
            } else {
                put(&dirs.root, "servers/local-upper.JSON", &serde_json::to_vec(&serde_json::json!({ "dir": other_dir })).unwrap());
            }
            assert!(!Unused::checked(&dirs).unwrap().unused(&dirs, &v1), "{mode}: upper .JSON must pin v1");
            let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
            assert!(report.removed.is_empty(), "{mode}: {report:?}");
            assert!(report.failed.is_empty(), "{mode}: {report:?}");
            assert!(path_of(&dirs, &v1).unwrap().is_dir(), "{mode}");
        }
    }

    #[cfg(unix)]
    #[test]
    #[cfg_attr(target_os = "macos", ignore = "APFS refuses non-UTF-8 file names, so the test can't make them")]
    fn checked_refuses_symlinked_records_sidecars_and_non_utf8_json() {
        for rel in ["installs/g-unit.json", "installs/g-unit.active.json", "installs/g-unit.launch.json"] {
            let (t, dirs, _g, v1) = setup(&format!("sym-{}", rel.replace('/', "-")));
            let target = dirs.root.join(rel);
            let outside = t.0.join("outside.json");
            if target.exists() {
                std::fs::rename(&target, &outside).unwrap();
            } else {
                std::fs::write(&outside, b"{}").unwrap();
            }
            std::os::unix::fs::symlink(&outside, &target).unwrap();
            let err = Unused::checked(&dirs).err().expect("must refuse symlink");
            assert_eq!(err.code, ErrorCode::Refused, "{rel}: {err:?}");
            let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
            assert!(report.removed.is_empty(), "{rel}: {report:?}");
            assert_eq!(report.failed.len(), 1, "{rel}: {report:?}");
            assert_eq!(report.failed[0].error.code, ErrorCode::Refused, "{rel}");
        }

        use std::ffi::OsStr;
        use std::os::unix::ffi::OsStrExt;
        for tail in [b".json".as_slice(), b".launch.json"] {
            let (_t, dirs, _g, v1) = setup("non-utf8");
            let mut name = vec![0xff];
            name.extend_from_slice(tail);
            std::fs::write(dirs.installs().join(OsStr::from_bytes(&name)), b"{broken").unwrap();
            let err = Unused::checked(&dirs).err().expect("must refuse non-utf8 json");
            assert_eq!(err.code, ErrorCode::Parse);
            let report = remove_unused_of(&dirs, std::slice::from_ref(&v1), &mut |_, _| Ok(None));
            assert!(report.removed.is_empty(), "{report:?}");
            assert_eq!(report.failed.len(), 1, "{report:?}");
            assert_eq!(report.failed[0].error.code, ErrorCode::Parse);
        }
    }
}

#[cfg(test)]
mod helper_folder_tests {
    use super::*;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn tmp(tag: &str) -> Tmp {
        static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
        let seq = NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let p = std::env::temp_dir().join(format!("km-lib-helper-{tag}-{}-{seq}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p).unwrap();
        Tmp(p.canonicalize().unwrap())
    }

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    /// learned_game_folder trusts a native entry only under the name package_dll_identity gives a package's DLL, which it
    /// gives only to a DLL under a name the game loads by itself.
    #[test]
    fn only_a_package_dlls_own_name_tells_an_eml_entry_its_game_folder() {
        assert!(named_after_package_dll("World Edit - Alpha (for Kiln and EMF) (xinput1_4.dll)"));
        assert!(named_after_package_dll("AutoLootPlus (DINPUT8.DLL)"));
        for no in ["Pack (helper.dll)", "Pack (rusty_boot.dll)", " (xinput1_4.dll)", "XHL-Core", "xinput1_4.dll", "Pack (xinput1_4.dll) extra"] {
            assert!(!named_after_package_dll(no), "{no}");
        }
    }

    #[test]
    fn is_docs_file_accepts_real_docs_and_rejects_non_doc_prefix_or_dot_names() {
        for yes in [
            "LINUX.txt",
            "dinput8-chain.ini.example",
            "dinput8-chain.ini.sample",
            "README",
            "README.md",
            "README.markdown",
            "README.rst",
            "README.1st",
            "LICENSE",
            "LICENSE-MIT",
            "LICENSE.MIT",
            "LICENSE.APACHE",
            "COPYING",
            "CHANGELOG",
            "THIRD_PARTY_NOTICES",
            "vortex_override_instructions.json",
            "Uninstall Mod.bat",
            "setup.sh",
        ] {
            assert!(is_docs_file(yes), "expected doc: {yes}");
        }
        for no in [
            "",
            ".DS_Store",
            ".readme.txt",
            ".example",
            "readme.",
            "mod.json",
            "MOD.JSON",
            "kiln.mod.json",
            "native.json",
            "foo.dll.mod",
            "readme.dll",
            "readme.dll.disabled",
            "readme.dll.bak",
            "readme.json",
            "readme.jsonc",
            "readme.xml",
            "readme.mod",
            "credits.pdb",
            "notice.kfc_resources",
            "noticeboard",
            "uninstall.msi",
            "dinput8-chain.ini",
            "minimap_config.ini",
            "unlock_map_markers.log",
            "hdworld.pak",
        ] {
            assert!(!is_docs_file(no), "must not be doc: {no}");
        }
    }

    #[test]
    fn is_helper_only_dir_requires_docs_and_fails_closed_on_damaged_or_oversized_trees() {
        let t = tmp("rules");

        // Genuine helper folders (flat, nested, and with OS metadata alongside docs).
        put(&t.0, "linux/LINUX.txt", b"guide");
        put(&t.0, "linux/dinput8-chain.ini.example", b"[chain]\n");
        put(&t.0, "linux/.DS_Store", b"meta");
        assert!(is_helper_only_dir(&t.0.join("linux")));

        put(&t.0, "nested/docs/LINUX.txt", b"guide");
        put(&t.0, "nested/examples/chain.ini.sample", b"[chain]\n");
        assert!(is_helper_only_dir(&t.0.join("nested")));

        // Empty folder, empty subdirectory beside a README, and metadata-only folder must fail closed.
        let empty = t.0.join("empty");
        std::fs::create_dir_all(&empty).unwrap();
        assert!(!is_helper_only_dir(&empty), "empty dir must not be helper-only");

        put(&t.0, "empty-subdir/README.txt", b"readme");
        std::fs::create_dir_all(t.0.join("empty-subdir/src")).unwrap();
        assert!(!is_helper_only_dir(&t.0.join("empty-subdir")), "damaged dir with empty subdir must fail closed");

        put(&t.0, "meta-only/.DS_Store", b"meta");
        put(&t.0, "meta-only/Thumbs.db", b"thumbs");
        assert!(!is_helper_only_dir(&t.0.join("meta-only")), "metadata-only dir must fail closed");

        // Hidden dot-directory or hidden dot-file must fail closed.
        put(&t.0, "dot-dir/README.txt", b"readme");
        put(&t.0, "dot-dir/.git/notes.txt", b"repo");
        assert!(!is_helper_only_dir(&t.0.join("dot-dir")), "dot-dir must fail closed");

        put(&t.0, "dot-file/.notes.txt", b"hidden");
        assert!(!is_helper_only_dir(&t.0.join("dot-file")), "dotfile-only dir must fail closed");

        // Exceeding MAX_DEPTH (16) must fail closed.
        let mut deep = t.0.join("too-deep");
        for i in 0..=17 {
            deep = deep.join(format!("d{i}"));
        }
        put(&deep, "LINUX.txt", b"deep");
        assert!(!is_helper_only_dir(&t.0.join("too-deep")), "depth > 16 must fail closed");

        // Exceeding MAX_ENTRIES (4096) must fail closed.
        let wide = t.0.join("too-wide");
        std::fs::create_dir_all(&wide).unwrap();
        for i in 0..4097 {
            std::fs::write(wide.join(format!("note-{i}.txt")), b"x").unwrap();
        }
        assert!(!is_helper_only_dir(&wide), "entries > 4096 must fail closed");
    }

    #[cfg(unix)]
    #[test]
    #[cfg_attr(target_os = "macos", ignore = "APFS refuses non-UTF-8 file names, so the test can't make them")]
    fn is_helper_only_dir_fails_closed_on_non_utf8_dir_and_file_names() {
        use std::ffi::OsStr;
        use std::os::unix::ffi::OsStrExt;

        let t = tmp("non-utf8");
        let bad_dir_root = t.0.join("bad-dir");
        let bad_sub = bad_dir_root.join(OsStr::from_bytes(b"sub-\xff"));
        std::fs::create_dir_all(&bad_sub).unwrap();
        std::fs::write(bad_sub.join("LINUX.txt"), b"guide").unwrap();
        assert!(!is_helper_only_dir(&bad_dir_root), "non-UTF-8 subdir name must fail closed");

        let bad_file_root = t.0.join("bad-file");
        std::fs::create_dir_all(&bad_file_root).unwrap();
        std::fs::write(bad_file_root.join("LINUX.txt"), b"guide").unwrap();
        std::fs::write(bad_file_root.join(OsStr::from_bytes(b"\xff.txt")), b"guide").unwrap();
        assert!(!is_helper_only_dir(&bad_file_root), "non-UTF-8 file name must fail closed");
    }
}

#[cfg(test)]
mod unpack_folder_name_tests {
    use super::*;

    /// The folders that read as Kiln's unpack folder (engine_mods' Enshwick found-check and EML game folder) are exactly
    /// the ones `unpack_to_temp` makes: one tag for both, so the two cannot drift apart.
    #[test]
    fn only_the_folder_unpack_to_temp_makes_reads_as_the_unpack_folder() {
        let parent = std::env::temp_dir().join(format!("km-lib-unpack-name-{}", std::process::id()));
        let made = TempDir::new(&parent, UNPACK_TAG).unwrap();
        assert!(is_unpack_folder_name(&file_name(made.path())), "{}", made.path().display());
        drop(made);
        let _ = std::fs::remove_dir_all(&parent);
        for name in ["kiln-unpack-0a1b2c3d4e5f", ".kiln-unpacked", ".kiln-import-0a1b2c3d4e5f", "Glow Tweaks", ""] {
            assert!(!is_unpack_folder_name(name), "{name}");
        }
    }

    #[cfg(feature = "zip")]
    #[test]
    fn space_check_does_not_charge_for_a_second_copy_of_skipped_files() {
        use std::io::Write;
        let t = TempDir::new(&std::env::temp_dir(), "km-skip-space").unwrap();
        let path = t.path().join("files.zip");
        let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        z.start_file("readme.txt", zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(&[0; 65536]).unwrap();
        drop(z.finish().unwrap());
        let dirs = DataDirs::at(t.path().join("data"));
        let r = crate::fetch::with_free_space_for_tests(Some(crate::data_folder::needed_bytes(65536, 1, 4096)), || {
            import(&dirs, &[path], &mut crate::task::NoProgress)
        }).unwrap();
        assert_eq!(r.skipped.len(), 1);
        assert!(std::fs::read_dir(dirs.library()).unwrap().next().is_none());
    }

    #[cfg(feature = "zip")]
    #[test]
    fn scratch_needs_cooked_assets_once_and_only_copies_the_rest() {
        use std::io::Write;
        let t = TempDir::new(&std::env::temp_dir(), "km-cooked-space").unwrap();
        let path = t.path().join("mod.zip");
        let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        let opts = zip::write::SimpleFileOptions::default();
        z.start_file("kiln.mod.json", opts).unwrap();
        z.write_all(br#"{"id":"space","name":"Space","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"#).unwrap();
        z.start_file("M.dll", opts).unwrap();
        z.write_all(b"dll").unwrap();
        z.start_file("assets/cooked/large.bin", opts).unwrap();
        z.write_all(&[0; 65536]).unwrap();
        drop(z.finish().unwrap());
        let dirs = DataDirs::at(t.path().join("data"));
        let free = crate::data_folder::needed_bytes(65536 + 1024, 5, 4096);
        let r = crate::fetch::with_free_space_for_tests(Some(free), || {
            import(&dirs, &[path], &mut crate::task::NoProgress)
        }).unwrap();
        assert_eq!(r.imported.len(), 1, "{:?}", r.skipped);
        assert!(!path_of(&dirs, &r.imported[0]).unwrap().join("assets/cooked").exists());
    }

    #[cfg(feature = "zip")]
    #[test]
    fn unpack_to_temp_refuses_low_disk_space_before_creating_files() {
        use std::io::Write;
        let t = TempDir::new(&std::env::temp_dir(), "km-lib-unpack-space").unwrap();
        let zip_path = t.path().join("mod.zip");
        {
            let mut z = zip::ZipWriter::new(std::fs::File::create(&zip_path).unwrap());
            z.start_file("a.bin", zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(&[0u8; 4096]).unwrap();
            z.finish().unwrap();
        }
        let parent = t.path().join("out");
        std::fs::create_dir_all(&parent).unwrap();
        let e = crate::fetch::with_free_space_for_tests(Some(1024), || unpack_to_temp(&zip_path, &parent))
            .err()
            .expect("must refuse on low disk space");
        assert!(crate::quick::is_disk_space_error(&e), "{e:?}");
        assert!(std::fs::read_dir(&parent).unwrap().next().is_none(), "no leftover temp dir on refusal");
    }
}
