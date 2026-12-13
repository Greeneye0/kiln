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
//! - `steam-verify` ([`Check::GameData`]): the game's data files are not what Steam installed and there is no clean
//!   copy of them, so ShroudForge and EML mods cannot load. Opens Steam's "Verify integrity of game files"
//!   (`steam://validate/<app>`). Kiln changes no file; the record waits until a later check finds Steam's files.
//! - `set-aside-loader` ([`Check::OutsideLoader`]): another loader's own loader file next to the game makes Kiln's
//!   adapter for that engine stand aside. Moves the file into `kiln/doctor/backups/<id>/files/` and switches its
//!   `[chain]` lines off in `kiln/chain.ini`. Undo puts both back.
//! - `chain-off` ([`Check::ChainMissing`]): `kiln/chain.ini` names a DLL that is gone. Switches those lines off.
//!   Undo puts the text back.
//!
//! Every repair holds the game's lock ([`crate::state::lock_game`]) and refuses while the game runs or Steam changes its
//! files. What ran is kept in `kiln/doctor/history.json` (newest first, at most [`HISTORY_MAX`]), which the support
//! report carries. Nothing here needs administrator rights, and nothing lowers a protection (no antivirus, Windows
//! security or UAC setting is read or written).

pub mod depot;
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
    /// Steam runs with Windows' "prefer System32 images" (kiln#241).
    SteamSystem32,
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
    /// A line of a file gets a leading `;` (`path`, `line`).
    SwitchOff,
    /// Steam checks the game's files and puts back what differs (`path`: the game folder).
    SteamVerify,
    /// Kiln's installer runs (`path`: the game folder; `to`: the version).
    Install,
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
    /// [`FixKind::Doctor`]: `steam-verify`, `set-aside-loader` or `chain-off`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action: Option<String>,
    /// Exactly what changes.
    #[serde(default)]
    pub changes: Vec<Change>,
    /// The same in English, one line each (the MCP question, launcher.log).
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
    /// Stable: `game-data-not-steam`, `outside-loader-<engine>`, `chain-missing`, `kiln-files`, `unlisted-mods`,
    /// `kiln-update-needed`, `steam-prefers-system32`.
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
}

/// What a record's repair did.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum RecordState {
    Done,
    /// Steam was asked; a later check says whether its files are back.
    Waiting,
    /// It failed and changed nothing (or put back what it had changed).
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
    /// `<UTC stamp>-<action>`: also the backup folder's name.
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
    /// `kiln/chain.ini` before and after the repair (Undo writes `before` back only while it is still `after`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub chain_before: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub chain_after: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub undone_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl RepairRecord {
    /// Undo is possible: a Doctor repair that changed files and was not undone.
    pub fn can_undo(&self) -> bool {
        self.state == RecordState::Done && (!self.files.is_empty() || self.chain_before.is_some())
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
struct History {
    format: u32,
    #[serde(default)]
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
    /// The repairs that ran, newest first; a `waiting` Steam check whose finding is gone shows as `done`.
    pub history: Vec<RepairRecord>,
    /// Checks that could not look, and why (English).
    #[serde(default)]
    pub skipped: Vec<String>,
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

/// Checks the game. Reads only.
pub fn scan(input: &ScanInput<'_>) -> Scan {
    let install = input.install;
    let game = install.path.as_path();
    let running = crate::proc::find_game(install).ok().flatten().is_some();
    let steam_updating = steam_updating(install);
    let mut skipped = Vec::new();
    let mut findings = Vec::new();
    let profile_file = crate::profile::read_game_profile(game).ok().flatten();

    if running {
        skipped.push("The game runs: its data files and loaders are checked once it is closed.".to_string());
    } else {
        match check_game_data(input) {
            Ok(Some(f)) => findings.push(f),
            Ok(None) => {}
            Err(why) => skipped.push(why),
        }
    }
    findings.extend(check_outside_loaders(input, profile_file.as_ref()));
    findings.extend(check_chain_missing(game));
    let state = match &input.install_state {
        Some(s) => Some(s.clone()),
        None => crate::install::status(input.dirs, install).ok(),
    };
    if let Some(st) = &state {
        findings.extend(check_kiln_files(st));
        findings.extend(check_kiln_update(input, st, profile_file.as_ref()));
    }
    findings.extend(check_unlisted(input, profile_file.as_ref()));
    if install.platform == Platform::Windows && input.steam_prefers_system32 == Some(true) {
        findings.push(steam_system32_finding());
    }
    for f in &mut findings {
        if let Some(fix) = &mut f.fix
            && fix.blocked.is_none()
            && fix.game_closed
        {
            if running {
                fix.blocked = Some(format!("{} is running: close the game first.", install.exe));
            } else if steam_updating {
                fix.blocked = Some("Steam is updating or checking the game's files: wait until it is done.".into());
            }
        }
    }
    findings.sort_by(|a, b| a.level.cmp(&b.level).then(a.check.cmp(&b.check)).then(a.id.cmp(&b.id)));
    let mut history = read_history(game).records;
    for r in &mut history {
        if r.state == RecordState::Waiting && r.action == "steam-verify" && !running && !findings.iter().any(|f| f.id == r.finding) {
            r.state = RecordState::Done;
        }
    }
    Scan { game_id: install.id.clone(), at: crate::util::now_rfc3339(), game_running: running, steam_updating, findings, history, skipped }
}

/// The finding `id` of a fresh check (None: not found now).
pub fn find(input: &ScanInput<'_>, id: &str) -> Option<DoctorFinding> {
    scan(input).findings.into_iter().find(|f| f.id == id)
}

fn steam_updating(install: &GameInstall) -> bool {
    install.library.as_deref().is_some_and(|lib| {
        crate::steam::app_manifest(lib, install.app_id).ok().flatten().is_some_and(|m| m.updating)
    })
}

/// A fingerprint of what a fix will do (its changes and the files' sizes/hashes as previewed).
fn token_of(parts: &[String]) -> String {
    crate::hash::sha256_hex(parts.join("\n").as_bytes())[..16].to_string()
}

// ---------------------------------------------------------------- game data (steam-verify)

/// The size and SHA-1 of a file (SHA-1 only when `hash`), None when it is not there.
fn file_facts(p: &Path, hash: bool) -> Option<(u64, Option<[u8; 20]>)> {
    let m = std::fs::metadata(p).ok().filter(|m| m.is_file())?;
    if !hash {
        return Some((m.len(), None));
    }
    use sha1::{Digest, Sha1};
    use std::io::Read;
    let mut f = std::fs::File::open(p).ok()?;
    let mut h = Sha1::new();
    let mut buf = vec![0u8; 1 << 20];
    loop {
        let n = f.read(&mut buf).ok()?;
        if n == 0 {
            break;
        }
        h.update(&buf[..n]);
    }
    let mut a = [0u8; 20];
    a.copy_from_slice(&h.finalize());
    Some((m.len(), Some(a)))
}

/// Whether the file at `p` is the one Steam lists: the size, and the SHA-1 when Steam gives one and `hash` (the small
/// header file; the multi-gigabyte resource file is compared by size).
fn same_as_listed(p: &Path, listed: &depot::Listed, hash: bool) -> Option<bool> {
    let (size, _) = file_facts(p, false)?;
    if size != listed.size {
        return Some(false);
    }
    if !hash || listed.sha1.is_none() {
        return Some(true);
    }
    let (_, sha) = file_facts(p, true)?;
    Some(sha == listed.sha1)
}

fn check_game_data(input: &ScanInput<'_>) -> std::result::Result<Option<DoctorFinding>, String> {
    let install = input.install;
    if install.kind != GameKind::Client {
        return Ok(None);
    }
    let game = install.path.as_path();
    let Some(library) = install.library.as_deref() else {
        return Err("The game's data files were not compared with Steam's record: the game is not in a Steam library.".into());
    };
    let roots_owned;
    let roots = match input.roots {
        Some(r) => r,
        None => {
            roots_owned = crate::steam::roots().unwrap_or_default();
            &roots_owned
        }
    };
    let steam = depot::installed(library, install.app_id, roots);
    let sf_said = sf_clean_copy_failure(game, install.platform != Platform::Windows);
    let files = match steam {
        depot::Installed::Known { files, .. } => files,
        depot::Installed::Unknown(_) => {
            // no record to compare with: ShroudForge's own word about the last start is the only evidence
            return Ok(sf_said.map(|said| game_data_finding(input, &said, None)));
        }
    };
    let (Some(kfc), Some(res)) = (files.get(DATA_FILES[0]), files.get(DATA_FILES[1])) else {
        return Err("Steam's record of the installed build does not list the game's data files.".into());
    };
    let pair_ok = |names: [&str; 2]| -> Option<bool> {
        let a = same_as_listed(&game.join(names[0]), kfc, true)?;
        let b = same_as_listed(&game.join(names[1]), res, false)?;
        Some(a && b)
    };
    let live = pair_ok(DATA_FILES);
    if live == Some(true) {
        return Ok(None); // Steam's files are in place: a clean copy can be taken from them
    }
    if pair_ok(BACKUP_FILES) == Some(true) {
        return Ok(None); // the live data carries mods, and the clean copy is Steam's: as it should be
    }
    let live_size = file_facts(&game.join(DATA_FILES[0]), false).map(|(s, _)| s);
    let what = match live_size {
        None => format!("{} is missing", DATA_FILES[0]),
        Some(s) if s != kfc.size => format!("{} has {s} bytes, Steam's has {}", DATA_FILES[0], kfc.size),
        Some(_) => format!("{} or {} has other bytes than Steam's", DATA_FILES[0], DATA_FILES[1]),
    };
    let bak = if game.join(BACKUP_FILES[0]).is_file() { "the clean copy (enshrouded.kfc.bak) is not Steam's either" } else { "there is no clean copy (enshrouded.kfc.bak is missing)" };
    let mut f = game_data_finding(input, &format!("{what}, and {bak}"), Some(kfc.size));
    if let Some(s) = live_size {
        f.args.insert("size".into(), s.to_string());
    }
    if let Some(said) = sf_said {
        f.text.push_str(&format!(" ShroudForge said at the last start: {said}"));
    }
    Ok(Some(f))
}

/// ShroudForge's record of the last start, when it says its clean copy of the game data cannot be used.
fn sf_clean_copy_failure(game: &Path, wine: bool) -> Option<String> {
    let f = crate::sf_startup::failure(game, wine)?;
    let text = f.text();
    let lower = text.to_lowercase();
    ["clean copy", "kfc.bak", "baseline", "not the files steam installed"].iter().any(|w| lower.contains(w)).then_some(text)
}

fn game_data_finding(input: &ScanInput<'_>, what: &str, steam_size: Option<u64>) -> DoctorFinding {
    let install = input.install;
    let uri = format!("steam://validate/{}", install.app_id);
    let change = Change { op: ChangeOp::SteamVerify, path: String::new(), to: None, size: None, line: None };
    let lines = vec![format!("Steam checks the game's files ({uri}) and downloads the ones that differ. Kiln changes no file.")];
    let mut args = BTreeMap::new();
    args.insert("what".into(), what.to_string());
    if let Some(s) = steam_size {
        args.insert("steamSize".into(), s.to_string());
    }
    DoctorFinding {
        id: "game-data-not-steam".into(),
        check: Check::GameData,
        level: Level::Problem,
        title: "The game's data files are not the ones Steam installed, and there is no clean copy of them.".into(),
        text: format!(
            "{what}. ShroudForge and EML mods need a clean copy of the game's data, so they can't load. Steam's \"Verify \
             integrity of game files\" puts Steam's files back; the next start through Kiln then makes a new clean copy."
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
            token: token_of(&["steam-verify".into(), uri, what.to_string()]),
            blocked: None,
        }),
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
    /// Mods only that loader ran: in its folder, not in the profile.
    only_there: Vec<String>,
}

fn engine_word(engine: crate::engines::Engine) -> String {
    serde_json::to_value(engine).ok().and_then(|v| v.as_str().map(str::to_string)).unwrap_or_else(|| "loader".into())
}

/// The engine's plugin stood aside at the last start (its `kiln/state/<plugin>.json`).
fn stood_aside_last_start(game: &Path, kinds: &[ModKind]) -> bool {
    crate::engine_mods::status(game).iter().filter(|s| kinds.contains(&s.kind)).any(|s| s.state.as_ref().is_some_and(crate::report::stood_aside))
}

fn loader_plans(input: &ScanInput<'_>, profile: Option<&crate::profile::ProfileFile>) -> Vec<LoaderPlan> {
    use crate::own_loaders::Via;
    let install = input.install;
    let game = install.path.as_path();
    let Some(profile) = profile else { return Vec::new() };
    let view = crate::own_loaders::ProfileView::of_file(profile);
    let loaders = crate::own_loaders::find(game, Some(&view));
    let proxies = crate::engines::scan_proxies(game);
    let windows = install.platform == Platform::Windows;
    let mut plans: Vec<LoaderPlan> = Vec::new();
    for l in loaders.iter().filter(|l| matches!(l.via, Via::Proxy | Via::Chain)) {
        if !hosted_engine(l.engine) || l.delivery == crate::own_loaders::Delivery::None {
            continue;
        }
        let name = l.file.replace('\\', "/");
        // Kiln's own dinput8.dll slot: another loader in it is the "Kiln's files" finding (the runtime repair)
        if l.via == Via::Proxy && name.eq_ignore_ascii_case("dinput8.dll") {
            continue;
        }
        // a modified EML loader with code of its own (Holster Toggle's dbghelp.dll) is a mod: never set aside
        if l.via == Via::Proxy && proxies.iter().any(|p| p.name.eq_ignore_ascii_case(&name) && p.class.modified.is_some()) {
            continue;
        }
        let plan = match plans.iter_mut().position(|p| p.engine == l.engine) {
            Some(i) => &mut plans[i],
            None => {
                plans.push(LoaderPlan { engine: l.engine, kinds: Vec::new(), files: Vec::new(), chain: Vec::new(), only_there: Vec::new() });
                plans.last_mut().unwrap()
            }
        };
        if !plan.kinds.contains(&l.kind) {
            plan.kinds.push(l.kind);
        }
        match l.via {
            Via::Proxy => {
                if !plan.files.iter().any(|f| f.0.eq_ignore_ascii_case(&name))
                    && let Ok((sha, size)) = crate::hash::sha256_file(&game.join(&name))
                {
                    plan.files.push((name, size, sha));
                }
            }
            _ => {
                let entry = l.file.strip_prefix("kiln/").or_else(|| l.file.strip_prefix("kiln\\")).unwrap_or(&l.file).replace('/', "\\");
                if !plan.chain.iter().any(|c| c.eq_ignore_ascii_case(&entry)) {
                    plan.chain.push(entry);
                }
            }
        }
    }
    // a plan counts only when the profile has mods of its kinds (else the loader runs its own folder on purpose),
    // and the loader loads: always on Windows, under Wine/Proton only with an override (its plugin stood aside)
    plans.retain(|p| {
        (!p.files.is_empty() || !p.chain.is_empty())
            && p.kinds.iter().any(|k| view.enabled(*k).next().is_some())
            && (windows || stood_aside_last_start(game, &p.kinds))
    });
    if plans.is_empty() {
        return plans;
    }
    let found = crate::found::scan(input.dirs, install, &crate::report::profile_view(profile));
    for p in &mut plans {
        p.only_there = found
            .mods
            .iter()
            .filter(|m| m.kind.is_some_and(|k| p.kinds.contains(&k)) && m.profile_mod.is_none() && m.via == Some(crate::found::FoundVia::OwnLoader))
            .map(|m| m.name.clone())
            .collect();
    }
    plans
}

fn check_outside_loaders(input: &ScanInput<'_>, profile: Option<&crate::profile::ProfileFile>) -> Vec<DoctorFinding> {
    loader_plans(input, profile).into_iter().map(|p| loader_finding(&p)).collect()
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
    let mut parts = vec!["set-aside-loader".to_string(), word.clone()];
    parts.extend(p.files.iter().map(|(f, s, h)| format!("{f} {s} {h}")));
    parts.extend(p.chain.iter().cloned());
    DoctorFinding {
        id: format!("outside-loader-{word}"),
        check: Check::OutsideLoader,
        level: Level::Problem,
        title: format!("{name}'s own loader runs next to Kiln, so Kiln doesn't load your {name} mods."),
        text: format!(
            "{} is {name}'s own loader. While it is in the game folder, Kiln steps aside for it, and your profile's {name} mods \
             don't load through Kiln. The fix moves it into a backup folder, so Kiln runs those mods again. Undo puts it back.",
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
    }
}

// ---------------------------------------------------------------- chain.ini lines to missing DLLs (chain-off)

/// Where a chain.ini entry points (None: an absolute path this system cannot check).
fn chain_entry_path(game: &Path, entry: &crate::chain::ChainEntry) -> Option<PathBuf> {
    if entry.relative {
        let mut p = game.join(crate::paths::game::KILN);
        for part in entry.path.split('\\').filter(|s| !s.is_empty()) {
            p.push(part);
        }
        return Some(p);
    }
    cfg!(windows).then(|| PathBuf::from(&entry.path))
}

/// The `[chain]` and `[late]` entries whose DLL is gone.
fn missing_chain_entries(game: &Path) -> Vec<String> {
    let Ok(ini) = crate::chain::read(game) else { return Vec::new() };
    let mut out: Vec<String> = Vec::new();
    for e in ini.chain.iter().chain(&ini.late) {
        let Some(p) = chain_entry_path(game, e) else { continue };
        if !p.exists() && !out.iter().any(|o| o.eq_ignore_ascii_case(&e.path)) {
            out.push(e.path.clone());
        }
    }
    out
}

fn check_chain_missing(game: &Path) -> Option<DoctorFinding> {
    let missing = missing_chain_entries(game);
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
    let mut parts = vec!["chain-off".to_string()];
    parts.extend(missing.iter().cloned());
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
            token: token_of(&parts),
            blocked: None,
        }),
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
        let body = raw.strip_suffix('\r').unwrap_or(raw);
        let body = if i == 0 { body.trim_start_matches('\u{feff}') } else { body };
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

fn check_kiln_files(st: &InstallState) -> Option<DoctorFinding> {
    let receipt = st.receipt.as_ref()?;
    let version = receipt.runtime.version.clone();
    let proxy = st.proxy.as_ref().map(|p| p.kind);
    let foreign = proxy.is_some_and(|k| !matches!(k, crate::pe::ProxyKind::Kiln | crate::pe::ProxyKind::None));
    let missing = &st.missing_files;
    let changed: Vec<&String> = st.modified.iter().filter(|m| !missing.contains(m)).collect();
    if !foreign && missing.is_empty() && changed.is_empty() {
        return None;
    }
    let sf = proxy == Some(crate::pe::ProxyKind::ShroudForge);
    let mut args = BTreeMap::new();
    args.insert("version".into(), version.clone());
    args.insert("missing".into(), missing.len().to_string());
    args.insert("changed".into(), changed.len().to_string());
    let files: Vec<&str> = missing.iter().map(String::as_str).chain(changed.iter().map(|s| s.as_str())).take(6).collect();
    args.insert("files".into(), files.join(", "));
    let (title, text) = if foreign {
        let who = proxy.and_then(crate::engines::Engine::of_proxy).map(|e| e.name()).unwrap_or("another mod").to_string();
        args.insert("proxy".into(), who.clone());
        ("Another mod's installer replaced Kiln's dinput8.dll.".to_string(),
         format!("dinput8.dll in the game folder is not Kiln's now ({who}), so Kiln doesn't start. {}",
            if sf { "Runtime's \"Switch from ShroudForge\" puts Kiln back and keeps ShroudForge running through Kiln." }
            else { "Repair puts Kiln's file back and keeps the other DLL: Kiln loads it after itself." }))
    } else if !missing.is_empty() {
        (format!("{} of Kiln's files {} missing.", missing.len(), if missing.len() == 1 { "is" } else { "are" }),
         format!("Missing: {}. An antivirus often removes DLLs like these. Repair installs Kiln {version} again; your mods, profiles and settings stay.",
            files.join(", ")))
    } else {
        (format!("{} of Kiln's files {} changed since the install.", changed.len(), if changed.len() == 1 { "was" } else { "were" }),
         format!("Changed: {}. Another installer or a manual copy changed them. Repair puts Kiln {version}'s files back; the changed ones are kept in a backup.",
            files.join(", ")))
    };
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
    })
}

fn check_unlisted(input: &ScanInput<'_>, profile: Option<&crate::profile::ProfileFile>) -> Option<DoctorFinding> {
    let profile = profile?;
    let found = crate::found::scan(input.dirs, input.install, &crate::report::profile_view(profile));
    if !found.kiln_installed {
        return None;
    }
    let off: Vec<&crate::found::FoundMod> = found.mods.iter().filter(|m| m.state == crate::found::FoundState::Off).collect();
    if off.is_empty() {
        return None;
    }
    let names: Vec<&str> = off.iter().map(|m| m.name.as_str()).collect();
    let mut args = BTreeMap::new();
    args.insert("mods".into(), names.join(", "));
    args.insert("count".into(), names.len().to_string());
    Some(DoctorFinding {
        id: "unlisted-mods".into(),
        check: Check::UnlistedMods,
        level: Level::Warning,
        title: format!("{} {} in the game folder {} load with your profile.", names.len(), if names.len() == 1 { "mod" } else { "mods" },
            if names.len() == 1 { "doesn't" } else { "don't" }),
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
    }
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

/// Runs the Doctor's repair of finding `id`, the one whose preview had `token`. `open` hands a `steam://` link to the
/// desktop (the launcher: [`crate::launch::desktop_open`]). The game must be closed; the game's lock is held.
pub fn repair(input: &ScanInput<'_>, id: &str, token: &str, by: By, open: &dyn Fn(&str) -> Result<()>) -> Result<RepairRecord> {
    let install = input.install;
    let game = install.path.as_path();
    if let Some(p) = crate::proc::find_game(install)? {
        return Err(Error::new(ErrorCode::GameRunning, format!("{} is running (pid {}): close the game first.", install.exe, p.pid)));
    }
    if steam_updating(install) {
        return Err(Error::new(ErrorCode::SteamUpdating, "Steam is updating or checking the game's files: wait until it is done."));
    }
    // the lock first: the plan checked against the token below is the one that runs (cooks, installs and starts hold it too)
    let _lock = crate::state::lock_game(game, std::time::Duration::from_secs(3), &|| false)?;
    let finding = find(input, id).ok_or_else(|| Error::not_found(format!("Kiln Doctor finds no \"{id}\" now: check again.")))?;
    let fix = finding.fix.as_ref().ok_or_else(|| refused(format!("\"{id}\" has no repair.")))?;
    if fix.kind != FixKind::Doctor {
        return Err(refused(format!("\"{id}\" is repaired by the launcher itself ({}), not by Kiln Doctor.", kind_words(fix.kind))));
    }
    if fix.token != token {
        return Err(Error::new(ErrorCode::Conflict, "Something changed since the check: check again, then look at the repair before you say yes."));
    }
    let action = fix.action.clone().unwrap_or_default();
    let now = crate::util::now_unix();
    let rid = format!("{}-{action}", crate::util::ts_compact(now));
    let mut rec = RepairRecord {
        id: rid.clone(),
        action: action.clone(),
        finding: id.to_string(),
        at: crate::util::rfc3339(now),
        by: by.word().into(),
        state: RecordState::Done,
        summary: String::new(),
        changes: fix.changes.clone(),
        files: Vec::new(),
        chain_before: None,
        chain_after: None,
        undone_at: None,
        error: None,
    };
    let result = match action.as_str() {
        "steam-verify" => run_steam_verify(install, &mut rec, open),
        "set-aside-loader" => {
            let profile = crate::profile::read_game_profile(game).ok().flatten();
            let plan = loader_plans(input, profile.as_ref())
                .into_iter()
                .find(|p| format!("outside-loader-{}", engine_word(p.engine)) == id)
                .ok_or_else(|| Error::not_found("The loader is not there now: check again."))?;
            run_set_aside(game, &plan, &mut rec)
        }
        // exactly the lines the preview listed (its token matched just now)
        "chain-off" => run_chain_off(game, &fix.changes.iter().filter_map(|c| c.line.clone()).collect::<Vec<_>>(), &mut rec),
        other => Err(refused(format!("Kiln Doctor has no repair \"{other}\"."))),
    };
    if let Err(e) = &result {
        rec.state = RecordState::Failed;
        rec.error = Some(e.message.clone());
        if rec.summary.is_empty() {
            rec.summary = format!("{} failed; nothing was changed.", action_words(&action));
        }
    }
    push_history(game, rec.clone())?;
    result.map(|()| rec)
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
        "steam-verify" => "Steam's file check",
        "set-aside-loader" => "Setting the other loader aside",
        "chain-off" => "Switching off the missing chain-load line",
        _ => "The repair",
    }
}

fn run_steam_verify(install: &GameInstall, rec: &mut RepairRecord, open: &dyn Fn(&str) -> Result<()>) -> Result<()> {
    let uri = format!("steam://validate/{}", install.app_id);
    open(&uri)?;
    rec.state = RecordState::Waiting;
    rec.summary = format!("Asked Steam to verify the game's files ({uri}). Check again once Steam is done.");
    Ok(())
}

fn rel_join(game: &Path, rel: &str) -> PathBuf {
    let mut p = game.to_path_buf();
    for part in rel.split(['/', '\\']).filter(|s| !s.is_empty()) {
        p.push(part);
    }
    p
}

fn write_chain(game: &Path, text: &str) -> Result<()> {
    crate::util::write_atomic(&game.join(crate::paths::game::CHAIN), text.as_bytes())
}

/// chain.ini's text when it is plain UTF-8 (the form Kiln writes), else a refusal.
fn chain_text(game: &Path) -> Result<Option<String>> {
    let p = game.join(crate::paths::game::CHAIN);
    match std::fs::read(&p) {
        Ok(b) => String::from_utf8(b).map(Some).map_err(|_| refused("kiln/chain.ini is not plain text: Kiln Doctor leaves it as it is.")),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(crate::util::io_at(&p, "reading")(e)),
    }
}

fn run_set_aside(game: &Path, plan: &LoaderPlan, rec: &mut RepairRecord) -> Result<()> {
    let backup_dir = format!("{BACKUPS}/{}/files", rec.id);
    let mut moved: Vec<MovedFile> = Vec::new();
    // chain.ini first (no file moved yet when it cannot be changed)
    let mut chain_change = None;
    if !plan.chain.is_empty() {
        let before = chain_text(game)?.ok_or_else(|| Error::not_found("kiln/chain.ini is gone: check again."))?;
        let after = switch_off_lines(&before, &plan.chain);
        if after != before {
            chain_change = Some((before, after));
        }
    }
    let rollback = |moved: &[MovedFile]| {
        for m in moved.iter().rev() {
            let _ = std::fs::rename(rel_join(game, &m.backup), rel_join(game, &m.from));
        }
    };
    for (file, size, sha) in &plan.files {
        let from = rel_join(game, file);
        let (now_sha, now_size) = crate::hash::sha256_file(&from)?;
        if &now_sha != sha || now_size != *size {
            rollback(&moved);
            return Err(Error::new(ErrorCode::Conflict, format!("{file} changed since the check: check again.")));
        }
        let to_rel = format!("{backup_dir}/{file}");
        let to = rel_join(game, &to_rel);
        if let Some(parent) = to.parent() {
            std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
        }
        if let Err(e) = std::fs::rename(&from, &to) {
            rollback(&moved);
            return Err(crate::util::io_at(&from, "moving")(e));
        }
        moved.push(MovedFile { from: file.clone(), backup: to_rel, size: *size, sha256: sha.clone() });
    }
    if let Some((before, after)) = chain_change {
        if let Err(e) = write_chain(game, &after) {
            rollback(&moved);
            return Err(e);
        }
        rec.chain_before = Some(before);
        rec.chain_after = Some(after);
    }
    let names: Vec<String> = moved.iter().map(|m| m.from.clone()).chain(plan.chain.iter().cloned()).collect();
    rec.files = moved;
    rec.summary = format!("Set {}'s own loader aside ({}). Kiln runs its mods again; Undo puts it back.", plan.engine.name(), names.join(", "));
    Ok(())
}

fn run_chain_off(game: &Path, entries: &[String], rec: &mut RepairRecord) -> Result<()> {
    if entries.is_empty() {
        return Err(Error::not_found("No chain-load line points at a missing file now: check again."));
    }
    let before = chain_text(game)?.ok_or_else(|| Error::not_found("kiln/chain.ini is gone: check again."))?;
    let after = switch_off_lines(&before, entries);
    if after == before {
        return Err(Error::not_found("The lines are switched off already: check again."));
    }
    write_chain(game, &after)?;
    rec.chain_before = Some(before);
    rec.chain_after = Some(after);
    rec.summary = format!("Switched off {} in kiln/chain.ini (the file is gone). Undo switches it on again.", entries.join(", "));
    Ok(())
}

/// Puts back what repair `record_id` changed: each moved file (only where its name is free again and the backup still
/// has its bytes) and chain.ini (only while it is still what the repair wrote). Refuses otherwise, changing nothing.
pub fn undo(install: &GameInstall, record_id: &str, by: By) -> Result<RepairRecord> {
    let game = install.path.as_path();
    if let Some(p) = crate::proc::find_game(install)? {
        return Err(Error::new(ErrorCode::GameRunning, format!("{} is running (pid {}): close the game first.", install.exe, p.pid)));
    }
    let _lock = crate::state::lock_game(game, std::time::Duration::from_secs(3), &|| false)?;
    let mut history = read_history(game);
    let rec = history.records.iter_mut().find(|r| r.id == record_id).ok_or_else(|| Error::not_found(format!("No Kiln Doctor repair {record_id}.")))?;
    if !rec.can_undo() {
        return Err(refused(match rec.state {
            RecordState::Undone => "This repair was undone already.",
            _ => "This repair has nothing to undo.",
        }));
    }
    // check everything first: an Undo that can only half run does not start
    for m in &rec.files {
        let from = rel_join(game, &m.from);
        if std::fs::symlink_metadata(&from).is_ok() {
            return Err(Error::new(ErrorCode::Conflict, format!("{} is in the game folder again: Kiln Doctor leaves both as they are.", m.from)));
        }
        let (sha, size) = crate::hash::sha256_file(&rel_join(game, &m.backup))
            .map_err(|_| Error::not_found(format!("The backup of {} is gone ({}).", m.from, m.backup)))?;
        if sha != m.sha256 || size != m.size {
            return Err(Error::new(ErrorCode::Conflict, format!("The backup of {} changed since the repair: Kiln Doctor leaves it as it is.", m.from)));
        }
    }
    if let (Some(_), Some(after)) = (&rec.chain_before, &rec.chain_after) {
        let now = chain_text(game)?.unwrap_or_default();
        if &now != after {
            return Err(Error::new(ErrorCode::Conflict, "kiln/chain.ini changed since the repair (a profile change or another tool): Kiln Doctor leaves it as it is."));
        }
    }
    let mut back: Vec<&MovedFile> = Vec::new();
    for m in &rec.files {
        if let Err(e) = std::fs::rename(rel_join(game, &m.backup), rel_join(game, &m.from)) {
            for b in back.iter().rev() {
                let _ = std::fs::rename(rel_join(game, &b.from), rel_join(game, &b.backup));
            }
            return Err(crate::util::io_at(&rel_join(game, &m.from), "putting back")(e));
        }
        back.push(m);
    }
    if let Some(before) = &rec.chain_before
        && let Err(e) = write_chain(game, before)
    {
        for b in back.iter().rev() {
            let _ = std::fs::rename(rel_join(game, &b.from), rel_join(game, &b.backup));
        }
        return Err(e);
    }
    rec.state = RecordState::Undone;
    rec.undone_at = Some(crate::util::now_rfc3339());
    rec.summary = format!("{} (undone{}).", rec.summary.trim_end_matches('.'), if by == By::Mcp { " by an AI assistant with the player's yes" } else { "" });
    let out = rec.clone();
    // the emptied backup folder goes; a folder that still holds something stays
    let folder = rel_join(game, &format!("{BACKUPS}/{}", out.id));
    let _ = std::fs::remove_dir(folder.join("files"));
    let _ = std::fs::remove_dir(&folder);
    write_history(game, &history)?;
    Ok(out)
}

// ---------------------------------------------------------------- history

fn read_history(game: &Path) -> History {
    crate::util::read_json::<History>(&game.join(HISTORY)).ok().flatten().unwrap_or(History { format: 1, records: Vec::new() })
}

fn write_history(game: &Path, h: &History) -> Result<()> {
    let p = game.join(HISTORY);
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    crate::util::write_json_atomic(&p, &History { format: 1, records: h.records.clone() })
}

fn push_history(game: &Path, rec: RepairRecord) -> Result<()> {
    let mut h = read_history(game);
    h.records.retain(|r| r.id != rec.id);
    h.records.insert(0, rec);
    h.records.truncate(HISTORY_MAX);
    write_history(game, &h)
}

/// The repairs that ran in this game, newest first.
pub fn history(game: &Path) -> Vec<RepairRecord> {
    read_history(game).records
}

/// For the support report: one line per repair that ran ("2026-12-12T23:15:00Z launcher steam-verify (waiting): ...").
pub fn history_lines(game: &Path) -> Vec<String> {
    history(game)
        .iter()
        .map(|r| {
            let state = serde_json::to_value(r.state).ok().and_then(|v| v.as_str().map(str::to_string)).unwrap_or_default();
            let undone = r.undone_at.as_deref().map(|u| format!(", undone {u}")).unwrap_or_default();
            let err = r.error.as_deref().map(|e| format!(" Error: {e}")).unwrap_or_default();
            format!("{} {} {} for {} ({state}{undone}): {}{err}", r.at, r.by, r.action, r.finding, r.summary)
        })
        .collect()
}

/// The finding the support report lists for the launcher's Doctor (`doctor-offers`): what Kiln Doctor would fix now.
pub fn report_finding(scan: &Scan) -> Option<crate::report::Finding> {
    let fixable: Vec<String> = scan
        .findings
        .iter()
        .filter(|f| f.fix.as_ref().is_some_and(|x| x.kind != FixKind::Advice))
        .map(|f| format!("{} ({})", f.title.trim_end_matches('.'), f.id))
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
