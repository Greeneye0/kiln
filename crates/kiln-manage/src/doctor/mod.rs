//! Kiln Doctor (0.2.0-dev.33, the launcher's Doctor page; docs/kiln/launcher/doctor.md): checks a game for the common
//! problems past support cases had (dev33/out/launcher-doctor/CATALOG.md) and offers the repair for each, never
//! without the player's yes. It is mechanism only: detect, explain, offer.
//!
//! [`scan`] reads; it changes nothing. Each [`DoctorFinding`] says what is wrong in plain words and carries its
//! [`Fix`]: one Kiln Doctor runs itself ([`FixKind::Doctor`], through [`repair`], with a backup and [`undo`] where a
//! file changes), a repair the launcher already has ([`FixKind::RuntimeRepair`] and the rest: the Doctor only points the
//! button at it), or steps for the player ([`FixKind::Advice`]). A repair runs only with the token its preview showed
//! ([`Fix::token`]): if anything changed since, it refuses and asks for a new check.
//!
//! The Doctor's own repairs:
//! - `repair-eml` restores a single, receipt-owned file from a copy Steam verifies. Keeps the displaced file.
//! - `steam-verify` ([`Check::GameData`]): the game's data files are not what Steam installed and there is no clean
//!   copy of them, so ShroudForge and EML mods cannot load. Opens Steam's "Verify integrity of game files"
//!   (`steam://validate/<app>`). Kiln records the request and waits until a later check finds Steam's files. When the
//!   files differ again after such a request, something rewrites them at every start: the finding is then a warning
//!   with steps (reason `verifyLoop`, [`FixKind::Advice`]), never Steam's check once more.
//! - `set-aside-loader` ([`Check::OutsideLoader`]): another loader's own loader file next to the game makes Kiln's
//!   adapter for that engine stand aside. Moves the file into `kiln/doctor/backups/<id>/files/` and switches its
//!   `[chain]` lines off in `kiln/chain.ini`. Undo puts both back.
//! - `chain-off` ([`Check::ChainMissing`]): `kiln/chain.ini` names a DLL that is gone. Switches those lines off.
//!   Undo puts the text back.
//! - `compat-layers` ([`Check::CompatLayers`]): Windows compatibility layers (`RUNASADMIN`, `RUNASHIGHEST`,
//!   `ELEVATECREATEPROCESS`, and older Windows compatibility modes) set for this account (`HKCU\...\AppCompatFlags\Layers`)
//!   on the game's exes, `shroudforge\shroudforge.exe`, or the launcher. Removes only those Kiln-relevant layers from the
//!   player's own HKCU values (display/other flags stay), with backup and Undo. All-users (`HKLM`) values need
//!   administrator rights and are never modified here: Doctor reports them with manual steps and points to Windows settings
//!   ([`admin`], behind Windows' own UAC prompt).
//!
//! Every repair holds the game's lock ([`crate::state::lock_game`]) and refuses while the game runs or Steam changes its
//! files. What ran is kept in `kiln/doctor/history.json` (newest first, at most [`HISTORY_MAX`]), which the support
//! report summarizes. Nothing here needs administrator rights, and nothing lowers a protection (no antivirus, Windows
//! security or UAC setting is read or written; `compat-layers` only edits the player's own HKCU compatibility layers).

pub mod admin;
pub mod compat;
pub mod creature_room;
pub mod depot;
pub mod effect_data;
pub mod effect_textures;
mod libraries;
pub(crate) mod loader_read;
pub(crate) mod lua_host;
pub mod missing_content;
pub mod model_room;
pub mod program_room;
pub mod quick;
pub mod server;
mod mixed;
mod stale_backup;
pub(crate) mod toolkit;
mod transaction;
pub mod voxel_store;
pub use compat::{CompatRegistries, CompatRegistriesMut};
pub use transaction::{repair, repair_with_compat, undo, undo_with_compat};
use transaction::read_history;
#[cfg(test)]
mod tests;

use crate::game::{GameInstall, GameKind, Platform};
use crate::install::InstallState;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::report::Level;
use crate::steam::SteamRoot;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

/// `<game>/kiln/doctor/history.json`: the repairs that ran.
pub const HISTORY: &str = "kiln/doctor/history.json";
/// `<game>/kiln/doctor/backups/<record id>/`: what a repair moved or replaced, for Undo.
pub const BACKUPS: &str = "kiln/doctor/backups";
/// Records kept in the history (the oldest go; their backup folders stay until the player removes them).
pub const HISTORY_MAX: usize = 50;
/// The game's data files the game-data check compares with Steam's record (the client's).
pub const DATA_FILES: [&str; 2] = ["enshrouded.kfc", "enshrouded.kfc_resources"];
/// Their working backups (EML's and ShroudForge's clean copy).
pub const BACKUP_FILES: [&str; 2] = ["enshrouded.kfc.bak", "enshrouded.kfc_resources.bak"];

/// What a check looks at.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum Check {
    /// The game's data files against Steam's record, and ShroudForge's word about its clean copy.
    GameData,
    /// Another loader's own loader next to the game.
    OutsideLoader,
    /// `kiln/chain.ini` lines whose DLL is gone.
    ChainMissing,
    /// Kiln's own files in the game (receipt against files).
    KilnFiles,
    /// Mods in the game folder the profile does not load.
    UnlistedMods,
    /// Mods of the profile that need a newer Kiln.
    KilnUpdate,
    /// A selected community library cannot use the binding in this installation.
    CommunityLibraries,
    /// An enabled mod failed to prepare assets for this game and mod version.
    ModCook,
    /// Steam runs with Windows' "prefer System32 images" (kiln#241).
    SteamSystem32,
    /// Manually copied EMF mod folders missing their DLL or main Lua file.
    IncompleteEmfMods,
    /// Conditional startup check when a prior start failed early with an identified third-party loader present.
    StartupLoader,
    /// Unified component inventory findings (mixed replacement proxies, unverified chaining, missing companions, unresolved loader names).
    MixedComponents,
    /// Kiln runtime or .NET runtime DLLs mistakenly imported into the mod Library (KR-ZY7P).
    RuntimeInLibrary,
    /// Dynamic Solid VoxelStore expansion or worlds exceeding vanilla's building-memory envelope (0.2.0-dev.33.10+).
    VoxelStore,
    /// A world that was loaded without things from mods it was saved with (0.2.0-dev.33.23).
    MissingContent,
    /// Almost no room left for mods' creature templates or action sequences (0.2.0-dev.33.28).
    CreatureRoom,
    /// Effects turned invisible: the game had no room for a texture (0.2.0-dev.33.28).
    EffectTextures,
    /// Effects turned invisible: the game had no room for their data (0.2.0-dev.33.28).
    EffectData,
    /// Models missing: the game had no room for them (0.2.0-dev.33.35).
    ModelRoom,
    /// Spells and buffs of mods that do nothing: the game's list of effect programs was full (0.2.0-dev.33.40).
    ProgramRoom,
    /// Windows compatibility layers (RUNASADMIN, RUNASHIGHEST, ELEVATECREATEPROCESS, older OS modes) in HKCU/HKLM (0.2.0-dev.33.17).
    CompatLayers,
    /// The Embervale Toolkit next to the game: named, never touched.
    EmbervaleToolkit,
    /// A separate EMF Lua host (`lua` mod) alongside Kiln's bundled Lua host (`kiln/plugins/emf-lua/`).
    EmfLuaHost,
    /// Mods that are on and change the game outside Kiln ([`crate::outside_mods`]): a warning only, nothing to repair.
    OutsideMods,
}

/// Who carries a fix out.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum FixKind {
    /// Kiln Doctor itself ([`repair`]).
    Doctor,
    /// The Runtime page's Repair: the installed Kiln again (`runtime_install` of [`Fix::version`]).
    RuntimeRepair,
    /// Runtime's "Switch from ShroudForge" (ShroudForge's loader took Kiln's `dinput8.dll`): its own dialog.
    SwitchFromShroudforge,
    /// Update Kiln to [`Fix::version`] (`runtime_install`).
    RuntimeUpdate,
    /// A launcher page where the player chooses ([`Fix::page`]).
    Page,
    /// Steps for the player ([`Fix::steps`]); nothing Kiln can do.
    Advice,
}

/// One change a fix makes, for its preview.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ChangeOp {
    /// A file moves (`path` to `to`), kept for Undo.
    Move,
    /// Replace a single EML output (`path`) from a Steam-verified backup (`to`).
    RestoreEml,
    /// A line of a file gets a leading `;` (`path`, `line`).
    SwitchOff,
    /// Steam checks the game's files and puts back what differs (`path`: the game folder).
    SteamVerify,
    /// Kiln's installer runs (`path`: the game folder; `to`: the version).
    Install,
    /// A per-user Windows registry value changes or is removed (`path`: value name; `line`: old text; `to`: new text or None).
    RegistryValue,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Change {
    pub op: ChangeOp,
    /// Game-relative, '/' separated (the game folder itself: "").
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub to: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub line: Option<String>,
}

/// How a finding is fixed.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Fix {
    pub kind: FixKind,
    /// [`FixKind::Doctor`]: `repair-eml`, `steam-verify`, `set-aside-loader` or `chain-off`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action: Option<String>,
    /// Exactly what changes.
    #[serde(default)]
    pub changes: Vec<Change>,
    /// The same in English, one line each. The launcher and MCP use localized change descriptions.
    #[serde(default)]
    pub lines: Vec<String>,
    /// Undo is offered after it ran (a backup is kept).
    pub undo: bool,
    /// The game must be closed for it.
    pub game_closed: bool,
    /// [`FixKind::RuntimeRepair`] / [`FixKind::RuntimeUpdate`]: the Kiln version to install.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    /// [`FixKind::Page`]: the launcher route.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub page: Option<String>,
    /// [`FixKind::Advice`]: the player's steps, in English.
    #[serde(default)]
    pub steps: Vec<String>,
    /// The plan's fingerprint: [`repair`] runs only for this one.
    pub token: String,
    /// Why it cannot run now (the game runs, Steam is updating, a repair that would lose player files).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub blocked: Option<String>,
}

/// One problem found, in plain words.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DoctorFinding {
    /// Stable IDs include `game-data-not-steam`, `outside-loader-<engine>`, `chain-missing`, `kiln-files`, `greeneye-support`, `unlisted-mods`,
    /// `kiln-update-needed`, `steam-prefers-system32`, `incomplete-emf-mods`, `startup-loader-ual`, `mixed-components`,
    /// `mod-cook`, `runtime-in-library`, `voxel-store-capped`, `voxel-store-over-vanilla`, `missing-content`, `creature-room-low`, `effect-textures-full`, `effect-data-full`, `model-room-full`, `program-room-full`, `community-libraries`, `community-libraries-dedicated` and `community-libraries-fixture`.
    pub id: String,
    pub check: Check,
    pub level: Level,
    /// One short sentence (English; the launcher says `doctor.finding.<check>` with [`DoctorFinding::args`]).
    pub title: String,
    /// What it means and what the fix does (English).
    pub text: String,
    /// Values for the launcher's own words (file names, counts, versions).
    #[serde(default)]
    pub args: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fix: Option<Fix>,
    /// The quick check before Play only ([`quick::check`]; the Doctor page leaves it out): this finding as found now,
    /// SHA-256 of its id, level, plan token and values. The launcher remembers the player's "Play anyway" for it and asks
    /// again as soon as it changes (another file size, another record), never from the token itself, which stays private.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fingerprint: Option<String>,
}

/// What a record's repair did.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum RecordState {
    Done,
    /// Steam was asked; a later check says whether its files are back.
    Waiting,
    /// The repair failed. The error also identifies any incomplete rollback.
    Failed,
    Undone,
}

/// A file a repair moved.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MovedFile {
    /// Where it was (game-relative).
    pub from: String,
    /// Where it is now (game-relative).
    pub backup: String,
    pub size: u64,
    pub sha256: String,
}

/// One repair that ran.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RepairRecord {
    /// A unique, plan-bound id, also the backup folder's name.
    pub id: String,
    pub action: String,
    /// The finding it fixed.
    pub finding: String,
    /// When it ran (RFC 3339 UTC).
    pub at: String,
    /// Who asked: `launcher` (the Doctor page) or `mcp` (an AI assistant, with the player's Yes).
    pub by: String,
    pub state: RecordState,
    /// One English sentence.
    pub summary: String,
    #[serde(default)]
    pub changes: Vec<Change>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub files: Vec<MovedFile>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub undone_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl RepairRecord {
    /// Undo is possible: a Doctor repair that changed files, chain.ini, or HKCU compatibility layers and was not undone.
    pub fn can_undo(&self) -> bool {
        self.state == RecordState::Done
            && ((matches!(self.action.as_str(), "set-aside-loader" | "chain-off")
                && (!self.files.is_empty() || self.changes.iter().any(|c| c.op == ChangeOp::SwitchOff)))
                || (self.action == "compat-layers"
                    && self.changes.iter().any(|c| c.op == ChangeOp::RegistryValue)))
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
struct History {
    format: u32,
    records: Vec<RepairRecord>,
}

/// A check's result.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Scan {
    pub game_id: String,
    /// When (RFC 3339 UTC).
    pub at: String,
    pub game_running: bool,
    pub steam_updating: bool,
    /// Worst first.
    pub findings: Vec<DoctorFinding>,
    /// Newest first. Steam checks show as done only on a positive comparison.
    pub history: Vec<RepairRecord>,
    /// Checks that could not look, and why (English).
    #[serde(default)]
    pub skipped: Vec<String>,
    /// Unified component inventory for the game folder (`crate::mixed_inventory`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub inventory: Option<crate::mixed_inventory::ComponentInventory>,
}

/// What [`scan`] reads besides the game folder.
pub struct ScanInput<'a> {
    pub dirs: &'a DataDirs,
    pub install: &'a GameInstall,
    /// Steam roots for the depot manifests (None: [`crate::steam::roots`]).
    pub roots: Option<&'a [SteamRoot]>,
    /// Kiln's install state as the launcher has it (None: [`crate::install::status`] here).
    pub install_state: Option<InstallState>,
    /// Steam runs with "prefer System32 images" (None: not known; the launcher reads it on Windows).
    pub steam_prefers_system32: Option<bool>,
}

// ---------------------------------------------------------------- scan

/// A retry is available in Mods, and Play tries again automatically. There is no file repair to apply.
#[cfg(feature = "cooktools")]
pub(crate) fn cook_finding(install: &GameInstall, file: &crate::profile::ProfileFile) -> Option<DoctorFinding> {
    if install.kind != GameKind::Client {
        return None;
    }
    let failed = crate::cook::failed_mods(install, file);
    if failed.is_empty() {
        return None;
    }
    let mut mods = failed.iter().take(5).cloned().collect::<Vec<_>>().join(", ");
    if failed.len() > 5 {
        mods.push_str(&format!(" (+{})", failed.len() - 5));
    }
    Some(DoctorFinding {
        id: "mod-cook".into(), check: Check::ModCook, level: Level::Warning,
        title: "Kiln could not prepare mod assets".into(),
        text: format!("Models, animations or sounds may be missing or out of date for {mods}. In Mods, open the mod's menu and choose Cook again. Play also retries automatically."),
        args: BTreeMap::from([("mods".into(), mods), ("count".into(), failed.len().to_string())]),
        fix: None,
        fingerprint: None,
    })
}

/// Checks the game. Reads only.
pub fn scan(input: &ScanInput<'_>) -> Scan {
    scan_with_compat(input, None)
}

/// Checks the game, also checking Windows `AppCompatFlags\Layers` when `compat` is supplied. Reads only.
pub fn scan_with_compat(input: &ScanInput<'_>, compat: Option<&CompatRegistries<'_>>) -> Scan {
    let install = input.install;
    let game = install.path.as_path();
    let process = crate::proc::find_game(install);
    let running = matches!(process, Ok(Some(_)));
    let steam = steam_state(install);
    let steam_updating = matches!(steam, Ok(true));
    let mut skipped = Vec::new();
    let mut findings = Vec::new();
    let profile = crate::profile::read_game_profile(game);
    if let Ok(file) = &profile {
        findings.extend(libraries::check(input, file.as_ref()));
        #[cfg(feature = "cooktools")]
        findings.extend(file.as_ref().and_then(|f| cook_finding(install, f)));
    }
    let profile_file = profile.unwrap_or_else(|_| {
        skipped.push("Kiln could not read the active profile to check its mods.".into());
        None
    });

    let mut verified = false;
    let log_boot = (!running && install.kind == GameKind::Client).then(|| read_kiln_log_boot(game)).flatten();
    // A missing process reader is handled at the repair itself. Keep the read-only scan usable.
    let unavailable = process.err().filter(|e| !crate::proc::table_unavailable(e)).or_else(|| steam.err()).map(|e| e.message);
    if let Some(why) = &unavailable {
        skipped.push(why.clone());
    }
    if running {
        skipped.push("Close the game to check its data files.".to_string());
    } else if steam_updating {
        skipped.push("Wait for Steam to finish before checking the game data.".into());
    } else if unavailable.is_none() {
        match check_game_data(input, log_boot.as_ref()) {
            Ok((finding, live_ok)) => {
                if let Some(f) = finding {
                    findings.push(f);
                }
                verified = live_ok;
            }
            Err(why) => skipped.push(why),
        }
    }
    let found_cell = std::cell::OnceCell::<crate::found::FoundReport>::new();
    let scan_found = || -> &crate::found::FoundReport {
        found_cell.get_or_init(|| {
            let view = profile_file.as_ref().map(crate::report::profile_view).unwrap_or_else(blank_profile);
            crate::found::scan(input.dirs, install, &view)
        })
    };
    findings.extend(check_outside_loaders(input, profile_file.as_ref(), Some(&found_cell)));
    findings.extend(check_chain_missing(game));
    let state = match &input.install_state {
        Some(s) => Some(s.clone()),
        None => crate::install::status(input.dirs, install).ok(),
    };
    let inv = crate::mixed_inventory::inspect_game(
        game,
        state.as_ref().and_then(|s| s.receipt.as_ref()),
        None,
    );
    if let Some(st) = &state {
        findings.extend(check_kiln_files(game, st, profile_file.as_ref(), Some(&inv)));
        findings.extend(check_kiln_update(input, st, profile_file.as_ref()));
    } else {
        skipped.push("Kiln could not check the installed runtime.".into());
    }
    findings.extend(check_mixed_components(&inv));
    let found = scan_found();
    if profile_file.is_some() {
        findings.extend(unlisted_mods_finding(found, install.kind == GameKind::Server));
    }
    findings.extend(incomplete_emf_finding(found));
    findings.extend(outside_mods_finding(crate::outside_mods::in_game(Some(input.dirs), game, profile_file.as_ref(), Some(found))));
    findings.extend(check_runtime_in_library(input.dirs));
    if !running && install.kind == GameKind::Client {
        findings.extend(check_startup_loader(input, log_boot.as_ref()));
    }
    if install.platform == Platform::Windows && input.steam_prefers_system32 == Some(true) {
        findings.push(steam_system32_finding());
    }
    findings.extend(compat::check(install, compat, &mut skipped));
    findings.extend(voxel_store::check(input, &mut skipped));
    findings.extend(missing_content::check(game));
    findings.extend(creature_room::check(game));
    findings.extend(effect_textures::check(game));
    findings.extend(effect_data::check(game));
    findings.extend(model_room::check(game));
    findings.extend(program_room::check(game));
    findings.extend(toolkit::check(game));
    findings.extend(lua_host::check(input, profile_file.as_ref()));
    let history = read_history(game);
    let history_problem = history.as_ref().err().map(|_| "Kiln Doctor could not read its repair history. It will leave your files alone.".to_string());
    skipped.extend(history_problem.clone());
    for f in &mut findings {
        if let Some(fix) = &mut f.fix
            && fix.blocked.is_none()
            && fix.game_closed
        {
            if fix.kind == FixKind::Doctor {
                fix.token = for_game(install, &fix.token);
            }
            if running {
                fix.blocked = Some(format!("{} is running: close the game first.", install.exe));
            } else if steam_updating {
                fix.blocked = Some("Steam is updating or checking the game's files: wait until it is done.".into());
            } else if fix.kind == FixKind::Doctor {
                fix.blocked = unavailable.clone().or_else(|| history_problem.clone()).or_else(|| {
                    (!game.join(crate::paths::game::KILN).is_dir()).then(|| "Kiln's game folder is missing. Check the installation on Runtime.".into())
                });
            }
        }
    }
    findings.sort_by(|a, b| a.level.cmp(&b.level).then(a.check.cmp(&b.check)).then(a.id.cmp(&b.id)));
    let mut history = history.unwrap_or_default().records;
    // Only offer Undo for the same record we will require under the game lock.
    for r in &mut history {
        if r.can_undo() && !transaction::has_snapshot(install, r) {
            r.files.clear();
            r.changes.clear();
            skipped.push("A repair's backup record is missing or has changed. Undo is unavailable for that repair.".into());
        }
        if r.state == RecordState::Waiting && r.action == "steam-verify" && verified {
            r.state = RecordState::Done;
        }
    }
    let inventory = (!inv.components.is_empty() || !inv.issues.is_empty()).then_some(inv);
    Scan { game_id: install.id.clone(), at: crate::util::now_rfc3339(), game_running: running, steam_updating, findings, history, skipped, inventory }
}

/// The finding `id` of a fresh check (None: not found now).
pub fn find(input: &ScanInput<'_>, id: &str) -> Option<DoctorFinding> {
    find_with_compat(input, None, id)
}

/// The finding `id` of a fresh check with optional Windows compatibility-layer registries (None: not found now).
pub fn find_with_compat(input: &ScanInput<'_>, compat: Option<&CompatRegistries<'_>>, id: &str) -> Option<DoctorFinding> {
    scan_with_compat(input, compat).findings.into_iter().find(|f| f.id == id)
}

fn steam_state(install: &GameInstall) -> Result<bool> {
    let Some(lib) = &install.library else { return Ok(false) };
    let m = depot::app_record(lib, install.app_id)?.map(|(app, _)| app)
        .filter(|m| m.app_id == install.app_id && m.state_flags != 0 && crate::winpath::same_folder(&m.install_dir, &install.path))
        .ok_or_else(|| refused("Steam's record for this game is missing or has changed. Check the game folder in Steam."))?;
    Ok(m.updating)
}

fn for_game(install: &GameInstall, token: &str) -> String {
    token_of(&[install.id.clone(), install.path.to_string_lossy().into_owned(), token.into()])
}

fn token_of(parts: &[String]) -> String {
    crate::hash::sha256_hex(&serde_json::to_vec(parts).expect("strings serialize"))
}

// ---------------------------------------------------------------- game data (steam-verify)

/// Whether the archive originals a mod loader kept in the client folder `game` (`enshrouded.kfc.bak` +
/// `enshrouded.kfc_resources.bak`) are stale: no longer the installed game's own data, because an update, a rollback or
/// a branch switch replaced the archive after they were kept. The one notion of a stale backup in Kiln: the game-data
/// page decides it so (the check before Play only guesses from the build tags when hashing would be slow), and
/// gameart reads the originals (`Kfc::unpatched`) only when this is not `Some(true)`.
/// - Steam's file list for this folder is on the machine: stale unless the backup header has Steam's size and SHA-1 and
///   the backup resources Steam's size (a patched live header that carries another build tag does not matter).
/// - Otherwise: stale when the KFC4 build tags of the live and the backup header differ (EML and ShroudForge keep the
///   tag verbatim; [`mixed::stale_version`]).
///
/// None: it cannot be told (a file missing, unreadable or not a regular file).
pub fn backup_stale(game: &Path) -> Option<bool> {
    if let Some((header, resources)) = steam_data_files(game) {
        let b = file_facts(game, BACKUP_FILES[0], true).ok()??;
        let r = file_facts(game, BACKUP_FILES[1], false).ok()??;
        return Some(b != (header.size, header.sha1) || r.0 != resources.size);
    }
    mixed::stale_version(game, None)
}

/// Steam's listing of the client archive (`enshrouded.kfc` with its SHA-1, `enshrouded.kfc_resources`) for a game folder
/// in a Steam library whose app record names this very folder; None otherwise.
fn steam_data_files(game: &Path) -> Option<(depot::Listed, depot::Listed)> {
    let dir = crate::steam::canon(game);
    let app_id = crate::game::exe_kind(&dir)?.2;
    let lib = crate::game::library_of(&dir)?;
    let m = crate::steam::app_manifest(&lib, app_id).ok().flatten()?;
    if !crate::steam::same_path(&crate::steam::canon(&m.install_dir), &dir) {
        return None;
    }
    let depot::Installed::Known { files, .. } = depot::installed(&lib, app_id, &crate::steam::roots().unwrap_or_default()) else {
        return None;
    };
    let (k, r) = (files.get(DATA_FILES[0])?, files.get(DATA_FILES[1])?);
    (k.sha1.is_some() && k.size > 0 && r.size > 0).then(|| (k.clone(), r.clone()))
}

/// Hash resources only for a suspected mixed pair in the full check.
fn file_facts(game: &Path, name: &str, hash: bool) -> Result<Option<(u64, Option<[u8; 20]>)>> {
    use sha1::{Digest, Sha1};
    let Some(p) = game_file(game, name)? else { return Ok(None) };
    let meta = std::fs::metadata(&p)?;
    if !meta.is_file() {
        return Err(refused("The game data is not a regular file."));
    }
    let digest = if hash && let Some(bytes) = loader_read::limited_bytes(&p) {
        // before Play (a header of at most 16 MiB)
        let bytes = bytes.map_err(|why| refused(why.why()))?.ok_or_else(|| refused("The game data changed while it was read."))?;
        Some(Sha1::digest(&bytes).into())
    } else if hash {
        let mut f = std::fs::File::open(&p)?;
        let mut h = Sha1::new();
        use std::io::Read;
        let mut buf = vec![0; 1 << 16];
        loop {
            let n = f.read(&mut buf)?;
            if n == 0 { break; }
            h.update(&buf[..n]);
        }
        Some(h.finalize().into())
    } else { None };
    Ok(Some((meta.len(), digest)))
}

fn check_game_data(input: &ScanInput<'_>, log_boot: Option<&crate::logs::BootState>) -> std::result::Result<(Option<DoctorFinding>, bool), String> {
    game_data(input, true, log_boot, None)
}

/// A step of the check before Play that its time cut short ([`quick::Quick::skipped`]).
const OUT_OF_TIME: &str = "not checked (out of time)";

/// [`check_game_data`]. Before Play only the stale-header case needs a digest. Never hash resources there.
/// Every loader and header it reads is held to `deadline` ([`loader_read::within`]). Err([`OUT_OF_TIME`]) when that passed
/// before it was clear who wrote the files, and Err too when a file that tells it could not be read: which loader wrote
/// them decides what helps, so then no finding rather than the wrong steps.
/// Returns `(finding, live_verified)` so a post-verify stale-backup warning can still let a waiting
/// `steam-verify` history record flip to `Done`.
fn game_data(
    input: &ScanInput<'_>,
    hash: bool,
    log_boot: Option<&crate::logs::BootState>,
    deadline: Option<std::time::Instant>,
) -> std::result::Result<(Option<DoctorFinding>, bool), String> {
    let (compared, unread) = loader_read::within(deadline, || compare_game_data(input, hash, log_boot, deadline));
    match unread {
        None => {}
        Some(loader_read::Unread::OutOfTime) => return Err(OUT_OF_TIME.into()),
        Some(why) => return Err(format!("not compared: a file that shows who wrote the data files was not read ({})", why.why())),
    }
    let (mut finding, live_ok) = compared?;
    if let Some(f) = &mut finding {
        toolkit::note_game_data(&input.install.path, hash, f, deadline);
    }
    Ok((finding, live_ok))
}

fn compare_game_data(
    input: &ScanInput<'_>,
    hash: bool,
    log_boot: Option<&crate::logs::BootState>,
    deadline: Option<std::time::Instant>,
) -> std::result::Result<(Option<DoctorFinding>, bool), String> {
    let install = input.install;
    if install.kind != GameKind::Client {
        return Ok((None, false));
    }
    let game = install.path.as_path();
    let Some(library) = install.library.as_deref() else {
        return Err("The game is outside a Steam library. Kiln could not compare its files with Steam's copy.".into());
    };
    if install.app_id != crate::CLIENT_APP_ID {
        return Err("Steam's app record does not identify this game folder.".into());
    }
    let roots_owned;
    let roots = match input.roots {
        Some(r) => r,
        None => {
            roots_owned = crate::steam::roots().unwrap_or_default();
            &roots_owned
        }
    };
    let read = |name, hash| file_facts(game, name, hash).map_err(|_| format!("Kiln could not read {name}. Check again when the files are available."));
    let header = read(DATA_FILES[0], hash)?;
    let resources = read(DATA_FILES[1], false)?;
    let backup = read(BACKUP_FILES[0], hash)?;
    let backup_resources = read(BACKUP_FILES[1], false)?;
    let facts = (header, resources, backup, backup_resources);
    let steam = depot::installed(library, install.app_id, roots);
    let listed = match &steam {
        depot::Installed::Known { files, .. } => files.get(DATA_FILES[0]).zip(files.get(DATA_FILES[1])),
        depot::Installed::Unknown(_) => None,
    };
    let Some((kfc, res)) = listed.filter(|(k, r)| k.sha1.is_some() && k.size > 0 && r.size > 0) else {
        // A prior failure does not prove that a backup present now is bad. The quick check before Play never shows a
        // finding from an earlier start's record: only a mismatch with Steam's list now.
        if hash && mixed::failed_backup(game) {
            let mut f = game_data_finding(input, "EML could not make a clean backup at the last start", None, &serde_json::to_string(&facts).unwrap());
            f.title = "EML could not make a clean backup at the last start.".into();
            f.args.insert("reason".into(), "emlBackup".into());
            mixed::add_mods(game, &mut f);
            return Ok((Some(f), false));
        }
        let sf_stale = backup.is_none() || backup_resources.is_none() || mixed::stale_version(game, None) == Some(true);
        if hash && sf_stale && sf_clean_copy_failure(game, install.platform != Platform::Windows) {
            let what = if backup.is_none() || backup_resources.is_none() {
                "ShroudForge could not use a clean copy at the last start and the backup is incomplete"
            } else {
                "ShroudForge could not use a clean copy at the last start because the backup is of another game build"
            };
            let mut f = game_data_finding(input, what, None, &serde_json::to_string(&facts).unwrap());
            mixed::add_mods(game, &mut f);
            if backup.is_some() && backup_resources.is_some() {
                f.args.insert("reason".into(), "sfStale".into());
                stale_backup::enrich_sf_stale(input, roots, &mut f);
            }
            return Ok((Some(f), false));
        }
        return Err("Steam's file list is unavailable. Kiln could not check the game data.".into());
    };
    let wanted = (Some((kfc.size, if hash { kfc.sha1 } else { None })), Some((res.size, None)));
    if (backup, backup_resources) == wanted {
        // A patched pair normally has a perfectly good backup. Only when the live resources differ and
        // both headers could be Steam's by size, look for a build change (two tiny version reads).
        if hash || header != wanted.0 || resources == wanted.1 { return Ok((None, true)); }
        // The page hashes the backup header and finds nothing when it is Steam's. Two version tags that differ (the
        // live header may carry another tag) agree with it only after the same comparison, when the header is small
        // enough to hash before Play (33.13: else Fix opened a page that had nothing to fix, at every start).
        let stale = match mixed::stale_version(game, kfc.sha1) {
            Some(false) => false,
            Some(true) => kfc.size > 16 << 20 || read(BACKUP_FILES[0], true)? != Some((kfc.size, kfc.sha1)),
            None => kfc.size <= 16 << 20 && read(BACKUP_FILES[0], true)? != Some((kfc.size, kfc.sha1)),
        };
        if !stale { return Ok((None, true)); }
    } else if (header, resources) == wanted {
        let backup_stale = backup.is_some_and(|b| Some(b) != wanted.0)
            || backup_resources.is_some_and(|b| Some(b) != wanted.1);
        // Changed bytes need not change length. Hash only on the full page with a stale backup.
        if !hash || !backup_stale || res.sha1.is_none()
            || read(DATA_FILES[1], true)? == Some((res.size, res.sha1))
        {
            let warn = if hash && backup_stale {
                stale_backup::after_verify_finding(input, roots, backup, backup_resources, (kfc.size, kfc.sha1), res.size)
            } else {
                None
            };
            return Ok((warn, true));
        }
    }
    if hash && let Ok(plan) = mixed::Plan::read(input, usize::from(header == wanted.0)) {
        return Ok((Some(plan.finding()), false));
    }
    let live_header_matches = header == wanted.0;
    let live_resources_matches = resources == wanted.1;
    if let (Some((header_size, _)), Some(_)) = (header, resources)
        // which loader wrote the files decides what helps: without the time to look, no finding rather than the wrong steps
        && let Some(writer) = mixed::standalone_eml_writer(game, log_boot, deadline).map_err(|_| OUT_OF_TIME.to_string())?
    {
        let backup_header_stale = match backup {
            Some(_) if backup != wanted.0 => true,
            // as the page decides it (a hashed backup header): another version tag alone does not make it stale
            Some(_) if !hash => match mixed::stale_version(game, kfc.sha1) {
                Some(false) => false,
                Some(true) | None => kfc.size > 16 << 20 || read(BACKUP_FILES[0], true)? != Some((kfc.size, kfc.sha1)),
            },
            _ => false,
        };
        let backup_mismatched = backup_header_stale || (backup_resources.is_some() && backup_resources != wanted.1);
        let other_owner = backup_mismatched
            || mixed::has_shroudforge_data_ownership(game)
            || sf_clean_copy_failure(game, install.platform != Platform::Windows)
            || mixed::has_kiln_eml_live_header(game, header_size, hash);
        if !other_owner {
            let live_header_is_steam = if !live_header_matches {
                false
            } else if hash {
                true
            } else if kfc.size <= 16 << 20 {
                read(DATA_FILES[0], true)? == Some((kfc.size, kfc.sha1))
            } else {
                true
            };
            if !live_header_is_steam {
                let changed_files = if !live_resources_matches {
                    format!("{} and {}", DATA_FILES[0], DATA_FILES[1])
                } else {
                    DATA_FILES[0].to_string()
                };
                let missing_backup = if backup.is_none() {
                    Some(BACKUP_FILES[0])
                } else if backup_resources.is_none() {
                    Some(BACKUP_FILES[1])
                } else {
                    None
                };
                let evidence = serde_json::to_string(&(facts, wanted)).expect("file facts serialize");
                return Ok((Some(mixed::standalone_eml_finding(&writer, &changed_files, missing_backup, &evidence)), false));
            }
        }
    }
    let (reason, file, what) = match header {
        None => ("missing", DATA_FILES[0], format!("{} is missing", DATA_FILES[0])),
        Some((s, _)) if s != kfc.size => ("size", DATA_FILES[0], format!("{} has {s} bytes, Steam's has {}", DATA_FILES[0], kfc.size)),
        _ if resources.is_none() => ("missing", DATA_FILES[1], format!("{} is missing", DATA_FILES[1])),
        _ if resources.is_some_and(|r| r.0 != res.size) => ("size", DATA_FILES[1],
            format!("{} has {} bytes, Steam's has {}", DATA_FILES[1], resources.unwrap().0, res.size)),
        _ => ("different", "", "The game data differs from Steam's copy".into()),
    };
    let (missing_backup, bak) = if backup.is_none() {
        (Some(BACKUP_FILES[0]), "there is no clean copy (enshrouded.kfc.bak is missing)")
    } else if backup_resources.is_none() {
        (Some(BACKUP_FILES[1]), "the backup is missing enshrouded.kfc_resources.bak")
    } else {
        (None, "the backup is not Steam's either")
    };
    let evidence = serde_json::to_string(&(facts, wanted)).expect("file facts serialize");
    let mut f = game_data_finding(input, &format!("{what}, and {bak}"), Some(kfc.size), &evidence);
    f.args.insert("reason".into(), reason.into());
    if !file.is_empty() {
        f.args.insert("file".into(), file.into());
    }
    if let Some(name) = missing_backup {
        f.args.insert("backupFile".into(), name.into());
    }
    let resource = file == DATA_FILES[1];
    if let Some((s, _)) = if resource { resources } else { header } {
        f.args.insert("size".into(), s.to_string());
        f.args.insert("steamSize".into(), if resource { res.size } else { kfc.size }.to_string());
    }
    mixed::add_mods(game, &mut f);
    let stale_step = if hash {
        stale_backup::enrich_steam_verify(input, roots, backup, backup_resources, (kfc.size, kfc.sha1), res.size, &what, &mut f)
    } else {
        None
    };
    if let Some(rec) = verify_requested(game).filter(|r| written_since(game, &r.at, hash)) {
        verify_loop(&mut f, &rec, &what, stale_step.as_deref());
    }
    Ok((Some(f), false))
}

/// The newest `steam-verify` record that asked Steam to check the files (`Waiting`) or saw Steam's files after it
/// (`Done`). Read bounded, as before Play ([`quick::small_json`]); a history Kiln cannot read counts as none.
fn verify_requested(game: &Path) -> Option<RepairRecord> {
    let history = quick::small_json::<History>(game, HISTORY).filter(|h| h.format == 1)?;
    history.records.into_iter().find(|r| r.action == "steam-verify" && matches!(r.state, RecordState::Done | RecordState::Waiting))
}

/// Someone other than Kiln wrote a live data file after `at` (the record's RFC 3339 time, whole seconds): the mismatch
/// came back after Steam's check was asked for. Files untouched since then (Steam not started yet, its check called off)
/// still get Steam's check. A tool that restores the files with their old times looks untouched here: Steam's check, as
/// before. Writes Kiln's own last pass recorded ([`kiln_wrote`]) are no other loader's either: Steam's check stays.
fn written_since(game: &Path, at: &str, hash: bool) -> bool {
    let Some(at) = crate::util::parse_rfc3339(at) else { return false };
    let newest = DATA_FILES.iter().filter_map(|name| {
        game_file(game, name).ok().flatten()
            .and_then(|p| std::fs::metadata(p).and_then(|m| m.modified()).ok())
            .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
            .and_then(|d| i64::try_from(d.as_secs()).ok())
    }).max();
    newest.is_some_and(|s| s > at) && !kiln_wrote(game, at, newest.unwrap_or_default(), hash)
}

/// Kiln's own last pass wrote the live data files, by that pass's own record, not by their times alone (KR-2QZ6). The
/// pass is one of
/// - kiln-eml's: its completed ownership receipt (`kiln/eml/ownership/enshrouded.json`) names the live pair as its
///   output (the header's digest, the resources' size), and the pass ended when kiln-eml wrote it
///   ([`mixed::kiln_eml_pass_end`]);
/// - Kiln's hosted ShroudForge's: Kiln's adapter hosted ShroudForge in Kiln's last start and ShroudForge recorded that
///   start's pass ([`crate::sf_startup::hosted_pass_end`]);
///
/// and it explains the writes: it ended at or after the request at `at`, and no data file was written after it ended
/// (`newest`, with the same two minutes of clock slack [`crate::sf_startup::applied`] allows). A receipt or record from
/// before the request, or a write after the pass, is someone else's. So is every write while a loader that rewrites the
/// data files itself is next to the game or chained ([`data_loader_beside`]): a pass's record cannot tell its writes
/// from that loader's in the same start (KR-2QZ6 had ShroudForge's own loader and Kiln's hosted pass both).
fn kiln_wrote(game: &Path, at: i64, newest: i64, hash: bool) -> bool {
    let explains = |end: i64| end >= at && newest <= end.saturating_add(crate::sf_startup::BOOT_SLACK as i64);
    let pass = mixed::kiln_eml_pass_end(game, hash).is_some_and(explains)
        || crate::sf_startup::hosted_pass_end(game).and_then(|e| i64::try_from(e).ok()).is_some_and(explains);
    pass && !data_loader_beside(game)
}

/// A loader that rewrites the game's data files itself is there: ShroudForge's own or EML's next to the game or chained
/// (`kiln/chain.ini`, EMF's `dinput8-chain.ini`), the data-writing loaders of `stale_backup`, or EML-R's next to the
/// game (as `own_loaders::interpreter_blocker` looks for it; [`crate::own_loaders::find`] lists it under no kind).
fn data_loader_beside(game: &Path) -> bool {
    use crate::engines::Engine;
    use crate::own_loaders::Via;
    crate::own_loaders::find(game, None).iter()
        .any(|l| matches!(l.engine, Engine::ShroudForge | Engine::Eml) && matches!(l.via, Via::Proxy | Via::Chain | Via::EmfChain))
        || crate::engines::scan_proxies(game).iter().any(|s| s.class.kind == crate::pe::ProxyKind::EmlR)
}

/// The data files differ from Steam's again after Steam's check was asked for: something rewrites them at every start
/// (another loader or tool), so a second check would only repeat the loop (33.13, a player's popup at every start).
/// The finding stays `game-data-not-steam`, as a warning with steps ([`FixKind::Advice`], reason `verifyLoop`, the
/// mismatch it replaces in `mismatch`): Fix can never open Steam's check again from here. With a stale backup and
/// separate loaders found on the page, `stale_step` is that enrichment's own step (the old backups, then each loader's
/// own action: a `dinput8.dll` loader is repaired on Runtime, a chained one switched off in its chain file).
/// The words follow the record (`verifyState`, `verifyAt`): only one Kiln saw finish (`Done`) says Steam's check ran;
/// one still `Waiting` says it was asked for then and not seen to finish (KR-2QZ6). The steps are the same.
fn verify_loop(f: &mut DoctorFinding, rec: &RepairRecord, what: &str, stale_step: Option<&str>) {
    let mismatch = f.args.get("reason").cloned().unwrap_or_default();
    f.args.insert("reason".into(), "verifyLoop".into());
    f.args.insert("mismatch".into(), mismatch);
    let waiting = rec.state == RecordState::Waiting;
    f.args.insert("verifyState".into(), if waiting { "waiting" } else { "done" }.into());
    f.args.insert("verifyAt".into(), rec.at.clone());
    f.level = Level::Warning;
    let stale = f.args.get("staleBackupLoaders").cloned().zip(f.args.get("staleBackupFiles").cloned()).zip(stale_step);
    let found = stale.as_ref().map(|((loaders, files), step)| {
        format!(" Kiln found {loaders} and the old backup {files}. {step}")
    }).unwrap_or_default();
    let mods = f.args.get("mods").map(|m| format!(" Affected mods include {m}.")).unwrap_or_default();
    if waiting {
        f.title = "Kiln asked Steam to check the game's files, but they changed again after that.".into();
        f.text = format!(
            "{what}. Kiln asked Steam to check the game's files at {}, and has not seen that check finish, but {} or {} \
             changed after that. If another mod loader or tool rewrites them each time the game starts, asking Steam again \
             would only repeat this. Find it and move it out of the game folder or switch it off, then verify once in Steam \
             and start through Kiln.{found}{mods}",
            rec.at, DATA_FILES[0], DATA_FILES[1],
        );
    } else {
        f.title = "Steam already checked the game's files, but something changes them again at every start.".into();
        f.text = format!(
            "{what}, although Steam's file check ran ({}). Another mod loader or tool rewrites {} or {} each time the game starts, \
             so checking them in Steam again would only repeat this. Find it and move it out of the game folder or switch it off, \
             then verify once in Steam and start through Kiln.{found}{mods}",
            rec.at, DATA_FILES[0], DATA_FILES[1],
        );
    }
    let find = match &stale {
        Some((_, step)) => (*step).to_owned(),
        None => format!(
            "Find the other mod loader or tool that changes {} and {} when the game starts (another ShroudForge or EML install, or a mod manager) and move it out of the game folder or switch it off.",
            DATA_FILES[0], DATA_FILES[1]
        ),
    };
    let token = f.fix.as_ref().map(|x| x.token.clone()).unwrap_or_default();
    f.fix = Some(Fix {
        kind: FixKind::Advice,
        action: None,
        changes: Vec::new(),
        lines: Vec::new(),
        undo: false,
        game_closed: false,
        version: None,
        page: None,
        steps: vec![
            "Close the game.".into(),
            find,
            "Verify integrity of game files in Steam once, then start the game through Kiln.".into(),
        ],
        token: token_of(&["verify-loop".into(), token, rec.id.clone()]),
        blocked: None,
    });
}

fn sf_clean_copy_failure(game: &Path, wine: bool) -> bool {
    if crate::sfi_routing::route_of(game).interpreter() {
        return false;
    }
    crate::sf_startup::failure(game, wine).is_some_and(|failure| failure.needs_client_verify())
}

fn game_data_finding(input: &ScanInput<'_>, what: &str, steam_size: Option<u64>, evidence: &str) -> DoctorFinding {
    let install = input.install;
    let uri = format!("steam://validate/{}", install.app_id);
    let change = Change { op: ChangeOp::SteamVerify, path: String::new(), to: None, size: None, line: None };
    let lines = vec![format!("Steam checks the game's files ({uri}) and downloads the ones that differ. Kiln records the request. Only Steam changes game data.")];
    let mut args = BTreeMap::new();
    if let Some(s) = steam_size {
        args.insert("steamSize".into(), s.to_string());
    } else {
        args.insert("reason".into(), "startup".into());
    }
    DoctorFinding {
        id: "game-data-not-steam".into(),
        check: Check::GameData,
        level: Level::Problem,
        title: if steam_size.is_some() {
            "The game's data files differ from Steam's files and there is no clean backup."
        } else {
            "ShroudForge could not find a usable backup at the last start."
        }.into(),
        text: format!(
            "{what}. ShroudForge and EML mods need a clean copy of the game's data. Verify integrity of game files in Steam, then start through Kiln to make a fresh backup."
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Doctor,
            action: Some("steam-verify".into()),
            changes: vec![change],
            lines,
            undo: false,
            game_closed: true,
            version: None,
            page: None,
            steps: Vec::new(),
            token: token_of(&["steam-verify".into(), uri, what.to_string(), evidence.to_string()]),
            blocked: None,
        }),
        fingerprint: None,
    }
}

// ---------------------------------------------------------------- outside loaders (set-aside-loader)

/// The loaders Kiln hosts itself, whose own loader the Doctor may set aside.
fn hosted_engine(engine: crate::engines::Engine) -> bool {
    use crate::engines::Engine::*;
    matches!(engine, Eml | ShroudForge | Greeneye | Flame | Shroudtopia | Set | Enshwick | Dllmod)
}

/// One outside loader the Doctor would set aside: its files next to the game and its `[chain]` lines.
#[derive(Debug, Clone, PartialEq, Eq)]
struct LoaderPlan {
    engine: crate::engines::Engine,
    kinds: Vec<ModKind>,
    /// Game-relative files next to the game.
    files: Vec<(String, u64, String)>,
    /// `[chain]` entries (as chain.ini writes them).
    chain: Vec<String>,
    targets: BTreeMap<String, String>,
    chain_hash: String,
    /// Mods only that loader ran: in its folder, not in the profile.
    only_there: Vec<String>,
}

fn engine_word(engine: crate::engines::Engine) -> String {
    serde_json::to_value(engine).ok().and_then(|v| v.as_str().map(str::to_string)).unwrap_or_else(|| "loader".into())
}

/// The engine's plugin stood aside at the last start (its `kiln/state/<plugin>.json`).
/// Stepping aside for a qualifying native host (`hostedBy` in `greeneye.json`) is not an own-loader stand-aside.
fn stood_aside_last_start(game: &Path, kinds: &[ModKind]) -> bool {
    crate::engine_mods::status(game).iter().filter(|s| kinds.contains(&s.kind)).any(|s| {
        s.state.as_ref().is_some_and(|st| {
            crate::report::stood_aside(st)
                && !(s.kind == ModKind::Greeneye && crate::native_hosts::state_host(st).is_some())
        })
    })
}

fn loader_plans(input: &ScanInput<'_>, profile: Option<&crate::profile::ProfileFile>) -> Vec<LoaderPlan> {
    loader_plans_with_found(input, profile, None)
}

fn loader_plans_with_found(
    input: &ScanInput<'_>,
    profile: Option<&crate::profile::ProfileFile>,
    found_cell: Option<&std::cell::OnceCell<crate::found::FoundReport>>,
) -> Vec<LoaderPlan> {
    use crate::own_loaders::Via;
    let install = input.install;
    let game = install.path.as_path();
    let Some(profile) = profile else { return Vec::new() };
    let view = crate::own_loaders::ProfileView::of_file(profile);
    let loaders = crate::own_loaders::find(game, Some(&view));
    let chain = chain_bytes(game);
    let windows = install.platform == Platform::Windows;
    let mut plans: Vec<LoaderPlan> = Vec::new();
    for l in loaders.iter().filter(|l| matches!(l.via, Via::Proxy | Via::Chain)) {
        if !hosted_engine(l.engine) || l.delivery == crate::own_loaders::Delivery::None {
            continue;
        }
        let name = match l.file.strip_prefix("kiln/") {
            Some(line) if l.via == Via::Chain => chain_file(&line.replace('/', "\\")),
            _ => l.file.replace('\\', "/"),
        };
        // Classify and hash the same bytes, including chained DLLs. A cached scan is only a hint.
        if l.via == Via::Proxy && !movable(&name) {
            continue;
        }
        let Ok(Some(path)) = game_file(game, &name) else { continue };
        let Some((engine, sha, size)) = loader_bytes(&path) else { continue };
        if engine != l.engine {
            continue;
        }
        let plan = match plans.iter_mut().position(|p| p.engine == l.engine) {
            Some(i) => &mut plans[i],
            None => {
                plans.push(LoaderPlan { engine: l.engine, kinds: Vec::new(), files: Vec::new(), chain: Vec::new(), targets: BTreeMap::new(), chain_hash: String::new(), only_there: Vec::new() });
                plans.last_mut().unwrap()
            }
        };
        if !plan.kinds.contains(&l.kind) {
            plan.kinds.push(l.kind);
        }
        match l.via {
            Via::Proxy => {
                if !plan.files.iter().any(|f| f.0.eq_ignore_ascii_case(&name)) {
                    plan.files.push((name, size, sha));
                }
            }
            _ => {
                let entry = l.file.strip_prefix("kiln/").or_else(|| l.file.strip_prefix("kiln\\")).unwrap_or(&l.file).replace('/', "\\");
                if !plan.chain.iter().any(|c| c.eq_ignore_ascii_case(&entry)) {
                    plan.targets.insert(entry.clone(), sha);
                    plan.chain.push(entry);
                }
            }
        }
    }
    // a plan counts only when Kiln runs mods of its kinds ([`loader_counts`]; else the loader runs its own folder on
    // purpose), and the loader loads: always on Windows, under Wine/Proton only with an override (its plugin stood aside)
    let sf_dropins = std::cell::OnceCell::new();
    plans.retain_mut(|p| {
        if !p.chain.is_empty() {
            let Ok(Some(bytes)) = &chain else { return false };
            p.chain_hash = crate::hash::sha256_hex(bytes);
        }
        (!p.files.is_empty() || !p.chain.is_empty())
            && loader_counts(game, profile, &view, p.engine, &p.kinds, &sf_dropins)
            && (windows || stood_aside_last_start(game, &p.kinds))
    });
    if plans.is_empty() {
        return plans;
    }
    let owned;
    let found = match found_cell {
        Some(cell) => cell.get_or_init(|| crate::found::scan(input.dirs, install, &crate::report::profile_view(profile))),
        None => {
            owned = crate::found::scan(input.dirs, install, &crate::report::profile_view(profile));
            &owned
        }
    };
    for p in &mut plans {
        // ShroudForge drop-ins: Kiln's hosted ShroudForge reads the same mods folder, so none stops running
        if p.engine == crate::engines::Engine::ShroudForge && sf_dropins.get().copied() == Some(true) {
            continue;
        }
        p.only_there = found
            .mods
            .iter()
            .filter(|m| m.kind.is_some_and(|k| p.kinds.contains(&k)) && m.profile_mod.is_none() && m.via == Some(crate::found::FoundVia::OwnLoader))
            .map(|m| m.name.clone())
            .collect();
    }
    plans
}

/// The loader-plan gate, the Doctor page's and the quick check's: another engine's own loader next to the game counts
/// only when Kiln runs mods it would take, that is the profile has mods of its `kinds` switched on, or (ShroudForge's own
/// loader) Kiln hosts ShroudForge for the profile's ShroudForge drop-ins ([`crate::own_loaders::hosts_shroudforge`]).
/// Without either the loader runs its own folder on purpose. KR-2QZ6: with drop-ins only, ShroudForge 1.8.4's own
/// loader stayed unflagged, ran in place of Kiln's ShroudForge 1.8.5 and put its old backups back at every start.
/// `sf_dropins` keeps the drop-in answer (Some(true): counted through drop-ins only) for the plan's affected mods.
#[cfg(feature = "sfi-scan")]
fn interpreter_hosts_sf_dropins(game: &Path) -> bool {
    use crate::sf_paths::{ci_child, scan, Field, Scan};
    if !game.join(crate::sfi_routing::INTERPRETER_PLUGIN).is_file() {
        return false;
    }
    let inputs = crate::sfi_routing::inputs_of(game);
    if inputs.selected != Some(crate::sfi_backend::Backend::Kiln)
        || inputs.env_off
        || !inputs.interpreter
        || !matches!(inputs.own_loader, Some(crate::sfi_routing::OwnLoader::ShroudForge(_)))
    {
        return false;
    }
    std::fs::read_dir(game.join(crate::sfi_routing::INTERPRETER_MODS)).into_iter().flatten().flatten().any(|e| {
        let ext = ci_child(&e.path(), "extended.mod.json");
        if !std::fs::metadata(&ext).is_ok_and(|m| m.is_file()) { return false; }
        let Scan::Doc(d @ Field::Obj(_)) = scan(&ext, &["enabled", "launcher"], &[]) else { return true };
        match d.get("enabled") {
            Some(Field::Bool(false)) => false,
            None | Some(Field::Bool(true)) => !matches!(d.get("launcher"), Some(Field::Str(s)) if s == "EML"),
            Some(_) => true,
        }
    })
}

#[cfg(not(feature = "sfi-scan"))]
fn interpreter_hosts_sf_dropins(_game: &Path) -> bool {
    false
}

fn loader_counts(
    game: &Path,
    profile: &crate::profile::ProfileFile,
    view: &crate::own_loaders::ProfileView,
    engine: crate::engines::Engine,
    kinds: &[ModKind],
    sf_dropins: &std::cell::OnceCell<bool>,
) -> bool {
    // a native mod of the profile hosts Greeneye mods: Kiln loads none of them, so their loader takes nothing from Kiln
    if engine == crate::engines::Engine::Greeneye && crate::native_hosts::host_for_profile_file(profile, game, "greeneye").is_some() {
        return false;
    }
    if kinds.iter().any(|k| view.enabled(*k).next().is_some()) {
        return true;
    }
    engine == crate::engines::Engine::ShroudForge
        && view.dropins_shroudforge
        && *sf_dropins.get_or_init(|| {
            crate::own_loaders::hosts_shroudforge(game, view) || interpreter_hosts_sf_dropins(game)
        })
}

fn check_outside_loaders(
    input: &ScanInput<'_>,
    profile: Option<&crate::profile::ProfileFile>,
    found_cell: Option<&std::cell::OnceCell<crate::found::FoundReport>>,
) -> Vec<DoctorFinding> {
    loader_plans_with_found(input, profile, found_cell).into_iter().map(|p| loader_finding(&p)).collect()
}

fn loader_finding(p: &LoaderPlan) -> DoctorFinding {
    let word = engine_word(p.engine);
    let name = p.engine.name();
    let mut changes = Vec::new();
    let mut lines = Vec::new();
    for (file, size, _) in &p.files {
        changes.push(Change { op: ChangeOp::Move, path: file.clone(), to: Some(format!("{BACKUPS}/<this repair>/files/{file}")), size: Some(*size), line: None });
        lines.push(format!("Move {file} out of the game folder into {BACKUPS}/ (kept; Undo puts it back)."));
    }
    for entry in &p.chain {
        changes.push(Change { op: ChangeOp::SwitchOff, path: crate::paths::game::CHAIN.into(), to: None, size: None, line: Some(entry.clone()) });
        lines.push(format!("Switch off the line {entry} in kiln/chain.ini (Undo switches it on again)."));
    }
    if !p.only_there.is_empty() {
        lines.push(format!("These mods are only in {name}'s own folder, not in your profile, and stop running until you add them in the Library: {}.",
            p.only_there.join(", ")));
    }
    let files: Vec<&str> = p.files.iter().map(|f| f.0.as_str()).chain(p.chain.iter().map(String::as_str)).collect();
    let mut args = BTreeMap::new();
    args.insert("loader".into(), name.to_string());
    args.insert("files".into(), files.join(", "));
    args.insert("onlyThere".into(), p.only_there.join(", "));
    let mut parts = vec!["set-aside-loader".to_string(), word.clone(), p.files.len().to_string(), p.chain.len().to_string()];
    parts.extend(p.files.iter().map(|(f, s, h)| format!("{f} {s} {h}")));
    parts.push(p.chain_hash.clone());
    for entry in &p.chain {
        parts.extend([entry.clone(), p.targets[entry].clone()]);
    }
    parts.extend(p.only_there.iter().cloned());
    DoctorFinding {
        id: format!("outside-loader-{word}"),
        check: Check::OutsideLoader,
        level: Level::Problem,
        title: format!("{name}'s own loader runs next to Kiln, so Kiln doesn't load your {name} mods."),
        text: format!(
            "Kiln steps aside when {name} starts through {}. The fix sets aside the listed files or switches off their chain entries so Kiln can load your profile's mods. Undo restores the previous setup.",
            files.join(" and ")
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Doctor,
            action: Some("set-aside-loader".into()),
            changes,
            lines,
            undo: true,
            game_closed: true,
            version: None,
            page: None,
            steps: Vec::new(),
            token: token_of(&parts),
            blocked: None,
        }),
        fingerprint: None,
    }
}

// ---------------------------------------------------------------- chain.ini lines to missing DLLs (chain-off)

fn movable(file: &str) -> bool {
    crate::engines::is_proxy_name(file)
        && !file.eq_ignore_ascii_case("dinput8.dll")
        // Steam's own API DLL cannot be removed without breaking startup.
        && !file.eq_ignore_ascii_case("steam_api64.dll")
}

/// Enforce limits before allocating and while reading, including files that grew after the metadata check.
fn read_bounded(path: &Path, max: u64) -> Result<Option<Vec<u8>>> {
    use std::io::Read;
    let meta = match std::fs::symlink_metadata(path) {
        Ok(meta) => meta,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(crate::util::io_at(path, "reading")(e)),
    };
    if !meta.is_file() || crate::hash::is_reparse_point(&meta) || meta.len() > max {
        return Err(refused("Kiln Doctor cannot read a link, special file or oversized file."));
    }
    let mut bytes = Vec::new();
    std::fs::File::open(path)?.take(max + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > max {
        return Err(refused("The file grew too large while Kiln Doctor was reading it."));
    }
    Ok(Some(bytes))
}

fn loader_bytes(path: &Path) -> Option<(crate::engines::Engine, String, u64)> {
    let bytes = read_bounded(path, 256 << 20).ok()??;
    let class = crate::pe::classify_bytes(&bytes);
    let engine = crate::engines::Engine::of_proxy(class.kind)?;
    if class.modified.is_some() || !hosted_engine(engine) {
        return None;
    }
    Some((engine, class.sha256?, class.size?))
}

/// Resolve a Windows relative file name even on a case-sensitive Proton drive. Ambiguous
/// spellings, links, unreadable folders and paths outside the game are never evidence of absence.
fn game_file(game: &Path, rel: &str) -> Result<Option<PathBuf>> {
    let mut dir = game.to_owned();
    for part in rel.split(['/', '\\']).filter(|s| !s.is_empty() && *s != ".") {
        if part == ".." || part.contains(':') || part.ends_with([' ', '.']) || crate::winpath::dos_device_name(part) {
            return Err(refused("Kiln Doctor cannot check this file name safely."));
        }
        let key = part.to_lowercase();
        let mut found = None;
        for entry in std::fs::read_dir(&dir).map_err(crate::util::io_at(&dir, "reading"))? {
            let entry = entry.map_err(crate::util::io_at(&dir, "reading"))?;
            if entry.file_name().to_string_lossy().to_lowercase() == key
                && found.replace(entry.path()).is_some()
            {
                return Err(refused("Two files have the same name under Windows."));
            }
        }
        let Some(path) = found else { return Ok(None) };
        crate::engine_mods::refuse_symlink_path(game, &path)?;
        dir = path;
    }
    Ok(Some(dir))
}

/// The game-relative file of a relative `kiln/chain.ini` line. `..\x.dll` is a DLL next to the game, as Kiln writes the line for a
/// loader that was there before it (`install::chain_line`). Any other `..` stays in the name, and [`game_file`] refuses it.
fn chain_file(line: &str) -> String {
    match line.strip_prefix("..\\") {
        Some(beside_the_game) => beside_the_game.to_string(),
        None => format!("kiln/{line}"),
    }
}

fn chain_bytes(game: &Path) -> Result<Option<Vec<u8>>> {
    let path = game.join(crate::paths::game::CHAIN);
    crate::engine_mods::refuse_symlink_path(game, &path)?;
    read_bounded(&path, crate::chain::MAX_BYTES as u64)
}

fn missing(game: &Path, path: &str) -> bool {
    if crate::chain::game_path(path).1 {
        matches!(game_file(game, &chain_file(&path.replace('/', "\\"))), Ok(None))
    } else {
        // Do not probe UNC shares or device paths from a config file.
        cfg!(windows) && !path.starts_with("\\") && matches!(Path::new(path).try_exists(), Ok(false))
    }
}

fn missing_chain_entries(game: &Path, bytes: &[u8]) -> Vec<String> {
    let ini = crate::chain::parse(bytes);
    let mut out: Vec<String> = Vec::new();
    for e in ini.chain.iter().chain(&ini.late) {
        if e.status == crate::chain::EntryStatus::Refused {
            // Removing a line could activate a previously refused DLL.
            return Vec::new();
        }
        if missing(game, &e.path) && !out.iter().any(|o| o.eq_ignore_ascii_case(&e.path)) {
            out.push(e.path.clone());
        }
    }
    out
}

fn chain_token(bytes: &[u8], missing: &[String]) -> String {
    let mut parts = vec!["chain-off".to_string(), crate::hash::sha256_hex(bytes)];
    parts.extend_from_slice(missing);
    token_of(&parts)
}

fn check_chain_missing(game: &Path) -> Option<DoctorFinding> {
    let bytes = chain_bytes(game).ok()??;
    chain_missing_finding(&bytes, missing_chain_entries(game, &bytes))
}

fn chain_missing_finding(bytes: &[u8], missing: Vec<String>) -> Option<DoctorFinding> {
    if missing.is_empty() {
        return None;
    }
    let changes = missing
        .iter()
        .map(|m| Change { op: ChangeOp::SwitchOff, path: crate::paths::game::CHAIN.into(), to: None, size: None, line: Some(m.clone()) })
        .collect();
    let lines = missing.iter().map(|m| format!("Switch off the line {m} in kiln/chain.ini (the file is gone; Undo switches it on again).")).collect();
    let mut args = BTreeMap::new();
    args.insert("files".into(), missing.join(", "));
    args.insert("count".into(), missing.len().to_string());
    let token = chain_token(bytes, &missing);
    Some(DoctorFinding {
        id: "chain-missing".into(),
        check: Check::ChainMissing,
        level: Level::Warning,
        title: "Kiln's chain-load list names a DLL that is gone.".into(),
        text: format!(
            "kiln/chain.ini lists {} to load with Kiln, but the file is gone, so every start reports it as failed. The fix switches \
             the line off (a ';' in front). Nothing that loads now stops loading. Undo switches it on again.",
            missing.join(", ")
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Doctor,
            action: Some("chain-off".into()),
            changes,
            lines,
            undo: true,
            game_closed: true,
            version: None,
            page: None,
            steps: Vec::new(),
            token,
            blocked: None,
        }),
        fingerprint: None,
    })
}

/// chain.ini's text with a leading `;` on every `[chain]`/`[late]` line whose entry is one of `entries` (case
/// ignored). Lines before any section count as `[chain]`, as chain.ini's reader takes them. Line ends are kept.
pub fn switch_off_lines(text: &str, entries: &[String]) -> String {
    let mut out = String::with_capacity(text.len() + 8 * entries.len());
    let mut section = "chain".to_string();
    for (i, raw) in text.split('\n').enumerate() {
        if i > 0 {
            out.push('\n');
        }
        let raw = if i == 0 && raw.starts_with('\u{feff}') {
            out.push('\u{feff}');
            &raw['\u{feff}'.len_utf8()..]
        } else { raw };
        let body = raw.strip_suffix('\r').unwrap_or(raw);
        let line = body.trim_matches([' ', '\t']);
        if line.starts_with('[') && line.ends_with(']') && line.len() >= 2 {
            section = line[1..line.len() - 1].trim_matches([' ', '\t']).to_lowercase();
            out.push_str(raw);
            continue;
        }
        let comment = line.is_empty() || line.starts_with(';') || line.starts_with('#') || line.starts_with("//");
        let value = line.split_once('=').map_or(line, |(_, v)| v.trim_matches([' ', '\t']));
        let hit = !comment
            && matches!(section.as_str(), "chain" | "late")
            && value.to_lowercase().ends_with(".dll")
            && entries.iter().any(|e| crate::chain::game_path(value).0.eq_ignore_ascii_case(e));
        if hit {
            out.push_str("; ");
        }
        out.push_str(raw);
    }
    out
}

// ---------------------------------------------------------------- registered repairs (the launcher's own)

fn check_kiln_files(
    game: &Path,
    st: &InstallState,
    profile: Option<&crate::profile::ProfileFile>,
    inventory: Option<&crate::mixed_inventory::ComponentInventory>,
) -> Option<DoctorFinding> {
    let receipt = st.receipt.as_ref()?;
    let version = receipt.runtime.version.clone();
    let proxy = st.proxy.as_ref().map(|p| p.kind);
    let foreign = proxy.is_some_and(|k| !matches!(k, crate::pe::ProxyKind::Kiln | crate::pe::ProxyKind::None));
    let missing = &st.missing_files;
    let changed: Vec<&String> = st.modified.iter().filter(|m| !missing.contains(m)).collect();
    let greeneye_hosted = profile.is_some_and(|p| crate::native_hosts::host_for_profile_file(p, game, "greeneye").is_some());
    let affected = if greeneye_hosted {
        String::new()
    } else {
        profile.into_iter().flat_map(|p| &p.mods.greeneye).filter(|m| m.enabled)
            .map(|m| m.id.as_str()).take(12).collect::<Vec<_>>().join(", ")
    };
    let support = st.greeneye.filter(|_| !affected.is_empty());
    if !foreign && missing.is_empty() && changed.is_empty() {
        let issue = support?;
        // An intentional opt-out is advice for this profile. Runtime's generic Repair preserves the opt-out.
        return Some(DoctorFinding {
            id: "greeneye-support".into(), check: Check::KilnFiles, level: Level::Warning,
            title: "Check GreenEye support".into(), text: format!("{affected}. {}", issue.advice()),
            args: BTreeMap::from([("mods".into(), affected), ("support".into(), if issue == crate::install::GreeneyeIssue::Off { "off" } else { "unverified" }.into())]),
            fix: None,
            fingerprint: None,
        });
    }
    let sf = proxy == Some(crate::pe::ProxyKind::ShroudForge);
    let mixed_paired: Vec<&str> = inventory
        .filter(|inv| inv.layout == crate::mixed_inventory::DistributionLayout::MixedReplacement)
        .map(|inv| {
            inv.components
                .iter()
                .filter(|c| {
                    c.role == crate::mixed_inventory::ComponentRole::NativeProxy
                        && !c.path.contains('/')
                        && !c.filename.eq_ignore_ascii_case(crate::install::PROXY)
                        && c.owner != crate::mixed_inventory::FileOwner::KilnGameFile
                        && c.group.as_deref().is_some_and(|g| g.starts_with("mixed-native:"))
                })
                .map(|c| c.filename.as_str())
                .collect()
        })
        .unwrap_or_default();
    let mut args = BTreeMap::new();
    args.insert("version".into(), version.clone());
    args.insert("missing".into(), missing.len().to_string());
    args.insert("changed".into(), changed.len().to_string());
    let files: Vec<&str> = missing.iter().map(String::as_str).chain(changed.iter().map(|s| s.as_str())).take(6).collect();
    args.insert("files".into(), files.join(", "));
    let (title, text) = if foreign {
        let who = proxy.and_then(crate::engines::Engine::of_proxy).map(|e| e.name()).unwrap_or("another mod").to_string();
        args.insert("proxy".into(), who.clone());
        let follow = if sf {
            "Runtime's \"Switch from ShroudForge\" puts Kiln back and keeps ShroudForge running through Kiln.".to_string()
        } else if !mixed_paired.is_empty() {
            let paired = mixed_paired.join(", ");
            args.insert("mixedPaired".into(), paired.clone());
            format!(
                "Repair puts Kiln's dinput8.dll back and moves the replaced DLL aside, while {paired} stays in the game folder. \
                 Repair restores Kiln's loader, but repair alone does not establish that an editor works through chaining."
            )
        } else {
            "Repair puts Kiln's file back and keeps the other DLL: Kiln loads it after itself.".to_string()
        };
        ("Another mod's installer replaced Kiln's dinput8.dll.".to_string(),
         format!("dinput8.dll in the game folder is not Kiln's now ({who}), so Kiln doesn't start. {follow}"))
    } else if !missing.is_empty() && !changed.is_empty() {
        ("Some Kiln files are missing and others have changed.".into(),
         format!("{} missing and {} changed. Repair reinstalls Kiln {version} and backs up the files it replaces.", missing.len(), changed.len()))
    } else if !missing.is_empty() {
        let why = if st.dinput8_recycled_by_shroudforge && missing.len() > 1 {
            "ShroudForge's Updater moved dinput8.dll to its recycle bin; an antivirus may have removed the others."
        } else if st.dinput8_recycled_by_shroudforge {
            "ShroudForge's Updater moved dinput8.dll to its recycle bin."
        } else {
            "An antivirus often removes DLLs like these."
        };
        (format!("{} of Kiln's files {} missing.", missing.len(), if missing.len() == 1 { "is" } else { "are" }),
         format!("Missing: {}. {why} Repair installs Kiln {version} again; your mods, profiles and settings stay.",
            files.join(", ")))
    } else {
        (format!("{} of Kiln's files {} changed since the install.", changed.len(), if changed.len() == 1 { "was" } else { "were" }),
         format!("Changed: {}. Another installer or a manual copy changed them. Repair puts Kiln {version}'s files back; the changed ones are kept in a backup.",
            files.join(", ")))
    };
    let text = if let Some(issue) = support {
        args.insert("greeneye".into(), affected.clone());
        if issue == crate::install::GreeneyeIssue::Missing {
            args.insert("greeneyeMissing".into(), "true".into());
        }
        format!("{text} Greeneye mods affected: {affected}. {}", issue.advice())
    } else { text };
    let kind = if sf { FixKind::SwitchFromShroudforge } else { FixKind::RuntimeRepair };
    Some(DoctorFinding {
        id: "kiln-files".into(),
        check: Check::KilnFiles,
        level: if foreign || !missing.is_empty() { Level::Problem } else { Level::Warning },
        title,
        text,
        args,
        fix: Some(Fix {
            kind,
            action: None,
            changes: vec![Change { op: ChangeOp::Install, path: String::new(), to: Some(version.clone()), size: None, line: None }],
            lines: vec![format!("Kiln {version} is installed again into the game folder (the Runtime page's Repair); files it replaces are kept in kiln/backups/.")],
            undo: false,
            game_closed: true,
            version: Some(version.clone()),
            page: sf.then(|| "/runtime".to_string()),
            steps: Vec::new(),
            token: token_of(&["kiln-files".into(), version, files.join(",")]),
            blocked: st.repair_blocked.clone(),
        }),
        fingerprint: None,
    })
}

fn check_mixed_components(inv: &crate::mixed_inventory::ComponentInventory) -> Option<DoctorFinding> {
    use crate::mixed_inventory::{DistributionLayout, InventoryIssueKind};
    let issue = inv
        .issues
        .iter()
        .find(|i| i.kind == InventoryIssueKind::LoaderSlotCollision && i.missing_effect.as_deref().is_some_and(|m| m.contains("two files share")))
        .or_else(|| inv.issues.iter().find(|i| i.kind == InventoryIssueKind::LoaderSlotCollision))
        .or_else(|| inv.issues.iter().find(|i| i.kind == InventoryIssueKind::UnverifiedChainedCoexistence))
        .or_else(|| inv.issues.iter().find(|i| i.kind == InventoryIssueKind::IncompleteComponent))
        .or_else(|| inv.issues.iter().find(|i| i.kind == InventoryIssueKind::UnresolvedProxyName))?;

    let files = issue.files.join(", ");
    let mut args = BTreeMap::new();
    args.insert("files".into(), files.clone());
    if let Some(owner) = &issue.installed_owner {
        args.insert("owner".into(), owner.clone());
    }

    let (level, reason_key, title, steps) = match issue.kind {
        InventoryIssueKind::LoaderSlotCollision
            if issue.missing_effect.as_deref().is_some_and(|m| m.contains("two files share")) =>
        {
            (
                Level::Problem,
                "caseCollision",
                "Two files share one Windows proxy filename.",
                vec![
                    format!("With the game closed, move or remove the extra copy among {files} so only one file occupies that slot."),
                    "If Kiln's dinput8.dll was replaced, run Repair on the Runtime page afterward.".into(),
                ],
            )
        }
        InventoryIssueKind::LoaderSlotCollision if inv.layout == DistributionLayout::MixedReplacement => (
            Level::Problem,
            "mixedReplacement",
            "A mixed loader package replaced dinput8.dll alongside a paired proxy DLL.",
            vec![
                "Repair Kiln on the Runtime page to restore Kiln's own dinput8.dll (Kiln leaves your blueprints and other installers' files intact).".into(),
                "Repair alone does not establish that an editor works through chaining. Remove the conflicting editor files per its own uninstall steps, or use a separate Kiln/EMF download without a replacement dinput8.dll.".into(),
            ],
        ),
        InventoryIssueKind::UnverifiedChainedCoexistence => (
            Level::Warning,
            "unverifiedChaining",
            "Kiln's loader is healthy, but chained editor coexistence is unverified.",
            vec![
                "Kiln's own dinput8.dll is restored and healthy; only the displaced chained DLL and its paired proxy remain unverified.".into(),
                "Remove the conflicting editor files per its own uninstall steps (keeping Kiln's files and your blueprints), or switch to a separate Kiln/EMF download without a replacement dinput8.dll.".into(),
            ],
        ),
        InventoryIssueKind::IncompleteComponent => {
            let missing: Vec<&str> = inv
                .components
                .iter()
                .filter(|c| c.owner == crate::mixed_inventory::FileOwner::Missing)
                .map(|c| c.path.as_str())
                .collect();
            let missing_joined = missing.join(", ");
            if !missing_joined.is_empty() {
                args.insert("missing".into(), missing_joined);
            }
            let affected_only: Vec<&str> = issue
                .files
                .iter()
                .map(String::as_str)
                .filter(|f| !missing.iter().any(|m| m.eq_ignore_ascii_case(f)))
                .collect();
            if !affected_only.is_empty() {
                args.insert("files".into(), affected_only.join(", "));
            }
            if inv.kiln_loader_healthy == Some(true) {
                args.insert("kilnHealthy".into(), "true".into());
            }
            (
                Level::Warning,
                "incomplete",
                "A native component in the game folder is missing a required companion DLL.",
                vec![
                    "Install the complete package that matches your setup, or remove the incomplete component's files (keeping Kiln's files and your blueprints).".into(),
                ],
            )
        }
        InventoryIssueKind::UnresolvedProxyName => (
            Level::Warning,
            "unresolvedBinary",
            "An unrecognized file uses a loader or proxy filename.",
            vec![
                format!("Kiln left {files} untouched because its bytes do not match a recognized loader."),
                "Check which installer placed it before removing or replacing it.".into(),
            ],
        ),
        _ => return None,
    };
    args.insert("reason".into(), reason_key.into());

    Some(DoctorFinding {
        id: "mixed-components".into(),
        check: Check::MixedComponents,
        level,
        title: title.into(),
        text: issue.explanation.clone(),
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps,
            token: token_of(&["mixed-components".into(), reason_key.into(), files]),
            blocked: None,
        }),
        fingerprint: None,
    })
}

fn check_kiln_update(input: &ScanInput<'_>, st: &InstallState, profile: Option<&crate::profile::ProfileFile>) -> Option<DoctorFinding> {
    let receipt = st.receipt.as_ref()?;
    let newer = crate::game::newer_mods_for_receipt(input.dirs, Some(receipt), profile.map(|p| p.id.as_str()));
    if newer.is_empty() {
        return None;
    }
    let ids: Vec<&str> = newer.iter().map(|m| m.id.as_str()).collect();
    let mut args = BTreeMap::new();
    args.insert("mods".into(), ids.join(", "));
    args.insert("installed".into(), receipt.runtime.version.clone());
    let fix = match &st.upgrade_available {
        Some(v) => {
            args.insert("version".into(), v.clone());
            Fix {
                kind: FixKind::RuntimeUpdate,
                action: None,
                changes: vec![Change { op: ChangeOp::Install, path: String::new(), to: Some(v.clone()), size: None, line: None }],
                lines: vec![format!("Kiln {v} is installed into the game folder (an update, as on the Runtime page).")],
                undo: false,
                game_closed: true,
                version: Some(v.clone()),
                page: None,
                steps: Vec::new(),
                token: token_of(&["kiln-update".into(), v.clone(), ids.join(",")]),
                blocked: st.repair_blocked.clone(),
            }
        }
        None => Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: vec!["Update the Kiln Launcher: the update brings the newer Kiln these mods need.".into()],
            token: token_of(&["kiln-update".into(), ids.join(",")]),
            blocked: None,
        },
    };
    Some(DoctorFinding {
        id: "kiln-update-needed".into(),
        check: Check::KilnUpdate,
        level: Level::Warning,
        title: format!("{} {} a newer Kiln than the one in the game.", ids.join(", "), if ids.len() == 1 { "needs" } else { "need" }),
        text: format!("Kiln {} is in the game. Mods made for a newer Kiln don't start with it.", receipt.runtime.version),
        args,
        fix: Some(fix),
        fingerprint: None,
    })
}

fn blank_profile() -> crate::profile::Profile {
    let file: crate::profile::ProfileFile = serde_json::from_str(
        r#"{"format":1,"id":"","generation":0,"dropins":false,"mods":{}}"#,
    )
    .expect("blank profile fixture parses");
    crate::report::profile_view(&file)
}

fn outside_mods_finding(names: Vec<String>) -> Option<DoctorFinding> {
    if names.is_empty() {
        return None;
    }
    let list = names.join(", ");
    Some(DoctorFinding {
        id: "outside-mods".into(),
        check: Check::OutsideMods,
        level: Level::Warning,
        title: format!("{list} {} the game outside Kiln.", if names.len() == 1 { "changes" } else { "change" }),
        text: crate::outside_mods::text(&names),
        args: BTreeMap::from([("mods".into(), list), ("count".into(), names.len().to_string())]),
        fix: None,
        fingerprint: None,
    })
}

fn unlisted_mods_finding(found: &crate::found::FoundReport, server: bool) -> Option<DoctorFinding> {
    if !found.kiln_installed {
        return None;
    }
    let off: Vec<&crate::found::FoundMod> = found.mods.iter().filter(|m| m.state == crate::found::FoundState::Off).collect();
    if off.is_empty() {
        return None;
    }
    let (sf_off, other): (Vec<&crate::found::FoundMod>, Vec<&crate::found::FoundMod>) =
        off.iter().copied().partition(|m| m.is_shroudforge_switched_off());

    if sf_off.is_empty() {
        let names: Vec<&str> = other.iter().map(|m| m.name.as_str()).collect();
        let mut args = BTreeMap::new();
        args.insert("mods".into(), names.join(", "));
        args.insert("count".into(), names.len().to_string());
        return Some(DoctorFinding {
            id: "unlisted-mods".into(),
            check: Check::UnlistedMods,
            level: Level::Warning,
            title: format!(
                "{} {} in the game folder {} load with your profile.",
                names.len(),
                if names.len() == 1 { "mod" } else { "mods" },
                if names.len() == 1 { "doesn't" } else { "don't" }
            ),
            text: format!(
                "{}. They're in the game folder, but your profile doesn't load them. On Play, each one has its own button to add it, \
                 or leave a leftover out.",
                names.join(", ")
            ),
            args,
            fix: Some(Fix {
                kind: FixKind::Page,
                action: None,
                changes: Vec::new(),
                lines: Vec::new(),
                undo: false,
                game_closed: false,
                version: None,
                page: Some("/".into()),
                steps: Vec::new(),
                token: token_of(&["unlisted".into(), names.join(",")]),
                blocked: None,
            }),
            fingerprint: None,
        });
    }

    if other.is_empty() {
        let sf_names: Vec<&str> = sf_off.iter().map(|m| m.name.as_str()).collect();
        let sf_list = sf_names.join(", ");
        let one = sf_names.len() == 1;
        let reason = if server { "shroudforgeOffServer" } else { "shroudforgeOff" };
        let mut args = BTreeMap::new();
        args.insert("mods".into(), sf_list.clone());
        args.insert("count".into(), sf_names.len().to_string());
        args.insert("reason".into(), reason.into());
        let (text, steps) = if server {
            (
                format!(
                    "{sf_list}. ShroudForge manages hand-placed EML folders while ShroudForge mods are active, and {} switched off. \
                     A server has no in-game menu: remove {} from mods/ and add {} with Add mods so Kiln places its own {} switched on.",
                    if one { "it is" } else { "they are" },
                    if one { "the hand-placed folder" } else { "the hand-placed folders" },
                    if one { "the mod" } else { "the mods" },
                    if one { "copy" } else { "copies" }
                ),
                vec![
                    format!(
                        "Remove {} for {sf_list} from mods/ on the server.",
                        if one { "the hand-placed folder" } else { "the hand-placed folders" }
                    ),
                    format!(
                        "Add {} with Add mods so Kiln places its own {}, switched on, then restart the server.",
                        if one { "the mod" } else { "the mods" },
                        if one { "copy" } else { "copies" }
                    ),
                ],
            )
        } else {
            (
                format!(
                    "{sf_list}. ShroudForge manages hand-placed EML folders while ShroudForge mods are active, and {} switched off. \
                     Play has no Add button for {}. Switch {} on in-game (MODS > Mods > ShroudForge) and restart, or remove {} from mods/ and add {} with Add mods.",
                    if one { "it is" } else { "they are" },
                    if one { "it" } else { "them" },
                    if one { "it" } else { "them" },
                    if one { "the folder" } else { "the folders" },
                    if one { "the mod" } else { "the mods" }
                ),
                vec![
                    "Start the game and open MODS > Mods > ShroudForge.".into(),
                    format!("Switch on {sf_list}, then restart the game."),
                    format!(
                        "Or, to let Kiln manage {} instead, remove {} from mods/ and add {} with Add mods.",
                        if one { "the mod" } else { "the mods" },
                        if one { "its hand-placed folder" } else { "their hand-placed folders" },
                        if one { "it" } else { "them" }
                    ),
                ],
            )
        };
        return Some(DoctorFinding {
            id: "unlisted-mods".into(),
            check: Check::UnlistedMods,
            level: Level::Warning,
            title: format!(
                "{} {} in ShroudForge's folder {} switched off.",
                sf_names.len(),
                if one { "mod" } else { "mods" },
                if one { "is" } else { "are" }
            ),
            text,
            args,
            fix: Some(Fix {
                kind: FixKind::Advice,
                action: None,
                changes: Vec::new(),
                lines: Vec::new(),
                undo: false,
                game_closed: false,
                version: None,
                page: None,
                steps,
                token: token_of(&["unlisted".into(), reason.into(), sf_names.join(",")]),
                blocked: None,
            }),
            fingerprint: None,
        });
    }

    let other_names: Vec<&str> = other.iter().map(|m| m.name.as_str()).collect();
    let sf_names: Vec<&str> = sf_off.iter().map(|m| m.name.as_str()).collect();
    let other_list = other_names.join(", ");
    let sf_list = sf_names.join(", ");
    let reason = if server { "mixedShroudforgeOffServer" } else { "mixedShroudforgeOff" };
    let mut args = BTreeMap::new();
    args.insert("mods".into(), other_list.clone());
    args.insert("sfMods".into(), sf_list.clone());
    args.insert("count".into(), off.len().to_string());
    args.insert("reason".into(), reason.into());
    let sf_one = sf_names.len() == 1;
    let text = if server {
        format!(
            "On Play, you can add {other_list} to your profile. {sf_list} {} hand-placed in ShroudForge's folder and switched off \
             (a server has no in-game menu): remove {} from mods/ and add {} with Add mods so Kiln places its own {} switched on.",
            if sf_one { "is" } else { "are" },
            if sf_one { "the folder" } else { "the folders" },
            if sf_one { "it" } else { "them" },
            if sf_one { "copy" } else { "copies" }
        )
    } else {
        format!(
            "On Play, you can add {other_list} to your profile. {sf_list} {} hand-placed in ShroudForge's folder and switched off \
             (Play has no Add button for {}): switch {} on in-game (MODS > Mods > ShroudForge) and restart, or remove {} from mods/ and add {} with Add mods.",
            if sf_one { "is" } else { "are" },
            if sf_one { "it" } else { "them" },
            if sf_one { "it" } else { "them" },
            if sf_one { "the folder" } else { "the folders" },
            if sf_one { "it" } else { "them" }
        )
    };
    Some(DoctorFinding {
        id: "unlisted-mods".into(),
        check: Check::UnlistedMods,
        level: Level::Warning,
        title: format!(
            "{} {} in the game folder {} load with your profile.",
            off.len(),
            if off.len() == 1 { "mod" } else { "mods" },
            if off.len() == 1 { "doesn't" } else { "don't" }
        ),
        text,
        args,
        fix: Some(Fix {
            kind: FixKind::Page,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: Some("/".into()),
            steps: Vec::new(),
            token: token_of(&["unlisted".into(), reason.into(), other_names.join(","), sf_names.join(",")]),
            blocked: None,
        }),
        fingerprint: None,
    })
}

fn check_runtime_in_library(dirs: &DataDirs) -> Option<DoctorFinding> {
    let entries = crate::library::runtime_dll_entries(dirs);
    if entries.is_empty() {
        return None;
    }
    let count = entries.len();
    let shown: Vec<&str> = entries.iter().take(5).map(|(_, name)| name.as_str()).collect();
    let files = if count > shown.len() {
        format!("{}, ...", shown.join(", "))
    } else {
        shown.join(", ")
    };
    let mut args = BTreeMap::new();
    args.insert("count".into(), count.to_string());
    args.insert("files".into(), files.clone());
    let one = count == 1;
    Some(DoctorFinding {
        id: "runtime-in-library".into(),
        check: Check::RuntimeInLibrary,
        level: Level::Warning,
        title: format!(
            "{count} Kiln or .NET runtime {} in your Library.",
            if one { "DLL is" } else { "DLLs are" }
        ),
        text: format!(
            "Your Library holds {count} Kiln or .NET runtime {} imported as {} ({files}). {} and can clutter your mod list. \
             Close the game, remove any that were added to a profile, then open Settings > Mods & profiles > Library > Clean up.",
            if one { "file" } else { "files" },
            if one { "a mod" } else { "mods" },
            if one { "It is not a mod" } else { "They are not mods" }
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: vec![
                "If any of those runtime DLLs were added to a profile, remove them from the profile first.".into(),
                "Close Enshrouded, then open Settings > Mods & profiles > Library and click Clean up to remove unused copies.".into(),
            ],
            token: token_of(&["runtime-in-library".into(), count.to_string(), files]),
            blocked: None,
        }),
        fingerprint: None,
    })
}

const EMF_NO_DLL_PREFIX: &str = "An EMF mod without its DLL (";
const EMF_NO_LUA_MAIN_PREFIX: &str = "An EMF Lua mod without its main file (";
const EMF_DOWNLOAD_PREFIX: &str = "game\\emf\\mods\\";

enum IncompleteEmfKind {
    MissingDll { dll: String, target: Option<String> },
    MissingLuaMain { main: String },
}

struct IncompleteEmf<'a> {
    name: &'a str,
    path: &'a str,
    kind: IncompleteEmfKind,
}

impl IncompleteEmf<'_> {
    fn missing_file(&self) -> &str {
        match &self.kind {
            IncompleteEmfKind::MissingDll { dll, .. } => dll,
            IncompleteEmfKind::MissingLuaMain { main } => main,
        }
    }

    fn target(&self) -> Option<&str> {
        match &self.kind {
            IncompleteEmfKind::MissingDll { target, .. } => target.as_deref(),
            IncompleteEmfKind::MissingLuaMain { .. } => None,
        }
    }
}

fn extract_emf_download_target(tail: &str) -> Option<String> {
    let start = tail.find(EMF_DOWNLOAD_PREFIX)?;
    let rest = &tail[start..];
    let end = rest
        .find("\\ folder")
        .or_else(|| rest.find("\\ of the same download"))
        .map(|i| i + 1)?;
    let target = &rest[..end];
    (target.len() > EMF_DOWNLOAD_PREFIX.len()).then(|| target.to_string())
}

fn parse_incomplete_emf(m: &crate::found::FoundMod) -> Option<IncompleteEmf<'_>> {
    if m.state != crate::found::FoundState::CannotRun || m.kind.is_some() {
        return None;
    }
    if let Some(rest) = m.reason.strip_prefix(EMF_NO_DLL_PREFIX) {
        let (dll, tail) = rest.split_once("):").or_else(|| rest.split_once(')'))?;
        let dll = dll.trim();
        if dll.is_empty() {
            return None;
        }
        return Some(IncompleteEmf {
            name: m.name.as_str(),
            path: m.path.as_str(),
            kind: IncompleteEmfKind::MissingDll {
                dll: dll.to_string(),
                target: extract_emf_download_target(tail),
            },
        });
    }
    if let Some(rest) = m.reason.strip_prefix(EMF_NO_LUA_MAIN_PREFIX) {
        let main = rest.strip_suffix(").").or_else(|| rest.rsplit_once(')').map(|(a, _)| a))?.trim();
        if main.is_empty() {
            return None;
        }
        return Some(IncompleteEmf {
            name: m.name.as_str(),
            path: m.path.as_str(),
            kind: IncompleteEmfKind::MissingLuaMain { main: main.to_string() },
        });
    }
    None
}

fn push_unique<'a>(list: &mut Vec<&'a str>, value: &'a str) {
    if !list.contains(&value) {
        list.push(value);
    }
}

fn incomplete_emf_finding(found: &crate::found::FoundReport) -> Option<DoctorFinding> {
    let items: Vec<IncompleteEmf<'_>> = found.mods.iter().filter_map(parse_incomplete_emf).collect();
    if items.is_empty() {
        return None;
    }
    let mut mods: Vec<&str> = Vec::new();
    let mut targets: Vec<&str> = Vec::new();
    let mut paths: Vec<&str> = Vec::with_capacity(items.len());
    let mut details: Vec<String> = Vec::with_capacity(items.len());
    let mut any_dll = false;
    let mut any_lua = false;
    let mut token_parts = vec!["incomplete-emf-mods".to_string()];
    for item in &items {
        push_unique(&mut mods, item.name);
        paths.push(item.path);
        details.push(format!("{} ({}: {})", item.name, item.path, item.missing_file()));
        match &item.kind {
            IncompleteEmfKind::MissingDll { target, .. } => {
                any_dll = true;
                if let Some(t) = target.as_deref() {
                    push_unique(&mut targets, t);
                }
            }
            IncompleteEmfKind::MissingLuaMain { .. } => any_lua = true,
        }
        token_parts.push(item.path.to_string());
        token_parts.push(item.missing_file().to_string());
    }
    let paths_joined = paths.join(", ");
    let details_joined = details.join(", ");
    let targets_joined = targets.join(", ");
    let mut args = BTreeMap::new();
    args.insert("count".into(), items.len().to_string());
    args.insert("mods".into(), mods.join(", "));
    args.insert("paths".into(), paths_joined.clone());
    args.insert("details".into(), details_joined.clone());
    if !targets.is_empty() {
        args.insert("targets".into(), targets_joined.clone());
    }
    let plural = items.len() != 1;
    let title = format!(
        "{} incomplete EMF {} in the game folder can't run.",
        items.len(),
        if plural { "mods" } else { "mod" }
    );
    let text = match (any_dll, any_lua, items.as_slice()) {
        (true, false, [one]) => {
            let target = one.target().unwrap_or(r"game\emf\mods\<id>\");
            format!(
                "{} ({}) is missing its DLL ({}), so Kiln can't run it. This usually happens when EMF's manifest/source folder is copied instead of the built {target} folder. Kiln leaves your files alone.",
                one.name, one.path, one.missing_file()
            )
        }
        (true, false, _) => format!(
            "Missing required DLLs: {details_joined}. This usually happens when EMF's manifest/source folders are copied instead of the built game\\emf\\mods\\<id>\\ folders. Kiln leaves your files alone."
        ),
        (false, true, [one]) => format!(
            "{} ({}) is missing its main Lua file ({}), so Kiln can't run it. Kiln leaves your files alone.",
            one.name, one.path, one.missing_file()
        ),
        (false, true, _) => format!(
            "Missing required Lua files: {details_joined}. Kiln leaves your files alone."
        ),
        _ => format!(
            "Missing required files: {details_joined}. Kiln can't run incomplete EMF mod folders and leaves your files alone."
        ),
    };
    let step1 = match (any_dll, any_lua) {
        (true, false) => match targets.as_slice() {
            [one] => format!("Open your EMF download and find the built mod folder at {one} (or use the whole EMF download)."),
            [] => r"Open your EMF download and find each built mod folder under game\emf\mods\<id>\ (or use the whole EMF download).".into(),
            _ => format!("Open your EMF download and find each built mod folder under game\\emf\\mods\\ ({targets_joined}), or use the whole EMF download."),
        },
        (false, true) => {
            "Re-download the complete EMF mod (or the whole EMF download) so each missing .lua file is present beside mod.json.".into()
        }
        _ => {
            if targets.is_empty() {
                r"Open your EMF download and find the built game\emf\mods\<id>\ folder(s) for DLL mods and the complete folder(s) including each missing .lua file for Lua mods (or use the whole EMF download).".into()
            } else {
                format!("Open your EMF download and find the built DLL mod folder(s) ({targets_joined}) and the complete folder(s) including each missing .lua file for Lua mods (or use the whole EMF download).")
            }
        }
    };
    let step2 = if any_dll && !any_lua {
        if targets.len() == 1 || (!plural && targets.is_empty()) {
            r"In the Kiln Launcher, open Library and add the whole EMF download or that built game\emf\mods\ folder instead.".into()
        } else {
            r"In the Kiln Launcher, open Library and add the whole EMF download or those built game\emf\mods\ folders instead.".into()
        }
    } else {
        "In the Kiln Launcher, open Library and add the whole download or the complete mod folder(s).".into()
    };
    let step3 = if plural {
        format!("Remove the incomplete folders from your game directory yourself if you don't need them: {paths_joined} (Kiln never deletes your folders).")
    } else {
        format!("Remove the incomplete folder from your game directory yourself if you don't need it: {paths_joined} (Kiln never deletes your folders).")
    };
    Some(DoctorFinding {
        id: "incomplete-emf-mods".into(),
        check: Check::IncompleteEmfMods,
        level: Level::Warning,
        title,
        text,
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: vec![step1, step2, step3],
            token: token_of(&token_parts),
            blocked: None,
        }),
        fingerprint: None,
    })
}

fn steam_system32_finding() -> DoctorFinding {
    DoctorFinding {
        id: "steam-prefers-system32".into(),
        check: Check::SteamSystem32,
        level: Level::Problem,
        title: "Steam runs with a Windows setting that makes the game skip Kiln.".into(),
        text: "Steam picked up Windows' \"prefer System32 images\" rule from an updater or installer. Games it starts then \
               load Windows' own dinput8.dll and never Kiln's. Restarting Steam clears it."
            .into(),
        args: BTreeMap::new(),
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: vec![
                "Close the game.".into(),
                "In Steam, open the Steam menu and pick Exit.".into(),
                "Start Steam again from the Start menu or the desktop.".into(),
                "Press Play in the Kiln Launcher.".into(),
            ],
            token: token_of(&["steam-system32".into()]),
            blocked: None,
        }),
        fingerprint: None,
    }
}

// ---------------------------------------------------------------- conditional startup loader diagnosis (UAL)

/// `kiln/state/overlay-start.guard` phase (matches `native/services/ui/overlay_guard.h`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum GuardPhase {
    Complete,
    Trying,
    Guarded,
    Retry,
    Locked,
}

impl GuardPhase {
    pub(crate) fn label(self) -> &'static str {
        match self {
            GuardPhase::Complete => "complete",
            GuardPhase::Trying => "trying",
            GuardPhase::Guarded => "guarded (drawing off for one start)",
            GuardPhase::Retry => "retry",
            GuardPhase::Locked => "locked (drawing off until the record is deleted)",
        }
    }
}

/// `kiln/state/overlay-start.guard` stage (matches `native/services/ui/overlay_guard.h`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) enum GuardStage {
    Begun,
    Hooks,
    Instance,
    Device,
    Swapchain,
    Drawing,
    Stalled,
    Frame,
}

impl GuardStage {
    pub(crate) fn label(self) -> &'static str {
        match self {
            GuardStage::Begun => "before hooks",
            GuardStage::Hooks => "hooks installed",
            GuardStage::Instance => "instance seen",
            GuardStage::Device => "device seen",
            GuardStage::Swapchain => "swapchain created",
            GuardStage::Drawing => "the overlay's first draw",
            GuardStage::Stalled => "the game stalled after the overlay's first frame",
            GuardStage::Frame => "first frame presented",
        }
    }

    fn from_u32(v: u32) -> Option<Self> {
        Some(match v {
            0 => GuardStage::Begun,
            1 => GuardStage::Hooks,
            2 => GuardStage::Instance,
            3 => GuardStage::Device,
            4 => GuardStage::Swapchain,
            5 => GuardStage::Drawing,
            6 => GuardStage::Stalled,
            7 => GuardStage::Frame,
            _ => return None,
        })
    }
}

/// Parsed `kiln/state/overlay-start.guard` record (formats 1..=5).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct OverlayGuard {
    pub phase: GuardPhase,
    pub stage: GuardStage,
    pub failed_stage: GuardStage,
    pub failures: u32,
    pub kiln: Option<String>,
}

/// Parses `kiln/state/overlay-start.guard` using the exact format 1..=5 rules of `native/services/ui/overlay_guard.h`.
pub(crate) fn parse_overlay_guard(text: &str) -> Option<OverlayGuard> {
    if text.len() > 512 {
        return None;
    }
    let mut fields = text.split_ascii_whitespace();
    let n: Vec<u32> = fields.by_ref().take(5).map(str::parse).collect::<std::result::Result<_, _>>().ok()?;
    let [version, phase_n, mut stage_n, mut failed_n, failures] = n[..] else {
        return None;
    };
    if !(1..=5).contains(&version) || failures > 2 {
        return None;
    }
    let phase = match phase_n {
        0 => GuardPhase::Complete,
        1 => GuardPhase::Trying,
        2 => GuardPhase::Guarded,
        3 => GuardPhase::Retry,
        4 => GuardPhase::Locked,
        _ => return None,
    };
    if version >= 2 && fields.next()?.parse::<u32>().ok()? > 1 {
        return None;
    }
    let kiln = if version >= 3 {
        let tok = fields.next()?;
        if tok.len() > 64 {
            return None;
        }
        (tok != "-" && tok != "unknown").then(|| tok.to_string())
    } else {
        None
    };
    let last = if version == 5 { 7 } else if version == 4 { 6 } else { 5 };
    if stage_n > last || failed_n > last || fields.next()?.len() > 128 || fields.next().is_some() {
        return None;
    }
    if version < 5 {
        if stage_n == last {
            stage_n = 7;
        }
        if failed_n == last {
            failed_n = 7;
        }
    }
    Some(OverlayGuard {
        phase,
        stage: GuardStage::from_u32(stage_n)?,
        failed_stage: GuardStage::from_u32(failed_n)?,
        failures,
        kiln,
    })
}

fn read_kiln_log_boot(game: &Path) -> Option<crate::logs::BootState> {
    let path = game_file(game, "kiln/logs/kiln.log").ok()??;
    if !std::fs::symlink_metadata(&path).ok()?.is_file() {
        return None;
    }
    let tail = crate::logs::read_path(&path, None, Some(crate::logs::DEFAULT_MAX_BYTES)).ok()?;
    let st = crate::logs::boot_state(&tail.text);
    if st.started || !tail.truncated || tail.offset == 0 {
        return Some(st);
    }
    // Long gameplay sessions can grow kiln.log past 256 KiB; keep the current boot's non-overlapping head
    // (boot banner, Vulkan device, menu draw, standalone EML stand-aside) alongside the tail.
    let head_max = tail.offset.min(128 * 1024);
    let head = crate::logs::read_path(&path, Some(0), Some(head_max)).ok()?;
    let mut combined = String::with_capacity(head.text.len() + 1 + tail.text.len());
    combined.push_str(&head.text);
    if !combined.ends_with('\n') {
        combined.push('\n');
    }
    combined.push_str(&tail.text);
    Some(crate::logs::boot_state(&combined))
}

fn kiln_json_overlay_off(game: &Path) -> bool {
    let Ok(Some(path)) = game_file(game, "kiln/kiln.json") else { return false };
    let Ok(Some(bytes)) = read_bounded(&path, 256 * 1024) else { return false };
    let text = crate::manifest::decode_text(&bytes);
    crate::jsonc::parse(&text)
        .ok()
        .and_then(|v| v.pointer("/ui/overlay")?.as_str().map(|s| s == "off"))
        .unwrap_or(false)
}

fn read_overlay_guard(game: &Path) -> Option<OverlayGuard> {
    let path = game_file(game, "kiln/state/overlay-start.guard").ok()??;
    let bytes = read_bounded(&path, 512).ok()??;
    parse_overlay_guard(&String::from_utf8_lossy(&bytes))
}

fn base_kiln_version(v: &str) -> &str {
    v.split('+').next().unwrap_or(v).trim()
}

/// Locates DLLs inside `game` positively classified as `ProxyKind::UltimateAsiLoader` by PE inspection.
/// Checks Kiln's installer slot (`xinput9_1_0.dll`) first, then active relative `kiln/chain.ini` entries,
/// then UAL's other movable proxy names (`xinput1_4.dll`, `version.dll`, `dxgi.dll`, `winmm.dll`).
/// Never matches by filename alone.
fn find_identified_ual_candidates(game: &Path) -> Vec<String> {
    let mut candidates: Vec<String> = vec!["xinput9_1_0.dll".to_string()];
    if let Ok(Some(bytes)) = chain_bytes(game) {
        let ini = crate::chain::parse(&bytes);
        for entry in ini.chain.iter().chain(&ini.profile).chain(&ini.late) {
            if entry.relative && entry.status == crate::chain::EntryStatus::Ok
                && let Some(rel) = mixed::normalize_chain_rel(&entry.path)
                && !rel.eq_ignore_ascii_case("dinput8.dll")
                && !rel.eq_ignore_ascii_case("steam_api64.dll")
                && !candidates.iter().any(|c| c.eq_ignore_ascii_case(&rel))
            {
                candidates.push(rel);
            }
        }
    }
    for name in ["xinput1_4.dll", "version.dll", "dxgi.dll", "winmm.dll"] {
        if !candidates.iter().any(|c| c.eq_ignore_ascii_case(name)) {
            candidates.push(name.to_string());
        }
    }
    let mut found = Vec::new();
    for rel in candidates {
        let Ok(Some(path)) = game_file(game, &rel) else { continue };
        let Ok(Some(class)) = loader_read::loader_class(&path, None) else { continue };
        if class.kind == crate::pe::ProxyKind::UltimateAsiLoader {
            let shown = path.strip_prefix(game)
                .ok()
                .map(|p| p.to_string_lossy().replace('\\', "/"))
                .unwrap_or(rel);
            if !found.iter().any(|x: &String| x.eq_ignore_ascii_case(&shown)) {
                found.push(shown);
            }
        }
    }
    found
}

fn proxy_log_swapped_to_wine(game: &Path, dll_basename: &str) -> bool {
    let Ok(Some(path)) = game_file(game, crate::paths::game::PROXY_LOG) else { return false };
    if !std::fs::symlink_metadata(&path).is_ok_and(|m| m.is_file()) {
        return false;
    }
    let Ok(chunk) = crate::logs::read_path(&path, None, Some(64 * 1024)) else { return false };
    let base_lower = dll_basename.to_ascii_lowercase();
    let stem = base_lower.strip_suffix(".dll").unwrap_or(&base_lower);
    let wine_own = format!("wine's own {stem}");
    chunk.text.lines().any(|line| {
        let l = line.to_ascii_lowercase();
        l.contains(&wine_own) || (l.contains(&base_lower) && l.contains("but another file was loaded in its place"))
    })
}

fn find_asi_plugin_names(game: &Path) -> Vec<String> {
    let mut found = Vec::new();
    for dir_rel in ["plugins", "scripts", ""] {
        let dir = if dir_rel.is_empty() {
            Some(game.to_path_buf())
        } else {
            game_file(game, dir_rel).ok().flatten()
        };
        let Some(dir) = dir else { continue };
        if !std::fs::symlink_metadata(&dir).is_ok_and(|m| m.is_dir()) {
            continue;
        }
        let Ok(rd) = std::fs::read_dir(&dir) else { continue };
        for entry in rd.take(128).flatten() {
            let name = entry.file_name().to_string_lossy().into_owned();
            if !name.to_ascii_lowercase().ends_with(".asi") {
                continue;
            }
            let p = entry.path();
            if crate::engine_mods::refuse_symlink_path(game, &p).is_err() {
                continue;
            }
            if !std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_file()) {
                continue;
            }
            if !found.iter().any(|x: &String| x.eq_ignore_ascii_case(&name)) {
                found.push(name);
            }
        }
    }
    found.sort_by_key(|s| s.to_ascii_lowercase());
    found.truncate(12);
    found
}

struct UalStartupEvidence {
    file: String,
    stage: &'static str,
    plugins: Vec<String>,
}

fn normalize_game_rel(entry_path: &str) -> Option<String> {
    let mut parts: Vec<&str> = Vec::new();
    for comp in entry_path.split(['\\', '/']).filter(|s| !s.is_empty() && *s != ".") {
        if comp == ".." {
            if parts.is_empty() {
                return None;
            }
            parts.pop();
        } else if comp.contains(':') || comp.ends_with([' ', '.']) || crate::winpath::dos_device_name(comp) {
            return None;
        } else {
            parts.push(comp);
        }
    }
    (!parts.is_empty()).then(|| parts.join("/"))
}

fn strip_verbatim_prefix(p: &str) -> &str {
    if let Some(rest) = p.strip_prefix("//?/UNC/").or_else(|| p.strip_prefix("//?/unc/")) {
        rest
    } else if let Some(rest) = p.strip_prefix("//?/") {
        rest
    } else {
        p
    }
}

fn boot_chain_entry_matches(entry: &serde_json::Value, boot_game_dir: Option<&str>, cand: &str) -> bool {
    let Some(raw) = entry.get("path").and_then(|v| v.as_str()).map(str::trim).filter(|s| !s.is_empty()) else {
        return false;
    };
    let norm_owned = raw.replace('\\', "/");
    let norm = strip_verbatim_prefix(&norm_owned);
    let lower = norm.to_ascii_lowercase();
    if let Some(root) = boot_game_dir {
        let root_owned = root.trim().replace('\\', "/");
        let root_trimmed = strip_verbatim_prefix(&root_owned).trim_end_matches('/');
        if !root_trimmed.is_empty() {
            let prefix = format!("{}/", root_trimmed.to_ascii_lowercase());
            if lower.starts_with(&prefix) {
                let rel = &norm[prefix.len()..];
                return normalize_game_rel(rel).is_some_and(|r| r.eq_ignore_ascii_case(cand));
            }
        }
    }
    if let Some(idx) = lower.rfind("/kiln/chain/") {
        return normalize_game_rel(&norm[idx + 1..]).is_some_and(|r| r.eq_ignore_ascii_case(cand));
    }
    let is_abs = norm.starts_with('/') || norm.contains(':');
    if !is_abs {
        let rel = if entry.get("source").and_then(|v| v.as_str()) == Some("emf") {
            normalize_game_rel(norm)
        } else {
            mixed::normalize_chain_rel(norm)
        };
        return rel.is_some_and(|r| r.eq_ignore_ascii_case(cand));
    }
    if cand.contains('/') {
        return false;
    }
    let entry_base = norm.rsplit('/').next().unwrap_or(norm);
    entry_base.eq_ignore_ascii_case(cand)
}

fn detect_ual_startup_failure(
    game: &Path,
    platform: Platform,
    log_boot: Option<&crate::logs::BootState>,
) -> Option<UalStartupEvidence> {
    let ual_candidates = find_identified_ual_candidates(game);
    if ual_candidates.is_empty() {
        return None;
    }

    // Recover the head of kiln.log if the caller passed a tail-truncated BootState from a long session.
    let recovered_log;
    let log_boot = if log_boot.is_some_and(|b| !b.started) {
        recovered_log = read_kiln_log_boot(game);
        recovered_log.as_ref().or(log_boot)
    } else {
        log_boot
    };

    let boot_val = quick::small_json::<serde_json::Value>(game, crate::paths::game::BOOT_JSON);
    let progress_raw = game_file(game, crate::start_progress::PROGRESS_JSON)
        .ok()
        .flatten()
        .and_then(|p| read_bounded(&p, 256 * 1024).ok().flatten())
        .and_then(|b| crate::start_progress::parse_progress(&String::from_utf8_lossy(&b)));
    let guard_raw = read_overlay_guard(game);
    let eml_val = quick::small_json::<serde_json::Value>(game, crate::prestart::EML_JSON);

    let latest_pid = mixed::latest_start_pid(game, log_boot);
    let cur_log = log_boot.filter(|b| {
        b.started && b.pid.map(u64::from).is_none_or(|p| latest_pid.is_none_or(|lp| p == lp))
    });
    let cur_boot = boot_val.as_ref().filter(|v| {
        v["pid"].as_u64().is_none_or(|p| latest_pid.is_none_or(|lp| p == lp))
    });
    let cur_progress = progress_raw.as_ref().filter(|p| {
        p.pid > 0 && latest_pid.is_none_or(|lp| u64::from(p.pid) == lp)
    });
    let cur_eml = eml_val.as_ref().filter(|v| {
        v["format"].as_u64() == Some(1)
            && v["pid"].as_u64().is_some_and(|p| p > 0 && latest_pid.is_none_or(|lp| p == lp))
    });

    // Version-match overlay-start.guard against current boot/log/progress so an older Kiln record never fires.
    let current_kiln = cur_log
        .and_then(|b| b.kiln.as_deref())
        .or_else(|| cur_boot.and_then(|b| b["kiln"].as_str()))
        .or_else(|| cur_progress.and_then(|p| p.kiln.as_deref()))
        .map(base_kiln_version)
        .filter(|s| !s.is_empty());
    let cur_guard = guard_raw.as_ref().filter(|g| match (g.kiln.as_deref(), current_kiln) {
        (Some(gk), Some(ck)) => base_kiln_version(gk) == ck,
        _ => true,
    });

    // No startup evidence at all (fresh install): never warn.
    if cur_log.is_none() && cur_progress.is_none() && cur_guard.is_none() {
        return None;
    }

    // Server-side evidence is out of scope for client graphics/startup UAL diagnosis.
    if cur_log.is_some_and(|b| b.side.as_deref() == Some("server"))
        || cur_progress.is_some_and(|p| p.side.as_deref() == Some("server"))
        || cur_boot.is_some_and(|b| b["side"].as_str() == Some("server"))
    {
        return None;
    }

    // Pick the first PE-identified UAL candidate that was not skipped/refused in boot.json,
    // and under Wine/Proton require positive proof that Kiln's proxy loaded it without a Wine builtin swap.
    let chain_arr = cur_boot.and_then(|b| b.get("chain")).and_then(|v| v.as_array());
    let boot_game_dir = cur_boot.and_then(|b| b.pointer("/paths/game")).and_then(|v| v.as_str());
    let file = ual_candidates.into_iter().find(|cand| {
        let basename = cand.rsplit('/').next().unwrap_or(cand);
        let mut chain_loaded = false;
        let mut chain_matched = false;
        if let Some(chain) = chain_arr {
            for entry in chain {
                if boot_chain_entry_matches(entry, boot_game_dir, cand) {
                    chain_matched = true;
                    if entry.get("status").and_then(|v| v.as_str()) == Some("loaded") {
                        chain_loaded = true;
                    }
                }
            }
        }
        if chain_matched && !chain_loaded {
            return false;
        }
        if cand.contains('/') && !chain_loaded {
            return false;
        }
        if platform != Platform::Windows && (!chain_loaded || proxy_log_swapped_to_wine(game, basename)) {
            return false;
        }
        true
    })?;

    // Healthy runs, normal exits, later post-device sessions (e.g. Vulkan device loss after reaching the device/menu/world),
    // and known non-UAL stops/failures immediately suppress the diagnosis.
    if cur_progress.is_some_and(|p| matches!(p.state.as_str(), "ready" | "idle" | "failed") || p.world_ms.is_some()) {
        return None;
    }
    if cur_log.is_some_and(|b| b.ui_device || b.ui_swapchain || b.ui_menu_drawn || b.world_started || b.normal_exit) {
        return None;
    }
    if cur_log.is_some_and(|b| b.safe_idle.is_some() || (!b.clr_started && !b.clr_errors.is_empty())) {
        return None;
    }
    if cur_boot.is_some_and(|b| {
        b.get("safeIdle").and_then(|v| v.as_str()).is_some_and(|s| !s.is_empty())
            || b.pointer("/playOnce/mode").and_then(|v| v.as_str()) == Some("no-mods")
            || b.pointer("/boot/exitCode").and_then(|v| v.as_u64()).is_some_and(|c| c != 0)
            || (b.pointer("/clr/started").and_then(|v| v.as_bool()) == Some(false)
                && b.pointer("/clr/error").and_then(|v| v.as_str()).is_some_and(|s| !s.is_empty()))
    }) {
        return None;
    }
    if cur_eml.is_some_and(|e| e["phase"].as_str() == Some("failed")) {
        return None;
    }

    let unfinished_loading = cur_progress.is_some_and(|p| p.state == "loading" && p.world_ms.is_none());
    let log_pre_device_cutoff = cur_log.is_some_and(|b| {
        b.boot_complete && b.ui_instance && !b.ui_device && !b.ui_swapchain && !b.ui_menu_drawn && !b.world_started
    });
    let overlay_off_this_start = cur_log.is_some_and(|b| b.ui_overlay_off) || kiln_json_overlay_off(game);
    if let Some(g) = cur_guard {
        match g.phase {
            GuardPhase::Complete | GuardPhase::Retry => {
                // Only ignore a prior complete/retry guard if this start ran with overlay drawing off
                // (so it never touched overlay-start.guard) and stayed stuck in loading.
                if !(unfinished_loading && overlay_off_this_start) {
                    return None;
                }
            }
            GuardPhase::Trying if g.stage >= GuardStage::Device => return None,
            GuardPhase::Guarded | GuardPhase::Locked if g.failed_stage >= GuardStage::Device && !log_pre_device_cutoff => {
                return None;
            }
            _ => {}
        }
    }

    let guard_pre_device_stage = cur_guard.and_then(|g| match g.phase {
        GuardPhase::Trying if g.stage < GuardStage::Device => Some(g.stage),
        GuardPhase::Guarded | GuardPhase::Locked if g.failed_stage < GuardStage::Device => Some(g.failed_stage),
        _ => None,
    });
    let stage = if log_pre_device_cutoff {
        "after Vulkan instance creation"
    } else if let Some(st) = guard_pre_device_stage {
        match st {
            GuardStage::Instance => "after Vulkan instance creation",
            GuardStage::Hooks => "after Vulkan hooks were installed",
            GuardStage::Begun => "before Vulkan hooks finished installing",
            _ => return None,
        }
    } else if unfinished_loading
        && cur_log.is_some_and(|b| b.boot_complete && !b.ui_device && !b.ui_swapchain && !b.ui_menu_drawn && !b.world_started)
    {
        "during early game startup"
    } else {
        return None;
    };

    Some(UalStartupEvidence {
        file,
        stage,
        plugins: find_asi_plugin_names(game),
    })
}

fn check_startup_loader(input: &ScanInput<'_>, log_boot: Option<&crate::logs::BootState>) -> Option<DoctorFinding> {
    let ev = detect_ual_startup_failure(&input.install.path, input.install.platform, log_boot)?;
    let plugins_joined = ev.plugins.join(", ");
    let mut args = BTreeMap::from([
        ("loader".into(), "Ultimate ASI Loader".into()),
        ("file".into(), ev.file.clone()),
        ("stage".into(), ev.stage.into()),
    ]);
    let mut text = format!(
        "The last start stopped before the game created its graphics device or reached the main menu ({}), and {} is identified as Ultimate ASI Loader. Moving {} aside also stops its .asi plugins from loading, so this does not prove which one caused the crash. Test one start with {} temporarily moved out of the game folder before removing anything permanently. Kiln leaves your files alone.",
        ev.stage, ev.file, ev.file, ev.file
    );
    if !plugins_joined.is_empty() {
        args.insert("plugins".into(), plugins_joined.clone());
        text.push_str(&format!(" Detected .asi plugins: {plugins_joined}."));
    }
    let plugin_note = if plugins_joined.is_empty() {
        "its .asi plugins".to_string()
    } else {
        format!("its .asi plugins ({plugins_joined})")
    };
    let steps = vec![
        format!("Close the game, temporarily move {} (Ultimate ASI Loader) out of the game folder to a safe location, and start the game once to see whether it reaches the main menu (this also prevents {plugin_note} from loading during the test).", ev.file),
        format!("If the game reaches the main menu without {}, you can put {} back with {plugin_note} moved aside to tell whether the loader or a plugin triggers the crash (then add plugins back one at a time) and check for updates for this game build; keep {} backed up so you can restore it.", ev.file, ev.file, ev.file),
        format!("If the game still fails to start without {}, move {} back into the game folder and save a support report on the Logs page.", ev.file, ev.file),
    ];
    Some(DoctorFinding {
        id: "startup-loader-ual".into(),
        check: Check::StartupLoader,
        level: Level::Warning,
        title: format!("The last start ended early while Ultimate ASI Loader ({}) was present.", ev.file),
        text,
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps,
            token: token_of(&["startup-loader-ual".into(), ev.file, ev.stage.into(), plugins_joined]),
            blocked: None,
        }),
        fingerprint: None,
    })
}

/// Conditional support-report finding for a failed pre-device client startup while an identified
/// Ultimate ASI Loader binary is present. Returns `None` on healthy installs and unrelated failures.
pub(crate) fn ual_startup_report_finding(
    game: &Path,
    platform: Platform,
    log_boot: Option<&crate::logs::BootState>,
) -> Option<crate::report::Finding> {
    let ev = detect_ual_startup_failure(game, platform, log_boot)?;
    let plugins = if ev.plugins.is_empty() {
        String::new()
    } else {
        format!(" Detected .asi plugins: {}.", ev.plugins.join(", "))
    };
    Some(crate::report::Finding {
        id: "ual-startup-failed".into(),
        level: Level::Warning,
        text: format!(
            "The last start stopped before the game created its graphics device or reached the main menu ({}) while {} (identified as Ultimate ASI Loader) was present. Moving {} out of the game folder for one test start also stops its .asi plugins from loading, so this does not isolate the loader from a plugin.{plugins} Test one start with {} temporarily moved aside, and keep a copy so you can put it back.",
            ev.stage, ev.file, ev.file, ev.file
        ),
    })
}

// ---------------------------------------------------------------- repair and undo

/// Who asks for a repair.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum By {
    Launcher,
    Mcp,
}

impl By {
    fn word(self) -> &'static str {
        match self {
            By::Launcher => "launcher",
            By::Mcp => "mcp",
        }
    }
}

fn refused(msg: impl Into<String>) -> Error {
    Error::new(ErrorCode::Refused, msg)
}

fn kind_words(k: FixKind) -> &'static str {
    match k {
        FixKind::RuntimeRepair => "the Runtime page's Repair",
        FixKind::SwitchFromShroudforge => "Runtime's Switch from ShroudForge",
        FixKind::RuntimeUpdate => "the Runtime page's update",
        FixKind::Page => "a launcher page",
        FixKind::Advice => "steps for the player",
        FixKind::Doctor => "Kiln Doctor",
    }
}

fn action_words(action: &str) -> &'static str {
    match action {
        "repair-eml" => "Restoring the game data",
        "steam-verify" => "Steam's file check",
        "set-aside-loader" => "Setting the other loader aside",
        "chain-off" => "Switching off the missing chain-load line",
        "compat-layers" => "Clearing Windows compatibility settings",
        _ => "The repair",
    }
}

/// The repairs that ran in this game, newest first.
pub fn history(game: &Path) -> Vec<RepairRecord> {
    read_history(game).unwrap_or_default().records
}

/// The attachment and finding use the same snapshot. Only known identifiers and normalized
/// times leave this module. A path in a chain line, a local error or an unknown field stays local.
pub(crate) fn report_history(game: &Path) -> Result<(serde_json::Value, Vec<String>)> {
    let mut rows = Vec::new();
    let mut lines = Vec::new();
    let time = |s: &str| crate::util::parse_rfc3339(s).map(crate::util::rfc3339);
    for r in read_history(game)?.records {
        let finding = match r.action.as_str() {
            "chain-off" => "chain-missing".to_owned(),
            "compat-layers" => "compat-layers".to_owned(),
            "steam-verify" | "repair-eml" => "game-data-not-steam".to_owned(),
            "set-aside-loader" => r.finding.strip_prefix("outside-loader-")
                .and_then(|name| serde_json::from_value::<crate::engines::Engine>(name.into()).ok())
                .filter(|&e| hosted_engine(e))
                .map(|e| format!("outside-loader-{}", engine_word(e)))
                .unwrap_or_else(|| "outside-loader".into()),
            _ => continue,
        };
        let by = match r.by.as_str() { "launcher" => "launcher", "mcp" => "mcp", _ => "unknown" };
        let at = time(&r.at).unwrap_or_else(|| "unknown".into());
        let undone = r.undone_at.as_deref().and_then(time);
        let state = serde_json::to_value(r.state)?;
        let mut row = serde_json::json!({"at": at, "by": by, "action": r.action, "finding": finding, "state": state});
        let suffix = if let Some(when) = undone {
            row["undoneAt"] = when.clone().into();
            format!(", undone {when}")
        } else { String::new() };
        lines.push(format!("{at} {by} {} for {finding} ({}{suffix})", r.action, state.as_str().unwrap_or("unknown")));
        rows.push(row);
    }
    Ok((serde_json::json!({"format": 1, "records": rows}), lines))
}

/// The finding the support report lists for the launcher's Doctor (`doctor-offers`): what Kiln Doctor would fix now.
pub fn report_finding(scan: &Scan) -> Option<crate::report::Finding> {
    let fixable: Vec<String> = scan
        .findings
        .iter()
        .filter(|f| f.fix.as_ref().is_some_and(|x| x.kind != FixKind::Advice))
        .map(|f| {
            let label = match f.check {
                Check::GameData if f.fix.as_ref().and_then(|x| x.action.as_deref()) == Some("repair-eml") => "restore one EML file",
                Check::GameData => "verify game files",
                Check::OutsideLoader => "set aside a loader",
                Check::ChainMissing => "switch off missing DLLs",
                Check::KilnFiles => "repair Kiln",
                Check::UnlistedMods => "review unlisted mods",
                Check::KilnUpdate => "update Kiln",
                Check::ModCook => "retry preparing mod assets",
                Check::CommunityLibraries => "check the installed community libraries",
                Check::SteamSystem32 => "restart Steam",
                Check::IncompleteEmfMods => "replace incomplete EMF mods",
                Check::StartupLoader => "check startup loader",
                Check::MixedComponents => "review mixed loader components",
                Check::RuntimeInLibrary => "clean up runtime DLLs in Library",
                Check::VoxelStore => "check building memory",
                Check::MissingContent => "restore a world's copy",
                Check::CreatureRoom => "make room for mod creatures",
                Check::EffectTextures | Check::EffectData => "bring invisible effects back",
                Check::ModelRoom => "explain missing models",
                Check::ProgramRoom => "explain spells that do nothing",
                Check::CompatLayers => "clear Windows compatibility settings",
                Check::EmbervaleToolkit => "name the Embervale Toolkit",
                Check::EmfLuaHost => "review separate EMF Lua host",
                Check::OutsideMods => "name the mods outside Kiln",
            };
            format!("{label} ({})", f.id)
        })
        .collect();
    if fixable.is_empty() {
        return None;
    }
    Some(crate::report::Finding {
        id: "doctor-offers".into(),
        level: Level::Info,
        text: format!("Kiln Doctor (the launcher's Doctor page) offers {}: {}.",
            if fixable.len() == 1 { "a repair" } else { "repairs" }, fixable.join("; ")),
    })
}

/// The data-file finding as a report finding (`game-data-not-steam`), which the report has no other check for.
pub fn report_game_data(scan: &Scan) -> Option<crate::report::Finding> {
    scan.findings.iter().find(|f| f.check == Check::GameData).map(|f| crate::report::Finding {
        id: f.id.clone(),
        level: f.level,
        text: format!("{} {}", f.title, f.text),
    })
}
