//! World backups of a server, three kinds:
//! - `kilnctl`: `<backup_dir>/<id>-savegame-<UTC stamp>.tar.gz` (the savegame folder, then `kiln/data`), kilnctl's
//!   format; made with the server stopped or running (tar retries when the game writes meanwhile).
//! - `kiln`: Kiln.Saves backups in `<server>/kiln/backups/<stamp>-<name>/backup.json`, consistent (made right after
//!   a save); created through the admin op `backup_create` while the server runs.
//! - `mods-off` (0.2.0-dev.32.9): made by every local start whose world loads without Kiln's mods ([`before_start`]),
//!   in `<backup_dir>/<id>-before-mods-off/<UTC stamp>/` (crate::saves' format: the savegame folder and Kiln's world
//!   records, each file with its sha256); listed as `before-mods-off-<stamp>` (`before-restore-<stamp>`: what a restore of
//!   one replaced).
//!
//! - `new-build` (0.2.0-dev.32.14): made by Kiln's core at the first start of a server build it has no verified record
//!   of, whoever started the server, before any hook, in `<server>/kiln/backups/new-build/<stamp>-<build>/`
//!   (native/core/src/save_backup.h; crate::saves' format); listed as `new-build-<id>` (`new-build-before-restore-<id>`:
//!   what a restore of one replaced), restored file by file like `mods-off`.
//!
//! Restore with the server stopped: a `kilnctl` or `kiln` backup is first unpacked whole into a staging folder in the
//! server folder; only then what it replaces moves to `<backup_dir>/before-restore-<stamp>/` and its files into place,
//! all of it or none ([`restore_over`]). A `mods-off` backup is put back file by file, all or nothing, after a backup of
//! what it replaces into its own set (crate::saves::restore_server). While it runs: a kiln backup is staged for the
//! next start (Kiln.Saves `backup_restore`); the others are refused.

use super::instance::ServerInstance;
use crate::saves::WithoutMods;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::Duration;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerBackup {
    pub name: String,
    pub created: String,
    pub bytes: u64,
    /// "kilnctl" (tar.gz) | "kiln" (Kiln.Saves) | "mods-off" (before a start without Kiln's mods, 0.2.0-dev.32.9) |
    /// "new-build" (by Kiln's core before a new game version's first start, 0.2.0-dev.32.14) | "missing-content" (by Kiln's
    /// core before a world lost things from mods it was saved with, 0.2.0-dev.33.23; in the same folder)
    pub source: String,
}

impl ServerBackup {
    /// Made by Kiln's core, in the server's `kiln/backups/new-build`.
    fn by_core(&self) -> bool {
        matches!(self.source.as_str(), "new-build" | "missing-content")
    }
}

/// The name prefixes of a `mods-off` set's backups in [`list`], its crate::saves id after them: one made before a start
/// without Kiln's mods, and one made before a restore of such a backup (what the restore replaced).
const MODS_OFF: &str = "before-mods-off-";
const MODS_OFF_RESTORE: &str = "before-restore-";
/// The name prefixes of the core's backups before a new game version's first start in [`list`], and of the backups made
/// before a restore of one (in the same folder).
const NEW_BUILD: &str = "new-build-";
const NEW_BUILD_RESTORE: &str = "new-build-before-restore-";
/// The name prefix of the core's copies of worlds that lost things from mods (in that folder too).
const MISSING_CONTENT: &str = "missing-content-";

/// The id a server's backups before starts without Kiln's mods are kept under: its kilnctl instance name when it is
/// one (what `kilnctl run` uses), else its id.
pub fn mods_off_id(instance: &ServerInstance) -> &str {
    instance.kilnctl.as_deref().unwrap_or(&instance.id)
}

/// (0.2.0-dev.32.9) Whether a start of the dedicated server in `dir` loads its world without Kiln's mods, and why:
/// - Kiln's folder (`kiln/`) is there without its proxy (`dinput8.dll`) or core (`kiln/kiln-core.dll`): the game runs
///   vanilla ([`WithoutMods::Vanilla`]). Counted only when Kiln has records of a world there, from a world Kiln ran.
/// - Kiln is installed without the server's symbol definitions (`kiln/sigdb/server.json`): Kiln stays idle
///   ([`WithoutMods::SafeIdle`]).
/// - Kiln has no verified record of the server exe's build (`kiln/sigdb/builds/server/<sha256>.json`) and the server's
///   policy (kiln.json, crate::config::build_policy) is `verified-only`: Kiln stays idle ([`WithoutMods::Unverified`]).
///   Under `ask` (the default) and `any` a server warns and continues with mods.
///
/// None: Kiln's mods load, or Kiln was never in the folder. The core decides by the same files at its boot
/// (native/core/src/boot.cpp); a safe idle only the running game can find (an exe Kiln cannot parse) is not foreseen.
pub fn without_mods(dir: &Path) -> Option<WithoutMods> {
    let kiln = dir.join("kiln");
    if !kiln.is_dir() {
        return None;
    }
    if !dir.join(crate::install::PROXY).is_file() || !kiln.join("kiln-core.dll").is_file() {
        let records = crate::saves::server_backup_dirs(dir, dir).into_iter().filter(|d| d.label != "savegame")
            .any(|d| d.path.read_dir().is_ok_and(|mut r| r.next().is_some()));
        return records.then_some(WithoutMods::Vanilla);
    }
    if !kiln.join("sigdb").join("server.json").is_file() {
        return Some(WithoutMods::SafeIdle);
    }
    let sha = crate::filecache::sha256(&dir.join(super::game::EXE)).ok()?.to_ascii_lowercase();
    let verified = crate::direct::known_in_game(dir, "server", &sha) == Some(true);
    let policy = std::fs::read_to_string(kiln.join("kiln.json")).map(|t| crate::config::build_policy(&t, "server")).unwrap_or_default();
    (!verified && policy == crate::config::BuildPolicy::VerifiedOnly).then_some(WithoutMods::Unverified)
}

fn without_mods_text(why: WithoutMods) -> &'static str {
    match why {
        WithoutMods::Vanilla => "Kiln's dinput8.dll or kiln-core.dll is missing: the server runs vanilla",
        WithoutMods::SafeIdle => "kiln/sigdb/server.json is missing: Kiln stays idle",
        WithoutMods::Unverified => "a game version Kiln has not verified, with the policy verified-only: Kiln stays idle",
        WithoutMods::NoMods | WithoutMods::Ask => "Kiln's mods stay off",
    }
}

/// (0.2.0-dev.32.9) Before a local start of the dedicated server in `dir` (server::run's start, `kilnctl run`, and so
/// `kilnctl supervise` and the launcher's restarts): a start whose world loads without Kiln's mods ([`without_mods`])
/// backs up the savegame folder `save_dir` and Kiln's world records first, into `<backup_dir>/<id>-before-mods-off/`
/// (crate::saves::backup_server_before_start: KEEP kept, the first of a run of such starts pinned, no new copy of a world
/// unchanged since the newest one), and returns the line that says where; a start with Kiln's mods is only remembered
/// for that pin. An error refuses the start (the world would lose its Kiln blocks and items at its next save with no
/// copy); its line names the backup folder and the ways out. A failed pruning after the backup does not refuse it.
pub fn before_start(dir: &Path, save_dir: &Path, backup_dir: &Path, id: &str) -> Result<Option<String>> {
    let Some(why) = without_mods(dir) else {
        // only a backup or restore of the set in progress refuses a start with mods; starts.json not written is a note lost
        if let Err(e) = crate::saves::note_server_start_with_mods(backup_dir, id) {
            if e.code == ErrorCode::Busy {
                return Err(Error::new(e.code, format!("the server was not started: {}", e.message)));
            }
        }
        return Ok(None);
    };
    let saves = crate::saves::server_backup_dirs(dir, save_dir);
    match crate::saves::backup_server_before_start(backup_dir, id, &saves, why) {
        Ok(Some(s)) => {
            let mut line = if s.made {
                format!("this start runs without Kiln's mods ({}), and a world loaded so loses the blocks and items mods added \
                         to it at its next save: the save and Kiln's world records are backed up first, {} files ({}) in {}",
                        without_mods_text(why), s.backup.files, crate::util::human_size(s.backup.bytes), s.folder.display())
            } else {
                format!("this start runs without Kiln's mods ({}): the save and Kiln's world records are unchanged since the \
                         backup in {}, so no new copy is made", without_mods_text(why), s.folder.display())
            };
            if let Some(e) = s.prune_error {
                line.push_str(&format!("; deleting the backups past the newest {} failed ({e}), so they take room until \
                                        deleted by hand", crate::saves::KEEP));
            }
            Ok(Some(line))
        }
        Ok(None) => Ok(Some(format!("this start runs without Kiln's mods ({}); no world to back up yet", without_mods_text(why)))),
        Err(e) => Err(Error::new(e.code, format!(
            "this start runs without Kiln's mods ({}), and the backup of the save before it failed, so the server was not \
             started: {}. Make room on the disk of {} (or set another backup folder: kilnctl's backup_dir) or {}, then \
             start it again (docs/kiln/dedicated-servers.md, \"A start without Kiln's mods backs up the world first\")",
            without_mods_text(why), e.message, backup_dir.display(), with_mods_text(why)))),
    }
}

/// The way to a start with Kiln's mods instead, for the line of a failed backup.
fn with_mods_text(why: WithoutMods) -> &'static str {
    match why {
        WithoutMods::Unverified => "let the world load with Kiln's mods (a Kiln update that knows this game version, or the \
                                    server's policy back to ask in kiln/kiln.json)",
        WithoutMods::SafeIdle => "let the world load with Kiln's mods (install Kiln again, so kiln/sigdb/server.json is there)",
        WithoutMods::Vanilla => "let the world load with Kiln's mods (install Kiln again, so dinput8.dll and kiln/kiln-core.dll \
                                 are there)",
        WithoutMods::NoMods | WithoutMods::Ask => "let the world load with Kiln's mods",
    }
}

fn backup_dir(instance: &ServerInstance) -> Result<PathBuf> {
    instance.backups().ok_or_else(|| Error::new(ErrorCode::Unsupported, "this server has no backup folder"))
}

fn dir_size(p: &Path) -> u64 {
    std::fs::read_dir(p)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| match e.file_type() {
            Ok(t) if t.is_dir() => dir_size(&e.path()),
            Ok(_) => e.metadata().map(|m| m.len()).unwrap_or(0),
            Err(_) => 0,
        })
        .sum()
}

pub fn list(instance: &ServerInstance) -> Result<Vec<ServerBackup>> {
    let server = instance.local_dir()?;
    let mut out = Vec::new();
    if let Ok(b) = backup_dir(instance) {
        for e in std::fs::read_dir(&b).into_iter().flatten().flatten() {
            let name = e.file_name().to_string_lossy().to_string();
            if !name.ends_with(".tar.gz") {
                continue;
            }
            let md = e.metadata()?;
            let created = md.modified().map(crate::util::fmt_utc).unwrap_or_default();
            out.push(ServerBackup { name, created, bytes: md.len(), source: "kilnctl".into() });
        }
    }
    for e in std::fs::read_dir(server.join("kiln/backups")).into_iter().flatten().flatten() {
        let p = e.path();
        let Ok(Some(meta)) = crate::util::read_json::<serde_json::Value>(&p.join("backup.json")) else { continue };
        let created = meta.get("created").and_then(|c| c.as_str()).map(String::from).unwrap_or_default();
        out.push(ServerBackup { name: e.file_name().to_string_lossy().into(), created, bytes: dir_size(&p), source: "kiln".into() });
    }
    for (_, s) in crate::saves::server_new_build_backups(server) {
        let (prefix, source) = match () {
            _ if s.reason == crate::saves::BackupReason::Restore => (NEW_BUILD_RESTORE, "new-build"),
            _ if s.missing_content.is_some() => (MISSING_CONTENT, "missing-content"),
            _ => (NEW_BUILD, "new-build"),
        };
        out.push(ServerBackup { name: format!("{prefix}{}", s.id), created: s.created, bytes: s.bytes, source: source.into() });
    }
    if let Ok(b) = backup_dir(instance) {
        for (_, s) in crate::saves::server_backups(&b, mods_off_id(instance)) {
            let prefix = if s.reason == crate::saves::BackupReason::Restore { MODS_OFF_RESTORE } else { MODS_OFF };
            out.push(ServerBackup { name: format!("{prefix}{}", s.id), created: s.created, bytes: s.bytes, source: "mods-off".into() });
        }
    }
    out.sort_by(|a, b| b.created.cmp(&a.created));
    Ok(out)
}

fn admin(instance: &ServerInstance) -> Option<crate::admin::client::AdminClient> {
    super::run::pid(instance)?;
    crate::admin::client::AdminClient::connect_dir(instance.dir.as_deref()?, &instance.id, crate::admin::client::Transport::Auto).ok()
}

/// Running with Kiln.Admin: a Kiln.Saves backup (consistent, right after a save). Otherwise a tarball.
pub fn create(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<ServerBackup> {
    if let Some(c) = admin(instance).filter(|c| c.session().ops.iter().any(|o| o == "backup_create")) {
        let name = format!("launcher-{}", crate::util::ts_compact(crate::util::now_unix()));
        progress.report(None, &format!("Kiln.Saves backup {name} (after a fresh save)"));
        let mut a = serde_json::Map::new();
        a.insert("name".into(), serde_json::Value::String(name));
        let r = c.call("backup_create", a)?;
        c.shutdown();
        let folder = r.get("folder").and_then(|f| f.as_str()).unwrap_or_default().to_string();
        return list(instance)?.into_iter().find(|b| b.name == folder).ok_or_else(|| Error::new(ErrorCode::Internal, format!("backup {folder} not found after creating it")));
    }
    tarball(instance, &super::run::save_dir(instance)?, false, progress)
}

/// A reset passes the exact save folder it checked and needs even the temporary files it will delete.
pub(super) fn tarball(instance: &ServerInstance, save: &Path, for_reset: bool, progress: &mut dyn Progress) -> Result<ServerBackup> {
    let server = instance.local_dir()?;
    if !save.is_dir() {
        return Err(Error::not_found(format!("no savegame folder yet ({})", save.display())));
    }
    let b = backup_dir(instance)?;
    std::fs::create_dir_all(&b).map_err(crate::util::io_at(&b, "creating"))?;
    let stamp = crate::util::stamp(std::time::SystemTime::now());
    let mut file = b.join(format!("{}-savegame-{stamp}.tar.gz", instance.id));
    let mut n = 1;
    while file.exists() {
        file = b.join(format!("{}-savegame-{stamp}-{n}.tar.gz", instance.id));
        n += 1;
    }
    let parent = save.parent().ok_or_else(|| Error::invalid("savegame folder has no parent"))?;
    let base = save.file_name().ok_or_else(|| Error::invalid("savegame folder name"))?;
    let mut args: Vec<std::ffi::OsString> = vec!["-czf".into(), file.clone().into()];
    if !for_reset {
        args.push("--exclude=*.tmp-*".into());
        args.push("--exclude=*.before-restore-*".into());
    }
    // tar stores a link as the link, so a linked save folder or kiln/data would leave the world out. Links are followed
    // then and only then: every other backup is made as before (a linked `kiln` is only passed through).
    let follow = is_link(save) || is_link(&server.join("kiln/data"));
    if follow {
        args.push("-h".into());
    }
    args.extend(["-C".into(), parent.into(), base.into()]);
    let with_data = server.join("kiln/data").is_dir();
    if with_data {
        args.extend(["-C".into(), server.into(), Path::new("kiln").join("data").into()]);
    }
    progress.report(None, &format!("tar -czf {}", file.display()));
    for attempt in 1..=3 {
        let before_tr = if !for_reset && with_data {
            match crate::saves::snapshot_transient_files(server) {
                Ok(s) => Some(s),
                Err(e) if e.code == ErrorCode::HashMismatch && attempt < 3 => {
                    progress.report(None, "transient journal files changed during the backup; retrying");
                    std::thread::sleep(Duration::from_secs(2));
                    continue;
                }
                Err(e) => return Err(e),
            }
        } else {
            None
        };
        let out = crate::hostenv::command("tar").args(&args).output().map_err(|e| Error::new(ErrorCode::Io, format!("running tar: {e}")))?;
        match out.status.code() {
            Some(0) => {
                if let Some(b_snap) = before_tr {
                    match crate::saves::snapshot_transient_files(server) {
                        Ok(a_snap) if a_snap == b_snap => {}
                        Ok(_) => {
                            let _ = std::fs::remove_file(&file);
                            if attempt < 3 {
                                progress.report(None, "transient journal files changed during the backup; retrying");
                                std::thread::sleep(Duration::from_secs(2));
                                continue;
                            }
                            return Err(Error::new(
                                ErrorCode::Io,
                                "transient journal files kept changing while creating the backup; try again when the server is idle or stopped",
                            ));
                        }
                        Err(e) if e.code == ErrorCode::HashMismatch => {
                            let _ = std::fs::remove_file(&file);
                            if attempt < 3 {
                                progress.report(None, "transient journal files changed during the backup; retrying");
                                std::thread::sleep(Duration::from_secs(2));
                                continue;
                            }
                            return Err(Error::new(
                                ErrorCode::Io,
                                "transient journal files kept changing while creating the backup; try again when the server is idle or stopped",
                            ));
                        }
                        Err(e) => {
                            let _ = std::fs::remove_file(&file);
                            return Err(e);
                        }
                    }
                }
                let md = std::fs::metadata(&file)?;
                progress.report(Some(1.0), &format!("backup {} ({})", file.display(), crate::util::human_size(md.len())));
                return Ok(ServerBackup { name: file.file_name().unwrap().to_string_lossy().into(), created: crate::util::now_rfc3339(), bytes: md.len(), source: "kilnctl".into() });
            }
            Some(1) if attempt < 3 => std::thread::sleep(Duration::from_secs(2)),  // a file changed while read: again
            _ => {
                let _ = std::fs::remove_file(&file);
                // GNU tar ends with 1 at a followed link that leads nowhere, and calls it a removed file
                let hint = if follow { ". If that is a link that leads nowhere, delete it or bring back what it leads to" } else { "" };
                return Err(Error::new(ErrorCode::Io, format!("{}{hint}", tar_failed(&out))));
            }
        }
    }
    let _ = std::fs::remove_file(&file);
    Err(Error::new(ErrorCode::Io, "the save kept changing during the backup"))
}

fn safe_name(name: &str) -> Result<()> {
    if name.is_empty() || name.contains('/') || name.contains('\\') || name.starts_with('.') || name.contains("..") {
        return Err(Error::invalid(format!("{name:?} is not a backup name")));
    }
    Ok(())
}

/// Server stopped: restores at once; running: stages it for the next start (Kiln.Saves backup_restore).
pub fn restore(instance: &ServerInstance, name: &str, progress: &mut dyn Progress) -> Result<()> {
    safe_name(name)?;
    let server = instance.local_dir()?.to_path_buf();
    let backups = list(instance)?;
    let b = backups.iter().find(|b| b.name == name).ok_or_else(|| Error::not_found(format!("no backup {name}")))?;
    if super::run::pid(instance).is_some() {
        if b.source == "mods-off" || b.by_core() {
            return Err(Error::new(ErrorCode::Conflict, "stop the server to restore this backup"));
        }
        if b.source != "kiln" {
            return Err(Error::new(ErrorCode::Conflict, "stop the server to restore a tarball backup"));
        }
        let c = admin(instance).ok_or_else(|| Error::new(ErrorCode::AdminUnavailable, "the running server has no admin connection"))?;
        let meta: serde_json::Value = crate::util::read_json(&server.join("kiln/backups").join(name).join("backup.json"))?.unwrap_or_default();
        let mut a = serde_json::Map::new();
        a.insert("name".into(), meta.get("name").cloned().unwrap_or_else(|| serde_json::Value::String(name.into())));
        c.call("backup_restore", a)?;
        progress.report(Some(1.0), "staged: restart the server to restore it");
        return Ok(());
    }
    let save = super::run::save_dir(instance)?;
    if b.source == "mods-off" {
        let id = name.strip_prefix(MODS_OFF).or_else(|| name.strip_prefix(MODS_OFF_RESTORE)).unwrap_or(name);
        let dir = backup_dir(instance)?;
        progress.report(Some(0.1), &format!("restoring {name}: the save and Kiln's world records, file by file"));
        let stopped = || match super::run::pid(instance) {
            Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to restore this backup (it runs again, pid {p})"))),
            None => Ok(()),
        };
        let out = crate::saves::restore_server_outcome(&dir, mods_off_id(instance), &crate::saves::server_backup_dirs(&server, &save), id, &stopped)?;
        let note = if out.world_files_omitted { format!(" ({})", crate::saves::WORLD_FILES_OMITTED_NOTE) } else { String::new() };
        let aside = match crate::saves::format_aside_summary(&out.world_files_aside) {
            Some(where_kept) => format!("; replaced world files were kept aside at {where_kept}"),
            None => String::new(),
        };
        progress.report(Some(1.0), &format!("restored {name}{note}{aside}; what it replaced is backed up in {}",
            crate::saves::server_store_dir(&dir, mods_off_id(instance)).join(&out.before.id).display()));
        return Ok(());
    }
    if b.by_core() {
        let id = [NEW_BUILD_RESTORE, NEW_BUILD, MISSING_CONTENT].iter().find_map(|p| name.strip_prefix(p)).unwrap_or(name);
        progress.report(Some(0.1), &format!("restoring {name}: the save and Kiln's world records, file by file"));
        let stopped = || match super::run::pid(instance) {
            Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to restore this backup (it runs again, pid {p})"))),
            None => Ok(()),
        };
        let out = crate::saves::restore_server_new_build_outcome(&server, &crate::saves::server_backup_dirs(&server, &save), id, &stopped)?;
        let note = if out.world_files_omitted { format!(" ({})", crate::saves::WORLD_FILES_OMITTED_NOTE) } else { String::new() };
        let aside = match crate::saves::format_aside_summary(&out.world_files_aside) {
            Some(where_kept) => format!("; replaced world files were kept aside at {where_kept}"),
            None => String::new(),
        };
        progress.report(Some(1.0), &format!("restored {name}{note}{aside}; what it replaced is backed up in {}",
            crate::saves::new_build_dir(&server).join(&out.before.id).display()));
        return Ok(());
    }
    // as a reset: with an unreadable enshrouded_server.json the save would go into a guessed folder
    let save = super::reset::save_dir(instance).map_err(|e| Error::new(e.code, format!("{}; nothing was changed", e.message)))?;
    let folder = backup_dir(instance)?;
    let source = if b.source == "kilnctl" { Source::Tarball(folder.join(name)) } else { Source::KilnSaves(server.join("kiln/backups").join(name)) };
    let stopped = || match super::run::pid(instance) {
        Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to restore this backup (it runs again, pid {p})"))),
        None => Ok(()),
    };
    progress.report(Some(0.1), &format!("unpacking {name}; nothing is changed yet"));
    let said = restore_over(&server, &save, &folder, mods_off_id(instance), &source, &stopped, progress)?;
    progress.report(Some(1.0), &format!("restored {name}{said}"));
    Ok(())
}

// ---- a tarball or a Kiln.Saves backup over the stopped server ----

/// What [`restore_over`] restores.
enum Source {
    /// A kilnctl tarball: `<savegame folder name>/`, then `kiln/data/` when the server had one.
    Tarball(PathBuf),
    /// The folder of a Kiln.Saves backup: `savegame/`, `worlds/`, `backup.json`.
    KilnSaves(PathBuf),
}

/// A backup unpacked into a staging folder: the parts it holds.
struct Unpacked {
    save: Option<PathBuf>,
    data: Option<PathBuf>,
    /// The folders of Kiln's records of the world ([`world_records`]), each with the backup's when it holds that one.
    records: Vec<(PathBuf, Option<PathBuf>)>,
}

/// The name of the staging folders in the server folder, a UUID after it.
const STAGING: &str = ".kiln-restore-";

/// One thing a restore replaces: what is at `live` (if anything) moves to `aside`, then `staged` (if the backup has it)
/// to `live`.
struct Swap {
    staged: Option<PathBuf>,
    live: PathBuf,
    aside: PathBuf,
}

/// One change made to the disk, so that it can be undone. The numbers are [`Swap`]s.
enum Did {
    Aside(usize),
    Placed(usize),
    Made(PathBuf),
}

/// Restores `source` over the stopped server. The whole backup is unpacked into a staging folder in the server folder
/// first; a failure up to there changes nothing. Then what the backup brings is swapped in ([`swap_in`]): the save
/// folder as a whole (a linked one stays a link, its contents are exchanged), Kiln's records of the world as a whole with
/// it ([`world_records`], also those the backup lacks), of the rest of `kiln/data` what the backup has (the server's
/// other files stay).
/// All of it, or everything is put back. Returns what to say after "restored <name>".
fn restore_over(server: &Path, save: &Path, backups: &Path, id: &str, source: &Source, stopped: &dyn Fn() -> Result<()>,
                progress: &mut dyn Progress) -> Result<String> {
    let unchanged = |e: Error| Error::new(e.code, format!("{}; nothing was changed", e.message));
    // the save folder is moved as a whole: never the server folder, one that holds it, a home folder or the backups
    super::reset::check_save_dir(server, save, backups).map_err(|_| unchanged(Error::invalid(format!(
        "the savegame folder {} is not a folder of its own, so it cannot be replaced (set saveDirectory in \
         enshrouded_server.json)", save.display()))))?;
    if is_link(save) && !save.is_dir() {
        return Err(unchanged(Error::not_found(format!("the savegame folder {} is a link to a folder that is not there (is its \
            disk connected?)", save.display()))));
    }
    std::fs::create_dir_all(backups).map_err(crate::util::io_at(backups, "creating")).map_err(unchanged)?;
    // the saves' lock of the server: no other restore, backup or reset meanwhile, and a start is refused
    let _lock = crate::saves::server_lock(backups, id).map_err(unchanged)?;
    stopped().map_err(unchanged)?;
    // what a restore that was killed left: copies of a backup only
    remove_staging(server, progress);
    let staging = server.join(format!("{STAGING}{}", crate::util::uuid_v4()?));
    std::fs::create_dir(&staging).map_err(crate::util::io_at(&staging, "creating")).map_err(unchanged)?;
    let done = (|| -> Result<String> {
        let parts = unpack(source, &staging, save).map_err(unchanged)?;
        stopped().map_err(unchanged)?;
        let aside = new_aside(backups).map_err(unchanged)?;
        let swaps = plan(server, save, &parts, &aside).map_err(|e| {
            let _ = std::fs::remove_dir(&aside);
            unchanged(e)
        })?;
        progress.report(Some(0.7), &format!("moving what the backup replaces to {}", aside.display()));
        let data = server.join("kiln/data");
        let unrecorded = parts.save.is_some() && parts.records.iter().any(|(rel, staged)| {
            staged.is_none() && data.join(rel).read_dir().is_ok_and(|mut r| r.next().is_some())
        });
        swap_all(&swaps, &aside)?;
        let mut said = String::new();
        if parts.save.is_none() {
            said.push_str(" (the backup holds no save: the world is as it was)");
        }
        if unrecorded {
            said.push_str(" (Kiln's records of the world that the backup lacks were put aside)");
        } else if parts.data.is_none() && data.is_dir() {
            said.push_str(" (the backup holds no kiln/data: that is as it was)");
        }
        if matches!(source, Source::KilnSaves(_)) && parts.save.is_some() {
            said.push_str(" (a Kiln.Saves backup does not include temporary blocks or spawned-entity lists, so the current ones were left as they are)");
        }
        // empty when there was nothing to replace
        if std::fs::remove_dir(&aside).is_err() {
            said.push_str(&format!("; what it replaced is in {}", aside.display()));
        }
        Ok(said)
    })();
    // copies of the backup only: what was replaced is in `aside`
    #[cfg(test)]
    if done.as_ref().is_err_and(restore_tests::is_power_cut) {
        return done;
    }
    remove_staging(server, progress);
    done
}

/// Deletes the staging folders in the server folder. Only under the saves' lock: no other restore uses one then.
fn remove_staging(server: &Path, progress: &mut dyn Progress) {
    for e in std::fs::read_dir(server).into_iter().flatten().flatten() {
        let dir = e.path();
        if e.file_name().to_string_lossy().starts_with(STAGING) && real_dir(&dir) {
            // a backup's folders can be read-only
            let _ = crate::util::make_tree_writable(&dir);
            if let Err(e) = std::fs::remove_dir_all(&dir) {
                progress.report(None, &format!("{} could not be deleted yet ({e}); the next restore deletes it", dir.display()));
            }
        }
    }
}

/// A link (on Windows a junction too). A trailing slash would be followed, so it is dropped first.
fn is_link(p: &Path) -> bool {
    crate::util::clean(p).symlink_metadata().is_ok_and(|m| m.file_type().is_symlink())
}

/// A folder itself, not a link to one.
fn real_dir(p: &Path) -> bool {
    p.symlink_metadata().is_ok_and(|m| m.is_dir())
}

/// A file itself, not a link to one.
fn real_file(p: &Path) -> bool {
    p.symlink_metadata().is_ok_and(|m| m.is_file())
}

fn entries(dir: &Path) -> Result<Vec<std::fs::DirEntry>> {
    let mut out = std::fs::read_dir(dir).and_then(|r| r.collect::<std::io::Result<Vec<_>>>()).map_err(crate::util::io_at(dir, "reading"))?;
    out.sort_by_key(std::fs::DirEntry::file_name);
    Ok(out)
}

/// Puts the whole backup into `staging` (`<save>/`, `kiln/data/`) and says which parts it holds.
fn unpack(source: &Source, staging: &Path, save: &Path) -> Result<Unpacked> {
    match source {
        Source::Tarball(file) => unpack_tarball(file, staging)?,
        Source::KilnSaves(dir) => copy_kiln_backup(dir, staging)?,
    }
    let kiln = staging.join("kiln");
    if real_dir(&kiln) && entries(&kiln)?.iter().any(|e| e.file_name() != "data") {
        return Err(Error::new(ErrorCode::Schema, "the backup's save folder is called kiln, as Kiln's own folder is: the two cannot \
            be told apart"));
    }
    let data = kiln.join("data");
    let data = (real_dir(&kiln) && real_dir(&data)).then_some(data);
    let save = match source {
        Source::Tarball(_) => staged_save(staging, save)?,
        Source::KilnSaves(_) => Some(staging.join("savegame")),
    };
    if save.is_none() && data.is_none() {
        return Err(Error::new(ErrorCode::Schema, "the backup holds neither a save nor kiln/data"));
    }
    let records = world_records(source, save.is_some()).into_iter().map(|rel| {
        // a link in its place holds no records
        let staged = data.as_ref().map(|d| d.join(&rel)).filter(|p| real_dir(p));
        (rel, staged)
    }).collect();
    Ok(Unpacked { save, data, records })
}

/// The folders in `kiln/data` that hold Kiln's records of the world, named by its id and nothing else in them: they are
/// exchanged with the save. A tarball holds all of `kiln/data`, so what it lacks was not there when it was made, and
/// today's would speak of a newer world. A Kiln.Saves backup only ever holds `worlds`; what else it lacks says nothing.
fn world_records(source: &Source, with_save: bool) -> Vec<PathBuf> {
    if !with_save || matches!(source, Source::KilnSaves(_)) {
        return vec!["worlds".into()];
    }
    let none = Path::new("");
    let mut out: Vec<PathBuf> = crate::saves::server_backup_dirs(none, none).into_iter().filter(|d| d.label != "savegame")
        .filter_map(|d| d.path.strip_prefix(crate::paths::game::DATA).ok().map(Path::to_path_buf)).collect();
    // the journal of temporary blocks and the list of what Kiln.Spawn made
    out.extend([Path::new("kiln.build").join("transient"), "spawn".into()]);
    out
}

fn unpack_tarball(file: &Path, into: &Path) -> Result<()> {
    // listed first: a damaged archive is found before a byte of it is written, and the sizes say whether it fits
    let mut list = crate::hostenv::command("tar");
    list.arg("-tvzf").arg(file);
    if let Some(need) = listed_bytes(&tar_output(list, "the backup cannot be read")?) {
        room(into, need)?;
    }
    let mut extract = crate::hostenv::command("tar");
    extract.arg("-xzf").arg(file).arg("-C").arg(into);
    tar_output(extract, "the backup could not be unpacked")?;
    Ok(())
}

/// Runs tar. A non-zero exit is an error.
fn tar_output(mut tar: std::process::Command, what: &str) -> Result<Vec<u8>> {
    let out = tar.output().map_err(|e| Error::new(ErrorCode::Io, format!("running tar: {e}")))?;
    if !out.status.success() {
        return Err(Error::new(ErrorCode::Io, format!("{what}: {}", tar_failed(&out))));
    }
    Ok(out.stdout)
}

/// How tar ended and the first line it wrote about it.
fn tar_failed(out: &std::process::Output) -> String {
    let why = String::from_utf8_lossy(&out.stderr);
    let why = why.lines().map(str::trim).find(|l| !l.is_empty()).unwrap_or("no reason given");
    format!("tar failed ({}): {why}", out.status)
}

/// The bytes of the files `tar -tvzf` lists. GNU tar writes `mode owner/group size 2026-12-23 ..`, bsdtar (Windows'
/// tar) `mode links owner group size Dec 23 ..`. None when a file's line is neither.
fn listed_bytes(list: &[u8]) -> Option<u64> {
    const MONTHS: [&str; 12] = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    let mut total = 0u64;
    for line in String::from_utf8_lossy(list).lines().filter(|l| l.starts_with('-')) {
        let fields: Vec<&str> = line.split_whitespace().collect();
        let size = fields.windows(2).find_map(|w| {
            let date = MONTHS.contains(&w[1]) || (w[1].len() == 10 && w[1].as_bytes()[4] == b'-');
            date.then(|| w[0].parse::<u64>().ok()).flatten()
        })?;
        total = total.saturating_add(size);
    }
    Some(total)
}

/// Refuses when the disk of `at` has less than `need` free. Unknown free space refuses nothing: unpacking finds out.
fn room(at: &Path, need: u64) -> Result<()> {
    #[cfg(test)]
    if let Some(free) = restore_tests::forced_free_space() {
        return if free < need {
            Err(Error::new(ErrorCode::Io, format!("not enough free space to unpack the backup \
                ({} needed, {} free)", crate::util::human_size(need), crate::util::human_size(free))))
        } else {
            Ok(())
        };
    }
    match crate::data_folder::space_at(at) {
        Some(s) if s.free < need => Err(Error::new(ErrorCode::Io, format!("not enough free space to unpack the backup \
            ({} needed, {} free)", crate::util::human_size(need), crate::util::human_size(s.free)))),
        _ => Ok(()),
    }
}

/// Copies a Kiln.Saves backup into the staging layout and checks every file its backup.json lists.
fn copy_kiln_backup(dir: &Path, staging: &Path) -> Result<()> {
    let (savegame, worlds) = (dir.join("savegame"), dir.join("worlds"));
    room(staging, dir_size(&savegame) + dir_size(&worlds))?;
    let data = staging.join("kiln").join("data");
    crate::util::copy_tree(&savegame, &staging.join("savegame"))?;
    if worlds.is_dir() {
        crate::util::copy_tree(&worlds, &data.join("worlds"))?;
    }
    let meta: serde_json::Value = crate::util::read_json(&dir.join("backup.json"))?.unwrap_or_default();
    let Some(files) = meta.get("files").and_then(|f| f.as_array()).filter(|f| !f.is_empty()) else {
        return Err(Error::new(ErrorCode::Schema, "the backup's backup.json lists no files, so it cannot be checked"));
    };
    for f in files {
        let rel = f.get("path").and_then(|p| p.as_str()).unwrap_or_default();
        crate::saves::backup_relative(rel)?;
        let copy = if rel.starts_with("worlds/") { data.join(rel) } else { staging.join(rel) };
        let whole = crate::hash::sha256_file(&copy).is_ok_and(|(sha, size)| {
            f.get("size").and_then(|s| s.as_u64()) == Some(size)
                && f.get("sha256").and_then(|s| s.as_str()).is_some_and(|want| want.eq_ignore_ascii_case(&sha))
        });
        if !whole {
            return Err(Error::new(ErrorCode::HashMismatch, format!("the backup is incomplete or damaged ({rel})")));
        }
    }
    Ok(())
}

/// The save folder in an unpacked tarball: the one with the folder's name, else the only other folder beside `kiln`
/// (a backup made before saveDirectory was changed). None: the tarball holds no save.
fn staged_save(staging: &Path, save: &Path) -> Result<Option<PathBuf>> {
    let found: Vec<_> = entries(staging)?.into_iter().map(|e| e.path()).filter(|p| p.file_name() != Some(std::ffi::OsStr::new("kiln"))).collect();
    if found.is_empty() {
        return Ok(None);
    }
    let own = found.iter().find(|p| p.file_name() == save.file_name());
    match own.or_else(|| (found.len() == 1).then(|| &found[0])) {
        Some(p) if real_dir(p) => Ok(Some(p.clone())),
        Some(p) if p.symlink_metadata().is_ok_and(|m| m.file_type().is_symlink()) => Err(Error::new(ErrorCode::Schema,
            "the backup holds only a link for the save folder, not the save itself")),
        _ => Err(Error::new(ErrorCode::Schema, "the backup does not hold one save folder")),
    }
}

/// A new `before-restore-<stamp>` folder (`-2`, `-3` when one was made in the same second).
fn new_aside(backups: &Path) -> Result<PathBuf> {
    let base = format!("before-restore-{}", crate::util::stamp(std::time::SystemTime::now()));
    for n in 1..1000 {
        let dir = backups.join(if n == 1 { base.clone() } else { format!("{base}-{n}") });
        match std::fs::create_dir(&dir) {
            Ok(()) => return Ok(dir),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(e) => return Err(crate::util::io_at(&dir, "creating")(e)),
        }
    }
    Err(Error::new(ErrorCode::Conflict, "too many restores in one second"))
}

/// What the backup replaces, the save first. `aside` keeps the layout `savegame/`, `kiln-data/`.
fn plan(server: &Path, save: &Path, parts: &Unpacked, aside: &Path) -> Result<Vec<Swap>> {
    let mut swaps = Vec::new();
    let (live, kept) = (server.join("kiln").join("data"), aside.join("kiln-data"));
    // Kiln's records of the world go with the save, as a whole: today's leave before the save is exchanged, also those
    // the backup lacks, and the backup's come after it. Stopped in between, no save is beside another's records.
    for (rel, staged) in &parts.records {
        if parts.save.is_some() || staged.is_some() {
            swaps.push(Swap { staged: None, live: live.join(rel), aside: kept.join(rel) });
        }
    }
    if let Some(staged) = &parts.save {
        let old_save = aside.join("savegame");
        if is_link(save) {
            // a linked save folder stays a link: today's files leave the folder it leads to, then the backup's arrive.
            // (Not the folder itself: it may be the root of a disk, or in a folder this user may not write.)
            for e in entries(save)? {
                swaps.push(Swap { staged: None, live: e.path(), aside: old_save.join(e.file_name()) });
            }
            for e in entries(staged)? {
                swaps.push(Swap { staged: Some(e.path()), live: save.join(e.file_name()), aside: old_save.join(e.file_name()) });
            }
        } else {
            swaps.push(Swap { staged: Some(staged.clone()), live: save.to_path_buf(), aside: old_save });
        }
    }
    for (rel, staged) in parts.records.iter().filter(|(_, staged)| staged.is_some()) {
        swaps.push(Swap { staged: staged.clone(), live: live.join(rel), aside: kept.join(rel) });
    }
    if let Some(data) = &parts.data {
        let records: Vec<PathBuf> = parts.records.iter().map(|(rel, _)| data.join(rel)).collect();
        merge(data, &live, &kept, &records, &mut swaps)?;
    }
    Ok(swaps)
}

/// The rest of kiln/data: a folder the server has too is entered, everything else the backup brings replaces what is
/// there. `records` have their own swaps: left out, and a folder that holds one is entered, never moved whole.
fn merge(staged: &Path, live: &Path, aside: &Path, records: &[PathBuf], swaps: &mut Vec<Swap>) -> Result<()> {
    if records.iter().any(|r| r == staged) {
        return Ok(());
    }
    if real_dir(staged) && (live.is_dir() || records.iter().any(|r| r.starts_with(staged))) {
        for e in entries(staged)? {
            merge(&e.path(), &live.join(e.file_name()), &aside.join(e.file_name()), records, swaps)?;
        }
    } else {
        swaps.push(Swap { staged: Some(staged.to_path_buf()), live: live.to_path_buf(), aside: aside.to_path_buf() });
    }
    Ok(())
}

/// Makes every swap, or none: after a failure what was done is undone, newest first.
fn swap_all(swaps: &[Swap], aside: &Path) -> Result<()> {
    let mut did = Vec::new();
    let Err(failed) = swap_in(swaps, &mut did) else { return Ok(()) };
    #[cfg(test)]
    if restore_tests::is_power_cut(&failed) {
        return Err(failed);
    }
    let stuck = put_back(swaps, &did);
    let message = if stuck.is_empty() {
        let _ = std::fs::remove_dir(aside);
        format!("{}; everything was put back, nothing was changed", failed.message)
    } else {
        format!("{}; NOT everything could be put back: {}. What was there before is in {}", failed.message, stuck.join("; "), aside.display())
    };
    Err(Error::new(failed.code, message))
}

fn swap_in(swaps: &[Swap], did: &mut Vec<Did>) -> Result<()> {
    for (i, s) in swaps.iter().enumerate() {
        match s.live.symlink_metadata() {
            Ok(_) => {
                #[cfg(test)]
                restore_tests::before_aside(&s.live)?;
                make_parents(&s.aside, did)?;
                if let Err((e, copied)) = move_entry(&s.live, &s.aside) {
                    if copied {
                        did.push(Did::Aside(i));
                    }
                    return Err(e);
                }
                did.push(Did::Aside(i));
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            // never put a file over one that could not be looked at
            Err(e) => return Err(crate::util::io_at(&s.live, "reading")(e)),
        }
        let Some(staged) = &s.staged else { continue };
        #[cfg(test)]
        restore_tests::before_placing(&s.live)?;
        make_parents(&s.live, did)?;
        let moved = move_entry(staged, &s.live);
        // also after a failure: nothing was at `live`, so whatever is there now is what this move left
        did.push(Did::Placed(i));
        // (e, true): the whole copy is in place, only the staged one could not be removed
        if let Err((e, false)) = moved {
            return Err(e);
        }
    }
    Ok(())
}

/// Creates the missing folders above `path`.
fn make_parents(path: &Path, did: &mut Vec<Did>) -> Result<()> {
    let missing: Vec<&Path> = path.ancestors().skip(1).take_while(|p| !p.exists()).collect();
    for dir in missing.into_iter().rev() {
        std::fs::create_dir(dir).map_err(crate::util::io_at(dir, "creating"))?;
        did.push(Did::Made(dir.to_path_buf()));
    }
    Ok(())
}

/// Undoes `did`, newest first. Returns what could not be put back, as sentences.
fn put_back(swaps: &[Swap], did: &[Did]) -> Vec<String> {
    let mut stuck = Vec::new();
    // by path: Kiln's records of the world leave and arrive in two swaps
    let mut in_the_way: Vec<&Path> = Vec::new();
    for d in did.iter().rev() {
        match d {
            // a copy of the backup: removed
            Did::Placed(i) => {
                if let Err(e) = remove_entry(&swaps[*i].live) {
                    in_the_way.push(&swaps[*i].live);
                    stuck.push(format!("{} still holds the backup's copy ({e})", swaps[*i].live.display()));
                }
            }
            Did::Aside(i) => {
                let s = &swaps[*i];
                let back = if in_the_way.contains(&s.live.as_path()) {
                    false
                } else if s.live.symlink_metadata().is_ok() {
                    // the move aside stopped while `live` was being removed: filled up again from the whole copy
                    let filled = copy_entry(&s.aside, &s.live).is_ok();
                    if filled {
                        let _ = remove_entry(&s.aside);
                    }
                    filled
                } else {
                    !matches!(move_entry(&s.aside, &s.live), Err((_, false)))
                };
                if !back {
                    stuck.push(format!("{} belongs in {}", s.aside.display(), s.live.display()));
                }
            }
            Did::Made(dir) => {
                let _ = std::fs::remove_dir(dir);
            }
        }
    }
    stuck
}

fn rename(from: &Path, to: &Path) -> std::io::Result<()> {
    #[cfg(test)]
    restore_tests::before_rename()?;
    let start = std::time::Instant::now();
    loop {
        match std::fs::rename(from, to) {
            // Windows: an antivirus may be reading what was just unpacked, and nobody renames it for that moment
            // (5: access denied, 32: sharing violation)
            Err(e) if cfg!(windows) && matches!(e.raw_os_error(), Some(5 | 32)) && start.elapsed() < Duration::from_secs(5) => {
                std::thread::sleep(Duration::from_millis(50));
            }
            done => return done,
        }
    }
}

/// Moves a file, folder or link to where nothing is. To another disk a rename is refused: then a copy, checked, and the
/// original removed. `Err((_, false))`: `from` is whole and `to` holds nothing; `Err((_, true))`: `to` holds the whole
/// copy, but `from` could not be removed whole.
fn move_entry(from: &Path, to: &Path) -> std::result::Result<(), (Error, bool)> {
    match rename(from, to) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::CrossesDevices => {
            if let Err(e) = copy_entry(from, to) {
                let _ = remove_entry(to);
                return Err((e, false));
            }
            if let Some(folder) = to.parent() {
                let _ = crate::durable::flush_dir(folder);
            }
            remove_entry(from).map_err(|e| (crate::util::io_at(from, "removing")(e), true))
        }
        Err(e) => Err((crate::util::io_at(from, "moving")(e), false)),
    }
}

/// Copies a file, folder or link (the link itself, never what it leads to) to `to`, every file read back and flushed.
fn copy_entry(from: &Path, to: &Path) -> Result<()> {
    let meta = from.symlink_metadata().map_err(crate::util::io_at(from, "reading"))?;
    if meta.file_type().is_symlink() {
        let target = std::fs::read_link(from).map_err(crate::util::io_at(from, "reading"))?;
        if std::fs::read_link(to).is_ok_and(|t| t == target) {
            return Ok(());
        }
        #[cfg(unix)]
        std::os::unix::fs::symlink(&target, to).map_err(crate::util::io_at(to, "linking"))?;
        #[cfg(windows)]
        if from.is_dir() {
            std::os::windows::fs::symlink_dir(&target, to).map_err(crate::util::io_at(to, "linking"))?;
        } else {
            std::os::windows::fs::symlink_file(&target, to).map_err(crate::util::io_at(to, "linking"))?;
        }
    } else if meta.is_dir() {
        std::fs::create_dir_all(to).map_err(crate::util::io_at(to, "creating"))?;
        for e in entries(from)? {
            copy_entry(&e.path(), &to.join(e.file_name()))?;
        }
        // not every disk can flush a folder
        let _ = crate::durable::flush_dir(to);
        // a disk without permissions keeps its own
        let _ = std::fs::set_permissions(to, meta.permissions());
    } else if !meta.is_file() {
        // reading a pipe would wait for ever
        return Err(Error::invalid(format!("{} is not a file, folder or link", from.display())));
    } else {
        // already there (what a removal that stopped halfway left), and perhaps read-only: not written again
        if real_file(to) && crate::hash::sha256_file(from)? == crate::hash::sha256_file(to)? {
            return Ok(());
        }
        #[cfg(test)]
        restore_tests::before_copy_file(to)?;
        std::fs::copy(from, to).map_err(crate::util::io_at(to, "copying to"))?;
        if crate::hash::sha256_file(from)? != crate::hash::sha256_file(to)? {
            return Err(Error::new(ErrorCode::HashMismatch, format!("{} differs from its copy", from.display())));
        }
        // Windows flushes through a writable handle only
        if !(cfg!(windows) && meta.permissions().readonly()) {
            crate::durable::flush_file(to)?;
        }
    }
    Ok(())
}

/// Removes a file, folder or link; a link is never followed. Nothing there is fine.
fn remove_entry(p: &Path) -> std::io::Result<()> {
    match p.symlink_metadata() {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e),
        Ok(m) if m.is_dir() => std::fs::remove_dir_all(p),
        // Windows removes a link to a folder as a folder
        Ok(_) => std::fs::remove_file(p).or_else(|_| std::fs::remove_dir(p)),
    }
}

#[cfg(test)]
#[path = "backup_restore_tests.rs"]
mod restore_tests;
