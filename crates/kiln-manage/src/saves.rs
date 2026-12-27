//! Save slots of a client (Steam userdata/<id>/1203620/remote/*.ksd; under Proton inside the prefix's Steam
//! folder), automatic backups (before a launch whose mod-set fingerprint changed or that runs without Kiln's mods, before
//! a modpack is applied; keep 10 per game) in `<data>/profiles/<pid>/save-backups/` or `<data>/backups/saves/<gameId>/`
//! without a profile, and restore (refused while the game runs). (0.2.0-dev.32.14) Kiln's core makes one more kind in
//! the game folder itself, `<game>/kiln/backups/new-build/` ([`new_build_dir`]): before the first start of a game build
//! it has no verified record of, whoever started it (native/core/src/save_backup.h); listed and restored with these. Every backup also copies Kiln's records of the
//! worlds ([`kiln_world_dirs`]), so a restore brings a world's Kiln content back with it. `editor` carries the Save
//! Editor's commands, Linux-aware.
//!
//! Where a client's saves are (checked on the Steam build of 2026-11): every Steam root's
//! `userdata/<steamid>/1203620/remote/` (`character<N>.ksd`, `world<N>.ksd`, `global.ksd`, `user_settings.json`; the
//! game's own rolling copies in `remote/backup/` are not backed up), plus the local settings in
//! `Saved Games/keen games/Enshrouded/` (`<pfx>/drive_c/users/steamuser/...` under Proton, `%USERPROFILE%` on
//! Windows). A backup is `<backup dir>/<id>/` with one sub folder per source (`steam-<steamid>/`, `local/`) and
//! `backup.json`; restore puts every file back byte-identically.
//!
//! A game folder can also hold saves of the game's old format in a `migrated` folder ([`OLD_COPIES_FOLDER`]), Steam's
//! `remote/` too: every backup and restore holds them, a profile switch leaves them there, and nothing lists them as a
//! save slot. A transfer carries those of the local folder; those of `remote/` stay on their PC.

use crate::game::{GameInstall, GameKind};
use crate::hash;
use crate::paths::DataDirs;
use crate::steam::{self, SteamRoot};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

pub mod archive;
pub mod editor_look;
pub mod editor_storage;
pub mod profile_saves;
pub mod transfer;
pub mod voxel_envelope;

pub const KEEP: usize = 10;
pub const BACKUP_JSON: &str = "backup.json";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum SlotKind {
    World,
    Character,
    Other,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveSlot {
    pub kind: SlotKind,
    pub file: String,
    pub path: String,
    pub modified: String,
    pub size: u64,
    pub steam_id: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum BackupReason {
    Launch,
    Modpack,
    Manual,
    Restore,
    ProfileSwap,
}

/// (0.2.0-dev.32.8) Why the start a launch backup was made before runs, or may run, without Kiln's mods. A world loaded
/// then loses the blocks and items Kiln mods added to it: the game has no template for them, drops them at the load and
/// makes that final at its next save. A launcher start like that always backs up first ([`crate::launch::without_mods`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum WithoutMods {
    /// Play once vanilla: no Kiln.
    Vanilla,
    /// Play once without mods: Kiln without any mod.
    NoMods,
    /// A game build Kiln has not verified, with the policy `verified-only`: Kiln stays idle.
    Unverified,
    /// A game build Kiln has not verified, the policy `ask` and no Continue from the launcher for it: the game asks, and
    /// its No starts without mods.
    Ask,
    /// (0.2.0-dev.32.9, dedicated servers) Kiln is installed but cannot start: the server's symbol definitions
    /// (`kiln/sigdb/server.json`) are missing, so Kiln stays idle.
    SafeIdle,
}

impl WithoutMods {
    /// The start loads no Kiln mod for sure (all but [`WithoutMods::Ask`], where the player's Continue in the game loads
    /// them): its launch backup records no mod-set fingerprint ([`SaveBackup::fingerprint`]).
    pub fn loads_no_mods(self) -> bool {
        !matches!(self, WithoutMods::Ask)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveBackup {
    pub id: String,
    pub created: String,
    pub reason: BackupReason,
    pub profile_id: Option<String>,
    /// Reason launch: the kms1 fingerprint of the Kiln mod set the start it was made before loads (crate::hash), not a
    /// hash of the backed-up files (each file's sha256 is in `backup.json`'s entries, which restore checks). None: no
    /// mod set (other reasons; since 0.2.0-dev.32.36 a start that loads no Kiln mod, [`WithoutMods::loads_no_mods`]).
    pub fingerprint: Option<String>,
    pub note: Option<String>,
    pub files: u32,
    pub bytes: u64,
    /// (0.2.0-dev.32.8) Reason launch: the start it was made before runs without Kiln's mods (or may: [`WithoutMods::Ask`]).
    /// Left out when not (and in every backup.json of an older launcher).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub without_mods: Option<WithoutMods>,
    /// (0.2.0-dev.32.14) Made by Kiln's core before the first start of a game build it has no verified record of
    /// (native/core/src/save_backup.h), in the game folder ([`new_build_dir`]): that exe's SHA-256. Left out otherwise.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub new_build: Option<String>,
    /// (0.2.0-dev.33.23) Made by Kiln's core because a world was about to lose things from mods it was saved with
    /// (native/core/src/save_backup.h), in the same folder as [`SaveBackup::new_build`]'s. Left out otherwise.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub missing_content: Option<MissingContent>,
}

/// What a core copy for missing mod content says about it ([`SaveBackup::missing_content`]).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MissingContent {
    /// `mod:name` of what the start did not have. Empty: not known (a start without mods, or a world last saved by a Kiln
    /// that did not note it).
    #[serde(default)]
    pub missing: Vec<String>,
}

impl SaveBackup {
    /// (0.2.0-dev.32.36) A launch backup an earlier launcher made before a start that loads no Kiln mod recorded the
    /// empty mod set's kms1 (`kms1:` + sha256 of nothing) as its fingerprint: read as none, as such a backup is written
    /// now. Only what is listed changes; the files, their sha256 and the restore are untouched.
    pub fn forget_empty_mod_set(&mut self) {
        if self.without_mods.is_some_and(WithoutMods::loads_no_mods) && self.fingerprint.as_deref() == Some(hash::fingerprint([]).as_str()) {
            self.fingerprint = None;
        }
    }
}

/// One folder holding saves: `label` names its sub folder in a backup (`steam-<steamid>`, `local`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveDir {
    pub label: String,
    pub path: PathBuf,
    pub steam_id: Option<String>,
    /// Walk sub folders (the local settings folder) or only the top level (Steam's remote/, whose backup/ is the
    /// game's own).
    pub recursive: bool,
}

/// One file of a backup (`backup.json` `entries[]`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupEntry {
    /// The SaveDir label it came from.
    pub dir: String,
    /// '/' separated, relative to the SaveDir (and to `<backup>/<dir>/`).
    pub rel: String,
    /// The host path it was copied from (informational; never authorizes a restore target).
    pub source: String,
    pub size: u64,
    pub sha256: String,
}

/// `<backup>/backup.json`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupManifest {
    pub format: u32,
    pub game_id: String,
    #[serde(flatten)]
    pub backup: SaveBackup,
    pub entries: Vec<BackupEntry>,
    /// (1.0.0) Per-world Kiln files (`kiln-transient`: `kiln/data/kiln.build/transient/<world>.bin/.log`,
    /// `kiln-spawn`: `kiln/data/spawn/<world>.json`). Present even when empty (`Some([])`) on backups made since 1.0.0;
    /// absent (`None`) on older backups, which leave existing files as they are. Kept outside `entries` so 33.x
    /// restores the backup without refusing unknown folder labels.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files: Option<Vec<BackupEntry>>,
}

/// Result of restoring a save backup ([`restore_to_outcome`], [`restore_server_outcome`],
/// [`restore_server_new_build_outcome`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RestoreOutcome {
    /// The pre-restore backup of what the restore replaced.
    pub before: SaveBackup,
    /// True when the restored backup contained a world without a `worldFiles` list (made by an earlier Kiln), so
    /// existing `kiln.build/transient` and `spawn` files were left as they are.
    pub world_files_omitted: bool,
    /// Host paths of live world files moved aside as `<name>.before-restore-<stamp>` during this restore.
    pub world_files_aside: Vec<String>,
}

/// Formats moved-aside world file paths for user-facing messages (e.g. `"*.before-restore-* in <dir>"`).
pub fn format_aside_summary(paths: &[String]) -> Option<String> {
    if paths.is_empty() {
        return None;
    }
    if paths.len() == 1 {
        return Some(paths[0].clone());
    }
    let mut dirs: Vec<String> = Vec::new();
    for p in paths {
        if let Some(parent) = Path::new(p).parent() {
            let s = parent.display().to_string();
            if !dirs.contains(&s) {
                dirs.push(s);
            }
        }
    }
    if dirs.is_empty() {
        Some(paths.join(", "))
    } else {
        Some(format!("*.before-restore-* in {}", dirs.join(", ")))
    }
}

/// Plain-English line for launcher results / logs when restoring a backup that had no `worldFiles` list.
pub const WORLD_FILES_OMITTED_NOTE: &str =
    "This older backup did not include temporary blocks or spawned-entity lists, so the current ones were left as they are.";

/// (0.2.0-dev.33.33) The folder the game moves the files of its old save format into once it has converted them (its
/// log's `[savedata2-migration]`), beside the new files. The game names it only to move files there, and its search for
/// saves skips folders, in Steam's list every name with a `/` (read in the client's exe, 2026-12-24, docs/re/saves.md):
/// what is in it is never loaded again.
pub const OLD_COPIES_FOLDER: &str = "migrated";

/// Whether a '/' separated folder path goes through an [`OLD_COPIES_FOLDER`]. Case does not matter: the game is a
/// Windows program, natively and under Proton.
pub(super) fn is_old_copy_dir(dir: &str) -> bool {
    dir.split('/').any(|p| p.eq_ignore_ascii_case(OLD_COPIES_FOLDER))
}

/// What of the file at `rel` lies below its [`OLD_COPIES_FOLDER`], None for any other file.
pub(super) fn old_copy_name(rel: &str) -> Option<&str> {
    let (dir, rest) = rel.split_once('/')?;
    if is_old_copy_dir(dir) { Some(rest) } else { old_copy_name(rest) }
}

/// Whether the file at `rel` ('/' separated, relative to `d`) is such an old copy. Only in the game's own save folders:
/// Kiln's records of the worlds have none.
pub(super) fn is_old_copy(d: &SaveDir, rel: &str) -> bool {
    is_old_copy_entry(&d.label, rel)
}

/// [`is_old_copy`] for a file of a backup, a set or an archive, which names its folder by label. An old copy is no world
/// the game loads, so it claims none of the world's files (`kiln-transient`, `kiln-spawn`).
pub(super) fn is_old_copy_entry(label: &str, rel: &str) -> bool {
    kiln_restore_folder(label).is_none() && rel.rsplit_once('/').is_some_and(|(dir, _)| is_old_copy_dir(dir))
}

// ---- time (UTC) ----

fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719_468;
    let era = (if z >= 0 { z } else { z - 146_096 }) / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = (if mp < 10 { mp + 3 } else { mp - 9 }) as u32;
    (yoe + era * 400 + i64::from(m <= 2), m, d)
}

fn utc(t: SystemTime) -> (i64, u32, u32, u32, u32, u32) {
    let secs = match t.duration_since(UNIX_EPOCH) {
        Ok(d) => d.as_secs() as i64,
        Err(e) => -(e.duration().as_secs() as i64),
    };
    let (days, rem) = (secs.div_euclid(86_400), secs.rem_euclid(86_400));
    let (y, mo, d) = civil_from_days(days);
    (y, mo, d, (rem / 3600) as u32, (rem / 60 % 60) as u32, (rem % 60) as u32)
}

/// `2026-11-04T12:00:00Z`
pub(crate) fn rfc3339(t: SystemTime) -> String {
    let (y, mo, d, h, mi, s) = utc(t);
    format!("{y:04}-{mo:02}-{d:02}T{h:02}:{mi:02}:{s:02}Z")
}

/// `20261104T120000Z` (backup folder names).
pub(crate) fn stamp(t: SystemTime) -> String {
    let (y, mo, d, h, mi, s) = utc(t);
    format!("{y:04}{mo:02}{d:02}T{h:02}{mi:02}{s:02}Z")
}

// ---- where saves are ----

/// The slot kind a file name suggests: `character*` -> Character, `world*` / an 8-hex-digit world id -> World.
pub fn slot_kind(file: &str) -> SlotKind {
    let lower = file.to_ascii_lowercase();
    let stem = lower.split('.').next().unwrap_or("");
    if stem.starts_with("character") {
        SlotKind::Character
    } else if stem.starts_with("world") || (stem.len() == 8 && stem.bytes().all(|b| b.is_ascii_hexdigit())) {
        SlotKind::World
    } else {
        SlotKind::Other
    }
}

#[cfg(all(test, windows))]
thread_local! {
    /// Tests on Windows: a temp folder standing in for the user's real Saved Games folder ([`windows_saved_games`]).
    pub(crate) static TEST_SAVED_GAMES: std::cell::RefCell<Option<PathBuf>> = const { std::cell::RefCell::new(None) };
}

/// The Windows user's Saved Games folder (its known-folder location, which may have been moved off `%USERPROFILE%`).
fn windows_saved_games() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        #[cfg(test)]
        if let Some(p) = TEST_SAVED_GAMES.with(|p| p.borrow().clone()) {
            return Some(p);
        }
        crate::steam::win::saved_games()
    }
    #[cfg(not(windows))]
    {
        std::env::var_os("USERPROFILE").map(|h| Path::new(&h).join("Saved Games"))
    }
}

pub(super) fn local_settings_dirs(install: &GameInstall) -> Vec<PathBuf> {
    let mut v = Vec::new();
    if cfg!(windows) || install.platform == crate::game::Platform::Windows {
        if let Some(base) = windows_saved_games() {
            v.push(base.join("keen games").join("Enshrouded"));
            v.push(base.join("Enshrouded"));
        }
    } else if let Some(pfx) = &install.prefix {
        let base = pfx.join("drive_c/users/steamuser/Saved Games");
        v.push(base.join("keen games/Enshrouded"));
        v.push(base.join("Enshrouded"));
    }
    v
}

/// The folders holding this client's saves, given the Steam roots (servers keep theirs in the server folder: none).
pub fn save_dirs_in(install: &GameInstall, roots: &[SteamRoot]) -> Vec<SaveDir> {
    discover_save_dirs(install, roots, false).0
}

/// The voxel guard must distinguish an unused save location from one that
/// could not be checked. Check each component below the Steam or profile root
/// before listing children, including moved Windows Saved Games folders.
fn discover_save_dirs(install: &GameInstall, roots: &[SteamRoot], guarded: bool) -> (Vec<SaveDir>, bool) {
    fn available(path: &Path, levels: usize, incomplete: &mut bool) -> bool {
        if levels > 1 && let Some(parent) = path.parent() && !available(parent, levels - 1, incomplete) {
            return false;
        }
        match std::fs::symlink_metadata(path) {
            Ok(md) if md.is_dir() => true,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
            _ => { *incomplete = true; false }
        }
    }
    let mut out: Vec<SaveDir> = Vec::new();
    if install.kind != GameKind::Client {
        return (out, false);
    }
    let mut incomplete = false;
    let mut remaining = voxel_envelope::MAX_VISITED_ENTRIES;
    let mut seen: std::collections::HashMap<String, PathBuf> = std::collections::HashMap::new();
    let preferred: Vec<SteamRoot> = match install.library.as_deref().and_then(|l| steam::root_of_library(roots, l)) {
        Some(r) => vec![r],
        None => roots.to_vec(),
    };
    for r in &preferred {
        let userdata = r.path.join("userdata");
        if guarded {
            // Steam itself may be reached through a symlink, so follow links on r.path
            // while still failing closed on missing/unmounted roots, broken symlinks, or files.
            if !std::fs::metadata(&r.path).is_ok_and(|md| md.is_dir()) {
                incomplete = true;
                continue;
            }
            if !available(&userdata, 1, &mut incomplete) {
                continue;
            }
        }
        let Ok(entries) = std::fs::read_dir(userdata) else { incomplete |= guarded; continue };
        let mut users = Vec::new();
        for entry in entries {
            if guarded {
                if remaining == 0 { incomplete = true; break; }
                remaining -= 1;
            }
            match entry {
                Ok(e) => users.push(e.path()),
                Err(_) => incomplete |= guarded,
            }
        }
        users.sort();
        for u in users {
            let Some(id) = u.file_name().and_then(|n| n.to_str()).filter(|n| n.bytes().all(|b| b.is_ascii_digit())) else {
                continue;
            };
            let remote = u.join(install.app_id.to_string()).join("remote");
            let present = if guarded { available(&remote, 3, &mut incomplete) } else { remote.is_dir() };
            if present {
                let canon_remote = steam::canon(&remote);
                match seen.get(id) {
                    None => {
                        seen.insert(id.to_string(), canon_remote);
                        out.push(SaveDir { label: format!("steam-{id}"), path: remote, steam_id: Some(id.to_string()), recursive: false });
                    }
                    Some(prev) if steam::same_path(prev, &canon_remote) => {}
                    Some(_) => {
                        incomplete |= guarded;
                    }
                }
            }
        }
    }
    for (i, d) in local_settings_dirs(install).into_iter().enumerate() {
        let present = if guarded { available(&d, if i == 0 { 3 } else { 2 }, &mut incomplete) } else { d.is_dir() };
        if present {
            out.push(SaveDir { label: if i == 0 { "local".into() } else { format!("local{}", i + 1) }, path: d, steam_id: None, recursive: true });
        }
    }
    let characters = install.path.join("kiln").join("data").join("characters");
    if !guarded && characters.is_dir() {
        out.push(SaveDir { label: "kiln-characters".into(), path: characters, steam_id: None, recursive: true });
    }
    (out, incomplete)
}

#[cfg(test)]
thread_local! {
    /// Unit tests: overrides [`save_dirs`] on this thread so profile activation tests never touch real host saves.
    static TEST_SAVE_DIRS: std::cell::RefCell<Option<Vec<SaveDir>>> = const { std::cell::RefCell::new(None) };
}

#[cfg(test)]
pub(crate) fn set_test_save_dirs(dirs: Option<Vec<SaveDir>>) {
    TEST_SAVE_DIRS.with(|d| *d.borrow_mut() = dirs);
}

pub fn save_dirs(install: &GameInstall) -> Result<Vec<SaveDir>> {
    #[cfg(test)]
    if let Some(d) = TEST_SAVE_DIRS.with(|d| d.borrow().clone()) {
        return Ok(d);
    }
    Ok(save_dirs_in(install, &steam::roots().unwrap_or_default()))
}

fn guard_dirs(install: &GameInstall) -> Result<(Vec<SaveDir>, bool)> {
    #[cfg(test)]
    if let Some(d) = TEST_SAVE_DIRS.with(|d| d.borrow().clone()) {
        return Ok((d, false));
    }
    Ok(discover_save_dirs(install, &steam::roots()?, true))
}

/// (0.2.0-dev.32.8) Kiln's own records of the client's worlds, outside the save files, that a world's Kiln content
/// depends on: Kiln.Saves' sidecars (`kiln/data/worlds/<world id>/`: every mod's world, player and entity data, by
/// generation; it keeps the newest 30, so a world file restored after more saves than that would load without them),
/// the building materials each world ran with (`kiln/data/worldtables/worlds/`), the chunks Kiln's terrain writes keep
/// (`kiln/data/kiln.build/regions/`) and the terrain mods' witnesses (`kiln/data/kiln.terrain/`). Backed up with the
/// saves and restored with them, never listed as save slots. A folder that is not there is left out; servers: none
/// (their backups are the server's own).
pub fn kiln_world_dirs(install: &GameInstall) -> Vec<SaveDir> {
    if install.kind != GameKind::Client {
        return Vec::new();
    }
    let data = install.path.join(crate::paths::game::DATA);
    [("kiln-worlds", data.join("worlds"), true), ("kiln-worldtables", data.join("worldtables").join("worlds"), false),
     ("kiln-build-regions", data.join("kiln.build").join("regions"), false), ("kiln-terrain", data.join("kiln.terrain"), true)]
        .into_iter()
        .filter(|(_, path, _)| path.is_dir())
        .map(|(label, path, recursive)| SaveDir { label: label.into(), path, steam_id: None, recursive })
        .collect()
}

/// Under `kiln-characters`: the item values that travel with a character (`Persist.Carried`,
/// `kiln/data/characters/items/<character>.json` and its `.prev`, written since 1.0.0). A backup, a transfer or a stashed
/// save set made before 1.0.0 holds none, and that says nothing about the ones that are there now.
pub(super) const CHARACTER_ITEMS: &str = "items/";

/// `saves` with Kiln's character sidecars (`kiln-characters`, as [`save_dirs_in`] has them) and [`kiln_world_dirs`] added,
/// each label once: what a backup copies and a restore puts back.
pub fn with_kiln_world_dirs(install: &GameInstall, saves: &[SaveDir]) -> Vec<SaveDir> {
    let mut out = saves.to_vec();
    let characters = install.path.join("kiln").join("data").join("characters");
    let mut kiln = Vec::new();
    if install.kind == GameKind::Client && characters.is_dir() {
        kiln.push(SaveDir { label: "kiln-characters".into(), path: characters, steam_id: None, recursive: true });
    }
    kiln.extend(kiln_world_dirs(install));
    for d in kiln {
        if !out.iter().any(|o| o.label == d.label) {
            out.push(d);
        }
    }
    out
}

/// What a backup of this client copies, given the Steam roots: its save folders ([`save_dirs_in`]) and Kiln's world
/// records ([`kiln_world_dirs`]).
pub fn backup_dirs_in(install: &GameInstall, roots: &[SteamRoot]) -> Vec<SaveDir> {
    with_kiln_world_dirs(install, &save_dirs_in(install, roots))
}

pub fn backup_dirs(install: &GameInstall) -> Result<Vec<SaveDir>> {
    Ok(backup_dirs_in(install, &steam::roots().unwrap_or_default()))
}

/// (relative path, absolute path) of every file in a SaveDir.
pub(super) fn files_of(d: &SaveDir) -> Result<Vec<(String, PathBuf)>> {
    files_of_checked(d, false)
}

fn files_of_checked(d: &SaveDir, guarded: bool) -> Result<Vec<(String, PathBuf)>> {
    let mut out = Vec::new();
    walk(&d.path, "", d.recursive, guarded, &mut out)?;
    // Of Steam's remote/ only the top folder is read (`backup/` holds the game's rolling copies) and (0.2.0-dev.33.33)
    // its old copies: the game has Steam forget them, so no cloud and no other PC has them.
    if d.steam_id.is_some() && !d.recursive {
        for e in std::fs::read_dir(&d.path).into_iter().flatten().flatten() {
            let name = e.file_name().to_string_lossy().into_owned();
            if is_old_copy_dir(&name) && e.file_type().is_ok_and(|t| t.is_dir()) {
                walk(&e.path(), &name, true, guarded, &mut out)?;
            }
        }
    }
    out.sort();
    Ok(out)
}

fn walk(dir: &Path, prefix: &str, recursive: bool, guarded: bool, out: &mut Vec<(String, PathBuf)>) -> Result<()> {
    let rd = match std::fs::read_dir(dir) {
        Ok(rd) => rd,
        Err(e) if !guarded && e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e.into()),
    };
    for e in rd {
        let e = e?;
        let name = e.file_name().to_string_lossy().into_owned();
        let rel = if prefix.is_empty() { name.clone() } else { format!("{prefix}/{name}") };
        let path = e.path();
        let md = std::fs::symlink_metadata(&path)?;
        if guarded && (crate::util::is_link_path(&path, &md) || e.file_name().to_str().is_none()
            || (voxel_envelope::is_world_ksd(&name) && !md.is_file()))
        {
            return Err(Error::new(ErrorCode::Refused, "A save entry could not be copied safely. Check your worlds and try again."));
        }
        // A link is neither. A file a storage driver Kiln does not know keeps elsewhere is a file here: it is read as the
        // game reads it, never left out of a backup without a word.
        let ft = md.file_type();
        if ft.is_file() {
            if !name.ends_with(".kiln-tmp") && !name.ends_with(".kiln-editor-lock") {
                out.push((rel, path));
            }
        } else if ft.is_dir() && recursive {
            walk(&path, &rel, true, guarded, out)?;
        }
    }
    Ok(())
}

/// The save files the game reads or writes, never an old copy ([`is_old_copy`]; [`archive::old_copies_in`] counts those).
pub fn list_in(dirs: &[SaveDir]) -> Result<Vec<SaveSlot>> {
    let mut out = Vec::new();
    for d in dirs {
        for (rel, p) in files_of(d)? {
            // the values of a character's items are part of its record, not a slot of their own
            if d.label == "kiln-characters" && rel.contains('/') {
                continue;
            }
            if is_old_copy(d, &rel) {
                continue;
            }
            let md = std::fs::metadata(&p)?;
            let file = rel.rsplit('/').next().unwrap_or(&rel).to_string();
            out.push(SaveSlot {
                kind: slot_kind(&file),
                file,
                path: p.display().to_string(),
                modified: rfc3339(md.modified().unwrap_or(UNIX_EPOCH)),
                size: md.len(),
                steam_id: d.steam_id.clone(),
            });
        }
    }
    Ok(out)
}

pub fn list(install: &GameInstall) -> Result<Vec<SaveSlot>> {
    list_in(&save_dirs(install)?)
}

// ---- backups ----

/// The profile of this data folder active in the game: another data folder's profile of the same id is not
/// (`profile::game_profile_owner`), so its save backups are not filed under this folder's profile.
pub(super) fn active_profile(dirs: &DataDirs, install: &GameInstall) -> Option<String> {
    match crate::profile::game_profile_owner(dirs, install) {
        Ok(crate::profile::GameProfileOwner::Here { id }) => Some(id),
        _ => None,
    }
}

/// Where a new backup of this install goes: the active profile's `save-backups/`, else `backups/saves/<gameId>/`.
pub fn backup_root(dirs: &DataDirs, install: &GameInstall, profile: Option<&str>) -> PathBuf {
    match profile {
        Some(pid) => dirs.profile(pid).join("save-backups"),
        None => dirs.backups().join("saves").join(&install.id),
    }
}

/// Where a set of backups lives: the folder a new one goes to, every folder they are listed (and pruned) from, the game
/// id their manifests carry, and for a client its game folder, under which Kiln's record labels are put back
/// ([`kiln_restore_folder`]). A client's set is in the data folder ([`client_store`]); since 0.2.0-dev.32.9 a dedicated
/// server's backups before a start without Kiln's mods are a set of their own beside its other backups
/// ([`server_store_dir`]), every label one of the SaveDirs given.
pub(super) struct Store<'a> {
    write: PathBuf,
    roots: Vec<PathBuf>,
    /// (0.2.0-dev.32.14) Sets in the game folder that Kiln's core writes ([`new_build_dir`]): listed and restored whatever
    /// game id their manifests carry (the folder says whose they are), never pruned from here (the core keeps its own
    /// newest ones, kiln.json new_build_backup.keep).
    game_roots: Vec<PathBuf>,
    game_id: &'a str,
    profile: Option<String>,
    kiln_root: Option<&'a Path>,
    /// When set, `kiln-transient` and `kiln-spawn` files are collected from `<root>/<label>/` (a stashed save set)
    /// rather than from the live game folder.
    world_files_root: Option<&'a Path>,
    /// When true, the backup source had no `worldFiles` tracking (a pre-1.0 stashed save set), so the backup writes
    /// `worldFiles: None` and restoring it leaves live transient/spawn files untouched.
    omit_world_files: bool,
    /// The pinned recovery copy is the oldest pre-mods-off backup made at or after this time (RFC 3339); None: the oldest
    /// of all (a client). See [`prune_in`].
    /// Only used for legacy sets. Once a recovery id is recorded, the clock no longer decides which copy stays.
    pin_since: Option<String>,
}

/// A client's set: the active profile's `save-backups/` (with `profile`) or `backups/saves/<gameId>/`, listed from both.
pub(super) fn client_store<'a>(dirs: &DataDirs, install: &'a GameInstall, profile: Option<String>) -> Store<'a> {
    let mut roots = vec![dirs.backups().join("saves").join(&install.id)];
    for e in std::fs::read_dir(dirs.profiles()).into_iter().flatten().flatten() {
        roots.push(e.path().join("save-backups"));
    }
    Store {
        write: backup_root(dirs, install, profile.as_deref()),
        roots,
        game_roots: if install.kind == GameKind::Client { vec![new_build_dir(&install.path)] } else { Vec::new() },
        game_id: &install.id,
        profile,
        kiln_root: (install.kind == GameKind::Client).then_some(install.path.as_path()),
        world_files_root: None,
        omit_world_files: false,
        pin_since: None,
    }
}

/// Every backup folder of this install: `(folder, manifest)`, newest first.
fn all_backups(dirs: &DataDirs, install: &GameInstall) -> Vec<(PathBuf, BackupManifest)> {
    backups_in(&client_store(dirs, install, None))
}

/// Every backup folder of a set: `(folder, manifest)`, newest first.
fn backups_in(store: &Store<'_>) -> Vec<(PathBuf, BackupManifest)> {
    let mut out = Vec::new();
    let game = store.game_roots.iter().map(|r| (r, true));
    for (r, any_game) in store.roots.iter().map(|r| (r, false)).chain(game) {
        for e in std::fs::read_dir(r).into_iter().flatten().flatten() {
            // never list a crash's `.<id>.partial` or any hidden folder as a finished backup
            if e.file_name().to_string_lossy().starts_with('.') { continue; }
            // the core's folder: a real folder only (no link), and only under its backup's own id below
            if any_game && !e.file_type().is_ok_and(|t| t.is_dir()) { continue; }
            let Ok(text) = std::fs::read_to_string(e.path().join(BACKUP_JSON)) else { continue };
            let Ok(mut m) = serde_json::from_str::<BackupManifest>(&text) else { continue };
            m.backup.forget_empty_mod_set();
            if any_game && e.file_name().to_str() != Some(m.backup.id.as_str()) { continue; }
            if any_game || m.game_id == store.game_id {
                out.push((e.path(), m));
            }
        }
    }
    out.sort_by_key(|b| std::cmp::Reverse(order_key(&b.1.backup)));
    out
}

/// Newest first: creation time, then the clash suffix (`<stamp>`, `<stamp>-2`, `<stamp>-3`, ...).
fn order_key(b: &SaveBackup) -> (String, String, u32) {
    let (base, n) = match b.id.rsplit_once('-') {
        Some((base, n)) if n.bytes().all(|c| c.is_ascii_digit()) => (base.to_string(), n.parse().unwrap_or(1)),
        _ => (b.id.clone(), 1),
    };
    (b.created.clone(), base, n)
}

pub fn backups(dirs: &DataDirs, install: &GameInstall) -> Result<Vec<SaveBackup>> {
    Ok(all_backups(dirs, install).into_iter().map(|(_, m)| m.backup).collect())
}

pub(super) fn copy_verified(src: &Path, dst: &Path) -> Result<(u64, String)> {
    if let Some(p) = dst.parent() {
        std::fs::create_dir_all(p)?;
    }
    let tmp = dst.with_file_name(format!(".{}.kiln-tmp", dst.file_name().unwrap_or_default().to_string_lossy()));
    std::fs::copy(src, &tmp)?;
    let _ = crate::util::make_writable(&tmp);
    let (want, size) = hash::sha256_file(src)?;
    let (got, _) = hash::sha256_file(&tmp)?;
    if want != got {
        let _ = std::fs::remove_file(&tmp);
        return Err(Error::new(ErrorCode::HashMismatch, format!("{} changed while it was copied", src.display())));
    }
    crate::util::rename_replace_new(&tmp, dst).inspect_err(|_| {
        let _ = std::fs::remove_file(&tmp);
    })?;
    Ok((size, want))
}

/// Removes leftover `.<id>.partial` staging folders under a locked backup or archive root (e.g. after a power cut).
pub(super) fn remove_stale_partials(root: &Path) {
    let Ok(rd) = std::fs::read_dir(root) else { return };
    for e in rd.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.len() > ".partial".len() + 1 && name.starts_with('.') && name.ends_with(".partial") {
            let p = e.path();
            if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_dir()) {
                let _ = crate::util::make_tree_writable(&p);
                let _ = std::fs::remove_dir_all(&p);
            }
        }
    }
}

fn write_json<T: Serialize>(path: &Path, v: &T) -> Result<()> {
    let mut bytes = serde_json::to_vec_pretty(v)?;
    bytes.push(b'\n');
    crate::durable::replace(path, &bytes)
}

/// Keep at most KEEP automatic backups, including protected copies. The oldest pre-mods-off snapshot may be the
/// only one made before the game saved the damage: pin it until the player explicitly deletes it. Newer modless
/// launches must not age that recovery copy out. Manual backups are never pruned.
fn prune(dirs: &DataDirs, install: &GameInstall, protect: Option<&str>) -> Result<()> {
    prune_in(&client_store(dirs, install, None), protect)
}

/// [`prune`] for a set. Keep the first backup of this run of starts without mods by id. It is the one
/// made before the game saved the damage. An earlier run's first copy ages out like any other then, so a server that
/// went without mods again after a game update keeps the copy from before that update's damage.
pub(super) fn prune_in(store: &Store<'_>, protect: Option<&str>) -> Result<()> {
    match protect {
        Some(id) => prune_in_protect(store, &[id]),
        None => prune_in_protect(store, &[]),
    }
}

fn prune_in_protect(store: &Store<'_>, protect: &[&str]) -> Result<()> {
    let auto: Vec<(PathBuf, BackupManifest)> = backups_in(store).into_iter()
        .filter(|(dir, m)| m.backup.reason != BackupReason::Manual && !store.game_roots.iter().any(|r| dir.parent() == Some(r.as_path())))
        .collect();
    let mut recovery = None;
    if let Some(root) = store.roots.first() && auto.iter().any(|(_, m)| m.backup.without_mods.is_some()) {
        // The client has one recovery copy across all profiles. A server
        // starts a fresh run after it loads with mods. A timestamp alone
        // cannot order either set across a change of clock.
        let path = root.join(SERVER_STARTS);
        // A damaged record starts over like an old set. It must never stop the start whose backup was just made.
        let mut starts = crate::util::read_json::<ServerStarts>(&path).ok().flatten().unwrap_or_default();
        let present = |id: &str| auto.iter().any(|(_, m)| m.backup.id == id && m.backup.without_mods.is_some());
        let current = protect.first().copied().filter(|id| present(id));
        let since = store.pin_since.as_deref().unwrap_or("");
        recovery = match starts.first_without_mods.as_deref() {
            _ if starts.awaiting_first => current.map(String::from),
            Some(id) if present(id) => Some(id.to_owned()),
            // Upgrade an old set with the original rule. Prefer a copy
            // already there over one just made under a reset clock.
            _ => auto.iter().rev().find(|(_, m)| m.backup.without_mods.is_some()
                    && m.backup.created.as_str() >= since && Some(m.backup.id.as_str()) != current)
                .map(|(_, m)| m.backup.id.clone()).or_else(|| current.map(String::from)),
        };
        if recovery.is_some() && recovery != starts.first_without_mods {
            starts.first_without_mods = recovery.clone();
            starts.awaiting_first = false;
            crate::durable::ensure_dir(root)?;
            write_json(&path, &starts)?;
        }
    }
    let protected = |m: &BackupManifest| protect.contains(&m.backup.id.as_str()) || recovery.as_deref() == Some(m.backup.id.as_str());
    let mut kept = auto.iter().filter(|(_, m)| protected(m)).count();
    for (dir, m) in auto {
        if protected(&m) { continue; }
        if kept < KEEP { kept += 1; } else { std::fs::remove_dir_all(&dir)?; }
    }
    Ok(())
}

/// `backup` from explicit save folders, with the profile and mod-set fingerprint recorded (launch backups).
pub fn backup_from(
    dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir], reason: BackupReason, note: Option<&str>,
    fingerprint: Option<&str>,
) -> Result<SaveBackup> {
    let _lock = backup_lock(dirs, install)?;
    let b = backup_unpruned(dirs, install, saves, reason, note, fingerprint, None)?;
    // the copy just made stays whatever its stamp says (a clock set back would make it the oldest)
    prune(dirs, install, Some(&b.id))?;
    Ok(b)
}

/// (0.2.0-dev.32.8) The backup before a launcher start (reason launch), from explicit folders, with the start's mod-set
/// fingerprint and, for a start without Kiln's mods, why ([`WithoutMods`]); prunes to KEEP like every automatic backup.
pub fn backup_before_start(
    dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir], fingerprint: Option<&str>, without_mods: Option<WithoutMods>,
) -> Result<SaveBackup> {
    let _lock = backup_lock(dirs, install)?;
    let b = backup_unpruned(dirs, install, saves, BackupReason::Launch, None, fingerprint, without_mods)?;
    prune(dirs, install, Some(&b.id))?;
    Ok(b)
}

fn backup_unpruned(
    dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir], reason: BackupReason, note: Option<&str>,
    fingerprint: Option<&str>, without_mods: Option<WithoutMods>,
) -> Result<SaveBackup> {
    backup_into(&client_store(dirs, install, active_profile(dirs, install)), saves, reason, note, fingerprint, without_mods)
}

pub(super) fn backup_into(
    store: &Store<'_>, saves: &[SaveDir], reason: BackupReason, note: Option<&str>, fingerprint: Option<&str>,
    without_mods: Option<WithoutMods>,
) -> Result<SaveBackup> {
    backup_into_checked(store, saves, reason, note, fingerprint, without_mods, None)
}

/// The list from the warning is only compared against verified copies. Never use
/// paths supplied by the UI to discover, open or select files to copy.
pub fn backup_for_voxel_guard(
    dirs: &DataDirs, install: &GameInstall, roots: &[SteamRoot], note: Option<&str>, expected: &[String],
) -> Result<SaveBackup> {
    let _lock = backup_lock(dirs, install)?;
    let store = client_store(dirs, install, active_profile(dirs, install));
    let (saves, incomplete) = discover_save_dirs(install, roots, true);
    if incomplete {
        return Err(Error::new(ErrorCode::Refused, "The save folders could not all be checked. Check your worlds and try again."));
    }
    let sources = with_kiln_world_dirs(install, &saves);
    let backup = backup_into_checked(&store, &sources, BackupReason::Manual, note, None, None, Some(expected))?;
    prune(dirs, install, None)?;
    Ok(backup)
}

fn backup_into_checked(
    store: &Store<'_>, saves: &[SaveDir], reason: BackupReason, note: Option<&str>, fingerprint: Option<&str>,
    without_mods: Option<WithoutMods>, expected: Option<&[String]>,
) -> Result<SaveBackup> {
    let now = SystemTime::now();
    let root = &store.write;
    std::fs::create_dir_all(root)?;
    remove_stale_partials(root);
    // `<stamp>`, then `<stamp>-2`, `-3`, ... above every id of that second (also pruned ones' successors), so the
    // order of ids is the order of creation
    let base = stamp(now);
    let mut taken: Vec<String> = backups_in(store).into_iter().map(|(_, m)| m.backup.id).collect();
    taken.extend(std::fs::read_dir(root).into_iter().flatten().flatten().map(|e| e.file_name().to_string_lossy().into_owned()));
    let max_n = taken
        .iter()
        .filter_map(|t| if *t == base { Some(1) } else { t.strip_prefix(&format!("{base}-"))?.parse::<u32>().ok() })
        .max();
    let id = match max_n {
        None => base.clone(),
        Some(n) => format!("{base}-{}", n + 1),
    };
    let partial = root.join(format!(".{id}.partial"));
    let _ = std::fs::remove_dir_all(&partial);
    std::fs::create_dir_all(&partial)?;
    let mut entries = Vec::new();
    let mut world_files = Vec::new();
    let mut run = || -> Result<()> {
        #[cfg(test)]
        let mut write_idx = 0usize;
        for d in saves {
            backup_relative(&d.label)?;
            if d.label.contains('/') { return Err(Error::new(ErrorCode::Schema, "bad backup folder label")); }
            let mut d = d.clone();
            if let (Some(rel), Some(game)) = (kiln_restore_folder(&d.label), store.kiln_root) {
                d.path = restore_path(game, rel)?;
            }
            let guarded = expected.is_some() && !d.label.starts_with("kiln-");
            if guarded && !voxel_envelope::plain_directory(&d.path) {
                return Err(Error::new(ErrorCode::Refused, "The save folder is unavailable or linked. Check your worlds and try again."));
            }
            for (rel, src) in files_of_checked(&d, guarded)? {
                backup_relative(&rel)?;
                #[cfg(test)]
                {
                    tests::check_fault(tests::RestoreStep::BackupWrite(write_idx))?;
                    write_idx += 1;
                }
                let dst = partial.join(&d.label).join(&rel);
                let (size, sha256) = copy_verified(&src, &dst)?;
                crate::durable::flush_file(&dst)?;
                entries.push(BackupEntry { dir: d.label.clone(), rel, source: src.display().to_string(), size, sha256 });
            }
        }
        if !store.omit_world_files {
            for attempt in 1..=3 {
                world_files.clear();
                let mut copied_wf = Vec::new();
                let wf_res = (|| -> Result<()> {
                    let collected_wf = match store.world_files_root {
                        Some(root) => collect_world_files_in_labeled_root(root, expected.is_some())?,
                        None => collect_world_files(store.kiln_root, saves, None, expected.is_some())?,
                    };
                    for (label, rel, src) in collected_wf {
                        backup_relative(&rel)?;
                        #[cfg(test)]
                        {
                            tests::check_fault(tests::RestoreStep::BackupWrite(write_idx))?;
                            write_idx += 1;
                        }
                        let dst = partial.join(&label).join(&rel);
                        let (size, sha256) = copy_verified(&src, &dst)?;
                        crate::durable::flush_file(&dst)?;
                        copied_wf.push((label.clone(), rel.clone(), src.clone(), size, sha256.clone()));
                        world_files.push(BackupEntry { dir: label, rel, source: src.display().to_string(), size, sha256 });
                    }
                    verify_transient_pairs(&copied_wf)
                })();
                match wf_res {
                    Ok(()) => break,
                    Err(e) if e.code == ErrorCode::HashMismatch && attempt < 3 => {
                        let _ = std::fs::remove_dir_all(partial.join(WORLD_FILE_TRANSIENT));
                        let _ = std::fs::remove_dir_all(partial.join(WORLD_FILE_SPAWN));
                        std::thread::sleep(std::time::Duration::from_millis(100));
                    }
                    Err(e) => return Err(e),
                }
            }
        }
        if let Some(worlds) = expected {
            // A failed scan can leave the warning with no known slot names. In
            // that case a character, sidecar or rolling backup alone is insufficient.
            let active_world = |entry: &BackupEntry| {
                !entry.dir.starts_with("kiln-")
                    && !entry.rel.split('/').any(|p| p.eq_ignore_ascii_case("backup") || p.eq_ignore_ascii_case(OLD_COPIES_FOLDER))
                    && voxel_envelope::is_world_ksd(entry.rel.rsplit('/').next().unwrap_or_default())
            };
            // Windows accepts both separators. Compare path components without
            // resolving or opening any path supplied by the UI.
            let copied = |path: &String| entries.iter().any(|entry| {
                Path::new(&entry.source) == Path::new(path) && active_world(entry)
            });
            if !entries.iter().any(active_world) || entries.iter().any(|entry| entry.size == 0 && active_world(entry))
                || !worlds.iter().all(copied) {
                return Err(Error::new(ErrorCode::Refused, "The save list changed. Check your worlds and try the backup again."));
            }
        }
        Ok(())
    };
    if let Err(e) = run() {
        #[cfg(test)]
        if tests::is_power_cut(&e) {
            return Err(e);
        }
        let _ = std::fs::remove_dir_all(&partial);
        return Err(e);
    }
    let backup = SaveBackup {
        id: id.clone(),
        created: rfc3339(now),
        reason,
        profile_id: store.profile.clone(),
        fingerprint: fingerprint.map(str::to_string),
        note: note.map(str::to_string),
        files: (entries.len() + world_files.len()) as u32,
        bytes: entries.iter().chain(&world_files).map(|e| e.size).sum(),
        without_mods,
        new_build: None,
        missing_content: None,
    };
    let m = BackupManifest {
        format: 1,
        game_id: store.game_id.to_string(),
        backup: backup.clone(),
        entries,
        world_files: if store.omit_world_files { None } else { Some(world_files) },
    };
    // a full disk can stop the manifest too: the copied files must not stay behind and take the room a later try needs
    let publish = (|| -> Result<()> {
        #[cfg(test)]
        tests::check_fault(tests::RestoreStep::BackupManifest)?;
        write_json(&partial.join(BACKUP_JSON), &m)?;
        crate::durable::flush_tree(&partial)?;
        #[cfg(test)]
        tests::check_fault(tests::RestoreStep::BackupPublish)?;
        crate::durable::rename_dir(&partial, &root.join(&id))
    })();
    if let Err(e) = publish {
        #[cfg(test)]
        if tests::is_power_cut(&e) {
            return Err(e);
        }
        let _ = std::fs::remove_dir_all(&partial);
        return Err(e);
    }
    Ok(backup)
}

/// Copies every save slot and Kiln's world records ([`backup_dirs`]); prunes to KEEP (manual backups are never pruned).
pub fn backup(dirs: &DataDirs, install: &GameInstall, reason: BackupReason, note: Option<&str>) -> Result<SaveBackup> {
    backup_from(dirs, install, &backup_dirs(install)?, reason, note, None)
}

/// `backup` with the launch's mod-set fingerprint (kms1) recorded.
pub fn backup_with_fingerprint(
    dirs: &DataDirs, install: &GameInstall, reason: BackupReason, note: Option<&str>, fingerprint: Option<&str>,
) -> Result<SaveBackup> {
    backup_from(dirs, install, &backup_dirs(install)?, reason, note, fingerprint)
}

fn find_backup(dirs: &DataDirs, install: &GameInstall, id: &str) -> Result<(PathBuf, BackupManifest)> {
    find_in(&client_store(dirs, install, None), id)
}

fn find_in(store: &Store<'_>, id: &str) -> Result<(PathBuf, BackupManifest)> {
    backups_in(store)
        .into_iter()
        .find(|(_, m)| m.backup.id == id)
        .ok_or_else(|| Error::not_found(format!("no save backup {id} for {}", store.game_id)))
}

/// Portable manifest paths: reject Windows separators, prefixes, streams and path aliases on every host.
pub(super) fn backup_relative(rel: &str) -> Result<()> {
    if rel.contains(['\\', ':', '\0']) || rel.split('/').any(|c| c.is_empty() || c == "." || c == ".." || c.ends_with(['.', ' '])) {
        return Err(Error::new(ErrorCode::Schema, format!("bad backup path {rel:?}")));
    }
    Ok(())
}

/// Follow no link below an authorized root, including when a missing Kiln folder has to be recreated. Safe Windows
/// storage/cloud reparse points (OneDrive/Cloud Files, NTFS deduplication, WOF) are allowed; all symlinks, junctions,
/// and other redirecting or special reparse points are refused.
pub(super) fn restore_path(root: &Path, rel: &str) -> Result<PathBuf> {
    backup_relative(rel)?;
    let mut p = root.to_path_buf();
    for c in rel.split('/') {
        p.push(c);
        match std::fs::symlink_metadata(&p) {
            Ok(m) if crate::util::is_link_path(&p, &m) => return Err(Error::new(ErrorCode::Refused, format!("restore path is a link: {}", p.display()))),
            Ok(_) => {}
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
        }
    }
    Ok(p)
}

pub(super) fn kiln_restore_folder(label: &str) -> Option<&'static str> {
    match label {
        "kiln-worlds" => Some("kiln/data/worlds"),
        "kiln-worldtables" => Some("kiln/data/worldtables/worlds"),
        "kiln-build-regions" => Some("kiln/data/kiln.build/regions"),
        "kiln-terrain" => Some("kiln/data/kiln.terrain"),
        "kiln-characters" => Some("kiln/data/characters"),
        _ => None,
    }
}

/// Labels for per-world files stored outside `entries` (under `worldFiles`) so 33.x restores remain compatible.
pub(super) const WORLD_FILE_TRANSIENT: &str = "kiln-transient";
pub(super) const WORLD_FILE_SPAWN: &str = "kiln-spawn";

pub(super) fn world_file_restore_folder(label: &str) -> Option<&'static str> {
    match label {
        WORLD_FILE_TRANSIENT => Some("kiln/data/kiln.build/transient"),
        WORLD_FILE_SPAWN => Some("kiln/data/spawn"),
        _ => None,
    }
}

fn world_file_data_sub(label: &str) -> Option<&'static str> {
    match label {
        WORLD_FILE_TRANSIENT => Some("kiln.build/transient"),
        WORLD_FILE_SPAWN => Some("spawn"),
        _ => None,
    }
}

pub(super) fn path_key(p: &Path) -> String {
    if cfg!(windows) {
        p.to_string_lossy().to_lowercase()
    } else {
        p.to_string_lossy().into_owned()
    }
}

/// Normalizes a world identifier (36-char dashed GUID, 32-char compact hex GUID, or 8-hex legacy world slot)
/// into a lowercase compact hex key. Rejects all-zero GUIDs and arbitrary names like `unknown-world`.
pub(super) fn normalize_world_id(stem: &str) -> Option<String> {
    let bytes = stem.as_bytes();
    if bytes.len() == 36 && bytes[8] == b'-' && bytes[13] == b'-' && bytes[18] == b'-' && bytes[23] == b'-' {
        let mut out = String::with_capacity(32);
        for (i, &b) in bytes.iter().enumerate() {
            if matches!(i, 8 | 13 | 18 | 23) {
                continue;
            }
            if !b.is_ascii_hexdigit() {
                return None;
            }
            out.push((b as char).to_ascii_lowercase());
        }
        return (!out.bytes().all(|b| b == b'0')).then_some(out);
    }
    if bytes.len() == 32 && bytes.iter().all(u8::is_ascii_hexdigit) {
        let out = stem.to_ascii_lowercase();
        return (!out.bytes().all(|b| b == b'0')).then_some(out);
    }
    if bytes.len() == 8 && bytes.iter().all(u8::is_ascii_hexdigit) {
        return Some(stem.to_ascii_lowercase());
    }
    None
}

/// If `rel` is a valid top-level world file for `label` (`<world>.bin`/`.log` in `kiln-transient`, `<world>.json`
/// in `kiln-spawn`), returns its normalized world id. Automatically excludes `.tmp`, `.bin.bad`, `.broken`,
/// `unknown-world.json`, `.before-restore-*`, `.kiln-tmp`, and subdirectories.
pub(super) fn world_file_id(label: &str, rel: &str) -> Option<String> {
    if rel.contains('/') || backup_relative(rel).is_err() {
        return None;
    }
    let low = rel.to_ascii_lowercase();
    let stem = match label {
        WORLD_FILE_TRANSIENT => low.strip_suffix(".bin").or_else(|| low.strip_suffix(".log"))?,
        WORLD_FILE_SPAWN => low.strip_suffix(".json")?,
        _ => return None,
    };
    normalize_world_id(stem)
}

pub(super) fn world_file_dir(kiln_root: Option<&Path>, saves: &[SaveDir], label: &str) -> Result<Option<PathBuf>> {
    if let (Some(rel), Some(game)) = (world_file_restore_folder(label), kiln_root) {
        return Ok(Some(restore_path(game, rel)?));
    }
    if let Some(sub) = world_file_data_sub(label)
        && let Some(worlds) = saves.iter().find(|d| d.label == "kiln-worlds")
        && let Some(data) = worlds.path.parent()
    {
        return Ok(Some(restore_path(data, sub)?));
    }
    Ok(None)
}

/// Collects live per-world files (`kiln-transient` `.bin`/`.log` and `kiln-spawn` `.json`), optionally filtered to
/// normalized world ids in `filter`. Deterministic sort order (`.bin` before `.log`).
pub(super) fn collect_world_files(
    kiln_root: Option<&Path>,
    saves: &[SaveDir],
    filter: Option<&std::collections::BTreeSet<String>>,
    reject_symlinks: bool,
) -> Result<Vec<(String, String, PathBuf)>> {
    let mut out = Vec::new();
    for label in [WORLD_FILE_TRANSIENT, WORLD_FILE_SPAWN] {
        let Some(dir) = world_file_dir(kiln_root, saves, label)? else { continue };
        let rd = match std::fs::read_dir(&dir) {
            Ok(rd) => rd,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(e) => return Err(e.into()),
        };
        for entry in rd {
            let entry = entry?;
            let name = entry.file_name().to_string_lossy().into_owned();
            let Some(wid) = world_file_id(label, &name) else { continue };
            if filter.is_some_and(|set| !set.contains(&wid)) {
                continue;
            }
            let path = entry.path();
            let md = std::fs::symlink_metadata(&path)?;
            if crate::util::is_link_path(&path, &md) {
                if reject_symlinks {
                    return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked world file: {}", path.display())));
                }
                continue;
            }
            if md.file_type().is_file() {
                out.push((label.to_string(), name, path));
            }
        }
    }
    out.sort();
    Ok(out)
}

/// Collects per-world files stored under `<root>/kiln-transient/` and `<root>/kiln-spawn/` (a stashed save set).
fn collect_world_files_in_labeled_root(
    root: &Path,
    reject_symlinks: bool,
) -> Result<Vec<(String, String, PathBuf)>> {
    let mut out = Vec::new();
    for label in [WORLD_FILE_TRANSIENT, WORLD_FILE_SPAWN] {
        let dir = restore_path(root, label)?;
        let rd = match std::fs::read_dir(&dir) {
            Ok(rd) => rd,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(e) => return Err(e.into()),
        };
        for entry in rd {
            let entry = entry?;
            let name = entry.file_name().to_string_lossy().into_owned();
            if world_file_id(label, &name).is_none() {
                continue;
            }
            let path = entry.path();
            let md = std::fs::symlink_metadata(&path)?;
            if crate::util::is_link_path(&path, &md) {
                if reject_symlinks {
                    return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked world file: {}", path.display())));
                }
                continue;
            }
            if md.file_type().is_file() {
                out.push((label.to_string(), name, path));
            }
        }
    }
    out.sort();
    Ok(out)
}

/// The line for a backup that is kept although the journal of temporary blocks was rewritten during every try. The
/// server reads such a pair (native/services/build/transient_journal.cpp: a log of another generation than its
/// snapshot's is skipped or replayed on top), and a server that is that busy is the one that needs its backup.
pub const TRANSIENT_KEPT_CHANGING: &str = "Kiln's journal of temporary blocks was rewritten during every try; the backup is \
    kept, and in it that journal can be a moment older or newer than the world";

/// What tells a rewritten journal of temporary blocks (`kiln/data/kiln.build/transient/<world>.bin/.log` under `server`)
/// from an untouched one: the snapshots' sha256 and the logs' first 24 bytes, which name their generation. Callers
/// wrapping `tar` compare it before and after: a file replaced by a rename is one tar does not notice. A log that only
/// grew is no change: a busy server appends to it all the time, and its end is skipped when it is torn. None: a file
/// went away meanwhile or could not be read (tar says so itself, when it is there).
pub fn transient_state(server: &Path) -> Option<Vec<(String, String)>> {
    let dir = server.join("kiln").join("data").join("kiln.build").join("transient");
    let entries = match std::fs::read_dir(&dir) {
        Ok(entries) => entries,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Some(Vec::new()),
        Err(_) => return None,
    };
    let mut out = Vec::new();
    for entry in entries {
        let entry = entry.ok()?;
        let (name, path) = (entry.file_name().to_string_lossy().to_ascii_lowercase(), entry.path());
        let log = name.ends_with(".log");
        if !(log || name.ends_with(".bin")) || !path.symlink_metadata().ok()?.is_file() {
            continue;
        }
        let mark = if log {
            let mut head = Vec::new();
            std::io::Read::read_to_end(&mut std::io::Read::take(std::fs::File::open(&path).ok()?, 24), &mut head).ok()?;
            hash::sha256_hex(&head)
        } else {
            hash::sha256_file(&path).ok()?.0
        };
        out.push((name, mark));
    }
    out.sort();
    Some(out)
}

/// Puts a finished backup file and its name on the disk itself: a world reset deletes the world right after it.
pub fn flush_backup(file: &Path) -> Result<()> {
    crate::durable::flush_file(file)?;
    file.parent().map_or(Ok(()), crate::durable::flush_dir)
}

/// Ensures every copied `kiln-transient` `.bin`/`.log` pair still matches the live disk after both were copied
/// (guards against a concurrent compaction leaving a `.bin` from generation G next to a `.log` from generation G+1).
pub(super) fn verify_transient_pairs(copied: &[(String, String, PathBuf, u64, String)]) -> Result<()> {
    let mut transient_seen: std::collections::BTreeMap<(PathBuf, String), std::collections::BTreeMap<String, (PathBuf, u64, String)>> =
        std::collections::BTreeMap::new();
    for (label, rel, src, size, sha) in copied {
        if label != WORLD_FILE_TRANSIENT {
            continue;
        }
        let Some(parent) = src.parent() else { continue };
        let low = rel.to_ascii_lowercase();
        let (stem, ext) = if let Some(s) = low.strip_suffix(".bin") {
            (s.to_string(), "bin")
        } else if let Some(s) = low.strip_suffix(".log") {
            (s.to_string(), "log")
        } else {
            continue;
        };
        transient_seen
            .entry((parent.to_path_buf(), stem))
            .or_default()
            .insert(ext.to_string(), (src.clone(), *size, sha.clone()));
    }
    for ((parent, stem), parts) in transient_seen {
        for (ext, (src, want_size, want_sha)) in &parts {
            let (got_sha, got_size) = hash::sha256_file(src)?;
            if got_size != *want_size || !got_sha.eq_ignore_ascii_case(want_sha) {
                return Err(Error::new(
                    ErrorCode::HashMismatch,
                    format!("{} ({stem}.{ext}) changed while its transient journal pair was copied", src.display()),
                ));
            }
        }
        // If only one of .bin/.log was copied, scan the folder case-insensitively to make sure a regular companion
        // file did not appear mid-copy (including uppercase companions on case-sensitive Linux/Proton filesystems).
        for missing_ext in ["bin", "log"] {
            if parts.contains_key(missing_ext) {
                continue;
            }
            let want = format!("{stem}.{missing_ext}");
            if let Ok(rd) = std::fs::read_dir(&parent) {
                for entry in rd.flatten() {
                    if !entry.file_name().to_string_lossy().eq_ignore_ascii_case(&want) {
                        continue;
                    }
                    let p = entry.path();
                    if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_file()) {
                        return Err(Error::new(
                            ErrorCode::HashMismatch,
                            format!("{} appeared while copying the transient journal pair", p.display()),
                        ));
                    }
                }
            }
        }
    }
    Ok(())
}

/// Extracts normalized world ids represented by `entries` (from SV2C headers on disk, legacy 8-hex filenames,
/// and `kiln-*` world folders) plus `world_files`.
fn worlds_in_backup(backup_dir: &Path, entries: &[BackupEntry], world_files: &[BackupEntry]) -> std::collections::BTreeSet<String> {
    let mut ids = std::collections::BTreeSet::new();
    for e in entries {
        match e.dir.as_str() {
            "kiln-worlds" | "kiln-terrain" => {
                if let Some(first) = e.rel.split('/').next()
                    && let Some(id) = normalize_world_id(first)
                {
                    ids.insert(id);
                }
            }
            "kiln-worldtables" | "kiln-build-regions" => {
                if let Some(stem) = e.rel.strip_suffix(".json").or_else(|| e.rel.strip_suffix(".JSON"))
                    && let Some(id) = normalize_world_id(stem)
                {
                    ids.insert(id);
                }
            }
            dir if !dir.starts_with("kiln-") && !is_old_copy_entry(dir, &e.rel) => {
                let basename = e.rel.rsplit('/').next().unwrap_or(&e.rel);
                if let Some(ident) = archive::classify_save_file(basename)
                    && ident.kind == archive::ArchiveKind::World
                {
                    if ident.format == archive::SlotFormat::LegacyHex
                        && let Some(id) = normalize_world_id(&ident.slot_key)
                    {
                        ids.insert(id);
                    }
                    if let Ok(src) = restore_path(backup_dir, &format!("{}/{}", e.dir, e.rel))
                        && let Some(guid) = archive::read_sv2c_guid(&src)
                        && let Some(id) = normalize_world_id(&guid)
                    {
                        ids.insert(id);
                    }
                }
            }
            _ => {}
        }
    }
    for e in world_files {
        if let Some(id) = world_file_id(&e.dir, &e.rel) {
            ids.insert(id);
        }
    }
    ids
}

fn has_any_world_entry(entries: &[BackupEntry]) -> bool {
    entries.iter().any(|e| {
        matches!(e.dir.as_str(), "kiln-worlds" | "kiln-worldtables" | "kiln-build-regions" | "kiln-terrain")
            || (!e.dir.starts_with("kiln-") && !is_old_copy_entry(&e.dir, &e.rel) && {
                let basename = e.rel.rsplit('/').next().unwrap_or(&e.rel);
                slot_kind(basename) == SlotKind::World
                    || archive::classify_save_file(basename).is_some_and(|id| id.kind == archive::ArchiveKind::World)
            })
    })
}

/// Serialize backup publication/pruning, deletion and restore across launcher instances and threads. The lock files are
/// in the data folder's save lock folder ([`crate::data_folder::SAVE_LOCKS`]: lock files, not data, never moved).
pub(super) fn backup_lock(dirs: &DataDirs, install: &GameInstall) -> Result<crate::state::HeldLock> {
    let name = hash::sha256_hex(install.id.as_bytes());
    crate::state::lock_file(&dirs.root.join(crate::data_folder::SAVE_LOCKS).join(name), std::time::Duration::ZERO, &|| false,
        "a save backup or restore is already in progress; wait for it to finish")
}

/// `restore` from explicit save folders (the running check stays). Only manifest entries are replaced: older backups
/// without Kiln world records leave those records untouched. Absolute manifest origins never select a destination.
pub fn restore_to(dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir], backup_id: &str) -> Result<()> {
    restore_to_outcome(dirs, install, saves, backup_id).map(|_| ())
}

/// Like [`restore_to`], also returning the pre-restore backup and whether the restored backup omitted `worldFiles`.
pub fn restore_to_outcome(dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir], backup_id: &str) -> Result<RestoreOutcome> {
    restore_to_outcome_checked(dirs, install, saves, backup_id, &|| Ok(crate::proc::check_game(install)?.is_some()))
}

pub(super) fn restore_to_outcome_checked(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    backup_id: &str,
    running: &dyn Fn() -> Result<bool>,
) -> Result<RestoreOutcome> {
    let _lock = backup_lock(dirs, install)?;
    if running()? {
        let err = Error::new(ErrorCode::GameRunning, "quit the game before restoring saves");
        return Err(match crate::proc::find_game(install) {
            Ok(Some(p)) => err.with_detail(serde_json::json!({"pid": p.pid})),
            _ => err,
        });
    }
    let _core = new_build_lock(&install.path)?;
    // A profile switch that was cut short is settled first: the next start would put its saves over the restored ones.
    // Propagate running-game/busy errors; an unrecoverable switch does not keep the player from restoring a backup.
    if install.kind == GameKind::Client {
        if let Err(e) = profile_saves::recover_pending_locked_protect(dirs, install, saves, running, Some(backup_id))
            && matches!(e.code, ErrorCode::GameRunning | ErrorCode::Busy)
        {
            return Err(e);
        }
        if running()? {
            return Err(Error::new(ErrorCode::GameRunning, "quit the game before restoring saves"));
        }
    }
    restore_in(&client_store(dirs, install, active_profile(dirs, install)), saves, backup_id)
}

/// Restores a backup of a set over `saves` (the caller holds the set's lock and checked the game is stopped): checks
/// every path and file first, backs up what it replaces (reason restore, kept in the same set), then replaces the files
/// all together or not at all ([`restore_files_with_aside`]). Returns that pre-restore backup and whether `worldFiles`
/// were absent.
fn restore_in(store: &Store<'_>, saves: &[SaveDir], backup_id: &str) -> Result<RestoreOutcome> {
    restore_in_protect(store, saves, backup_id, None)
}

pub(super) fn restore_in_protect(
    store: &Store<'_>,
    saves: &[SaveDir],
    backup_id: &str,
    also_protect: Option<&str>,
) -> Result<RestoreOutcome> {
    let (dir, m) = find_in(store, backup_id)?;
    let mut plan: Vec<RestoreInstall> = Vec::new();
    let mut asides: Vec<PathBuf> = Vec::new();
    let mut targets = std::collections::BTreeSet::new();
    let mut before_dirs = saves.to_vec();
    // Check every path and backup before touching any destination. Known Kiln labels are rooted in this game even
    // when that folder has disappeared; other labels must still have an authorized SaveDir.
    for e in &m.entries {
        backup_relative(&e.dir)?;
        if e.dir.contains('/') { return Err(Error::new(ErrorCode::Schema, "bad backup folder label")); }
        let src = restore_path(&dir, &format!("{}/{}", e.dir, e.rel))?;
        let src_md = std::fs::symlink_metadata(&src)?;
        if !src_md.is_file() || crate::util::is_link_path(&src, &src_md) {
            return Err(Error::new(ErrorCode::Refused, format!("backup {backup_id}: {}/{} is not a regular file", e.dir, e.rel)));
        }
        let target = if let (Some(rel), Some(game)) = (kiln_restore_folder(&e.dir), store.kiln_root) {
            let folder = restore_path(game, rel)?;
            if !before_dirs.iter().any(|d| d.label == e.dir) {
                before_dirs.push(SaveDir { label: e.dir.clone(), path: folder, steam_id: None, recursive: true });
            }
            restore_path(game, &format!("{rel}/{}", e.rel))?
        } else {
            let d = saves.iter().find(|d| d.label == e.dir)
                .ok_or_else(|| Error::new(ErrorCode::Refused, format!("backup folder {} has no current save folder", e.dir)))?;
            restore_path(&d.path, &e.rel)?
        };
        let key = path_key(&target);
        if !targets.insert(key) { return Err(Error::new(ErrorCode::Schema, "duplicate restore target")); }
        let (sha, size) = hash::sha256_file(&src)?;
        if sha != e.sha256 || size != e.size {
            return Err(Error::new(ErrorCode::HashMismatch, format!("backup {backup_id}: {}/{} is damaged", e.dir, e.rel)));
        }
        plan.push(RestoreInstall { src, target, sha256: e.sha256.clone(), size: e.size, keep_aside: false });
    }
    let world_files_omitted = match &m.world_files {
        Some(wf) => {
            for e in wf {
                backup_relative(&e.dir)?;
                if world_file_restore_folder(&e.dir).is_none() || world_file_id(&e.dir, &e.rel).is_none() {
                    return Err(Error::new(ErrorCode::Schema, format!("bad world file entry {}/{}", e.dir, e.rel)));
                }
                let src = restore_path(&dir, &format!("{}/{}", e.dir, e.rel))?;
                let src_md = std::fs::symlink_metadata(&src)?;
                if !src_md.is_file() || crate::util::is_link_path(&src, &src_md) {
                    return Err(Error::new(ErrorCode::Refused, format!("backup {backup_id}: {}/{} is not a regular file", e.dir, e.rel)));
                }
                let folder = world_file_dir(store.kiln_root, saves, &e.dir)?
                    .ok_or_else(|| Error::new(ErrorCode::Refused, format!("backup folder {} has no current Kiln data folder", e.dir)))?;
                let target = restore_path(&folder, &e.rel)?;
                let key = path_key(&target);
                if !targets.insert(key) { return Err(Error::new(ErrorCode::Schema, "duplicate restore target")); }
                let (sha, size) = hash::sha256_file(&src)?;
                if sha != e.sha256 || size != e.size {
                    return Err(Error::new(ErrorCode::HashMismatch, format!("backup {backup_id}: {}/{} is damaged", e.dir, e.rel)));
                }
                plan.push(RestoreInstall { src, target, sha256: e.sha256.clone(), size: e.size, keep_aside: true });
            }
            let worlds = worlds_in_backup(&dir, &m.entries, wf);
            if !worlds.is_empty() {
                for (_, _, live_path) in collect_world_files(store.kiln_root, saves, Some(&worlds), true)? {
                    if !targets.contains(&path_key(&live_path)) {
                        asides.push(live_path);
                    }
                }
            }
            false
        }
        None => has_any_world_entry(&m.entries),
    };
    let before = backup_into(store, &before_dirs, BackupReason::Restore, Some(&format!("before restoring {backup_id}")), None, None)?;
    let world_files_aside = restore_files_with_aside(&plan, &asides)
        .map_err(|e| Error::new(e.code, format!("{}; pre-restore backup: {}", e.message, before.id)))?;
    // The restore has committed. A pruning failure must not report that restoring the files failed.
    // The chosen backup is not pruned either: the player may want it again.
    let mut protect = vec![before.id.as_str(), backup_id];
    if let Some(extra) = also_protect {
        protect.push(extra);
    }
    let _ = prune_in_protect(store, &protect);
    Ok(RestoreOutcome { before, world_files_omitted, world_files_aside })
}

pub(super) struct RestoreInstall {
    pub src: PathBuf,
    pub target: PathBuf,
    pub sha256: String,
    pub size: u64,
    /// True for per-world files (`kiln-transient`, `kiln-spawn`): any present live file is moved aside to
    /// `<name>.before-restore-<stamp>` in Phase 1 and NEVER deleted.
    pub keep_aside: bool,
}

struct RestoreFile {
    target: PathBuf,
    staged: PathBuf,
    original: PathBuf,
    keep_aside: bool,
    moved: bool,
    installed: bool,
    original_needed_for_recovery: bool,
    #[cfg(windows)]
    was_readonly: bool,
}

#[cfg(windows)]
pub(super) fn restore_readonly(path: &Path) {
    if let Ok(m) = std::fs::symlink_metadata(path) {
        let mut perms = m.permissions();
        perms.set_readonly(true);
        let _ = std::fs::set_permissions(path, perms);
    }
}

struct AsideFile {
    target: PathBuf,
    aside: PathBuf,
    moved: bool,
}

fn choose_aside_path(target: &Path, stamp_str: &str, reserved: &mut std::collections::BTreeSet<String>) -> Result<PathBuf> {
    let name = target.file_name().ok_or_else(|| Error::invalid("restore target has no file name"))?.to_string_lossy();
    for n in 1u32..10_000 {
        let cand_name = if n == 1 {
            format!("{name}.before-restore-{stamp_str}")
        } else {
            format!("{name}.before-restore-{stamp_str}-{n}")
        };
        let cand = target.with_file_name(cand_name);
        let key = path_key(&cand);
        if reserved.contains(&key) {
            continue;
        }
        match std::fs::symlink_metadata(&cand) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                reserved.insert(key);
                return Ok(cand);
            }
            Ok(_) => continue,
            Err(e) => return Err(e.into()),
        }
    }
    Err(Error::new(ErrorCode::Conflict, "too many set-aside world files in one second"))
}

/// Preserves `target` at `backup` without unlinking or renaming `target` (so `target` stays intact through a power cut
/// until replaced atomically). Uses a same-filesystem hard link first and falls back to a flushed verified copy.
pub(super) fn preserve_original(target: &Path, backup: &Path) -> Result<()> {
    if std::fs::hard_link(target, backup).is_ok() {
        return Ok(());
    }
    let (want_sha, want_size) = hash::sha256_file(target)?;
    let mut out = std::fs::OpenOptions::new().write(true).create_new(true).open(backup)?;
    let write_res = (|| -> Result<()> {
        std::io::copy(&mut std::fs::File::open(target)?, &mut out)?;
        out.sync_all()?;
        Ok(())
    })();
    drop(out);
    if let Err(e) = write_res {
        let _ = std::fs::remove_file(backup);
        return Err(e);
    }
    let (got_sha, got_size) = hash::sha256_file(backup)?;
    if got_size != want_size || got_sha != want_sha {
        let _ = std::fs::remove_file(backup);
        return Err(Error::new(ErrorCode::HashMismatch, "backup of replaced save file changed while copying"));
    }
    Ok(())
}

/// Removes leftover `.kiln-restore-*.kiln-tmp` staging files in `dir` after a committed restore (never touches
/// `<name>.before-restore-*` set-aside files or `.original.kiln-tmp` files a 33.30 power cut left).
fn cleanup_restore_temps(dir: &Path) {
    let Ok(rd) = std::fs::read_dir(dir) else { return };
    for e in rd.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with(".kiln-restore-") && name.ends_with(".kiln-tmp") && !name.ends_with(".original.kiln-tmp") {
            let p = e.path();
            if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_file()) {
                #[cfg(windows)]
                let _ = crate::util::make_writable(&p);
                let _ = std::fs::remove_file(&p);
            }
        }
    }
}

/// Stage and verify the whole restore first, then retain originals until every replacement succeeded.
/// An ordinary copy/rename failure rolls back all replacements, including files that did not exist before.
#[cfg(test)]
pub(super) fn restore_files(plan: &[(PathBuf, PathBuf, String, u64)]) -> Result<()> {
    let installs: Vec<RestoreInstall> = plan
        .iter()
        .map(|(src, target, sha256, size)| RestoreInstall {
            src: src.clone(),
            target: target.clone(),
            sha256: sha256.clone(),
            size: *size,
            keep_aside: false,
        })
        .collect();
    restore_files_with_aside(&installs, &[]).map(|_| ())
}

/// All-or-nothing atomic restore for both regular save entries and per-world files (`kiln-transient`, `kiln-spawn`).
///
/// Order of operations:
/// 0. Validate every target (no symlinks/junctions/dirs), stage, flush and SHA-256 verify every incoming file into
///    `.kiln-restore-*.kiln-tmp`, and pre-check every live world file to set aside (assigning unique
///    `<name>.before-restore-<stamp>` names without touching live files).
/// 1. Move all present live world files (both `asides` and existing targets of `keep_aside` installs) to their
///    `<name>.before-restore-<stamp>` paths via no-replace rename and flush their folders. Nothing of a newer world's
///    transient journal or spawn list remains in an active path once Phase 2 begins, and no live world file is ever deleted.
/// 2. Replace all regular entries (`keep_aside == false`): preserve each existing file via hardlink/copy into
///    `.original.kiln-tmp` without removing the live file, then atomically replace the live path in one rename (zero
///    missing-file window on power cut or rollback).
/// 3. Move staged world files (`keep_aside == true`) into place via no-replace rename and flush all touched folders.
/// 4. Remove temporary `.kiln-restore-*.kiln-tmp` files ONLY; `<name>.before-restore-<stamp>` files stay permanently.
///
/// Returns the sorted host paths of live world files moved aside in Phase 1.
/// Any error rolls back Phase 3 -> Phase 2 -> Phase 1 in reverse order and cleans up staged files and new directories.
pub(super) fn restore_files_with_aside(installs: &[RestoreInstall], asides: &[PathBuf]) -> Result<Vec<String>> {
    let tag = hash::hex(&crate::util::random_bytes::<16>()?);
    let aside_stamp = stamp(SystemTime::now());
    let mut files: Vec<RestoreFile> = Vec::new();
    let mut aside_ops: Vec<AsideFile> = Vec::new();
    let mut created_dirs = Vec::new();
    let mut touched_parents: std::collections::BTreeSet<PathBuf> = std::collections::BTreeSet::new();
    let mut reserved_asides: std::collections::BTreeSet<String> = std::collections::BTreeSet::new();

    let run = (|| -> Result<()> {
        // Phase 0: validate targets and stage + flush + verify ALL incoming files before touching any live file.
        for (i, item) in installs.iter().enumerate() {
            let parent = item.target.parent().ok_or_else(|| Error::invalid("restore target has no parent"))?;
            let mut missing = Vec::new();
            let mut p = parent;
            while !p.exists() {
                missing.push(p.to_path_buf());
                p = p.parent().ok_or_else(|| Error::invalid("restore target has no root"))?;
            }
            for d in missing.into_iter().rev() { std::fs::create_dir(&d)?; created_dirs.push(d); }
            let staged = parent.join(format!(".kiln-restore-{tag}-{i}.kiln-tmp"));
            let original = if item.keep_aside {
                match std::fs::symlink_metadata(&item.target) {
                    Ok(m) if m.is_file() && !crate::util::is_link_path(&item.target, &m) => {
                        choose_aside_path(&item.target, &aside_stamp, &mut reserved_asides)?
                    }
                    Ok(_) => return Err(Error::new(ErrorCode::Refused, "restore target is not a regular file")),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => PathBuf::new(),
                    Err(e) => return Err(e.into()),
                }
            } else {
                match std::fs::symlink_metadata(&item.target) {
                    Ok(m) if m.is_file() && !crate::util::is_link_path(&item.target, &m) => {
                        parent.join(format!(".kiln-restore-{tag}-{i}.original.kiln-tmp"))
                    }
                    Ok(_) => return Err(Error::new(ErrorCode::Refused, "restore target is not a regular file")),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                        parent.join(format!(".kiln-restore-{tag}-{i}.original.kiln-tmp"))
                    }
                    Err(e) => return Err(e.into()),
                }
            };
            let mut out = std::fs::OpenOptions::new().write(true).create_new(true).open(&staged)?;
            files.push(RestoreFile {
                target: item.target.clone(),
                staged: staged.clone(),
                original,
                keep_aside: item.keep_aside,
                moved: false,
                installed: false,
                original_needed_for_recovery: false,
                #[cfg(windows)]
                was_readonly: false,
            });
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::StageWrite(i))?;
            std::io::copy(&mut std::fs::File::open(&item.src)?, &mut out)?;
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::StageFlush(i))?;
            out.sync_all()?;
            drop(out);
            let (got, bytes) = hash::sha256_file(&staged)?;
            if got != item.sha256 || bytes != item.size {
                return Err(Error::new(ErrorCode::HashMismatch, "staged restore differs from backup"));
            }
        }
        // Pre-validate every live world file scheduled to be set aside (absent from the backup).
        for target in asides {
            match std::fs::symlink_metadata(target) {
                Ok(m) if m.is_file() && !crate::util::is_link_path(target, &m) => {
                    let aside = choose_aside_path(target, &aside_stamp, &mut reserved_asides)?;
                    aside_ops.push(AsideFile { target: target.clone(), aside, moved: false });
                }
                Ok(_) => return Err(Error::new(ErrorCode::Refused, "set-aside world file is not a regular file")),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
        }

        // Phase 1: move ALL present live worldFiles aside first (never delete them).
        #[cfg(test)]
        let mut aside_step = 0usize;
        for a in &mut aside_ops {
            #[cfg(test)]
            {
                tests::check_fault(tests::RestoreStep::AsideMove(aside_step))?;
                aside_step += 1;
            }
            crate::util::rename_no_replace_new(&a.target, &a.aside)?;
            a.moved = true;
            if let Some(p) = a.target.parent() { touched_parents.insert(p.to_path_buf()); }
        }
        for f in files.iter_mut().filter(|f| f.keep_aside && !f.original.as_os_str().is_empty()) {
            #[cfg(test)]
            {
                tests::check_fault(tests::RestoreStep::AsideMove(aside_step))?;
                aside_step += 1;
            }
            crate::util::rename_no_replace_new(&f.target, &f.original)?;
            f.moved = true;
            if let Some(p) = f.target.parent() { touched_parents.insert(p.to_path_buf()); }
        }
        for p in &touched_parents {
            let _ = crate::durable::flush_dir(p);
        }

        // Phase 2: replace all regular entries (keep_aside == false) with zero missing-file window.
        #[cfg(test)]
        let mut entry_step = 0usize;
        for f in files.iter_mut().filter(|f| !f.keep_aside) {
            #[cfg(test)]
            if tests::RESTORE_FAIL_AT.with(|n| n.get() == Some(entry_step)) {
                return Err(Error::new(ErrorCode::Io, "injected restore replacement failure"));
            }
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::EntryMoveOrig(entry_step))?;
            match std::fs::symlink_metadata(&f.target) {
                Ok(m) if m.is_file() && !crate::util::is_link_path(&f.target, &m) => {
                    preserve_original(&f.target, &f.original)?;
                    f.moved = true;
                    #[cfg(windows)]
                    if m.permissions().readonly() {
                        f.was_readonly = true;
                        crate::util::make_writable(&f.target)?;
                    }
                }
                Ok(_) => return Err(Error::new(ErrorCode::Refused, "restore target is not a regular file")),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::EntryInstall(entry_step))?;
            crate::util::rename_replace_new(&f.staged, &f.target)?;
            f.installed = true;
            if let Some(p) = f.target.parent() { touched_parents.insert(p.to_path_buf()); }
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::EntryInstalled(entry_step))?;
            #[cfg(test)]
            {
                entry_step += 1;
            }
        }

        // Phase 3: install staged worldFiles (keep_aside == true).
        #[cfg(test)]
        let mut wf_step = 0usize;
        for f in files.iter_mut().filter(|f| f.keep_aside) {
            #[cfg(test)]
            tests::check_fault(tests::RestoreStep::WorldFileInstall(wf_step))?;
            crate::util::rename_no_replace_new(&f.staged, &f.target).map_err(|e| {
                if e.code == ErrorCode::Conflict {
                    Error::new(ErrorCode::Conflict, "world file appeared while restoring")
                } else {
                    e
                }
            })?;
            f.installed = true;
            if let Some(p) = f.target.parent() { touched_parents.insert(p.to_path_buf()); }
            #[cfg(test)]
            {
                wf_step += 1;
            }
        }

        for d in &created_dirs {
            if let Some(p) = d.parent() { touched_parents.insert(p.to_path_buf()); }
        }
        for p in &touched_parents {
            let _ = crate::durable::flush_dir(p);
        }
        Ok(())
    })();

    #[cfg(test)]
    if let Err(e) = &run
        && tests::is_power_cut(e)
    {
        // Hard power cut simulation: leave exact mid-flight filesystem state without rollback or cleanup.
        return Err(run.unwrap_err());
    }

    let mut rollback_error: Option<String> = None;
    if run.is_err() {
        // Reverse Phase 3: remove newly installed worldFiles (originals stay in f.original until Phase 1 rollback).
        for f in files.iter().rev().filter(|f| f.keep_aside) {
            if f.installed
                && let Err(e) = std::fs::remove_file(&f.target)
            {
                rollback_error = Some(e.to_string());
            }
        }
        // Reverse Phase 2: restore regular entries atomically without ever removing the live file first.
        for f in files.iter_mut().rev().filter(|f| !f.keep_aside) {
            let undo = if f.installed && f.moved {
                let res = crate::util::rename_replace_new(&f.original, &f.target).map_err(|e| e.message);
                #[cfg(test)]
                let res = if tests::ROLLBACK_FAILS.with(|x| x.get()) { Err("held".to_string()) } else { res };
                match res {
                    Ok(()) => {
                        #[cfg(windows)]
                        if f.was_readonly {
                            restore_readonly(&f.target);
                        }
                        Ok(())
                    }
                    Err(e) => {
                        f.original_needed_for_recovery = true;
                        Err(e)
                    }
                }
            } else if f.installed {
                #[cfg(windows)]
                let _ = crate::util::make_writable(&f.target);
                std::fs::remove_file(&f.target).map_err(|e| e.to_string())
            } else {
                Ok(())
            };
            if let Err(e) = undo { rollback_error = Some(e); }
        }
        // Reverse Phase 1: move all set-aside worldFiles back to their live paths.
        for f in files.iter().rev().filter(|f| f.keep_aside && f.moved) {
            if let Err(e) = crate::util::rename_no_replace_new(&f.original, &f.target) {
                rollback_error = Some(e.message);
            }
        }
        for a in aside_ops.iter().rev().filter(|a| a.moved) {
            if let Err(e) = crate::util::rename_no_replace_new(&a.aside, &a.target) {
                rollback_error = Some(e.message);
            }
        }
        for p in &touched_parents {
            let _ = crate::durable::flush_dir(p);
        }
    }
    let flushed = touched_parents.iter().fold(true, |ok, p| (!p.is_dir() || crate::durable::flush_dir(p).is_ok()) && ok);
    for f in &files {
        #[cfg(windows)]
        let _ = crate::util::make_writable(&f.staged);
        let _ = std::fs::remove_file(&f.staged);
        // Remove temporary `.original.kiln-tmp` for regular entries unless rollback failed to put it back
        // or the folder could not be flushed; NEVER delete `keep_aside` (`*.before-restore-*`) copies.
        if !f.keep_aside && !f.original_needed_for_recovery && flushed {
            #[cfg(windows)]
            let _ = crate::util::make_writable(&f.original);
            let _ = std::fs::remove_file(&f.original);
            #[cfg(windows)]
            if run.is_err() && !f.installed && f.was_readonly {
                restore_readonly(&f.target);
            }
        }
    }
    if run.is_ok() {
        for p in &touched_parents {
            cleanup_restore_temps(p);
        }
    }
    if run.is_err() && rollback_error.is_none() {
        for d in created_dirs.iter().rev() { let _ = std::fs::remove_dir(d); }
    }
    if let Some(e) = rollback_error {
        return Err(Error::new(ErrorCode::Io, format!("restore failed and rollback needs recovery: {e}")));
    }
    run?;
    let mut moved_asides: Vec<String> = aside_ops
        .iter()
        .filter(|a| a.moved)
        .map(|a| a.aside.display().to_string())
        .chain(
            files
                .iter()
                .filter(|f| f.keep_aside && f.moved)
                .map(|f| f.original.display().to_string()),
        )
        .collect();
    moved_asides.sort();
    Ok(moved_asides)
}

/// Refuses (GameRunning) while the game runs; backs up the current saves and Kiln's world records first (reason restore).
pub fn restore(dirs: &DataDirs, install: &GameInstall, backup_id: &str) -> Result<()> {
    restore_to(dirs, install, &backup_dirs(install)?, backup_id)
}

pub fn delete(dirs: &DataDirs, install: &GameInstall, backup_id: &str) -> Result<()> {
    let _lock = backup_lock(dirs, install)?;
    let (dir, _) = find_backup(dirs, install, backup_id)?;
    std::fs::remove_dir_all(dir)?;
    Ok(())
}

// ---- a dedicated server's backups before a start without Kiln's mods (0.2.0-dev.32.9) ----
//
// A dedicated server that starts its world without Kiln's mods (policy verified-only on a build Kiln has not verified,
// Kiln idle, Kiln's proxy gone: server::backup::without_mods) drops the blocks and items mods added to the world as it
// loads and makes that final at its next save, as a client does (0.2.0-dev.32.8). Its start (the launcher's, `kilnctl
// run`, `kilnctl supervise`) backs the world up first, with the client's code: the same manifest, the same KEEP and the
// same restore, kept in a set of its own beside the server's other backups.

/// `starts.json` in a backup set. Old sets have only the last server start with mods.
const SERVER_STARTS: &str = "starts.json";

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ServerStarts {
    #[serde(default)]
    last_with_mods: Option<String>,
    #[serde(default)]
    first_without_mods: Option<String>,
    #[serde(default)]
    awaiting_first: bool,
}

/// The folder of a dedicated server's backups before a start without Kiln's mods: `<backup dir>/<server id>-before-mods-off/`,
/// beside its tarballs (kilnctl's `backup_dir`, `<server>.backups` by default; one backup dir may serve several servers).
pub fn server_store_dir(backup_dir: &Path, server_id: &str) -> PathBuf {
    backup_dir.join(format!("{server_id}-before-mods-off"))
}

/// What a server's backup copies and its restore puts back: the savegame folder (`enshrouded_server.json`
/// `saveDirectory`, all of it, label `savegame`) and Kiln's records of the server's worlds under `<server>/kiln/data`,
/// the four folders and labels of a client's ([`kiln_world_dirs`]). Every folder is listed whether it is there or not,
/// so a restore puts back one deleted since.
pub fn server_backup_dirs(server: &Path, savegame: &Path) -> Vec<SaveDir> {
    let data = server.join(crate::paths::game::DATA);
    let mut out = vec![SaveDir { label: "savegame".into(), path: savegame.to_path_buf(), steam_id: None, recursive: true }];
    for (label, path, recursive) in [("kiln-worlds", data.join("worlds"), true),
        ("kiln-worldtables", data.join("worldtables").join("worlds"), false),
        ("kiln-build-regions", data.join("kiln.build").join("regions"), false), ("kiln-terrain", data.join("kiln.terrain"), true)]
    {
        out.push(SaveDir { label: label.into(), path, steam_id: None, recursive });
    }
    out
}

/// A server id or kilnctl instance name names a folder here: `[A-Za-z0-9_-]`, 1 to 64 of them.
fn check_server_id(id: &str) -> Result<()> {
    if id.is_empty() || id.len() > 64 || !id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_') {
        return Err(Error::invalid(format!("not a server id: {id:?}")));
    }
    Ok(())
}

fn server_store<'a>(backup_dir: &Path, server_id: &'a str) -> Store<'a> {
    let dir = server_store_dir(backup_dir, server_id);
    let starts: ServerStarts = std::fs::read_to_string(dir.join(SERVER_STARTS)).ok()
        .and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
    Store { write: dir.clone(), roots: vec![dir], game_roots: Vec::new(), game_id: server_id, profile: None, kiln_root: None,
            world_files_root: None, omit_world_files: false, pin_since: starts.last_with_mods }
}

/// One backup, restore or (0.2.0-dev.32.37) world reset of a server's save at a time (server::reset takes it too).
pub fn server_lock(backup_dir: &Path, server_id: &str) -> Result<crate::state::HeldLock> {
    server_lock_within(backup_dir, server_id, std::time::Duration::ZERO)
}

/// How long a start waits for [`server_lock`]: a backup has it for a moment ([`server_backup_lock`]), and a start that is
/// refused is not tried again by systemd.
const START_WAIT: std::time::Duration = std::time::Duration::from_secs(2);

fn server_lock_within(backup_dir: &Path, server_id: &str, wait: std::time::Duration) -> Result<crate::state::HeldLock> {
    crate::state::lock_file(&server_store_dir(backup_dir, server_id).join(".lock"), wait, &|| false,
        "a backup or restore of this server's save is already in progress; wait for it to finish")
}

/// What a tarball backup holds while it reads a server's save and `kiln/data`, stopped or running: the shared
/// `.world.lock`, so no restore, world reset or settling of a cut restore moves the world meanwhile. [`server_lock`] only
/// for a moment before (a restore by an older Kiln holds no other): a start takes it, and a server that crashed is to come
/// back while its backup is still being written. [`ErrorCode::Busy`]: one of those is at work. None: no lock can be made
/// there (a share without locks, files of another user), and the backup is made as before there were any.
pub fn server_backup_lock(backup_dir: &Path, server_id: &str) -> Result<Option<crate::state::HeldLock>> {
    let unless_busy = |lock: Result<crate::state::HeldLock>| match lock {
        Ok(l) => Ok(Some(l)),
        Err(e) if e.code == ErrorCode::Busy => Err(e),
        Err(_) => Ok(None),
    };
    let _moment = unless_busy(server_lock(backup_dir, server_id))?;
    unless_busy(crate::state::lock_file_shared(&server_store_dir(backup_dir, server_id).join(".world.lock"),
        std::time::Duration::ZERO, &|| false,
        "a restore or reset of this server's save is already in progress; wait for it to finish"))
}

/// Exclusive lock held while a restore, world reset, or cut-restore recovery moves or replaces a server's world files.
/// Acquired after [`server_lock`] and before [`new_build_lock`].
pub fn server_world_write_lock(backup_dir: &Path, server_id: &str) -> Result<crate::state::HeldLock> {
    crate::state::lock_file(&server_store_dir(backup_dir, server_id).join(".world.lock"), std::time::Duration::ZERO, &|| false,
        "a backup or restore of this server's save is already in progress; wait for it to finish")
}

/// What [`backup_server_before_start`] did.
#[derive(Debug)]
pub struct ServerStartBackup {
    /// The backup that holds the world as it is now: a new one, or the newest one when nothing changed since it.
    pub backup: SaveBackup,
    /// Its folder.
    pub folder: PathBuf,
    /// False: the save and Kiln's world records are byte for byte those of the newest start backup, so no copy was made
    /// (a restart loop, a crash before the world saved: no new copy pushes an older one out).
    pub made: bool,
    /// Removing backups past KEEP failed (the start goes on: the world is backed up); why.
    pub prune_error: Option<String>,
}

/// The newest start backup of a set when `saves` hold exactly its files now: the same folders, paths, sizes and sha256
/// (sizes first, then each live and archived file read once). None when anything differs or cannot be read, and when that backup is from
/// before the server last started with Kiln's mods: this run of starts without them makes its own first copy, the one
/// [`prune_in`] pins.
fn unchanged_since_last(store: &Store<'_>, saves: &[SaveDir]) -> Option<(PathBuf, BackupManifest)> {
    let (dir, m) = backups_in(store).into_iter().find(|(_, m)| m.backup.reason == BackupReason::Launch)?;
    let starts = crate::util::read_json::<ServerStarts>(&store.write.join(SERVER_STARTS)).ok()?.unwrap_or_default();
    if starts.awaiting_first || (starts.first_without_mods.is_none() && m.backup.created.as_str() < store.pin_since.as_deref().unwrap_or("")) {
        return None;
    }
    let wf_was = m.world_files.as_ref()?;
    let mut now = Vec::new();
    for d in saves {
        for (rel, src) in files_of(d).ok()? {
            now.push((d.label.clone(), rel, src));
        }
    }
    for (label, rel, src) in collect_world_files(store.kiln_root, saves, None, false).ok()? {
        now.push((label, rel, src));
    }
    let mut was: Vec<&BackupEntry> = m.entries.iter().chain(wf_was.iter()).collect();
    if now.len() != was.len() {
        return None;
    }
    now.sort();
    was.sort_by(|a, b| (&a.dir, &a.rel).cmp(&(&b.dir, &b.rel)));
    for ((label, rel, src), e) in now.iter().zip(&was) {
        if *label != e.dir || *rel != e.rel || std::fs::metadata(src).ok()?.len() != e.size {
            return None;
        }
    }
    for ((label, rel, src), e) in now.iter().zip(&was) {
        // A manifest cannot replace a missing or damaged copy. Check both
        // sides against it before telling a server it can reuse that copy.
        let archived = dir.join(label).join(rel);
        if !hash::sha256_file(src).ok()?.0.eq_ignore_ascii_case(&e.sha256)
            || !hash::sha256_file(&archived).ok()?.0.eq_ignore_ascii_case(&e.sha256) {
            return None;
        }
    }
    Some((dir, m))
}

/// Before a start of the server whose world loads without Kiln's mods (`without` says why): copies `saves`
/// ([`server_backup_dirs`]) into the server's set (reason launch, with why), then keeps KEEP automatic backups there with
/// the first one of this run of starts without mods pinned ([`prune_in`]). A world byte for byte the one of the set's
/// newest start backup is not copied again (restart loops). None when there is nothing to copy (no world yet). An error
/// is a backup that could not be made; a failed pruning after it is not one ([`ServerStartBackup::prune_error`]).
pub fn backup_server_before_start(backup_dir: &Path, server_id: &str, saves: &[SaveDir], without: WithoutMods)
    -> Result<Option<ServerStartBackup>> {
    check_server_id(server_id)?;
    // a folder that cannot be read counts as one with files: the backup says why it failed
    if !saves.iter().any(|d| files_of(d).map_or(true, |f| !f.is_empty())) {
        return Ok(None);
    }
    let _lock = server_lock_within(backup_dir, server_id, START_WAIT)?;
    let store = server_store(backup_dir, server_id);
    if let Some((folder, m)) = unchanged_since_last(&store, saves) {
        return Ok(Some(ServerStartBackup { backup: m.backup, folder, made: false, prune_error: None }));
    }
    let backup = backup_into(&store, saves, BackupReason::Launch, None, None, Some(without))?;
    let prune_error = prune_in(&store, Some(&backup.id)).err().map(|e| e.message);
    let folder = store.write.join(&backup.id);
    Ok(Some(ServerStartBackup { backup, folder, made: true, prune_error }))
}

/// A start of the server with Kiln's mods: remembered in its set (only when it has one), so the next start without
/// them pins its own first backup instead of an older run's ([`prune_in`]). [`ErrorCode::Busy`] while a backup or a
/// restore of the set runs: a start then (a systemd restart during a restore) must not load half-replaced files.
pub fn note_server_start_with_mods(backup_dir: &Path, server_id: &str) -> Result<()> {
    check_server_id(server_id)?;
    let dir = server_store_dir(backup_dir, server_id);
    if !dir.is_dir() {
        return Ok(());
    }
    let _lock = server_lock_within(backup_dir, server_id, START_WAIT)?;
    write_json(&dir.join(SERVER_STARTS), &ServerStarts {
        last_with_mods: Some(rfc3339(SystemTime::now())),
        first_without_mods: None,
        awaiting_first: true,
    })
}

/// The server's backups before starts without Kiln's mods (and before restores of them), newest first, with their folders.
pub fn server_backups(backup_dir: &Path, server_id: &str) -> Vec<(PathBuf, SaveBackup)> {
    backups_in(&server_store(backup_dir, server_id)).into_iter().map(|(dir, m)| (dir, m.backup)).collect()
}

/// Restores one of them over `saves` ([`server_backup_dirs`]); the caller checked that the server is stopped. Every path
/// and file is checked first, what it replaces is backed up into the same set (reason restore, returned), and the files
/// are replaced all together or not at all, as a client's restore. Only the backup's files are written: a file the
/// backup does not have stays.
/// `stopped` is asked again once the set's lock is held (a start takes it too, [`backup_server_before_start`],
/// [`note_server_start_with_mods`]): a server that started since the caller's check is not written under.
pub fn restore_server(backup_dir: &Path, server_id: &str, saves: &[SaveDir], backup_id: &str, stopped: &dyn Fn() -> Result<()>)
    -> Result<SaveBackup> {
    restore_server_outcome(backup_dir, server_id, saves, backup_id, stopped).map(|o| o.before)
}

/// Like [`restore_server`], also reporting whether the restored backup omitted `worldFiles`.
pub fn restore_server_outcome(backup_dir: &Path, server_id: &str, saves: &[SaveDir], backup_id: &str, stopped: &dyn Fn() -> Result<()>)
    -> Result<RestoreOutcome> {
    check_server_id(server_id)?;
    if !server_store_dir(backup_dir, server_id).is_dir() {
        return Err(Error::not_found(format!("no save backup {backup_id} for {server_id}")));
    }
    let _lock = server_lock(backup_dir, server_id)?;
    let _world = server_world_write_lock(backup_dir, server_id)?;
    let server_dir = saves.iter().find(|d| d.label == "kiln-worlds")
        .and_then(|d| d.path.parent()?.parent()?.parent());
    let _core = match server_dir {
        Some(s) => new_build_lock(s)?,
        None => None,
    };
    stopped()?;
    restore_in(&server_store(backup_dir, server_id), saves, backup_id)
}

// ---- Kiln's core's backups before a new game version's first start (0.2.0-dev.32.14) ----
//
// The core copies the save folders and Kiln's world records at the first start of a game build it has no verified record
// of, before any hook (native/core/src/save_backup.h): a client's launcher start and Steam Play start alike, a dedicated
// server whoever started it. It writes this module's manifest (format 1, the same labels, reason launch, `newBuild`) into
// the game folder; a client's Backups list has them ([`client_store`]'s game root), a server's Backups page too
// ([`server_new_build_backups`]), and both restore them with [`restore_in`].

/// `<game>/kiln/backups/new-build/`: Kiln's core's backups before a new game version's first start, in the game (or
/// server) folder; `builds/<exe sha256>.json` there are its markers (a build backed up once), no backups.
pub fn new_build_dir(game: &Path) -> PathBuf {
    game.join(crate::paths::game::NEW_BUILD_BACKUPS)
}

/// `<game>/kiln/backups/new-build/.lock`, held by a client's restore (the server's: [`restore_server_new_build`]): the core
/// backs up nothing while it is held (a game started meanwhile backs up at its next start), and holds it itself from listing
/// the saves to the finished copy (native/core/src/save_backup.cpp FolderLock: the whole file, as `File::try_lock`). Busy:
/// refused. None for a game folder without Kiln, or one where the lock file cannot be made (no core backup there either).
pub(crate) fn new_build_lock(game: &Path) -> Result<Option<crate::state::HeldLock>> {
    if !game.join(crate::paths::game::KILN).is_dir() {
        return Ok(None);
    }
    match crate::state::lock_file(&new_build_dir(game).join(".lock"), std::time::Duration::ZERO, &|| false,
        "Kiln is backing up this game's saves before a new game version's first start; wait until the game has started, then try again") {
        Ok(l) => Ok(Some(l)),
        Err(e) if e.code == ErrorCode::Busy => Err(e),
        Err(_) => Ok(None),
    }
}

fn new_build_server_store(server: &Path) -> Store<'static> {
    let dir = new_build_dir(server);
    Store { write: dir.clone(), roots: Vec::new(), game_roots: vec![dir], game_id: "server", profile: None, kiln_root: None,
            world_files_root: None, omit_world_files: false, pin_since: None }
}

/// A dedicated server's backups by Kiln's core before a new game version's first start (and before restores of them),
/// newest first, with their folders.
pub fn server_new_build_backups(server: &Path) -> Vec<(PathBuf, SaveBackup)> {
    backups_in(&new_build_server_store(server)).into_iter().map(|(dir, m)| (dir, m.backup)).collect()
}

/// Restores one of them over `saves` ([`server_backup_dirs`]) as [`restore_server`] restores a backup before a start
/// without Kiln's mods: every path and file checked first, what it replaces backed up into the same folder (reason
/// restore, returned), the files replaced all together or not at all; `stopped` asked again under the folder's lock.
pub fn restore_server_new_build(server: &Path, saves: &[SaveDir], backup_id: &str, stopped: &dyn Fn() -> Result<()>) -> Result<SaveBackup> {
    restore_server_new_build_outcome(server, saves, backup_id, stopped).map(|o| o.before)
}

/// Like [`restore_server_new_build`], also reporting whether the restored backup omitted `worldFiles`.
pub fn restore_server_new_build_outcome(server: &Path, saves: &[SaveDir], backup_id: &str, stopped: &dyn Fn() -> Result<()>) -> Result<RestoreOutcome> {
    let dir = new_build_dir(server);
    if !dir.is_dir() {
        return Err(Error::not_found(format!("no save backup {backup_id} in {}", dir.display())));
    }
    let _lock = crate::state::lock_file(&dir.join(".lock"), std::time::Duration::ZERO, &|| false,
        "a restore of this server's save is already in progress; wait for it to finish")?;
    stopped()?;
    restore_in(&new_build_server_store(server), saves, backup_id)
}

/// The Save Editor's Tauri commands (upstream src-tauri/src/main.rs), ported.
pub mod editor {
    use crate::{Error, ErrorCode, Result};
    use serde::{Deserialize, Serialize};
    use std::path::{Path, PathBuf};
    use std::time::UNIX_EPOCH;

    #[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
    #[serde(rename_all = "camelCase")]
    pub struct EditorSaveFile {
        pub path: String,
        pub file: String,
        /// ms since the epoch
        pub modified: f64,
    }

    #[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
    #[serde(rename_all = "camelCase")]
    pub struct EditorFileInfo {
        pub modified: f64,
    }

    #[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
    #[serde(rename_all = "camelCase")]
    pub struct EditorBackup {
        /// "game" (remote/backup) | "folder" (the editor's backups)
        pub kind: String,
        pub label: String,
        pub path: String,
        pub modified: f64,
        /// "matching" for this save; "legacy" for older backups whose origin is unknown.
        #[serde(default)]
        pub group: String,
        #[serde(default)]
        pub source: Option<EditorBackupSource>,
    }

    /// Canonical save folder and file, not just a basename shared by multiple accounts/installations.
    #[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
    #[serde(rename_all = "camelCase")]
    pub struct EditorBackupSource {
        pub folder: String,
        pub file: String,
    }

    const EDITOR_BACKUP_JSON: &str = "editor-backup.json";

    #[derive(Serialize, Deserialize)]
    struct EditorBackupManifest {
        source: EditorBackupSource,
    }

    pub(super) fn target_path(path: &Path) -> Result<PathBuf> {
        match std::fs::canonicalize(path) {
            Ok(p) => Ok(p),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                let absolute = std::path::absolute(path)?;
                let parent = absolute.parent().ok_or_else(|| Error::invalid("save has no parent folder"))?;
                Ok(std::fs::canonicalize(parent)?.join(absolute.file_name().ok_or_else(|| Error::invalid("save has no file name"))?))
            }
            Err(e) => Err(e.into()),
        }
    }

    fn source_identity(path: &Path) -> Result<EditorBackupSource> {
        // A launcher's manifest can outlive the original install. Its recorded absolute origin still identifies
        // it; do not require that another account's save folder still exists just to filter that backup out.
        let p = match target_path(path) {
            Ok(p) => p,
            Err(e) if e.code == ErrorCode::NotFound => std::path::absolute(path)?,
            Err(e) => return Err(e),
        };
        let folder = p.parent().ok_or_else(|| Error::invalid("save has no parent folder"))?.to_string_lossy().into_owned();
        let file = p.file_name().ok_or_else(|| Error::invalid("save has no file name"))?.to_string_lossy().into_owned();
        // Canonicalization expands short names and resolves case. Do not lowercase: Windows also supports
        // case-sensitive folders. Reuse the common verbatim-path rules for the persisted spelling.
        let folder = if cfg!(windows) { crate::winpath::plain_path(&folder).into_owned() } else { folder };
        Ok(EditorBackupSource { folder, file })
    }

    fn live_source(source: EditorBackupSource) -> Result<Option<EditorBackupSource>> {
        let path = Path::new(&source.folder).join(&source.file);
        match std::fs::metadata(&path) {
            Ok(md) if md.is_file() => source_identity(&path).map(Some),
            Ok(_) => Ok(None),
            // A move or rename loses the absolute origin, not the recovery copy. Never infer a new match.
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e.into()),
        }
    }

    fn same_source(a: &EditorBackupSource, b: &EditorBackupSource) -> Result<bool> {
        if a == b { return Ok(true); }
        #[cfg(windows)]
        {
            use std::os::windows::io::AsRawHandle;
            use windows_sys::Win32::Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle};
            let identity = |source: &EditorBackupSource| -> Result<Option<(u32, u64)>> {
                let path = Path::new(&source.folder).join(&source.file);
                let file = match std::fs::File::open(&path) {
                    Ok(file) => file,
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
                    Err(e) => return Err(e.into()),
                };
                let mut info = std::mem::MaybeUninit::<BY_HANDLE_FILE_INFORMATION>::uninit();
                // SAFETY: the handle is open and info has the required size.
                if unsafe { GetFileInformationByHandle(file.as_raw_handle(), info.as_mut_ptr()) } == 0 {
                    return Err(std::io::Error::last_os_error().into());
                }
                // SAFETY: the successful call initialized info.
                let info = unsafe { info.assume_init() };
                Ok(Some((info.dwVolumeSerialNumber, u64::from(info.nFileIndexHigh) << 32 | u64::from(info.nFileIndexLow))))
            };
            // Canonical UNC and drive names can still name the very same file. Compare live filesystem
            // identity, never contents (two different characters can have identical save bytes).
            return Ok(matches!((identity(a)?, identity(b)?), (Some(a), Some(b)) if a == b));
        }
        #[cfg(not(windows))]
        Ok(false)
    }

    /// The sidecar stays after unlocking: deleting it would let a third caller lock a different inode. Unlocked when it is
    /// dropped ([`crate::util::LockedFile`]): a program another thread starts meanwhile holds a copy of the file until its
    /// exec, and with a lock that only closes, the next save or restore read "already in progress".
    pub(super) fn lock_target(path: &Path) -> Result<crate::util::LockedFile> {
        let name = path.file_name().ok_or_else(|| Error::invalid("save has no file name"))?.to_string_lossy();
        let lock = path.with_file_name(format!(".{name}.kiln-editor-lock"));
        let file = std::fs::OpenOptions::new().read(true).write(true).create(true).truncate(false).open(&lock)?;
        match file.try_lock() {
            Ok(()) => Ok(crate::util::LockedFile(file)),
            Err(std::fs::TryLockError::WouldBlock) => Err(Error::new(ErrorCode::Busy, "a save or restore is already in progress for this file; wait for it to finish")),
            Err(std::fs::TryLockError::Error(e)) => Err(e.into()),
        }
    }

    fn modified_ms(p: &Path) -> f64 {
        std::fs::metadata(p)
            .and_then(|m| m.modified())
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as f64)
            .unwrap_or(0.0)
    }

    fn is_save(path: &str) -> Result<PathBuf> {
        let p = PathBuf::from(path);
        match p.extension().and_then(|e| e.to_str()) {
            Some(e) if e.eq_ignore_ascii_case("ksd") => Ok(p),
            _ => Err(Error::invalid("only .ksd files can be read or written")),
        }
    }

    pub(super) fn is_character_file(name: &str) -> bool {
        name.len() > 13
            && name.starts_with("character")
            && name.ends_with(".ksd")
            && name[9..name.len() - 4].bytes().all(|c| c.is_ascii_digit())
    }

    /// `characterN.ksd` in every Steam user's `1203620/remote/` (all Steam roots: native, Flatpak, Snap, Windows).
    pub fn list_saves_in(roots: &[crate::steam::SteamRoot]) -> Vec<EditorSaveFile> {
        let mut out = Vec::new();
        for r in roots {
            let mut users: Vec<PathBuf> = std::fs::read_dir(r.path.join("userdata")).into_iter().flatten().flatten().map(|e| e.path()).collect();
            users.sort();
            for u in users {
                let dir = u.join(crate::CLIENT_APP_ID.to_string()).join("remote");
                let mut files: Vec<PathBuf> = std::fs::read_dir(&dir).into_iter().flatten().flatten().map(|e| e.path()).collect();
                files.sort();
                for f in files {
                    let name = f.file_name().unwrap_or_default().to_string_lossy().into_owned();
                    if is_character_file(&name) {
                        out.push(EditorSaveFile { path: f.display().to_string(), file: name, modified: modified_ms(&f) });
                    }
                }
            }
        }
        out
    }

    pub fn list_saves() -> Result<Vec<EditorSaveFile>> {
        Ok(list_saves_in(&crate::steam::roots().unwrap_or_default()))
    }

    pub fn file_info(path: &str) -> Result<EditorFileInfo> {
        Ok(EditorFileInfo { modified: modified_ms(Path::new(path)) })
    }

    /// Only `.ksd` files.
    pub fn read_file(path: &str) -> Result<Vec<u8>> {
        Ok(std::fs::read(is_save(path)?)?)
    }

    #[cfg(feature = "saves")]
    pub fn zstd_decompress(data: &[u8]) -> Result<Vec<u8>> {
        zstd::stream::decode_all(data).map_err(|e| Error::new(ErrorCode::Parse, format!("zstd: {e}")))
    }

    #[cfg(feature = "saves")]
    pub fn zstd_compress(data: &[u8]) -> Result<Vec<u8>> {
        zstd::bulk::compress(data, 19).map_err(|e| Error::new(ErrorCode::Internal, format!("zstd: {e}")))
    }

    #[cfg(not(feature = "saves"))]
    pub fn zstd_decompress(data: &[u8]) -> Result<Vec<u8>> {
        let _ = data;
        Err(Error::new(ErrorCode::Unsupported, "zstd needs kiln-manage's \"saves\" feature"))
    }

    #[cfg(not(feature = "saves"))]
    pub fn zstd_compress(data: &[u8]) -> Result<Vec<u8>> {
        let _ = data;
        Err(Error::new(ErrorCode::Unsupported, "zstd needs kiln-manage's \"saves\" feature"))
    }

    /// Any `enshrouded.exe` process (the editor does not know which install a save belongs to).
    pub fn game_running() -> Result<bool> {
        #[cfg(test)]
        if tests::configured() { return Ok(false); }
        Ok(crate::proc::list()?.iter().any(|p| {
            p.name.eq_ignore_ascii_case("enshrouded.exe")
                || p.exe.as_deref().and_then(|e| e.file_name()).is_some_and(|n| n.eq_ignore_ascii_case("enshrouded.exe"))
        }))
    }

    /// The editor's backups: `<data>/backups/editor` (Windows: `%USERPROFILE%\Documents\Enshrouded-Backups\editor`, as
    /// the Save Editor keeps them).
    pub fn backups_dir() -> Result<PathBuf> {
        #[cfg(test)]
        if let Some(dir) = tests::backup_dir() { return Ok(dir); }
        if cfg!(windows)
            && let Some(home) = std::env::var_os("USERPROFILE")
        {
            return Ok(Path::new(&home).join("Documents").join("Enshrouded-Backups").join("editor"));
        }
        Ok(crate::paths::DataDirs::locate()?.backups().join("editor"))
    }

    fn backups_home() -> Result<PathBuf> {
        let r = backups_dir()?;
        Ok(r.parent().map(Path::to_path_buf).unwrap_or(r))
    }

    fn copy_dir(src: &Path, dst: &Path) -> std::io::Result<()> {
        std::fs::create_dir_all(dst)?;
        for e in std::fs::read_dir(src)?.flatten() {
            let t = dst.join(e.file_name());
            if e.path().is_dir() { copy_dir(&e.path(), &t)?; } else { std::fs::copy(e.path(), t)?; }
        }
        Ok(())
    }

    pub(super) fn make_backup(file: &Path) -> Result<PathBuf> {
        let secs = std::time::SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
        let base = backups_dir()?;
        crate::durable::ensure_dir(&base)?;
        let tag = crate::hash::hex(&crate::util::random_bytes::<16>()?);
        let name = format!("tauri-{secs}-{tag}");
        let partial = base.join(format!(".{name}.partial"));
        let dir = base.join(name);
        std::fs::create_dir(&partial)?;
        let run = || -> Result<()> {
            let name = file.file_name().ok_or_else(|| Error::invalid(format!("{}: no file name", file.display())))?;
            super::copy_verified(file, &partial.join(name))?;
            if let Some(parent) = file.parent() {
                let b = parent.join("backup");
                if b.is_dir() { copy_dir(&b, &partial.join("backup"))?; }
            }
            let manifest = EditorBackupManifest { source: source_identity(file)? };
            crate::durable::replace(&partial.join(EDITOR_BACKUP_JSON), &serde_json::to_vec(&manifest)?)?;
            crate::durable::flush_contents(&partial)?;
            crate::durable::rename_dir(&partial, &dir)
        };
        run().inspect_err(|_| { let _ = std::fs::remove_dir_all(&partial); })?;
        Ok(dir)
    }

    pub fn backup_file(path: &str) -> Result<String> {
        let p = target_path(&is_save(path)?)?;
        let _lock = lock_target(&p)?;
        make_backup(&p).map(|d| d.display().to_string())
    }

    fn running_refusal(what: &str) -> Error {
        Error::new(ErrorCode::GameRunning, format!("quit Enshrouded before {what}"))
    }

    /// Backs up first; refuses while the game runs.
    pub fn write_save(path: &str, data: &[u8]) -> Result<()> {
        if crate::proc::for_change(game_running())? {
            return Err(running_refusal("saving"));
        }
        let p = target_path(&is_save(path)?)?;
        let _lock = lock_target(&p)?;
        #[cfg(test)]
        tests::before_change();
        if data.len() < 0x30 || &data[..4] != b"SV2C" {
            return Err(Error::invalid("not a save (SV2C header missing)"));
        }
        if p.is_file() {
            // Kiln: a changed look must be one the game draws without a mod (saves/editor_look.rs)
            super::editor_look::check_write(&std::fs::read(&p)?, data)?;
            make_backup(&p)?;
        }
        replace_save(&p, data, None)
    }

    /// Resolve editor identity or the launcher's existing manifest; absent metadata means legacy, not a match.
    fn backup_source(path: &Path, home: &Path) -> Result<Option<EditorBackupSource>> {
        for dir in path.ancestors().skip(1).take_while(|d| d.starts_with(home)) {
            if let Some(m) = crate::util::read_json::<EditorBackupManifest>(&dir.join(EDITOR_BACKUP_JSON))? {
                // This manifest describes only the top-level save, not every other slot copied from backup/.
                if path.parent() != Some(dir) || !path.file_name().is_some_and(|file| crate::winpath::same_folder(Path::new(file), Path::new(&m.source.file))) {
                    return Err(Error::new(ErrorCode::Refused, "this file is not the save identified by its backup manifest"));
                }
                return live_source(m.source);
            }
            if let Some(m) = crate::util::read_json::<super::BackupManifest>(&dir.join(super::BACKUP_JSON))? {
                let rel = path.strip_prefix(dir).map_err(|_| Error::invalid("backup path outside its manifest"))?;
                for entry in m.entries {
                    if Path::new(&entry.dir).join(&entry.rel) == rel {
                        let path = Path::new(&entry.source);
                        return live_source(EditorBackupSource {
                            folder: path.parent().unwrap_or_else(|| Path::new("")).to_string_lossy().into_owned(),
                            file: path.file_name().unwrap_or_default().to_string_lossy().into_owned(),
                        });
                    }
                }
                return Err(Error::new(ErrorCode::Refused, "backup has no source entry in its manifest"));
            }
        }
        Ok(None)
    }

    /// A backup that cannot be read or identified (a damaged manifest, a file its manifest does not list, a folder that
    /// cannot be read) is left out of the list: it never hides the others, as the list did before origins were read
    /// (restore_backup still refuses such a file on its own).
    fn collect(dir: &Path, home: &Path, base: &str, source: &EditorBackupSource, depth: u32, out: &mut Vec<EditorBackup>) {
        let Ok(rd) = std::fs::read_dir(dir) else { return };
        for e in rd.flatten() {
            let p = e.path();
            // Do not follow links out of the backup tree or offer an incomplete new backup as legacy.
            let Ok(ft) = e.file_type() else { continue };
            if ft.is_dir() {
                if depth > 0 && !e.file_name().to_string_lossy().ends_with(".partial") {
                    collect(&p, home, base, source, depth - 1, out);
                }
            } else if ft.is_file() && e.file_name().to_string_lossy().eq_ignore_ascii_case(base) {
                let Ok(identity) = backup_source(&p, home) else { continue };
                if let Some(identity) = &identity {
                    if !same_source(identity, source).unwrap_or(false) { continue; }
                }
                let label = p.parent().and_then(|d| d.strip_prefix(home).ok()).map(|r| r.display().to_string()).unwrap_or_default();
                out.push(EditorBackup {
                    kind: "folder".into(), label, path: p.display().to_string(), modified: modified_ms(&p),
                    group: if identity.is_some() { "matching" } else { "legacy" }.into(), source: identity,
                });
            }
        }
    }

    /// Existing array shape; matching backups first, then older backups (origin unknown), never mixed together.
    pub fn list_backups(target: &str) -> Result<Vec<EditorBackup>> {
        let t = target_path(&is_save(target)?)?;
        let source = source_identity(&t)?;
        let base = t.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        let mut out = Vec::new();
        if let Some(dir) = t.parent() {
            for e in std::fs::read_dir(dir.join("backup")).into_iter().flatten().flatten() {
                let n = e.file_name().to_string_lossy().into_owned();
                if n.starts_with(&format!("{base}.backup-")) && e.file_type()?.is_file() {
                    out.push(EditorBackup {
                        kind: "game".into(), label: n, path: e.path().display().to_string(), modified: modified_ms(&e.path()),
                        group: "matching".into(), source: Some(source.clone()),
                    });
                }
            }
        }
        let home = backups_home()?;
        // Includes a launcher's backups/saves/<install>/<backup>/<source>/<file> layout.
        collect(&home, &home, &base, &source, 4, &mut out);
        out.sort_by(|a, b| (a.group == "legacy").cmp(&(b.group == "legacy"))
            .then_with(|| b.modified.partial_cmp(&a.modified).unwrap_or(std::cmp::Ordering::Equal)));
        Ok(out)
    }

    /// Stage next to the target, flush and verify it, then replace the name without ever deleting the old file first.
    pub(super) fn replace_save(target: &Path, data: &[u8], copy: Option<&Path>) -> Result<()> {
        use std::io::Write;
        let tag = crate::hash::hex(&crate::util::random_bytes::<16>()?);
        let name = target.file_name().ok_or_else(|| Error::invalid("save has no file name"))?.to_string_lossy();
        let tmp = target.with_file_name(format!(".{name}.{tag}.kiln-tmp"));
        let mut file = std::fs::OpenOptions::new().write(true).create_new(true).open(&tmp)?;
        let staged = (|| -> Result<()> {
            #[cfg(test)]
            {
                if copy.is_some() { tests::fail_step(tests::Fault::Copy, &tmp)?; }
                tests::fail_step(tests::Fault::Write, &tmp)?;
            }
            match copy {
                Some(src) => { std::io::copy(&mut std::fs::File::open(src)?, &mut file)?; }
                None => file.write_all(data)?,
            }
            Ok(())
        })();
        drop(file);
        let commit = || -> Result<()> {
            staged?;
            #[cfg(test)]
            {
                if tests::corrupt() { std::fs::write(&tmp, b"SV2Cdamaged")?; }
                tests::fail_step(tests::Fault::Flush, &tmp)?;
            }
            crate::durable::flush_file(&tmp)?;
            let (got, size) = crate::hash::sha256_file(&tmp)?;
            if size != data.len() as u64 || got != crate::hash::sha256_hex(data) {
                return Err(Error::new(ErrorCode::HashMismatch, "the staged save differs; the original save has not been changed"));
            }
            #[cfg(test)]
            tests::fail_step(tests::Fault::Rename, &tmp)?;
            #[cfg(windows)]
            {
                use windows_sys::Win32::Storage::FileSystem::{MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH};
                let (src, dst) = (crate::util::win32_path(&tmp)?, crate::util::win32_path(target)?);
                // SAFETY: both are valid NUL-terminated UTF-16 names for the duration of this call.
                // No COPY_ALLOWED: source and target are on the same volume, with NTFS atomic replace semantics.
                if unsafe { MoveFileExW(src.as_ptr(), dst.as_ptr(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) } == 0 {
                    return Err(crate::util::io_at(target, "replacing save")(std::io::Error::last_os_error()));
                }
            }
            #[cfg(not(windows))]
            crate::util::rename_replace(&tmp, target)?;
            if let Some(parent) = target.parent() { crate::durable::flush_dir(parent)?; }
            Ok(())
        };
        commit().inspect_err(|_| { let _ = std::fs::remove_file(&tmp); })
    }

    pub fn restore_backup(src: &str, target: &str) -> Result<()> {
        if crate::proc::for_change(game_running())? {
            return Err(running_refusal("restoring"));
        }
        let t = target_path(&is_save(target)?)?;
        let _lock = lock_target(&t)?;
        #[cfg(test)]
        tests::before_change();
        let s = std::fs::canonicalize(src)?;
        let home = backups_home()?;
        let game_backups = t.parent().map(|d| d.join("backup")).unwrap_or_default();
        let under = |dir: &Path| std::fs::canonicalize(dir).is_ok_and(|dir| s.starts_with(dir));
        let in_home = under(&home);
        if !(in_home || under(&game_backups)) || !s.is_file() {
            return Err(Error::not_found("backup not found"));
        }
        let target_source = source_identity(&t)?;
        let origin = if in_home {
            backup_source(&s, &std::fs::canonicalize(&home)?)?
        } else {
            // The current folder supplies the identity of the game's rolling backups, but not of another slot's.
            let prefix = format!("{}.backup-", t.file_name().unwrap_or_default().to_string_lossy());
            if !s.file_name().unwrap_or_default().to_string_lossy().starts_with(&prefix) {
                return Err(Error::new(ErrorCode::Refused, "this game backup belongs to a different save file"));
            }
            Some(target_source.clone())
        };
        if let Some(origin) = origin {
            if !same_source(&origin, &target_source)? {
                return Err(Error::new(ErrorCode::Refused, "this backup belongs to a different save folder or file"));
            }
        }
        let data = std::fs::read(&s)?;
        if data.len() < 4 || &data[..4] != b"SV2C" {
            return Err(Error::invalid("the backup is not a save (SV2C header missing)"));
        }
        if t.is_file() {
            make_backup(&t)?;
        }
        replace_save(&t, &data, Some(&s))
    }

    #[cfg(test)]
    pub(super) mod tests {
        use super::*;

        use std::cell::RefCell;
        use std::sync::{Arc, Barrier};
        use std::sync::atomic::{AtomicU64, Ordering};

        #[derive(Clone, Copy, Debug, PartialEq)]
        pub(super) enum Fault { Copy, Write, Flush, Rename, Corrupt }

        #[derive(Default)]
        struct TestIo {
            backups: Option<PathBuf>,
            fault: Option<Fault>,
            pause: Option<(Arc<Barrier>, Arc<Barrier>)>,
        }
        thread_local! { static IO: RefCell<TestIo> = RefCell::new(TestIo::default()); }
        pub(super) fn corrupt() -> bool { IO.with(|c| c.borrow().fault == Some(Fault::Corrupt)) }
        pub(super) fn configured() -> bool { IO.with(|c| c.borrow().backups.is_some()) }
        pub(super) fn backup_dir() -> Option<PathBuf> { IO.with(|c| c.borrow().backups.clone()) }
        pub(super) fn before_change() {
            let pause = IO.with(|c| c.borrow_mut().pause.take());
            if let Some((entered, resume)) = pause { entered.wait(); resume.wait(); }
        }
        pub(super) fn fail_step(step: Fault, path: &Path) -> Result<()> {
            if IO.with(|c| c.borrow().fault == Some(step)) {
                // A short write/copy must only damage a staging file, never the target.
                if matches!(step, Fault::Write | Fault::Copy) { std::fs::write(path, b"SV2Cpartial")?; }
                return Err(Error::new(ErrorCode::Io, format!("injected {step:?} failure")));
            }
            Ok(())
        }
        pub(in crate::saves) fn set_io(backups: PathBuf) { IO.with(|c| *c.borrow_mut() = TestIo { backups: Some(backups), ..Default::default() }); }

        struct Fixture { root: PathBuf, target: PathBuf, src: PathBuf }
        impl Fixture {
            fn new() -> Self {
                static NEXT: AtomicU64 = AtomicU64::new(0);
                let root = std::env::temp_dir().join(format!("kiln-editor-backups-{}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed)));
                let target = root.join("account-a/remote/character0.ksd");
                let src = root.join("backups/older/character0.ksd");
                for path in [&target, &src] { std::fs::create_dir_all(path.parent().unwrap()).unwrap(); }
                std::fs::write(&target, Self::bytes(1)).unwrap();
                std::fs::write(&src, Self::bytes(2)).unwrap();
                set_io(root.join("backups/editor"));
                Self { root, target, src }
            }
            fn bytes(value: u8) -> Vec<u8> { let mut b = vec![value; 128]; b[..4].copy_from_slice(b"SV2C"); b }
            fn restore(&self) -> Result<()> { restore_backup(self.src.to_str().unwrap(), self.target.to_str().unwrap()) }
            fn write(&self) -> Result<()> { write_save(self.target.to_str().unwrap(), &Self::bytes(3)) }
            fn backups(&self) -> Vec<EditorBackup> { list_backups(self.target.to_str().unwrap()).unwrap() }
            fn assert_original(&self) { assert_eq!(std::fs::read(&self.target).unwrap(), Self::bytes(1), "failed operation changed the original target"); }
            fn assert_no_staging(&self) {
                assert!(!std::fs::read_dir(self.target.parent().unwrap()).unwrap().flatten().any(|e| e.file_name().to_string_lossy().ends_with(".kiln-tmp")));
            }
        }
        impl Drop for Fixture {
            fn drop(&mut self) { IO.with(|c| *c.borrow_mut() = TestIo::default()); let _ = std::fs::remove_dir_all(&self.root); }
        }

        fn restore_failure(fault: Fault) {
            let f = Fixture::new();
            IO.with(|c| c.borrow_mut().fault = Some(fault));
            let result = f.restore();
            f.assert_original();
            assert!(result.is_err(), "{fault:?} failure was not exercised");
            f.assert_no_staging();
        }
        #[test] fn restore_copy_failure_keeps_original() { restore_failure(Fault::Copy); }
        #[test] fn restore_partial_write_keeps_original() { restore_failure(Fault::Write); }
        #[test] fn restore_flush_failure_keeps_original() { restore_failure(Fault::Flush); }
        #[test] fn restore_rename_failure_keeps_original() { restore_failure(Fault::Rename); }
        #[test] fn restore_verification_failure_keeps_original() { restore_failure(Fault::Corrupt); }

        #[test]
        fn restore_preserves_replaced_save() {
            let f = Fixture::new();
            f.restore().unwrap();
            assert_eq!(std::fs::read(&f.target).unwrap(), Fixture::bytes(2));
            assert!(f.backups().iter().any(|b| std::fs::read(&b.path).unwrap() == Fixture::bytes(1)));
            f.assert_no_staging();
        }

        #[test]
        fn save_flushes_before_replacement() {
            let f = Fixture::new();
            let (result, events) = crate::durable::recording(|| f.write());
            result.unwrap();
            let target = target_path(&f.target).unwrap();
            assert!(events.iter().any(|e| matches!(e, crate::durable::Event::File(p) if p.parent() == target.parent())), "no staged save flush: {events:?}");
            assert!(events.iter().any(|e| matches!(e, crate::durable::Event::Dir(p) if Some(p.as_path()) == target.parent())), "no save directory flush: {events:?}");
            let published = events.iter().position(|e| matches!(e, crate::durable::Event::Rename { to, .. } if to.parent() == backup_dir().as_deref())).unwrap();
            let staged = events.iter().position(|e| matches!(e, crate::durable::Event::File(p) if p.parent() == target.parent())).unwrap();
            assert!(published < staged, "save staged before its durable backup: {events:?}");
            assert!(events[..published].iter().any(|e| matches!(e, crate::durable::Event::File(p) if p.file_name() == target.file_name())), "backup contents not flushed before publication: {events:?}");
            assert_eq!(std::fs::read(&f.target).unwrap(), Fixture::bytes(3));
            f.assert_no_staging();
        }

        #[test]
        fn backups_separate_same_basename_and_label_legacy() {
            let f = Fixture::new();
            let a = backup_file(f.target.to_str().unwrap()).unwrap();
            let other = f.root.join("account-b/remote/character0.ksd");
            std::fs::create_dir_all(other.parent().unwrap()).unwrap();
            // Equal bytes are not proof of the same save or account.
            std::fs::write(&other, Fixture::bytes(1)).unwrap();
            let b = backup_file(other.to_str().unwrap()).unwrap();
            let list = serde_json::to_value(f.backups()).unwrap();
            let entries = list.as_array().unwrap();
            assert!(!entries.iter().any(|e| Path::new(e["path"].as_str().unwrap()).starts_with(&b)), "another account's backup was listed: {list}");
            let matching = entries.iter().find(|e| Path::new(e["path"].as_str().unwrap()).starts_with(&a)).unwrap();
            assert_eq!(matching["group"], "matching");
            assert_eq!(matching["source"]["file"], "character0.ksd");
            let legacy_path = std::fs::canonicalize(&f.src).unwrap();
            let legacy = entries.iter().find(|e| std::fs::canonicalize(e["path"].as_str().unwrap()).is_ok_and(|p| p == legacy_path)).unwrap();
            assert_eq!(legacy["group"], "legacy");
            assert!(legacy.get("groupLabel").is_none(), "headings are translated by the launcher");
            assert!(legacy["source"].is_null());
            assert_eq!(entries.last().unwrap()["group"], "legacy");
            // An old launcher still gets an array and every field it already consumes.
            for e in entries { for key in ["kind", "label", "path", "modified"] { assert!(e.get(key).is_some()); } }
            f.restore().unwrap(); // unidentified backups remain restorable
            let err = restore_backup(Path::new(&b).join("character0.ksd").to_str().unwrap(), f.target.to_str().unwrap()).unwrap_err();
            assert_eq!(err.code, ErrorCode::Refused);
        }

        #[test]
        fn launcher_backups_keep_known_origins_and_recover_missing_ones() {
            let f = Fixture::new();
            let add = |install: &str, source: &Path| {
                let dir = f.root.join("backups/saves").join(install).join("stamp");
                let path = dir.join("steam-1/character0.ksd");
                std::fs::create_dir_all(path.parent().unwrap()).unwrap();
                std::fs::write(&path, Fixture::bytes(4)).unwrap();
                let manifest = serde_json::json!({
                    "format": 1, "gameId": install, "id": "stamp", "created": "2026-11-22T00:00:00Z",
                    "reason": "manual", "files": 1, "bytes": 128,
                    "entries": [{"dir": "steam-1", "rel": "character0.ksd", "source": source.to_str().unwrap(), "size": 128, "sha256": "unused"}]
                });
                std::fs::write(dir.join("backup.json"), serde_json::to_vec(&manifest).unwrap()).unwrap();
                path
            };
            let own = add("own", &f.target);
            let foreign = add("removed-install", &f.root.join("removed-install/remote/character0.ksd"));
            let backups = list_backups(f.target.to_str().unwrap()).expect("a removed installation must not break this save's backup list");
            assert!(backups.iter().any(|b| Path::new(&b.path) == own && b.group == "matching"));
            assert!(backups.iter().any(|b| Path::new(&b.path) == foreign && b.group == "legacy" && b.source.is_none()));
            restore_backup(foreign.to_str().unwrap(), f.target.to_str().unwrap()).unwrap();
            assert_eq!(std::fs::read(&f.target).unwrap(), Fixture::bytes(4));
        }

        #[test]
        fn moved_save_keeps_its_backups_as_legacy_recovery() {
            let f = Fixture::new();
            let backup = backup_file(f.target.to_str().unwrap()).unwrap();
            let copied = Path::new(&backup).join("character0.ksd");
            let moved = f.root.join("moved-remote");
            std::fs::rename(f.target.parent().unwrap(), &moved).unwrap();
            let target = moved.join("character0.ksd");
            std::fs::write(&target, Fixture::bytes(3)).unwrap();
            let list = list_backups(target.to_str().unwrap()).unwrap();
            assert!(list.iter().any(|b| Path::new(&b.path) == copied && b.group == "legacy" && b.source.is_none()), "moved save lost its recovery backup: {list:?}");
            restore_backup(copied.to_str().unwrap(), target.to_str().unwrap()).unwrap();
            assert_eq!(std::fs::read(&target).unwrap(), Fixture::bytes(1));
        }

        #[test]
        fn copied_game_backup_of_another_file_is_refused() {
            let f = Fixture::new();
            let rolling = f.target.parent().unwrap().join("backup/character1.ksd.backup-1");
            std::fs::create_dir_all(rolling.parent().unwrap()).unwrap();
            std::fs::write(&rolling, Fixture::bytes(4)).unwrap();
            let backup = backup_file(f.target.to_str().unwrap()).unwrap();
            let copied = Path::new(&backup).join("backup/character1.ksd.backup-1");
            let result = restore_backup(copied.to_str().unwrap(), f.target.to_str().unwrap());
            f.assert_original();
            assert_eq!(result.unwrap_err().code, ErrorCode::Refused);
        }

        /// One backup whose origin cannot be read (a damaged launcher manifest, a manifest that does not list the file)
        /// is left out; the list still shows every other backup of this save.
        #[test]
        fn an_unreadable_backup_origin_does_not_hide_the_other_backups() {
            let f = Fixture::new();
            let own = backup_file(f.target.to_str().unwrap()).unwrap();
            let put = |install: &str, manifest: &[u8]| {
                let dir = f.root.join("backups/saves").join(install).join("stamp");
                let path = dir.join("steam-1/character0.ksd");
                std::fs::create_dir_all(path.parent().unwrap()).unwrap();
                std::fs::write(&path, Fixture::bytes(4)).unwrap();
                std::fs::write(dir.join("backup.json"), manifest).unwrap();
                path
            };
            let damaged = put("damaged", b"");
            let unlisted = put("unlisted", br#"{"format":1,"gameId":"unlisted","id":"stamp","created":"2026-11-22T00:00:00Z","reason":"manual","files":0,"bytes":0,"entries":[]}"#);
            let list = list_backups(f.target.to_str().unwrap()).expect("a damaged backup must not hide this save's backups");
            assert!(list.iter().any(|b| Path::new(&b.path).starts_with(&own) && b.group == "matching"), "{list:?}");
            let legacy = std::fs::canonicalize(&f.src).unwrap();
            assert!(list.iter().any(|b| std::fs::canonicalize(&b.path).is_ok_and(|p| p == legacy) && b.group == "legacy"), "{list:?}");
            for gone in [&damaged, &unlisted] {
                assert!(!list.iter().any(|b| Path::new(&b.path) == gone.as_path()), "{} listed: {list:?}", gone.display());
                assert!(restore_backup(gone.to_str().unwrap(), f.target.to_str().unwrap()).is_err(), "{} restored", gone.display());
            }
            f.assert_original();
        }

        #[cfg(windows)]
        #[test]
        fn windows_drive_and_unc_aliases_share_backup_identity() {
            let f = Fixture::new();
            let plain = crate::winpath::plain_path(f.target.to_str().unwrap()).replace('/', "\\");
            let bytes = plain.as_bytes();
            assert_eq!(bytes.get(1), Some(&b':'), "test fixture must be on a drive: {plain}");
            let unc = format!(r"\\localhost\{}${}", &plain[..1], &plain[2..]);
            if !Path::new(&unc).is_file() {
                eprintln!("UNC alias unavailable; native runner must provide its existing administrative share");
                return;
            }
            let backup = backup_file(&plain).unwrap();
            let backed_up = Path::new(&backup).join("character0.ksd");
            let aliases = [plain.to_uppercase(), plain.replace('\\', "/"), format!(r"\\?\{plain}"), unc.clone(), format!(r"\\?\UNC\{}", &unc[2..])];
            for alias in aliases {
                let list = list_backups(&alias).unwrap();
                assert!(list.iter().any(|b| Path::new(&b.path) == backed_up && b.group == "matching"), "same save hidden for {alias}: {list:?}");
                restore_backup(backed_up.to_str().unwrap(), &alias).unwrap();
                f.assert_original();
            }
            let _lock = lock_target(&target_path(&f.target).unwrap()).unwrap();
            assert_eq!(write_save(&unc, &Fixture::bytes(3)).unwrap_err().code, ErrorCode::Busy);
        }

        #[cfg(windows)]
        #[test]
        fn windows_case_sensitive_saves_do_not_share_backups() {
            let f = Fixture::new();
            let root = f.root.join("case-sensitive");
            std::fs::create_dir(&root).unwrap();
            let enabled = std::process::Command::new("fsutil").args(["file", "setCaseSensitiveInfo"])
                .arg(&root).arg("enable").output().unwrap();
            if !enabled.status.success() {
                eprintln!("case-sensitive directory unavailable: {} {}", String::from_utf8_lossy(&enabled.stdout), String::from_utf8_lossy(&enabled.stderr));
                return;
            }
            let a = root.join("Account/character0.ksd");
            let b = root.join("account/character0.ksd");
            for (path, value) in [(&a, 4), (&b, 5)] {
                std::fs::create_dir_all(path.parent().unwrap()).unwrap();
                std::fs::write(path, Fixture::bytes(value)).unwrap();
            }
            // fsutil exits 0 also when it refuses (Access is denied without the right): the folder decides
            if std::fs::read(&a).unwrap() == std::fs::read(&b).unwrap() {
                eprintln!("case-sensitive directory unavailable: fsutil did not make {} case-sensitive", root.display());
                return;
            }
            let backup = backup_file(a.to_str().unwrap()).unwrap();
            let copied = Path::new(&backup).join("character0.ksd");
            let list = list_backups(b.to_str().unwrap()).unwrap();
            assert!(!list.iter().any(|entry| Path::new(&entry.path) == copied), "distinct case-sensitive save was treated as matching: {list:?}");
            assert_eq!(restore_backup(copied.to_str().unwrap(), b.to_str().unwrap()).unwrap_err().code, ErrorCode::Refused);
            assert_eq!(std::fs::read(&b).unwrap(), Fixture::bytes(5));
        }

        #[cfg(windows)]
        #[test]
        fn windows_short_names_share_backup_identity_and_lock() {
            use std::os::windows::ffi::{OsStrExt, OsStringExt};
            use windows_sys::Win32::Storage::FileSystem::GetShortPathNameW;
            let f = Fixture::new();
            let name: Vec<u16> = f.target.as_os_str().encode_wide().chain(Some(0)).collect();
            let mut short = vec![0u16; 32768];
            // SAFETY: input is terminated and output has the advertised capacity.
            let size = unsafe { GetShortPathNameW(name.as_ptr(), short.as_mut_ptr(), short.len() as u32) };
            assert!(size > 0 && size < short.len() as u32, "{}", std::io::Error::last_os_error());
            let short = PathBuf::from(std::ffi::OsString::from_wide(&short[..size as usize]));
            if !short.to_string_lossy().contains('~') {
                eprintln!("8.3 names are disabled for the fixture; no short alias was available");
                return;
            }
            eprintln!("8.3 alias exercised");
            let backup = backup_file(f.target.to_str().unwrap()).unwrap();
            let copied = Path::new(&backup).join("character0.ksd");
            assert!(list_backups(short.to_str().unwrap()).unwrap().iter().any(|b| Path::new(&b.path) == copied && b.group == "matching"));
            restore_backup(copied.to_str().unwrap(), short.to_str().unwrap()).unwrap();
            let _lock = lock_target(&target_path(&f.target).unwrap()).unwrap();
            assert_eq!(write_save(short.to_str().unwrap(), &Fixture::bytes(3)).unwrap_err().code, ErrorCode::Busy);
        }

        #[test]
        fn game_backup_of_another_file_is_refused() {
            let f = Fixture::new();
            let other = f.target.parent().unwrap().join("backup/character1.ksd.backup-1");
            std::fs::create_dir_all(other.parent().unwrap()).unwrap();
            std::fs::write(&other, Fixture::bytes(4)).unwrap();
            let result = restore_backup(other.to_str().unwrap(), f.target.to_str().unwrap());
            f.assert_original();
            assert_eq!(result.unwrap_err().code, ErrorCode::Refused);
        }

        #[test]
        fn save_failures_keep_original_and_release_lock() {
            for fault in [Fault::Write, Fault::Flush, Fault::Rename, Fault::Corrupt] {
                let f = Fixture::new();
                IO.with(|c| c.borrow_mut().fault = Some(fault));
                assert!(f.write().is_err());
                f.assert_original();
                f.assert_no_staging();
                IO.with(|c| c.borrow_mut().fault = None);
                f.write().unwrap();
            }
        }

        #[test]
        fn target_lock_is_not_a_save_or_backup_entry() {
            let f = Fixture::new();
            f.write().unwrap();
            let dir = crate::saves::SaveDir {
                label: "steam-1".into(), path: f.target.parent().unwrap().to_path_buf(), steam_id: None, recursive: false,
            };
            let saves = crate::saves::list_in(&[dir]).unwrap();
            assert_eq!(saves.len(), 1);
            assert_eq!(saves[0].file, "character0.ksd");
        }

        #[test]
        fn lock_crash_child() {
            let Some(path) = std::env::var_os("KILN_EDITOR_LOCK_CRASH_TARGET") else { return; };
            let _lock = lock_target(Path::new(&path)).unwrap();
            // Exit without running destructors, as with a process crash.
            std::process::exit(0);
        }

        #[test]
        fn stale_lock_after_process_exit_does_not_block_editor_or_game_writes() {
            let f = Fixture::new();
            let target = target_path(&f.target).unwrap();
            let child = std::process::Command::new(std::env::current_exe().unwrap())
                .args(["--exact", "saves::editor::tests::lock_crash_child", "--nocapture"])
                .env("KILN_EDITOR_LOCK_CRASH_TARGET", &target).output().unwrap();
            assert!(child.status.success(), "{}", String::from_utf8_lossy(&child.stderr));
            assert!(target.with_file_name(".character0.ksd.kiln-editor-lock").is_file());
            f.write().unwrap();
            let _lock = lock_target(&target).unwrap();
            // The editor never locks the game's save handle, only its own sidecar.
            std::fs::write(&target, Fixture::bytes(4)).unwrap();
            assert_eq!(std::fs::read(&target).unwrap(), Fixture::bytes(4));
        }

        #[test]
        fn independent_targets_can_change_together() {
            let f = Fixture::new();
            let _first = lock_target(&target_path(&f.target).unwrap()).unwrap();
            let other = f.target.with_file_name("character1.ksd");
            std::fs::write(&other, Fixture::bytes(4)).unwrap();
            write_save(other.to_str().unwrap(), &Fixture::bytes(3)).unwrap();
            f.assert_original();
        }

        /// A program another thread starts while a save is written holds a copy of its lock file until its exec: the lock is
        /// unlocked when dropped, so the next save or restore is not refused as already in progress.
        #[test]
        fn the_lock_is_free_while_a_forked_copy_of_it_is_open() {
            let f = Fixture::new();
            let target = target_path(&f.target).unwrap();
            let lock = lock_target(&target).unwrap();
            let inherited = lock.0.try_clone().unwrap(); // the same open file, as after fork
            drop(lock);
            let again = lock_target(&target);
            assert!(again.is_ok(), "the copy still held the lock: {:?}", again.err());
            drop(inherited);
        }

        #[cfg(windows)]
        #[test]
        fn windows_sharing_refusal_keeps_original() {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_READ, FILE_SHARE_WRITE};
            let f = Fixture::new();
            // Another reader allows bytes to be written but refuses renaming/deletion of its file.
            let held = std::fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE).open(&f.target).unwrap();
            assert!(f.restore().is_err());
            f.assert_original();
            f.assert_no_staging();
            drop(held);
            f.restore().unwrap();
            assert_eq!(std::fs::read(&f.target).unwrap(), Fixture::bytes(2));
        }

        fn concurrent_changes(first_is_save: bool) {
            let f = Fixture::new();
            let entered = Arc::new(Barrier::new(2));
            let resume = Arc::new(Barrier::new(2));
            let target = f.target.clone(); let src = f.src.clone(); let backups = backup_dir().unwrap();
            let e = entered.clone(); let r = resume.clone();
            let worker = std::thread::spawn(move || {
                set_io(backups);
                IO.with(|c| c.borrow_mut().pause = Some((e, r)));
                if first_is_save { write_save(target.to_str().unwrap(), &Fixture::bytes(3)) }
                else { restore_backup(src.to_str().unwrap(), target.to_str().unwrap()) }
            });
            entered.wait();
            let restore = f.restore(); let save = f.write();
            resume.wait();
            worker.join().unwrap().unwrap();
            for result in [restore, save] {
                let err = result.expect_err("a second operation on this save was accepted");
                assert_eq!(err.code, ErrorCode::Busy);
                assert!(err.message.contains("already"));
            }
            // The lock must be released after the first operation returns.
            f.restore().unwrap();
        }
        #[test] fn restore_refuses_overlapping_changes() { concurrent_changes(false); }
        #[test] fn save_refuses_overlapping_changes() { concurrent_changes(true); }

        #[test]
        fn character_names() {
            assert!(is_character_file("character0.ksd"));
            assert!(is_character_file("character12.ksd"));
            assert!(!is_character_file("characters.ksd"));
            assert!(!is_character_file("character.ksd"));
            assert!(!is_character_file("world0.ksd"));
            assert!(is_save("x/a.KSD").is_ok());
            assert!(is_save("x/a.json").is_err());
        }

        #[cfg(feature = "saves")]
        #[test]
        fn zstd_round_trip() {
            let data = b"SV2C".repeat(100);
            let z = zstd_compress(&data).unwrap();
            assert!(z.len() < data.len());
            assert_eq!(zstd_decompress(&z).unwrap(), data);
            assert!(zstd_decompress(b"not zstd").is_err());
        }

        #[cfg(not(feature = "saves"))]
        #[test]
        fn zstd_needs_the_feature() {
            assert_eq!(zstd_compress(b"x").unwrap_err().code, ErrorCode::Unsupported);
        }
    }
}

#[cfg(test)]
#[path = "saves/world_files_tests.rs"]
mod world_files_tests;

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub(super) enum RestoreFaultKind {
        DiskFull,
        PowerCut,
    }

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub(super) enum RestoreStep {
        BackupWrite(usize),
        BackupManifest,
        BackupPublish,
        StageWrite(usize),
        StageFlush(usize),
        SwapStaged,
        AsideMove(usize),
        EntryMoveOrig(usize),
        EntryInstall(usize),
        EntryInstalled(usize),
        WorldFileInstall(usize),
    }

    pub(super) const SIMULATED_POWER_CUT: &str = "SIMULATED_POWER_CUT";

    thread_local! {
        pub(super) static RESTORE_FAIL_AT: std::cell::Cell<Option<usize>> = const { std::cell::Cell::new(None) };
        pub(super) static ROLLBACK_FAILS: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
        static RESTORE_FAULT: std::cell::Cell<Option<(RestoreStep, RestoreFaultKind)>> = const { std::cell::Cell::new(None) };
        static RESTORE_HOOK: std::cell::RefCell<Option<(RestoreStep, Box<dyn FnOnce() -> Result<()>>)>> =
            const { std::cell::RefCell::new(None) };
    }

    pub(super) fn set_restore_fault(step: RestoreStep, kind: RestoreFaultKind) {
        RESTORE_FAULT.with(|f| f.set(Some((step, kind))));
    }

    pub(super) fn set_restore_hook(step: RestoreStep, hook: impl FnOnce() -> Result<()> + 'static) {
        RESTORE_HOOK.with(|h| *h.borrow_mut() = Some((step, Box::new(hook))));
    }

    pub(super) fn clear_restore_fault() {
        RESTORE_FAULT.with(|f| f.set(None));
        RESTORE_HOOK.with(|h| *h.borrow_mut() = None);
    }

    pub(super) fn is_power_cut(e: &Error) -> bool {
        e.message.contains(SIMULATED_POWER_CUT)
    }

    pub(super) fn check_fault(step: RestoreStep) -> Result<()> {
        let hook = RESTORE_HOOK.with(|h| {
            let matches = h.borrow().as_ref().is_some_and(|(want, _)| *want == step);
            if matches { h.borrow_mut().take().map(|(_, f)| f) } else { None }
        });
        if let Some(f) = hook {
            return f();
        }
        let hit = RESTORE_FAULT.with(|f| match f.get() {
            Some((want, kind)) if want == step => {
                f.set(None);
                Some(kind)
            }
            _ => None,
        });
        match hit {
            Some(RestoreFaultKind::DiskFull) => Err(std::io::Error::from(std::io::ErrorKind::StorageFull).into()),
            Some(RestoreFaultKind::PowerCut) => Err(Error::new(ErrorCode::Io, format!("{SIMULATED_POWER_CUT} at {step:?}"))),
            None => Ok(()),
        }
    }

    #[test]
    fn multi_file_restore_rolls_back_replacements_and_new_files() {
        let root = std::env::temp_dir().join(format!("kiln-restore-rollback-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let src = root.join("backup");
        std::fs::write(&src, b"old bytes").unwrap();
        let target = root.join("existing");
        std::fs::write(&target, b"current bytes").unwrap();
        let new = root.join("new/nested/file");
        let plan: Vec<_> = [&target, &new, &root.join("last")].into_iter()
            .map(|p| (src.clone(), p.clone(), hash::sha256_hex(b"old bytes"), 9)).collect();
        RESTORE_FAIL_AT.with(|n| n.set(Some(2)));
        let result = restore_files(&plan);
        RESTORE_FAIL_AT.with(|n| n.set(None));
        assert!(result.is_err());
        assert_eq!(std::fs::read(&target).unwrap(), b"current bytes");
        assert!(!root.join("new").exists(), "new files and their newly created folders must be rolled back");
        assert_eq!(std::fs::read_dir(&root).unwrap().count(), 2, "no staging or rollback files left");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_power_cut_at_any_step_of_a_restore_leaves_every_file_under_its_name() {
        let root = std::env::temp_dir().join(format!("kiln-saves-restore-power-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let src = root.join("backup");
        std::fs::write(&src, b"restored").unwrap();
        for step in (0..3).flat_map(|i| [RestoreStep::EntryInstall(i), RestoreStep::EntryInstalled(i)]) {
            let dir = root.join(format!("{step:?}"));
            std::fs::create_dir_all(&dir).unwrap();
            let (world, info, new) = (dir.join("world0.ksd"), dir.join("world0_info"), dir.join("world1.ksd"));
            std::fs::write(&world, b"current world").unwrap();
            std::fs::write(&info, b"current info").unwrap();
            // what a power cut in 33.30's restore left: the only copy beside its missing file
            std::fs::write(dir.join(".kiln-restore-0-9.original.kiln-tmp"), b"only copy").unwrap();
            let plan: Vec<_> = [&world, &info, &new].into_iter()
                .map(|p| (src.clone(), p.clone(), hash::sha256_hex(b"restored"), 8)).collect();
            set_restore_fault(step, RestoreFaultKind::PowerCut);
            assert!(is_power_cut(&restore_files(&plan).unwrap_err()), "{step:?}");
            clear_restore_fault();
            for (path, was) in [(&world, &b"current world"[..]), (&info, &b"current info"[..])] {
                let now = std::fs::read(path).unwrap_or_else(|e| panic!("{step:?}: {} is gone: {e}", path.display()));
                assert!(now == was || now == b"restored", "{step:?}: {} holds {now:?}", path.display());
            }
            assert!(std::fs::read(&new).map_or(true, |c| c == b"restored"), "{step:?}");
            restore_files(&plan).unwrap();
            for path in [&world, &info, &new] { assert_eq!(std::fs::read(path).unwrap(), b"restored"); }
            let staged: Vec<String> = std::fs::read_dir(&dir).unwrap().flatten()
                .map(|e| e.file_name().to_string_lossy().into_owned())
                .filter(|n| n.starts_with(".kiln-restore-") && !n.ends_with(".original.kiln-tmp")).collect();
            assert!(staged.is_empty(), "{step:?}: {staged:?}");
            assert!(std::fs::read_dir(&dir).unwrap().flatten().any(|e| std::fs::read(e.path()).is_ok_and(|c| c == b"only copy")), "{step:?}");
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A fake dedicated server for the server set's tests: a savegame folder with a world and its rolling copy, and
    /// Kiln.Saves' sidecar of that world. Returns (root, server folder, backup dir, the SaveDirs).
    fn server_fixture(what: &str) -> (PathBuf, PathBuf, PathBuf, Vec<SaveDir>) {
        let root = std::env::temp_dir().join(format!("kiln-server-saves-{what}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let server = root.join("server");
        std::fs::create_dir_all(server.join("savegame")).unwrap();
        std::fs::write(server.join("savegame/3ad85aea"), b"world with mod blocks").unwrap();
        std::fs::write(server.join("savegame/3ad85aea_info"), b"info").unwrap();
        std::fs::create_dir_all(server.join("kiln/data/worlds/3ad85aea/7")).unwrap();
        std::fs::write(server.join("kiln/data/worlds/3ad85aea/7/world.json"), b"{\"relays\":3}").unwrap();
        let saves = server_backup_dirs(&server, &server.join("savegame"));
        (root.clone(), server, root.join("backups"), saves)
    }

    #[test]
    fn voxel_guard_does_not_certify_a_different_slot_after_a_partial_scan() {
        let (root, server, backups, saves) = server_fixture("voxel-guard-partial");
        let store = server_store(&backups, "lab");
        let slot = server.join("savegame/world0.ksd");
        let other = server.join("savegame/world1.ksd");
        std::fs::write(&slot, b"synthetic").unwrap();
        std::fs::write(&other, []).unwrap();
        let copy = || backup_into_checked(&store, &saves, BackupReason::Manual, None, None, None, Some(&[]));
        assert!(copy().is_err(), "one copied world cannot cover a second empty slot");
        std::fs::remove_file(&other).unwrap();
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&slot, &other).unwrap();
            assert!(copy().is_err(), "a linked world cannot silently disappear from a backup");
            std::fs::remove_file(&other).unwrap();
        }
        #[cfg(windows)]
        {
            let link = server.join("savegame/linked");
            crate::util::test_junction(&link, &server.join("kiln"));
            assert!(copy().is_err(), "a junction must not be followed into another tree");
            std::fs::remove_dir(&link).unwrap();
        }
        let expected = [slot.display().to_string(), other.display().to_string()];
        let both = || backup_into_checked(&store, &saves, BackupReason::Manual, None, None, None, Some(&expected));
        assert!(both().is_err(), "a missing second world cannot be replaced by the first");
        assert_eq!(std::fs::read_dir(&store.write).unwrap().count(), 0);
        std::fs::write(&other, b"second").unwrap();
        let copied = store.write.join(both().unwrap().id).join(&saves[0].label);
        assert_eq!(std::fs::read(copied.join("world0.ksd")).unwrap(), b"synthetic");
        assert_eq!(std::fs::read(copied.join("world1.ksd")).unwrap(), b"second");
        std::fs::remove_dir_all(root).unwrap();
    }

    /// /proc has no flush for folders, as some network and FUSE mounts have none: a backup folder there still works.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_folder_that_cannot_be_flushed_is_no_error() {
        crate::durable::flush_dir(Path::new("/proc")).unwrap();
        assert!(crate::durable::flush_dir(Path::new("/proc/no-such-folder")).is_err());
    }

    #[test]
    fn voxel_guard_backup_requires_every_warned_world_before_publication() {
        let (root, server, backups, saves) = server_fixture("voxel-guard");
        let store = server_store(&backups, "lab");
        let slot = server.join("savegame/world0.ksd");
        // Mixed separators from joining the relative save name are valid on Windows.
        let expected = vec![slot.display().to_string()];
        let copy = || backup_into_checked(&store, &saves, BackupReason::Manual, None, None, None, Some(&expected));
        let unknown = || backup_into_checked(&store, &saves, BackupReason::Manual, None, None, None, Some(&[]));
        assert!(copy().is_err(), "other files alone cannot count as success");
        assert!(unknown().is_err(), "an incomplete scan still needs a world in the backup");
        std::fs::write(&slot, []).unwrap();
        assert!(copy().is_err(), "an empty replacement is not a backup");
        assert_eq!(std::fs::read_dir(&store.write).unwrap().count(), 0);
        std::fs::write(&slot, b"synthetic").unwrap();
        #[cfg(unix)]
        {
            let mut linked = saves.clone();
            let link = server.join("link");
            std::os::unix::fs::symlink(&linked[0].path, &link).unwrap();
            linked[0].path = link;
            assert!(backup_into_checked(&store, &linked, BackupReason::Manual, None, None, None, Some(&[])).is_err());
        }
        let backup = copy().unwrap();
        assert_eq!(backup.reason, BackupReason::Manual);
        assert_eq!(std::fs::read(store.write.join(backup.id).join(&saves[0].label).join("world0.ksd")).unwrap(), b"synthetic");
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Sets a backup's creation time in its backup.json (the tests' clock: every backup of a test is made in one second).
    fn set_created(backup_dir: &Path, id: &str, created: &str) {
        let file = server_store_dir(backup_dir, "lab").join(id).join(BACKUP_JSON);
        let mut m: BackupManifest = serde_json::from_str(&std::fs::read_to_string(&file).unwrap()).unwrap();
        m.backup.created = created.into();
        write_json(&file, &m).unwrap();
    }

    /// (0.2.0-dev.32.9) A server's backup before a start without Kiln's mods holds its savegame folder and Kiln's world
    /// records, in its own set beside the server's backups; a server with no world makes none and no folder.
    #[test]
    fn a_server_backup_holds_the_savegame_and_kiln_world_records() {
        let (root, server, backups, saves) = server_fixture("content");
        assert_eq!(saves.iter().map(|d| d.label.as_str()).collect::<Vec<_>>(),
            ["savegame", "kiln-worlds", "kiln-worldtables", "kiln-build-regions", "kiln-terrain"]);
        let made = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap();
        let (b, folder) = (made.backup, made.folder);
        assert!(made.made && made.prune_error.is_none());
        assert_eq!(folder, backups.join("lab-before-mods-off").join(&b.id));
        assert_eq!((b.reason, b.without_mods, b.files), (BackupReason::Launch, Some(WithoutMods::Unverified), 3));
        assert_eq!(std::fs::read(folder.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
        assert_eq!(std::fs::read(folder.join("kiln-worlds/3ad85aea/7/world.json")).unwrap(), b"{\"relays\":3}");
        let m: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(folder.join(BACKUP_JSON)).unwrap()).unwrap();
        assert_eq!((m["gameId"].as_str(), m["withoutMods"].as_str()), (Some("lab"), Some("unverified")));
        assert_eq!(server_backups(&backups, "lab").iter().map(|(_, s)| s.id.clone()).collect::<Vec<_>>(), std::slice::from_ref(&b.id));
        assert!(server_backups(&backups, "other").is_empty(), "another server's set is its own");
        // nothing to copy: no backup, no folder
        let empty = root.join("empty");
        assert!(backup_server_before_start(&backups, "empty", &server_backup_dirs(&empty, &empty.join("savegame")), WithoutMods::SafeIdle)
            .unwrap().is_none());
        assert!(!server_store_dir(&backups, "empty").exists());
        assert_eq!(backup_server_before_start(&backups, "../x", &saves, WithoutMods::Vanilla).unwrap_err().code, ErrorCode::InvalidArgument);
        let _ = server;
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn review_first_recovery_survives_later_starts_after_a_clock_jump() {
        let (root, server, backups, saves) = server_fixture("clock-pin");
        let start = |i| {
            std::fs::write(server.join("savegame/3ad85aea"), format!("world {i}")).unwrap();
            backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap()
        };
        start(0);
        note_server_start_with_mods(&backups, "lab").unwrap();
        let first = start(1);
        set_created(&backups, &first.backup.id, "1999-01-01T00:00:00Z");
        for i in 2..KEEP + 4 {
            start(i);
        }
        assert!(first.folder.is_dir());
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn review_corrupt_backup_cannot_replace_an_unchanged_world() {
        let (root, _, backups, saves) = server_fixture("broken-reuse");
        let start = || backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap();
        let first = start();
        std::fs::remove_file(first.folder.join("savegame/3ad85aea")).unwrap();
        assert!(start().made);
        std::fs::remove_dir_all(root).unwrap();
    }

    /// KEEP automatic backups per server, and the first backup of a run of starts without mods is never pruned; after a
    /// start with mods the next run's first one is pinned instead, and the earlier run's ages out.
    #[test]
    fn a_server_keeps_keep_backups_and_pins_the_first_of_each_run_without_mods() {
        let (root, server, backups, saves) = server_fixture("pin");
        // each start finds the world saved since the one before (an unchanged world is not copied again)
        let mut saved = 0;
        let mut start = || {
            saved += 1;
            std::fs::write(server.join("savegame/3ad85aea"), format!("world, save {saved}")).unwrap();
            backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap().backup
        };
        let first = start();
        set_created(&backups, &first.id, "2000-01-01T00:00:00Z");
        let mut run1 = Vec::new();
        for i in 0..KEEP + 3 {
            let b = start();
            set_created(&backups, &b.id, &format!("2000-01-01T00:{:02}:00Z", i + 1));
            run1.push(b.id);
        }
        let ids = |b: &Path| server_backups(b, "lab").into_iter().map(|(_, s)| s.id).collect::<Vec<_>>();
        let kept = ids(&backups);
        assert_eq!(kept.len(), KEEP, "KEEP in all, the pinned one among them");
        assert!(kept.contains(&first.id), "the first backup before the damage is pinned: {kept:?}");
        assert!(!kept.contains(&run1[0]) && kept.contains(run1.last().unwrap()));
        // the server starts with mods again, then a game update makes it start without them: that run's first is pinned
        note_server_start_with_mods(&backups, "lab").unwrap();
        let second = start();
        for _ in 0..KEEP {
            start();
        }
        let kept = ids(&backups);
        assert_eq!(kept.len(), KEEP);
        assert!(kept.contains(&second.id), "this run's first backup is pinned: {kept:?}");
        assert!(!kept.contains(&first.id), "the earlier run's first ages out");
        // a start with mods leaves no set behind where there is none
        note_server_start_with_mods(&backups, "fresh").unwrap();
        assert!(!server_store_dir(&backups, "fresh").exists());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A restart loop (systemd's Restart=on-failure, the launcher's crash restarts) with a world that did not change since
    /// the last start backup makes no new copy, so the loop pushes no older backup out; a world that changed, even only
    /// in its bytes, is copied again; and after a start with Kiln's mods the next start without them makes its own first
    /// copy (the pin) even when the world is the same.
    #[test]
    fn an_unchanged_world_is_not_copied_again_on_a_restart() {
        let (root, server, backups, saves) = server_fixture("same");
        let set = server_store_dir(&backups, "lab");
        let copies = || std::fs::read_dir(&set).unwrap().flatten().filter(|e| e.path().join(BACKUP_JSON).is_file()).count();
        let first = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap();
        assert!(first.made);
        for _ in 0..3 {
            let again = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap();
            assert!(!again.made && again.prune_error.is_none());
            assert_eq!((again.backup.id.as_str(), again.folder.as_path()), (first.backup.id.as_str(), first.folder.as_path()));
        }
        assert_eq!(copies(), 1);
        // the same size, other bytes: copied again
        std::fs::write(server.join("savegame/3ad85aea"), b"world WITH mod blocks").unwrap();
        assert!(backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap().made);
        // a file more (a rolling copy the game made): copied again
        std::fs::write(server.join("savegame/3ad85aea-1"), b"rolling copy").unwrap();
        assert!(backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap().made);
        assert_eq!(copies(), 3);
        // a start with Kiln's mods since (one that did not save): this run's first copy is made and pinned
        let newest = server_backups(&backups, "lab")[0].1.id.clone();
        set_created(&backups, &newest, "2000-01-01T00:00:00Z");
        note_server_start_with_mods(&backups, "lab").unwrap();
        let run2 = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap();
        assert!(run2.made, "this run's own first copy");
        assert_eq!(copies(), 4);
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A pruning that fails after the backup was made does not refuse the start: the world is backed up, and the start's
    /// line says the old backups were not deleted.
    #[cfg(unix)]
    #[test]
    fn a_failed_pruning_after_the_backup_does_not_refuse_the_start() {
        use std::os::unix::fs::PermissionsExt;
        // SAFETY: geteuid has no preconditions. Root deletes from a read-only folder: nothing to show there.
        if unsafe { libc::geteuid() } == 0 {
            return;
        }
        let (root, server, backups, saves) = server_fixture("prune");
        let mut made = Vec::new();
        for i in 0..KEEP {
            std::fs::write(server.join("savegame/3ad85aea"), format!("world, save {i}")).unwrap();
            made.push(backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap());
        }
        // the oldest unpinned backup cannot be deleted (a folder in it is read-only)
        let stuck = made[1].folder.join("savegame");
        std::fs::set_permissions(&stuck, std::fs::Permissions::from_mode(0o555)).unwrap();
        std::fs::write(server.join("savegame/3ad85aea"), b"world, one more save").unwrap();
        let r = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified);
        std::fs::set_permissions(&stuck, std::fs::Permissions::from_mode(0o755)).unwrap();
        let r = r.expect("a failed pruning is no failed backup").expect("a world to back up");
        assert!(r.made && r.folder.join(BACKUP_JSON).is_file());
        assert!(r.prune_error.is_some(), "{r:?}");
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A server restore puts the backup's files back (a deleted Kiln folder too) after a backup of what it replaces, and a
    /// replacement that fails puts every file back as it was.
    #[test]
    fn a_server_restore_is_checked_backed_up_and_all_or_nothing() {
        let (root, server, backups, saves) = server_fixture("restore");
        let b = backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap().unwrap().backup;
        // the world saved without its mods' blocks, Kiln's records went, the game made another file
        std::fs::write(server.join("savegame/3ad85aea"), b"world without mod blocks").unwrap();
        std::fs::write(server.join("savegame/3ad85aea-1"), b"rolling copy").unwrap();
        std::fs::remove_dir_all(server.join("kiln/data/worlds")).unwrap();
        // a replacement that fails: nothing changed, the pre-restore backup named
        RESTORE_FAIL_AT.with(|n| n.set(Some(1)));
        let failed = restore_server(&backups, "lab", &saves, &b.id, &|| Ok(()));
        RESTORE_FAIL_AT.with(|n| n.set(None));
        let e = failed.unwrap_err();
        assert!(e.message.contains("pre-restore backup"), "{}", e.message);
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world without mod blocks");
        assert!(!server.join("kiln/data/worlds").exists(), "a folder the failed restore made is gone again");
        // the restore
        let before = restore_server(&backups, "lab", &saves, &b.id, &|| Ok(())).unwrap();
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
        assert_eq!(std::fs::read(server.join("kiln/data/worlds/3ad85aea/7/world.json")).unwrap(), b"{\"relays\":3}");
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea-1")).unwrap(), b"rolling copy", "a file the backup lacks stays");
        let before_dir = server_store_dir(&backups, "lab").join(&before.id);
        assert_eq!((before.reason, before.without_mods), (BackupReason::Restore, None));
        assert_eq!(std::fs::read(before_dir.join("savegame/3ad85aea")).unwrap(), b"world without mod blocks");
        assert_eq!(restore_server(&backups, "lab", &saves, "nope", &|| Ok(())).unwrap_err().code, ErrorCode::NotFound);
        assert_eq!(restore_server(&backups, "missing", &saves, &b.id, &|| Ok(())).unwrap_err().code, ErrorCode::NotFound);
        assert!(!server_store_dir(&backups, "missing").exists());
        // a server that started since the caller looked: refused under the lock, nothing written
        std::fs::write(server.join("savegame/3ad85aea"), b"world the running server saved").unwrap();
        let running = restore_server(&backups, "lab", &saves, &b.id, &|| Err(Error::new(ErrorCode::Conflict, "running"))).unwrap_err();
        assert_eq!(running.code, ErrorCode::Conflict);
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world the running server saved");
        // while a backup or restore holds the set, a start with Kiln's mods is refused too (Busy), and goes on after
        {
            let _held = server_lock(&backups, "lab").unwrap();
            assert_eq!(note_server_start_with_mods(&backups, "lab").unwrap_err().code, ErrorCode::Busy);
            assert_eq!(backup_server_before_start(&backups, "lab", &saves, WithoutMods::Unverified).unwrap_err().code, ErrorCode::Busy);
        }
        note_server_start_with_mods(&backups, "lab").unwrap();
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Copies a folder tree (the tests' stand-in for the core's backup, from schema/fixtures/save-backup).
    fn copy_tree(from: &Path, to: &Path) {
        std::fs::create_dir_all(to).unwrap();
        for e in std::fs::read_dir(from).unwrap().flatten() {
            if e.file_type().unwrap().is_dir() { copy_tree(&e.path(), &to.join(e.file_name())); }
            else { std::fs::copy(e.path(), to.join(e.file_name())).unwrap(); }
        }
    }

    /// (0.2.0-dev.32.14) The backup Kiln's core makes in the game folder before a new game version's first start
    /// (native/core/src/save_backup.h; its format is schema/fixtures/save-backup, which the core's host test checks its
    /// own output against): the client's Backups list has it, with the build, whatever its game id; a restore puts the
    /// save and Kiln's world records back with the launcher's own code; the launcher's pruning never deletes it (the core
    /// keeps its own); Delete removes it; the core's markers and anything else in that folder are no backup (a crash's
    /// `.<id>.partial`, a folder not named as its id); a restore waits for no core backup (the folder's .lock: Busy).
    #[test]
    fn the_cores_new_build_backup_is_listed_restored_and_never_pruned_here() {
        let root = std::env::temp_dir().join(format!("kiln-new-build-client-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let install = GameInstall {
            id: "client-a".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let id = "20261204T120000Z-1a2b3c4d5e6f";
        let fixture = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../schema/fixtures/save-backup/client").join(id);
        let set = new_build_dir(&install.path);
        copy_tree(&fixture, &set.join(id));
        std::fs::create_dir_all(set.join("builds")).unwrap();
        std::fs::write(set.join("builds").join(format!("{}.json", "1a".repeat(32))), b"{\"format\":1}").unwrap();
        std::fs::create_dir_all(set.join("notes")).unwrap();
        // a crash's copy before its rename (manifest and all) and a folder not named as its backup: no backup of the list
        copy_tree(&fixture, &set.join(format!(".{id}.partial")));
        copy_tree(&fixture, &set.join("renamed"));
        let remote = root.join("steam/userdata/12345/1203620/remote");
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::write(remote.join("world0.ksd"), b"the world, saved without its mods").unwrap();
        let saves = vec![SaveDir { label: "steam-12345".into(), path: remote.clone(), steam_id: Some("12345".into()), recursive: false }];

        let listed = backups(&dirs, &install).unwrap();
        assert_eq!(listed.len(), 1, "{listed:?}");
        assert_eq!((listed[0].id.as_str(), listed[0].reason, listed[0].files), (id, BackupReason::Launch, 2));
        assert_eq!(listed[0].new_build.as_deref(), Some("1a2b3c4d5e6f00112233445566778899aabbccddeeff00112233445566778899"));
        assert_eq!(listed[0].without_mods, None);
        // another install's backups are not this one's: its own folder
        let other = GameInstall { id: "client-b".into(), path: root.join("other-game"), ..install.clone() };
        assert!(backups(&dirs, &other).unwrap().is_empty());

        // more launcher backups than KEEP: the core's stays
        for _ in 0..KEEP + 2 {
            backup_before_start(&dirs, &install, &saves, Some("kms1-x"), None).unwrap();
        }
        let all = backups(&dirs, &install).unwrap();
        assert!(all.iter().any(|b| b.id == id), "the launcher never prunes the core's backup");
        assert_eq!(all.iter().filter(|b| b.new_build.is_none()).count(), KEEP);

        // the core backing up this game's saves (it holds the folder's .lock): refused, nothing replaced
        {
            let _core = crate::state::lock_file(&set.join(".lock"), std::time::Duration::ZERO, &|| false, "core").unwrap();
            assert_eq!(restore_to(&dirs, &install, &saves, id).unwrap_err().code, ErrorCode::Busy);
            assert_eq!(std::fs::read(remote.join("world0.ksd")).unwrap(), b"the world, saved without its mods");
        }
        // the restore: the save and Kiln's world records back, what it replaced in the launcher's own set
        restore_to(&dirs, &install, &saves, id).unwrap();
        assert_eq!(std::fs::read(remote.join("world0.ksd")).unwrap(), b"world0");
        assert_eq!(std::fs::read(install.path.join("kiln/data/worlds/0a1b2c3d/manifests/7.json")).unwrap(), b"gen 7");
        let before = backups(&dirs, &install).unwrap().into_iter().find(|b| b.reason == BackupReason::Restore).unwrap();
        assert!(before.note.as_deref().unwrap_or("").contains(id));
        assert!(!set.join(&before.id).exists(), "the pre-restore backup is the launcher's");
        // the folder's other content is untouched; Delete removes the backup only
        assert!(set.join("notes").is_dir() && set.join("builds").is_dir());
        delete(&dirs, &install, id).unwrap();
        assert!(!set.join(id).exists() && set.join("builds").is_dir());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// (0.2.0-dev.32.14) A dedicated server's backup by Kiln's core before a new game version's first start: listed with
    /// its folder, restored over the savegame folder and Kiln's world records, all or nothing, after a backup of what it
    /// replaces into the same folder (the core prunes that folder, never kiln-manage).
    #[test]
    fn a_servers_new_build_backup_is_listed_and_restored() {
        let (root, server, _backups, saves) = server_fixture("new-build");
        let id = "20261204T120000Z-27094742abcd";
        let set = new_build_dir(&server);
        std::fs::create_dir_all(set.join(id).join("savegame")).unwrap();
        std::fs::create_dir_all(set.join(id).join("kiln-worlds/3ad85aea/7")).unwrap();
        std::fs::write(set.join(id).join("savegame/3ad85aea"), b"world with mod blocks").unwrap();
        std::fs::write(set.join(id).join("kiln-worlds/3ad85aea/7/world.json"), b"{\"relays\":3}").unwrap();
        let entry = |dir: &str, rel: &str, bytes: &[u8]| serde_json::json!({"dir": dir, "rel": rel, "source": format!("C:\\srv\\{rel}"),
            "size": bytes.len(), "sha256": hash::sha256_hex(bytes)});
        let m = serde_json::json!({"format": 1, "gameId": "server", "id": id, "created": "2026-12-04T12:00:00Z", "reason": "launch",
            "profileId": null, "fingerprint": null, "note": null, "files": 2, "bytes": 33, "newBuild": "ab".repeat(32),
            "entries": [entry("savegame", "3ad85aea", b"world with mod blocks"), entry("kiln-worlds", "3ad85aea/7/world.json", b"{\"relays\":3}")]});
        std::fs::write(set.join(id).join(BACKUP_JSON), m.to_string()).unwrap();
        let listed = server_new_build_backups(&server);
        assert_eq!(listed.len(), 1);
        assert_eq!((listed[0].0.as_path(), listed[0].1.id.as_str()), (set.join(id).as_path(), id));
        // the world saved without its mods' blocks, Kiln's records went
        std::fs::write(server.join("savegame/3ad85aea"), b"world without mod blocks").unwrap();
        std::fs::remove_dir_all(server.join("kiln/data/worlds")).unwrap();
        let running = restore_server_new_build(&server, &saves, id, &|| Err(Error::new(ErrorCode::Conflict, "running"))).unwrap_err();
        assert_eq!(running.code, ErrorCode::Conflict);
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world without mod blocks");
        let before = restore_server_new_build(&server, &saves, id, &|| Ok(())).unwrap();
        assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
        assert_eq!(std::fs::read(server.join("kiln/data/worlds/3ad85aea/7/world.json")).unwrap(), b"{\"relays\":3}");
        assert_eq!(before.reason, BackupReason::Restore);
        assert_eq!(std::fs::read(set.join(&before.id).join("savegame/3ad85aea")).unwrap(), b"world without mod blocks");
        assert_eq!(server_new_build_backups(&server).len(), 2);
        assert_eq!(restore_server_new_build(&server, &saves, "nope", &|| Ok(())).unwrap_err().code, ErrorCode::NotFound);
        let empty = root.join("no-kiln");
        assert_eq!(restore_server_new_build(&empty, &saves, id, &|| Ok(())).unwrap_err().code, ErrorCode::NotFound);
        assert!(!new_build_dir(&empty).exists());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// (0.2.0-dev.33.23) The core's copies of worlds that were about to lose things from mods (native/core/src/save_backup.h
    /// run_idle, run_world): no new game version, so no `newBuild`; a start without mods carries its `withoutMods`, a world
    /// loaded without some of its mods the note with their names. Both are listed, kept by the launcher's pruning, and their
    /// restore writes that world and Kiln's records of it only: another world and the characters stay as they are.
    #[test]
    fn the_cores_copies_for_missing_mod_content_restore_their_world_only() {
        let root = std::env::temp_dir().join(format!("kiln-missing-content-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let install = GameInstall {
            id: "client-a".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let world = "5f0c9e2a-0000-4000-8000-00000000000a";
        let set = new_build_dir(&install.path);
        let put = |id: &str, files: &[(&str, String, &[u8])], extra: serde_json::Value| {
            let mut entries = Vec::new();
            for (dir, rel, bytes) in files {
                let to = set.join(id).join(dir).join(rel);
                std::fs::create_dir_all(to.parent().unwrap()).unwrap();
                std::fs::write(&to, bytes).unwrap();
                entries.push(serde_json::json!({"dir": dir, "rel": rel, "source": "C:\\x", "size": bytes.len(), "sha256": hash::sha256_hex(bytes)}));
            }
            let mut m = serde_json::json!({"format": 1, "gameId": "client", "id": id, "created": "2026-12-20T12:00:00Z", "reason": "launch",
                "profileId": null, "fingerprint": null, "note": null, "files": entries.len(), "bytes": 1, "entries": entries});
            m.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            std::fs::write(set.join(id).join(BACKUP_JSON), m.to_string()).unwrap();
        };
        let (one, all) = ("20261220T120000Z-missing-mods", "20261219T120000Z-no-mods");
        let about = serde_json::json!({"worlds": [{"world": world, "revision": 7, "worldUnix": 2000, "dir": "steam-12345", "rel": "world1.ksd"}],
            "missing": ["chestmod:big_chest"]});
        put(one, &[("steam-12345", "world1.ksd".into(), b"with the chest"), ("kiln-worlds", format!("{world}/manifests/7.json"), b"gen 7")],
            serde_json::json!({"note": "Made before this world was saved without: chestmod:big_chest", "missingContent": about}));
        put(all, &[("steam-12345", "world1.ksd".into(), b"older"), ("steam-12345", "character0.ksd".into(), b"hero")],
            serde_json::json!({"withoutMods": "safe-idle", "missingContent": about}));
        let remote = root.join("steam/userdata/12345/1203620/remote");
        let records = install.path.join("kiln/data/worlds");
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::create_dir_all(records.join("another/manifests")).unwrap();
        for (name, bytes) in [("world0.ksd", "another world"), ("world1.ksd", "saved without the chest"), ("character0.ksd", "hero, played on")] {
            std::fs::write(remote.join(name), bytes).unwrap();
        }
        std::fs::write(records.join("another/manifests/3.json"), b"gen 3").unwrap();
        let saves = vec![SaveDir { label: "steam-12345".into(), path: remote.clone(), steam_id: Some("12345".into()), recursive: false }];

        let listed = backups(&dirs, &install).unwrap();
        assert_eq!(listed.iter().map(|b| b.id.as_str()).collect::<Vec<_>>(), [one, all]);
        assert!(listed.iter().all(|b| b.reason == BackupReason::Launch && b.new_build.is_none()));
        assert_eq!((listed[0].without_mods, listed[1].without_mods), (None, Some(WithoutMods::SafeIdle)));
        assert!(listed[0].note.as_deref().unwrap().contains("chestmod:big_chest"));
        assert_eq!(listed[0].missing_content, Some(MissingContent { missing: vec!["chestmod:big_chest".into()] }));
        for _ in 0..KEEP + 2 {
            backup_before_start(&dirs, &install, &saves, Some("kms1-x"), None).unwrap();
        }
        assert!([one, all].iter().all(|id| set.join(id).is_dir()), "the launcher never prunes the core's copies");

        restore_to(&dirs, &install, &saves, one).unwrap();
        let read = |p: PathBuf| String::from_utf8(std::fs::read(p).unwrap()).unwrap();
        assert_eq!(read(remote.join("world1.ksd")), "with the chest");
        assert_eq!(read(records.join(world).join("manifests/7.json")), "gen 7");
        assert_eq!(read(remote.join("world0.ksd")), "another world");
        assert_eq!(read(remote.join("character0.ksd")), "hero, played on");
        assert_eq!(read(records.join("another/manifests/3.json")), "gen 3");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn backup_manifest_paths_are_portable_and_relative() {
        for bad in ["", "/absolute", "../outside", "x/../outside", "x//y", "./x", r"x\..\outside", r"C:\outside", "x:stream", "x/alias.", "x/alias "] {
            assert!(backup_relative(bad).is_err(), "accepted {bad:?}");
        }
        assert!(backup_relative("worlds/id/blob.json").is_ok());
    }

    #[test]
    fn review_client_keeps_the_first_recovery_when_a_later_copy_looks_older() {
        let root = std::env::temp_dir().join(format!("kiln-recovery-{}", crate::util::uuid_v4().unwrap()));
        let dirs = DataDirs::at(&root);
        let install = GameInstall {
            id: "clock".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let remote = root.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        let saves = [SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
        let start = || backup_before_start(&dirs, &install, &saves, None, Some(WithoutMods::Vanilla)).unwrap();
        std::fs::write(remote.join("world0.ksd"), b"original").unwrap();
        let first = start();
        let (dir, mut m) = find_backup(&dirs, &install, &first.id).unwrap();
        m.backup.created = "2000-01-01T00:00:00Z".into();
        write_json(&dir.join(BACKUP_JSON), &m).unwrap();
        std::fs::write(remote.join("world0.ksd"), b"saved again").unwrap();
        let later = start();
        let (dir, mut m) = find_backup(&dirs, &install, &later.id).unwrap();
        m.backup.created = "1999-01-01T00:00:00Z".into();
        write_json(&dir.join(BACKUP_JSON), &m).unwrap();
        for _ in 0..KEEP { start(); }
        assert!(find_backup(&dirs, &install, &first.id).is_ok());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// `starts.json` cut short by a power loss: the start goes on, the first copy stays, and the record is written again.
    #[test]
    fn a_damaged_record_of_the_first_copy_never_stops_a_start() {
        let root = std::env::temp_dir().join(format!("kiln-broken-starts-{}", crate::util::uuid_v4().unwrap()));
        let dirs = DataDirs::at(&root);
        let install = GameInstall {
            id: "broken".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let remote = root.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        let saves = [SaveDir { label: "steam-1".into(), path: remote.clone(), steam_id: Some("1".into()), recursive: false }];
        let start = || backup_before_start(&dirs, &install, &saves, None, Some(WithoutMods::Vanilla));
        std::fs::write(remote.join("world0.ksd"), b"original").unwrap();
        let first = start().unwrap();
        let record = find_backup(&dirs, &install, &first.id).unwrap().0.parent().unwrap().join(SERVER_STARTS);
        assert!(record.is_file());
        std::fs::write(&record, b"").unwrap();
        for i in 0..KEEP + 2 {
            std::fs::write(remote.join("world0.ksd"), format!("later {i}")).unwrap();
            start().unwrap();
        }
        assert!(find_backup(&dirs, &install, &first.id).is_ok());
        assert_eq!(crate::util::read_json::<ServerStarts>(&record).unwrap().unwrap().first_without_mods, Some(first.id));
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A clock set back (a CMOS battery, a time zone fixed by hand, a Proton prefix's clock): the backup just made before a
    /// start is older by its stamp than the KEEP before it, and the pruning that follows it deleted it at once, so the start
    /// had no backup at all.
    #[test]
    fn a_backup_made_under_a_clock_set_back_is_not_pruned_at_once() {
        let root = std::env::temp_dir().join(format!("kiln-clock-back-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(&root);
        let install = GameInstall {
            id: "clock".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let remote = root.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::write(remote.join("world0.ksd"), b"world").unwrap();
        let saves = vec![SaveDir { label: "steam-1".into(), path: remote, steam_id: Some("1".into()), recursive: false }];
        for _ in 0..KEEP {
            backup_before_start(&dirs, &install, &saves, Some("kms1-x"), None).unwrap();
        }
        // the clock was ahead when those were made
        for (i, (dir, mut m)) in all_backups(&dirs, &install).into_iter().enumerate() {
            m.backup.created = format!("2999-01-01T00:{i:02}:00Z");
            write_json(&dir.join(BACKUP_JSON), &m).unwrap();
        }
        let b = backup_before_start(&dirs, &install, &saves, Some("kms1-x"), None).unwrap();
        assert!(find_backup(&dirs, &install, &b.id).is_ok(), "the backup just made is kept");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn pending_restore_lock_prevents_backup_pruning_and_deletion() {
        let root = std::env::temp_dir().join(format!("kiln-restore-lock-{}", std::process::id()));
        let dirs = DataDirs::at(&root);
        let install = GameInstall {
            id: "lock".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let b = backup_before_start(&dirs, &install, &[], None, Some(WithoutMods::Vanilla)).unwrap();
        let lock = backup_lock(&dirs, &install).unwrap();
        assert_eq!(backup_before_start(&dirs, &install, &[], None, None).unwrap_err().code, ErrorCode::Busy);
        assert_eq!(delete(&dirs, &install, &b.id).unwrap_err().code, ErrorCode::Busy);
        assert!(find_backup(&dirs, &install, &b.id).is_ok());
        drop(lock);
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn kinds_and_times() {
        assert_eq!(slot_kind("character0.ksd"), SlotKind::Character);
        assert_eq!(slot_kind("world2.ksd"), SlotKind::World);
        assert_eq!(slot_kind("3ad85aea"), SlotKind::World);
        assert_eq!(slot_kind("3ad85aea_info"), SlotKind::Other);
        assert_eq!(slot_kind("global.ksd"), SlotKind::Other);
        assert_eq!(slot_kind("user_settings.json"), SlotKind::Other);
        let t = UNIX_EPOCH + std::time::Duration::from_secs(1_793_756_357);
        assert_eq!(rfc3339(t), "2026-11-04T01:39:17Z");
        assert_eq!(stamp(t), "20261104T013917Z");
    }

    /// Windows: the Saved Games known folder from the registry (expanded, absolute), and both of the game's folders in
    /// it for a native client.
    #[cfg(windows)]
    #[test]
    fn windows_saved_games_known_folder() {
        let base = windows_saved_games().expect("Saved Games folder");
        assert!(base.is_absolute() && !base.to_string_lossy().contains('%'), "{}", base.display());
        if let Some(home) = std::env::var_os("USERPROFILE") {
            // the default location unless the user moved it
            eprintln!("Saved Games: {} (USERPROFILE {})", base.display(), Path::new(&home).display());
        }
        let g = GameInstall {
            id: "x".into(),
            kind: GameKind::Client,
            path: PathBuf::from(r"C:\Games\Enshrouded"),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: crate::game::Platform::Windows,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Native,
            source: "manual".into(),
        };
        assert_eq!(local_settings_dirs(&g), vec![base.join("keen games").join("Enshrouded"), base.join("Enshrouded")]);
    }

    #[test]
    fn a_backup_is_on_disk_before_it_gets_its_name() {
        let (root, _, backups, saves) = server_fixture("backup-flush");
        let store = server_store(&backups, "lab");
        let (made, events) = crate::durable::recording(|| backup_into(&store, &saves, BackupReason::Manual, None, None, None));
        let folder = store.write.join(made.unwrap().id);
        let published = events.iter()
            .position(|e| matches!(e, crate::durable::Event::Rename { to, .. } if *to == folder))
            .unwrap_or_else(|| panic!("published durably: {events:?}"));
        for name in ["3ad85aea", "3ad85aea_info", "world.json", BACKUP_JSON] {
            assert!(events[..published].iter().any(|e| matches!(e, crate::durable::Event::File(p)
                if p.file_name() == Some(std::ffi::OsStr::new(name)))), "{name} not flushed: {events:?}");
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_backup_removes_the_half_copy_a_power_cut_left() {
        let (root, _, backups, saves) = server_fixture("backup-partial");
        let store = server_store(&backups, "lab");
        let half = store.write.join(".20200101-000000.partial");
        std::fs::create_dir_all(half.join("savegame")).unwrap();
        std::fs::write(half.join("savegame/3ad85aea"), b"half").unwrap();
        for other in [".partial", "mine.partial", ".keep"] { std::fs::create_dir_all(store.write.join(other)).unwrap(); }
        backup_into(&store, &saves, BackupReason::Manual, None, None, None).unwrap();
        assert!(!half.exists());
        for other in [".partial", "mine.partial", ".keep"] { assert!(store.write.join(other).is_dir(), "{other}"); }
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_restore_that_cannot_roll_back_keeps_the_replaced_file() {
        let root = std::env::temp_dir().join(format!("kiln-saves-restore-stuck-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let src = root.join("backup");
        std::fs::write(&src, b"restored").unwrap();
        let (world, info) = (root.join("world0.ksd"), root.join("world0_info"));
        std::fs::write(&world, b"current world").unwrap();
        std::fs::write(&info, b"current info").unwrap();
        let plan: Vec<_> = [&world, &info].into_iter()
            .map(|p| (src.clone(), p.clone(), hash::sha256_hex(b"restored"), 8)).collect();
        RESTORE_FAIL_AT.with(|n| n.set(Some(1)));
        ROLLBACK_FAILS.with(|f| f.set(true));
        let failed = restore_files(&plan).unwrap_err();
        RESTORE_FAIL_AT.with(|n| n.set(None));
        ROLLBACK_FAILS.with(|f| f.set(false));
        assert!(failed.message.contains("needs recovery"), "{failed:?}");
        let kept = std::fs::read_dir(&root).unwrap().flatten()
            .any(|e| std::fs::read(e.path()).ok().as_deref() == Some(b"current world"));
        assert!(kept, "the replaced world is still beside its file");
        assert_eq!(std::fs::read(&info).unwrap(), b"current info");
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Windows: an antivirus reading the world for a moment lets nobody rename over it.
    #[cfg(windows)]
    #[test]
    fn a_restore_waits_for_a_file_held_open() {
        use std::os::windows::fs::OpenOptionsExt;
        let root = std::env::temp_dir().join(format!("kiln-saves-restore-held-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let src = root.join("backup");
        std::fs::write(&src, b"restored").unwrap();
        let world = root.join("world0.ksd");
        std::fs::write(&world, b"current world").unwrap();
        // FILE_SHARE_READ only: no rename or delete while it is open
        let held = std::fs::OpenOptions::new().read(true).share_mode(1).open(&world).unwrap();
        let reader = std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(500));
            drop(held);
        });
        restore_files(&[(src, world.clone(), hash::sha256_hex(b"restored"), 8)]).unwrap();
        reader.join().unwrap();
        assert_eq!(std::fs::read(&world).unwrap(), b"restored");
        std::fs::remove_dir_all(root).unwrap();
    }
}
