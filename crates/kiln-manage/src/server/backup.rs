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
//! all of it or none ([`restore_over`]); one that was cut short is taken back before the next start ([`settle_restore`]),
//! unless the world's files changed since (the server ran without Kiln, or somebody changed them): that one stays.
//! These folders are listed too (`replaced`). A `mods-off` backup is put back file by file, all or nothing, after a backup of
//! what it replaces into its own set (crate::saves::restore_server). While it runs: a kiln backup is staged for the
//! next start (Kiln.Saves `backup_restore`); the others are refused.

use super::instance::ServerInstance;
use crate::saves::WithoutMods;
use crate::task::Progress;
use crate::util::is_link;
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
    /// core before a world lost things from mods it was saved with, 0.2.0-dev.33.23; in the same folder) | "replaced" (what a
    /// restore of a tarball or a Kiln.Saves backup put aside: `<backup_dir>/before-restore-<stamp>/`, 0.2.0-dev.33.31)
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
///
/// (0.2.0-dev.33.31) A restore that was cut short is taken back before all that ([`settle_restore`]); an error refuses
/// the start too: the game would make a new world where the old one belongs.
pub fn before_start(dir: &Path, save_dir: &Path, backup_dir: &Path, id: &str) -> Result<Option<String>> {
    let settled = settle_restore(dir, backup_dir, id)
        .map_err(|e| Error::new(e.code, format!("the server was not started: {}", e.message)))?;
    let backed_up = backup_before_start(dir, save_dir, backup_dir, id)?;
    Ok(match (settled, backed_up) {
        (Some(a), Some(b)) => Some(format!("{a}. {b}")),
        (a, b) => a.or(b),
    })
}

fn backup_before_start(dir: &Path, save_dir: &Path, backup_dir: &Path, id: &str) -> Result<Option<String>> {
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
            let replaced = name.starts_with(MODS_OFF_RESTORE) && real_dir(&e.path());
            if !replaced && !name.ends_with(".tar.gz") {
                continue;
            }
            let md = e.metadata()?;
            let created = md.modified().map(crate::util::fmt_utc).unwrap_or_default();
            if replaced {
                if ["savegame", "kiln-data"].iter().any(|d| e.path().join(d).read_dir().is_ok_and(|mut r| r.next().is_some())) {
                    out.push(ServerBackup { name, created, bytes: dir_size(&e.path()), source: "replaced".into() });
                }
                continue;
            }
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
    create_with(instance, true, progress)
}

/// The backup before something replaces what is there. A save folder without a save must not stop it: that is when a
/// restore is needed most. It holds Kiln's records and whatever else is there.
pub fn create_safety(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<ServerBackup> {
    create_with(instance, false, progress)
}

fn create_with(instance: &ServerInstance, needs_save: bool, progress: &mut dyn Progress) -> Result<ServerBackup> {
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
    let stopped = || match super::run::pid_for_change(instance)? {
        Some(p) => Err(Error::new(ErrorCode::Conflict, format!("the server is running (pid {p})"))),
        None => Ok(()),
    };
    if super::run::pid(instance).is_none() {
        match settle_restore_checked(instance.local_dir()?, &backup_dir(instance)?, mods_off_id(instance), &stopped) {
            Ok(Some(line)) => progress.report(None, &line),
            Ok(None) => {}
            // If the server started between the pid check and taking the lock, skip settling and let tarball back up live.
            Err(e) if e.code == ErrorCode::Conflict && super::run::pid(instance).is_some() => {}
            Err(e) => return Err(e),
        }
    }
    // no restore, reset or settling of a cut restore moves the world while it is read; a start is not refused
    let _world = crate::saves::server_backup_lock(&backup_dir(instance)?, mods_off_id(instance))?;
    // the save folder as a restore finds it: a config that cannot be read refuses the backup, never one of ./savegame
    tarball(instance, &super::run::save_dir(instance)?, false, needs_save, progress)
}

/// A reset passes the exact save folder it checked and needs even the temporary files it will delete.
pub(super) fn tarball(instance: &ServerInstance, save: &Path, for_reset: bool, needs_save: bool, progress: &mut dyn Progress) -> Result<ServerBackup> {
    let server = instance.local_dir()?;
    if !save.is_dir() {
        return Err(Error::not_found(format!("no savegame folder yet ({})", save.display())));
    }
    let b = backup_dir(instance)?;
    crate::durable::ensure_dir(&b)?;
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
        let journal = crate::saves::transient_state(server);
        let out = crate::hostenv::command("tar").args(&args).output().map_err(|e| Error::new(ErrorCode::Io, format!("running tar: {e}")))?;
        #[cfg(test)]
        restore_tests::after_tar();
        match out.status.code() {
            Some(0) => {
                // a reset's server is stopped, and it needs the files as they are
                if !for_reset && with_data && (journal.is_none() || crate::saves::transient_state(server) != journal) {
                    if attempt < 3 {
                        progress.report(None, "Kiln's journal of temporary blocks was rewritten during the backup; retrying");
                        std::thread::sleep(Duration::from_secs(2));
                        continue;
                    }
                    progress.report(None, crate::saves::TRANSIENT_KEPT_CHANGING);
                }
                if !for_reset {
                    check_tarball(instance, save, &file, needs_save).inspect_err(|_| { let _ = std::fs::remove_file(&file); })?;
                }
                crate::saves::flush_backup(&file)?;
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

/// Check the actual tarball before reporting success. A directory can
/// contain only excluded files, and Kiln's records alone are not the save.
/// A reset verifies its snapshot separately, including records-only worlds.
/// `needs_save` false: the backup before an update or a restore, where a save folder without a save is fine.
pub fn check_tarball(instance: &ServerInstance, save: &Path, file: &Path, needs_save: bool) -> Result<()> {
    if super::reset::world_save_dir(instance)? != save {
        return Err(Error::new(ErrorCode::Conflict, "saveDirectory changed during the backup. Try again."));
    }
    let name = save.file_name().ok_or_else(|| Error::invalid("savegame folder name"))?;
    let mut list = crate::hostenv::command("tar");
    list.arg("-tvzf").arg(file).arg("--").arg(name);
    let lines = tar_output(list, "the save could not be checked")?;
    if needs_save && !lines.split(|&b| b == b'\n').any(|l| l.starts_with(b"-")) {
        return Err(Error::not_found(format!("no save files to back up in {}", save.display())));
    }
    Ok(())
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
    if super::run::pid_for_change(instance)?.is_some() {
        if matches!(b.source.as_str(), "mods-off" | "replaced") || b.by_core() {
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
    let stopped = || match super::run::pid_for_change(instance)? {
        Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to restore this backup (it runs again, pid {p})"))),
        None => Ok(()),
    };
    check_no_native_restore_active(&server)?;
    // else the next start would take this restore back with the one that was cut short
    if let Some(line) = settle_restore_checked(&server, &backup_dir(instance)?, mods_off_id(instance), &stopped)? {
        progress.report(None, &line);
        if !list(instance)?.iter().any(|b| b.name == name) {
            // asked for was what that restore had put aside: it is back in place
            progress.report(Some(1.0), &line);
            return Ok(());
        }
    }
    // never a guessed folder: with an unreadable enshrouded_server.json the save would go into one (every kind of
    // restore: the file-by-file ones below copy the world into it as well); saveDirectory alone says where it is
    let save = super::reset::world_save_dir(instance).map_err(|e| Error::new(e.code, format!("{}; nothing was changed", e.message)))?;
    if b.source == "mods-off" || b.by_core() {
        super::reset::check_save_dir(&server, &save, &backup_dir(instance)?)
            .map_err(|_| Error::invalid(format!("the savegame folder {} is not a folder of its own; nothing was changed", save.display())))?;
    }
    if b.source == "mods-off" {
        let id = name.strip_prefix(MODS_OFF).or_else(|| name.strip_prefix(MODS_OFF_RESTORE)).unwrap_or(name);
        let dir = backup_dir(instance)?;
        progress.report(Some(0.1), &format!("restoring {name}: the save and Kiln's world records, file by file"));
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
        let dir = backup_dir(instance)?;
        progress.report(Some(0.1), &format!("restoring {name}: the save and Kiln's world records, file by file"));
        let _lock = crate::saves::server_lock(&dir, mods_off_id(instance))?;
        let _world = crate::saves::server_world_write_lock(&dir, mods_off_id(instance))?;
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
    let folder = backup_dir(instance)?;
    let source = match b.source.as_str() {
        "kilnctl" => Source::Tarball(folder.join(name)),
        "replaced" => Source::Replaced(folder.join(name)),
        _ => Source::KilnSaves(server.join("kiln/backups").join(name)),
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
    /// What an earlier restore replaced ([`new_aside`]): `savegame/`, `kiln-data/`, [`REPLACED`].
    Replaced(PathBuf),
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
    /// Of the save or Kiln's records of the world: they only come back together ([`put_back`]).
    world: bool,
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
    // the saves' lock of the server (then world write lock, then core's new-build lock): no other restore, backup or
    // reset meanwhile, and a start is refused
    let _lock = crate::saves::server_lock(backups, id).map_err(unchanged)?;
    let _world = crate::saves::server_world_write_lock(backups, id).map_err(unchanged)?;
    let _core = crate::saves::new_build_lock(server).map_err(unchanged)?;
    stopped().map_err(unchanged)?;
    check_no_native_restore_active(server).map_err(unchanged)?;
    // what a restore that was killed left: copies of a backup only
    remove_staging(server, progress);
    let staging = server.join(format!("{STAGING}{}", crate::util::uuid_v4()?));
    std::fs::create_dir(&staging).map_err(crate::util::io_at(&staging, "creating")).map_err(unchanged)?;
    let done = (|| -> Result<String> {
        let parts = unpack(source, &staging, save).and_then(|parts| flush_all(&staging).map(|()| parts)).map_err(unchanged)?;
        stopped().map_err(unchanged)?;
        let aside = new_aside(backups).map_err(unchanged)?;
        let (swaps, marker) = plan(server, save, &parts, &aside).and_then(|swaps| {
            let marker = Marker::new(server, save, source, &aside, &swaps, parts.save.as_deref())?;
            crate::durable::replace(&server.join(MARKER), &serde_json::to_vec_pretty(&marker)?)?;
            Ok((swaps, marker))
        }).map_err(|e| {
            let _ = std::fs::remove_dir(&aside);
            unchanged(e)
        })?;
        #[cfg(test)]
        restore_tests::step();
        progress.report(Some(0.7), &format!("moving what the backup replaces to {}", aside.display()));
        let data = server.join("kiln/data");
        let unrecorded = parts.save.is_some() && parts.records.iter().any(|(rel, staged)| {
            staged.is_none() && data.join(rel).read_dir().is_ok_and(|mut r| r.next().is_some())
        });
        swap_all(server, &swaps, &aside)?;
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
            // for a restore of this folder: which of Kiln's records were not there either
            let _ = crate::util::write_json_atomic(&aside.join(REPLACED), &marker);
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

/// A folder itself, not a link to one.
fn real_dir(p: &Path) -> bool {
    let cleaned = crate::util::clean(p);
    cleaned.symlink_metadata().is_ok_and(|m| m.is_dir() && !crate::util::is_link_path(&cleaned, &m))
}

/// A file itself, not a link to one.
fn real_file(p: &Path) -> bool {
    let cleaned = crate::util::clean(p);
    cleaned.symlink_metadata().is_ok_and(|m| m.is_file() && !crate::util::is_link_path(&cleaned, &m))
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
        Source::Replaced(dir) => {
            room(staging, dir_size(dir))?;
            for (from, to) in [("savegame", staging.join("savegame")), ("kiln-data", staging.join("kiln").join("data"))] {
                if real_dir(&dir.join(from)) {
                    std::fs::create_dir_all(to.parent().unwrap_or(staging)).map_err(crate::util::io_at(&to, "creating"))?;
                    copy_entry(&dir.join(from), &to)?;
                }
            }
        }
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
        Source::Replaced(_) => Some(staging.join("savegame")).filter(|p| real_dir(p)),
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
/// What a restore replaced names the ones that restore exchanged (one made before 0.2.0-dev.33.31: those it holds).
fn world_records(source: &Source, with_save: bool) -> Vec<PathBuf> {
    if !with_save || matches!(source, Source::KilnSaves(_)) {
        return vec!["worlds".into()];
    }
    let none = Path::new("");
    let mut out: Vec<PathBuf> = crate::saves::server_backup_dirs(none, none).into_iter().filter(|d| d.label != "savegame")
        .filter_map(|d| d.path.strip_prefix(crate::paths::game::DATA).ok().map(Path::to_path_buf)).collect();
    // the journal of temporary blocks and the list of what Kiln.Spawn made
    out.extend([Path::new("kiln.build").join("transient"), "spawn".into()]);
    if let Source::Replaced(dir) = source {
        let marker = crate::util::read_json::<Marker>(&dir.join(REPLACED)).ok().flatten();
        out.retain(|rel| {
            let at = Path::new("kiln-data").join(rel);
            real_dir(&dir.join(&at)) || marker.as_ref().is_some_and(|m| m.paths.iter().any(|p| Path::new(&p.at) == at))
        });
    }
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
        Some(p) if is_link(p) => Err(Error::new(ErrorCode::Schema,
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
            swaps.push(Swap { staged: None, live: live.join(rel), aside: kept.join(rel), world: true });
        }
    }
    if let Some(staged) = &parts.save {
        let old_save = aside.join("savegame");
        if is_link(save) {
            // a linked save folder stays a link: today's files leave the folder it leads to, then the backup's arrive.
            // (Not the folder itself: it may be the root of a disk, or in a folder this user may not write.)
            for e in entries(save)? {
                swaps.push(Swap { staged: None, live: e.path(), aside: old_save.join(e.file_name()), world: true });
            }
            for e in entries(staged)? {
                swaps.push(Swap { staged: Some(e.path()), live: save.join(e.file_name()), aside: old_save.join(e.file_name()),
                    world: true });
            }
        } else {
            swaps.push(Swap { staged: Some(staged.clone()), live: save.to_path_buf(), aside: old_save, world: true });
        }
    }
    for (rel, staged) in parts.records.iter().filter(|(_, staged)| staged.is_some()) {
        swaps.push(Swap { staged: staged.clone(), live: live.join(rel), aside: kept.join(rel), world: true });
    }
    if let Some(data) = &parts.data {
        let records: Vec<PathBuf> = parts.records.iter().map(|(rel, _)| data.join(rel)).collect();
        merge(data, &live, &kept, &records, true, &mut swaps)?;
    }
    Ok(swaps)
}

/// The rest of kiln/data: a folder the server has too is entered, everything else the backup brings replaces what is
/// there. `records` have their own swaps: left out, and a folder that holds one is entered, never moved whole.
/// Only the top-level `kiln/data` folder (`allow_root_link`) may be a link; links below it are never followed.
fn merge(staged: &Path, live: &Path, aside: &Path, records: &[PathBuf], allow_root_link: bool, swaps: &mut Vec<Swap>) -> Result<()> {
    if records.iter().any(|r| r == staged) {
        return Ok(());
    }
    let holds_record = records.iter().any(|r| r.starts_with(staged));
    if !allow_root_link && holds_record && is_link(live) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is a link inside kiln/data", live.display())));
    }
    let live_dir = if allow_root_link { live.is_dir() } else { real_dir(live) };
    if real_dir(staged) && (live_dir || holds_record) {
        for e in entries(staged)? {
            merge(&e.path(), &live.join(e.file_name()), &aside.join(e.file_name()), records, false, swaps)?;
        }
    } else {
        swaps.push(Swap { staged: Some(staged.to_path_buf()), live: live.to_path_buf(), aside: aside.to_path_buf(), world: false });
    }
    Ok(())
}

// ---- a restore that was cut short (0.2.0-dev.33.31) ----

/// In the server folder while a restore moves things: a power cut then leaves the world in `before-restore-<stamp>/`, and
/// the next start would let the game make a new one.
const MARKER: &str = ".kiln-restore.json";
/// The same in `before-restore-<stamp>/` afterwards ([`world_records`]).
const REPLACED: &str = "restore.json";

/// What a restore is about to move.
#[derive(Debug, Serialize, Deserialize)]
struct Marker {
    /// The backup's name.
    backup: String,
    /// The savegame folder (from the server folder when it is in it) and the `before-restore-<stamp>` folder.
    save: PathBuf,
    aside: PathBuf,
    /// When it began (Unix time; later where a clock was ahead: the newest save file, the server's or the backup's).
    /// Always written by 1.0 for 0.2.0-dev.33.31 compatibility; optional when reading so markers without it still load.
    #[serde(default)]
    began: Option<i64>,
    /// Save files known when the restore began (both the pre-restore save folder and the backup's staged save folder).
    /// Any live save file outside this set proves the world changed after the cut regardless of system clocks or file
    /// timestamps. Optional so 0.2.0-dev.33.31 markers still load; 33.31 ignores this field when reading a 1.0 marker.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    known_save_files: Option<Vec<KnownSaveFile>>,
    paths: Vec<Moved>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
enum SaveOrigin {
    Before,
    Staged,
}

#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
struct KnownSaveFile {
    rel: String,
    size: u64,
    sha256: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    origin: Option<SaveOrigin>,
}

#[derive(Debug, Serialize, Deserialize)]
struct Moved {
    /// Its place in the `before-restore-<stamp>` folder, which says where it belongs: `savegame[/..]`, `kiln-data/..`.
    at: String,
    /// It was there before the restore.
    was: bool,
}

impl Marker {
    fn new(server: &Path, save: &Path, source: &Source, aside: &Path, swaps: &[Swap], staged_save: Option<&Path>) -> Result<Marker> {
        let (Source::Tarball(from) | Source::KilnSaves(from) | Source::Replaced(from)) = source;
        let mut paths: Vec<Moved> = Vec::new();
        for s in swaps {
            // a name that is not text cannot be written down: it stays in the folder, for a hand to put back
            let Some(at) = s.aside.strip_prefix(aside).ok().and_then(Path::to_str) else { continue };
            if !paths.iter().any(|p| p.at == at) {
                paths.push(Moved { at: at.into(), was: there(&s.live) });
            }
        }
        let mut known = hash_save_dir(save)?.0;
        for f in &mut known {
            f.origin = Some(SaveOrigin::Before);
        }
        if let Some(staged) = staged_save {
            for mut f in hash_save_dir(staged)?.0 {
                f.origin = Some(SaveOrigin::Staged);
                known.push(f);
            }
        }
        known.sort();
        known.dedup();
        Ok(Marker {
            backup: from.file_name().unwrap_or_default().to_string_lossy().into(),
            save: save.strip_prefix(server).unwrap_or(save).into(),
            aside: aside.into(),
            began: Some([newest(save), staged_save.and_then(newest)].into_iter().flatten().fold(crate::util::now_unix(), i64::max)),
            known_save_files: Some(known),
            paths,
        })
    }
}

fn collect_save_hashes(base: &Path, dir: &Path, out: &mut Vec<KnownSaveFile>, has_other: &mut bool) -> Result<()> {
    for e in entries(dir)? {
        if e.file_name().to_string_lossy().ends_with(PARTIAL) {
            continue;
        }
        let p = e.path();
        let meta = p.symlink_metadata().map_err(crate::util::io_at(&p, "reading"))?;
        if crate::util::is_link_path(&p, &meta) {
            *has_other = true;
            continue;
        }
        if meta.is_dir() {
            collect_save_hashes(base, &p, out, has_other)?;
        } else if meta.is_file() {
            let rel = p.strip_prefix(base).unwrap_or(&p).components()
                .map(|c| c.as_os_str().to_string_lossy())
                .collect::<Vec<_>>().join("/");
            // a file another program has open without sharing (Windows) is named, not only the system's reason
            let (sha256, size) = crate::hash::sha256_file_io(&p).map_err(crate::util::io_at(&p, "reading"))?;
            out.push(KnownSaveFile { rel, size, sha256: sha256.to_ascii_lowercase(), origin: None });
        } else {
            *has_other = true;
        }
    }
    Ok(())
}

/// Hashes every regular file under `dir` (ignoring `.kiln-partial` entries). The boolean is `true` if `dir` also held
/// any link, unsupported reparse point, or special file.
fn hash_save_dir(dir: &Path) -> Result<(Vec<KnownSaveFile>, bool)> {
    let mut out = Vec::new();
    let mut has_other = false;
    if dir.is_dir() {
        collect_save_hashes(dir, dir, &mut out, &mut has_other)?;
    }
    out.sort();
    out.dedup();
    Ok((out, has_other))
}

fn same_file(a: &KnownSaveFile, b: &KnownSaveFile) -> bool {
    a.rel == b.rel && a.size == b.size && a.sha256.eq_ignore_ascii_case(&b.sha256)
}

fn same_file_set(live: &[KnownSaveFile], expected: &[&KnownSaveFile]) -> bool {
    live.len() == expected.len() && live.iter().zip(expected.iter()).all(|(a, b)| same_file(a, b))
}

/// When the newest file in the save folder `dir` was written (Unix time).
fn newest(dir: &Path) -> Option<i64> {
    written_checked(dir).ok().flatten().map(|(_, last)| last)
}

/// Oldest and newest regular-file mtimes under `path` (handles both directories and regular files). Propagates read
/// errors and refuses links/reparse points so callers never silently skip unreadable or redirected entries.
fn written_checked(path: &Path) -> Result<Option<(i64, i64)>> {
    let cleaned = crate::util::clean(path);
    let meta = cleaned.symlink_metadata().map_err(crate::util::io_at(&cleaned, "reading"))?;
    if crate::util::is_link_path(&cleaned, &meta) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is a link", cleaned.display())));
    }
    if meta.is_file() {
        let at = crate::util::unix(meta.modified().map_err(crate::util::io_at(&cleaned, "reading"))?);
        return Ok(Some((at, at)));
    }
    if !meta.is_dir() {
        return Err(Error::invalid(format!("{} is not a file or folder", cleaned.display())));
    }
    let mut span: Option<(i64, i64)> = None;
    for e in entries(&cleaned)? {
        if e.file_name().to_string_lossy().ends_with(PARTIAL) {
            continue;
        }
        if let Some((first, last)) = written_checked(&e.path())? {
            span = Some(match span {
                Some((a, b)) => (a.min(first), b.max(last)),
                None => (first, last),
            });
        }
    }
    Ok(span)
}

/// A new world that was saved for longer than this was played. (The server saves every 30 seconds.)
const PLAYED_S: i64 = 10 * 60;

/// Whether `save` is a new world the game just made because the cut had left none: the old one is in `aside`, the
/// backup's still in its staging folder, the restore record has hashes and a sane start time, no live file matches the
/// backup's staged save (cross-disk cut before removing staging), and every file is from the folder's first [`PLAYED_S`]
/// with no backward clock jump or future timestamp. A linked save folder is exchanged file by file, so this cannot be
/// told there.
fn just_made(server: &Path, save: &Path, aside: &Path, marker: &Marker, live: &[KnownSaveFile], staged_files: &[&KnownSaveFile]) -> bool {
    let Some(began) = marker.began else {
        return false;
    };
    if marker.known_save_files.is_none() {
        return false;
    }
    let staged_dir = || entries(server).into_iter().flatten()
        .filter(|e| e.file_name().to_string_lossy().starts_with(STAGING) && real_dir(&e.path()))
        .any(|e| entries(&e.path()).into_iter().flatten().any(|part| part.file_name() != "kiln" && real_dir(&part.path())));
    if is_link(save) || !real_dir(&aside.join("savegame")) || !staged_dir() {
        return false;
    }
    if !staged_files.is_empty() && live.iter().any(|f| staged_files.iter().any(|s| same_file(f, s))) {
        return false;
    }
    let now = crate::util::now_unix();
    if now < began {
        return false;
    }
    let Ok(made) = save.symlink_metadata().and_then(|m| m.created()).map(crate::util::unix) else {
        return false;
    };
    // (some file systems keep times to 2 seconds)
    if made < began - 2 || made > now + 2 {
        return false;
    }
    matches!(written_checked(save), Ok(Some((first, last))) if first >= made - 2 && last <= made + PLAYED_S && last <= now + 2)
}

/// Whether `live` holds records made anew that must stay (not be replaced by `aside`): true when written for longer than
/// [`PLAYED_S`] or when timestamps/contents cannot prove they are only freshly made (clock jump, future-mtime backup
/// poisoning `began`, hand-copied older files, missing birth time, unreadable entry or link). A genuinely empty folder
/// holds no records and returns `false`.
fn played_records(live: &Path, began: Option<i64>) -> bool {
    let Ok(times) = written_checked(live) else {
        return true;
    };
    let Some((first, last)) = times else {
        return false;
    };
    let Some(began) = began else {
        return true;
    };
    let now = crate::util::now_unix();
    if now < began || last > now + 2 {
        return true;
    }
    let Ok(made) = live.symlink_metadata().and_then(|m| m.created()).map(crate::util::unix) else {
        return true;
    };
    if made < began - 2 || made > now + 2 {
        return true;
    }
    !(first >= made - 2 && last <= made + PLAYED_S)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum LiveSave {
    /// No live save folder, empty save folder, or broken link.
    Empty,
    /// Live save matches the pre-restore save recorded in the marker (or `aside/savegame`).
    Before,
    /// Live save matches the backup's staged save recorded in the marker (and differs from `Before`). In a linked save
    /// folder: holds files of the backup that were not there before the restore, and nothing else that is not known.
    Staged,
    /// Linked save folder: some of the files from before the restore and nothing else. Marker without `origin` tags:
    /// every live file matches a recorded hash.
    MatchedKnown,
    /// Freshly-made empty world after a cut that left no save folder ([`just_made`]).
    JustMade,
    /// Live save differs from the recorded hashes (written, added, or deleted on a non-linked save folder).
    Changed,
    /// Cannot prove the live save is unchanged (missing hashes, unreadable file, link/special entry): keep both.
    Unsure(&'static str),
}

/// Classifies the live `save` folder against the restore marker. Never guesses in favour of the older save: when unsure
/// (no file hashes in marker, unreadable file, link/special entry), returns [`LiveSave::Unsure`] so both worlds are kept
/// and the owner is told why.
fn classify_live_save(server: &Path, save: &Path, aside: &Path, marker: &Marker) -> LiveSave {
    if !there(save) || (is_link(save) && !save.is_dir()) {
        return LiveSave::Empty;
    }
    let Ok((live, has_other)) = hash_save_dir(save) else {
        return LiveSave::Unsure("a save file could not be read");
    };
    if has_other {
        return LiveSave::Unsure("the save folder holds a link or special file");
    }
    if live.is_empty() {
        return LiveSave::Empty;
    }
    let Some(known) = &marker.known_save_files else {
        // Older marker without `known_save_files`: only roll back automatically if live is provably identical to
        // `aside/savegame`; never guess from timestamps alone.
        let aside_save = aside.join("savegame");
        if let Ok((aside_files, false)) = hash_save_dir(&aside_save) && !aside_files.is_empty() {
            let matches = if is_link(save) {
                live.iter().all(|f| aside_files.iter().any(|a| same_file(f, a)))
            } else {
                let expected: Vec<&KnownSaveFile> = aside_files.iter().collect();
                same_file_set(&live, &expected)
            };
            if matches {
                return LiveSave::Before;
            }
        }
        return LiveSave::Unsure("its restore record has no file hashes");
    };
    let has_origins = known.iter().any(|k| k.origin.is_some());
    if has_origins {
        let mut before: Vec<&KnownSaveFile> = known.iter().filter(|k| k.origin == Some(SaveOrigin::Before)).collect();
        before.sort_by(|a, b| (&a.rel, a.size, a.sha256.to_ascii_lowercase()).cmp(&(&b.rel, b.size, b.sha256.to_ascii_lowercase())));
        let mut staged: Vec<&KnownSaveFile> = known.iter().filter(|k| k.origin == Some(SaveOrigin::Staged)).collect();
        staged.sort_by(|a, b| (&a.rel, a.size, a.sha256.to_ascii_lowercase()).cmp(&(&b.rel, b.size, b.sha256.to_ascii_lowercase())));
        if !before.is_empty() && same_file_set(&live, &before) {
            return LiveSave::Before;
        }
        if is_link(save) {
            // exchanged file by file: the backup's files arrive one after the other, once all from before have left
            let from = |set: &[&KnownSaveFile], f: &KnownSaveFile| set.iter().any(|k| same_file(f, k));
            return match live.iter().all(|f| from(&before, f) || from(&staged, f)) {
                false => LiveSave::Changed,
                true if live.iter().all(|f| from(&before, f)) => LiveSave::MatchedKnown,
                true => LiveSave::Staged,
            };
        }
        if !staged.is_empty() && same_file_set(&live, &staged) {
            return LiveSave::Staged;
        }
        if just_made(server, save, aside, marker, &live, &staged) {
            return LiveSave::JustMade;
        }
        return LiveSave::Changed;
    }
    if live.iter().all(|f| known.iter().any(|k| same_file(f, k))) {
        return LiveSave::MatchedKnown;
    }
    if just_made(server, save, aside, marker, &live, &[]) {
        return LiveSave::JustMade;
    }
    LiveSave::Changed
}

fn there(p: &Path) -> bool {
    p.symlink_metadata().is_ok()
}

/// Flushes the folders of `moved` and deletes the marker: the restore is over.
fn forget_restore<'a>(server: &Path, moved: impl Iterator<Item = &'a Path>) -> Result<()> {
    let folders: std::collections::BTreeSet<&Path> = moved.filter_map(Path::parent).filter(|p| p.is_dir()).collect();
    for folder in folders {
        let _ = crate::durable::flush_dir(folder);
    }
    let marker = server.join(MARKER);
    std::fs::remove_file(&marker).map_err(|e| Error::new(ErrorCode::Io, format!("the files are in place, but {} could not be \
        deleted ({e}): delete it before the next start, which would take the restore back", marker.display())))?;
    let _ = crate::durable::flush_dir(server);
    Ok(())
}

/// Refuses overwriting a server's save or world records while Kiln.Saves has an interrupted staged restore
/// (`kiln/backups/restore.active.json`) waiting to roll back at the next server start.
pub(super) fn check_no_native_restore_active(server: &Path) -> Result<()> {
    let active = server.join("kiln/backups/restore.active.json");
    if there(&active) {
        return Err(Error::new(
            ErrorCode::Conflict,
            format!(
                "a restore by Kiln.Saves was cut short ({}): start the server once, and Kiln puts the world back as it was \
                 before it; then try again. If the server does not run with Kiln any more, delete that file",
                active.display()
            ),
        ));
    }
    Ok(())
}

fn dir_stopped(server: &Path) -> Result<()> {
    crate::proc::check_local_programs()?;
    #[cfg(unix)]
    if let Some(pid) = super::procs::servers_in_dir(server).into_iter().next() {
        return Err(Error::new(ErrorCode::Conflict, format!("the server is running (pid {pid})")));
    }
    #[cfg(windows)]
    if let Some(p) = crate::proc::find_exe_readable(server, super::game::EXE) {
        return Err(Error::new(ErrorCode::Conflict, format!("the server is running (pid {})", p.pid)));
    }
    Ok(())
}

/// Takes back a restore of the stopped server in `server` that was cut short (a power cut, a Kiln that was killed) and
/// says so; None when there was none. What the restore had put aside goes back to its place. What is there now (the
/// backup's copy, a new world the game made because it found none) moves to a `before-restore-<stamp>` folder of its own
/// first: nothing is deleted. A world that changed since the cut ([`classify_live_save`]) stays instead: with Kiln's
/// records of it put back when it had not left its place yet, else what the restore had put aside stays on the Backups
/// list. An error: not everything is back, the marker stays, and the next call
/// goes on.
pub fn settle_restore(server: &Path, backups: &Path, id: &str) -> Result<Option<String>> {
    settle_restore_checked(server, backups, id, &|| dir_stopped(server))
}

/// Like [`settle_restore`], re-checking `stopped` under both `server_lock` and `new_build_lock` before reading or
/// moving anything so a server started in the meantime is never written under.
pub fn settle_restore_checked(
    server: &Path,
    backups: &Path,
    id: &str,
    stopped: &dyn Fn() -> Result<()>,
) -> Result<Option<String>> {
    let path = server.join(MARKER);
    if !there(&path) {
        return Ok(None);
    }
    if is_link(&path) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is a link, not a restore record", path.display())));
    }
    // The backup folder is gone with what the restore put aside in it: its disk is not connected (a USB drive unplugged
    // after the cut). Nothing can be put back, so say that, and leave everything as it is (the saves' lock would make the
    // folder again, or fail on the missing drive with a bare path). A restore at work has its backup folder.
    if !backups.is_dir() {
        if let Ok(Some(m)) = crate::util::read_json::<Marker>(&path) {
            if !real_dir(&m.aside) {
                return Err(Error::not_found(format!("the restore of the backup {} was cut short, and what it put aside is in {}, \
                    but the backup folder {} is not there (is its disk connected?). Nothing was changed: connect it and start \
                    again. If that disk is gone for good, delete {} to use the world as it is now", m.backup, m.aside.display(),
                    backups.display(), path.display())));
            }
        }
    }
    // a restore that is still at work holds it; acquire server_lock -> server_world_write_lock -> new_build_lock
    let _lock = crate::saves::server_lock(backups, id)?;
    let _world = crate::saves::server_world_write_lock(backups, id)?;
    let _core = crate::saves::new_build_lock(server)?;
    stopped()?;
    dir_stopped(server)?;
    if is_link(&path) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is a link, not a restore record", path.display())));
    }
    let marker = match crate::util::read_json::<Marker>(&path) {
        Ok(None) => return Ok(None),
        Ok(Some(m)) => m,
        Err(e) if e.code == ErrorCode::Parse => {
            let bad = path.with_extension("json.bad");
            crate::util::rename_replace_new(&path, &bad)?;
            return Err(Error::new(e.code, format!("a restore of a backup was cut short, and its record cannot be read (now {}). Is the \
                world not there? What the restore had put aside is in the newest before-restore folder in {}, on the server's \
                Backups page: restore that one. Else start the server again", bad.display(), backups.display())));
        }
        Err(e) => {
            return Err(Error::new(e.code, format!("a restore of a backup was cut short, and its record {} cannot be read ({}). Fix \
                permissions or check the disk and try again; what the restore had put aside is in the newest before-restore folder \
                in {}, on the server's Backups page", path.display(), e.message, backups.display())));
        }
    };
    let aside = if real_dir(&marker.aside) {
        marker.aside.clone()
    } else if let Some(name) = marker.aside.file_name().filter(|n| !n.is_empty()) {
        backups.join(name)
    } else {
        return Err(Error::new(ErrorCode::Schema, format!("restore record {} has an invalid before-restore folder path; check the \
            newest before-restore folder in {} on the server's Backups page, or delete {} to use the live world as it is",
            path.display(), backups.display(), path.display())));
    };
    if is_link(&aside) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is a link, not a before-restore folder", aside.display())));
    }
    let said = take_back(server, backups, &marker, &aside).map_err(|e| Error::new(e.code, format!("the restore of the backup {} was \
        cut short, and what was there before it could not be put back: {}. It is in {}. The next try goes on from here; to use \
        the world as it is now instead, delete {}", marker.backup, e.message, aside.display(), path.display())))?;
    remove_staging(server, &mut crate::task::NoProgress);
    Ok(Some(said))
}

fn take_back(server: &Path, backups: &Path, marker: &Marker, aside: &Path) -> Result<String> {
    let save = server.join(&marker.save);
    // (its place in the folder, it was there before, where it belongs)
    let mut paths: Vec<(PathBuf, bool, PathBuf)> = Vec::new();
    for p in &marker.paths {
        let at = Path::new(&p.at);
        if !at.components().all(|c| matches!(c, std::path::Component::Normal(_))) {
            return Err(Error::new(ErrorCode::Schema, format!("{:?} is not a place in a backup", p.at)));
        }
        let live = match at.strip_prefix("savegame") {
            Ok(rest) if rest.as_os_str().is_empty() => save.clone(),
            Ok(rest) => save.join(rest),
            Err(_) => server.join("kiln").join("data").join(at.strip_prefix("kiln-data").unwrap_or(at)),
        };
        paths.push((at.into(), p.was, live));
    }
    let of_save = |at: &Path| at.starts_with("savegame");
    let any_was = paths.iter().any(|(_, was, _)| *was);
    let save_was = paths.iter().any(|(at, was, _)| *was && of_save(at));
    let live_save = classify_live_save(server, &save, aside, marker);
    let unsure_why = match live_save {
        LiveSave::Unsure(why) => Some(why),
        _ => None,
    };
    // A restore makes `aside` before its record and deletes it after: gone, its disk is not connected, or somebody deleted
    // it. That nothing is in it says nothing then.
    let gone = !there(aside);
    // No file of the save from before has left its place: what is there now is that world, however long it was played since.
    let save_stayed = save_was && !gone && !matches!(live_save, LiveSave::Empty | LiveSave::Staged) && match is_link(&save) {
        // (its folder in `aside` is made before the first file moves)
        true => !there(&aside.join("savegame")) || entries(&aside.join("savegame"))
            .is_ok_and(|e| e.iter().all(|e| e.file_name().to_string_lossy().ends_with(PARTIAL))),
        false => !there(&aside.join("savegame")),
    };
    let missing = paths.iter().find(|(at, was, live)| *was && !there(live) && !there(&aside.join(at))
        // a file of a linked save folder the server deleted since
        && !(save_stayed && of_save(at)));
    // The backup's save arrives before the rest of what it brings: none of it is there yet.
    let nothing_arrived = paths.iter().any(|(at, ..)| of_save(at)) && match live_save {
        LiveSave::Before => true,
        // (an empty folder can be the backup's too)
        LiveSave::Empty => !save_was || marker.known_save_files.as_ref()
            .is_some_and(|known| !known.iter().any(|f| f.origin == Some(SaveOrigin::Before))),
        _ => false,
    };
    // the backup's copy is in its place, and the save from before the restore is nowhere
    let save_lost = save_was && matches!(live_save, LiveSave::Staged) && !there(&aside.join("savegame"));
    // where no world was, the backup's arrives before anything leaves
    let came = paths.iter().any(|(at, ..)| of_save(at)) && match live_save {
        LiveSave::Staged => true,
        LiveSave::Empty => false,
        _ => !save_was,
    };
    // else what was there leaves first: with none of it gone the restore had not begun, and all there is now is the server's
    let begun = paths.iter().any(|(at, was, _)| *was && there(&aside.join(at))) || !any_was || came || (gone && !nothing_arrived);
    let played = (begun || missing.is_some()) && match live_save {
        LiveSave::Changed => true,
        // with the folder gone nothing says whose world it is: refused below
        LiveSave::Unsure(_) => !(gone && any_was),
        _ => false,
    };
    // Kiln's records leave before the save: cut in between, the records in `aside` are the live world's. They go back, and
    // the save stays. (That the save never left is all this needs, also without file hashes, as in a record of
    // 0.2.0-dev.33.31, or with a file that cannot be compared.)
    if played && !(save_stayed && missing.is_none()) {
        return keep_played(server, marker, aside, &paths, unsure_why);
    }
    if let Some((at, _, live)) = missing {
        return Err(Error::not_found(format!("{} is not in its place, nor is {} there (is its disk connected?)", live.display(),
            aside.join(at).display())));
    }
    if save_lost || (gone && any_was && !nothing_arrived) {
        let now = match live_save {
            LiveSave::Staged | LiveSave::MatchedKnown => format!("{} holds the backup's copy", save.display()),
            LiveSave::Unsure(why) => format!("Kiln cannot tell whether {} holds the world from before it ({why})", save.display()),
            _ => "some of the files in place may be the backup's".into(),
        };
        let lost = if gone { aside.to_path_buf() } else { aside.join("savegame") };
        return Err(Error::not_found(format!("{now}, and {} is not there (is its disk connected?)", lost.display())));
    }
    let failed = |(e, _): (Error, bool)| e;
    let mut now: Option<PathBuf> = None;
    if begun && is_link(&save) {
        // a linked save folder is exchanged file by file: one the marker does not name was made since
        for e in entries(&save)? {
            if !paths.iter().any(|(.., live)| *live == e.path()) && !e.file_name().to_string_lossy().ends_with(PARTIAL) {
                paths.push((Path::new("savegame").join(e.file_name()), false, e.path()));
            }
        }
    }
    // Two rounds, so that the power going again leaves no world beside another's records: first everything there now
    // leaves, then what was there comes back, the save before its records. In the first the ones that were not there before
    // go first: they are only told apart as long as something is aside.
    paths.sort_by_key(|(_, was, _)| *was);
    let mut newer = false;
    let mut stays: Vec<&Path> = Vec::new();
    for (at, was, live) in &paths {
        let kept = &aside.join(at);
        // copies and remains of what is whole under its own name (always safe to remove before skipping `live`)
        for part in [partial(live), partial(kept)] {
            remove_entry(&part).map_err(crate::util::io_at(&part, "removing"))?;
        }
        // records Kiln made for the world while it was played: those of a new kind, or of more than its first minutes
        if played && there(live) && (!was || (there(kept) && played_records(live, marker.began))) {
            newer |= there(kept);
            stays.push(at);
            continue;
        }
        if begun && there(live) && (there(kept) || !was) {
            let dir = match &now {
                Some(dir) => dir.clone(),
                None => now.insert(new_aside(backups)?).clone(),
            };
            let to = dir.join(at);
            make_parents(&to, &mut Vec::new())?;
            move_entry(live, &to).map_err(failed)?;
            if !dir.join(REPLACED).exists() {
                let _ = crate::util::write_json_atomic(&dir.join(REPLACED), marker);
            }
        }
    }
    let mut restored_any = false;
    let (of_the_save, others): (Vec<_>, Vec<_>) = paths.iter().partition(|(at, ..)| of_save(at));
    for (at, _, live) in of_the_save.into_iter().chain(others) {
        let kept = &aside.join(at);
        if there(kept) && !stays.contains(&at.as_path()) {
            make_parents(live, &mut Vec::new())?;
            move_entry(kept, live).map_err(failed)?;
            restored_any = true;
        }
    }
    let kept: Vec<PathBuf> = paths.iter().map(|(at, ..)| aside.join(at)).collect();
    forget_restore(server, paths.iter().map(|(.., live)| live.as_path()).chain(kept.iter().map(PathBuf::as_path)))?;
    if newer {
        let _ = crate::util::write_json_atomic(&aside.join(REPLACED), marker);
    }
    remove_empty(aside);
    let mut said = if !begun {
        format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed) before anything was moved: the world \
            stays as it is now", marker.backup)
    } else if played {
        let aside_name = aside.file_name().unwrap_or_default().to_string_lossy();
        // a record without hashes cannot tell whether the world did change
        let changed_since = if unsure_why.is_none() { ", which changed since" } else { "" };
        match (restored_any, newer) {
            (true, true) => format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed) before it came \
                to the world{changed_since}: the world stays as it is now, and Kiln's other records of it are back; some \
                records were made anew since and stay as they are now, the older ones are {} on the server's Backups page (in {})",
                marker.backup, aside_name, aside.display()),
            (false, true) => format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed) before it came \
                to the world{changed_since}: the world stays as it is now, and the records Kiln made anew stay as they are \
                now; the older ones are {} on the server's Backups page (in {})", marker.backup, aside_name, aside.display()),
            (true, false) => format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed) before it came \
                to the world{changed_since}: the world stays as it is now, and Kiln's records of it are back", marker.backup),
            (false, false) => format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed) before it came \
                to the world{changed_since}: the world stays as it is now", marker.backup),
        }
    } else if !save_was && paths.iter().any(|(at, ..)| of_save(at)) {
        format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed), so it was taken back: there was no \
            world before it, and there is none now", marker.backup)
    } else {
        format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed), so it was taken back: the world and \
            Kiln's records are those from before it", marker.backup)
    };
    if let Some(dir) = now {
        let _ = crate::util::write_json_atomic(&dir.join(REPLACED), marker);
        said.push_str(&format!("; what was in their place is kept as {} on the server's Backups page (in {})",
            dir.file_name().unwrap_or_default().to_string_lossy(), dir.display()));
    }
    Ok(said)
}

/// The restore stays as far as it got: the live world changed since the cut (or cannot be proven unchanged), and nobody's
/// world is swapped for an older one unasked. What was there before the restore stays in `aside`, on the Backups list.
fn keep_played(server: &Path, marker: &Marker, aside: &Path, paths: &[(PathBuf, bool, PathBuf)], unsure_why: Option<&str>) -> Result<String> {
    // copies and remains of what is whole under its own name
    for part in paths.iter().flat_map(|(at, _, live)| [partial(live), partial(&aside.join(at))]) {
        let _ = remove_entry(&part);
    }
    let lost = paths.iter().any(|(at, was, live)| *was && (!there(aside) || at.starts_with("savegame") || !there(live)));
    let before = if paths.iter().any(|(at, ..)| there(&aside.join(at))) {
        let _ = crate::util::write_json_atomic(&aside.join(REPLACED), marker);
        format!("what that restore had put aside, from before it, is {} on the server's Backups page (in {}): restore that one to \
                 have it back", aside.file_name().unwrap_or_default().to_string_lossy(), aside.display())
    } else if !lost {
        "there was no world before that restore".into()
    } else {
        format!("what that restore had put aside, from before it, was in {} and is not there now (once a disk that was not connected \
                 is back, it is on the server's Backups page)", aside.display())
    };
    forget_restore(server, std::iter::empty())?;
    remove_empty(aside);
    match unsure_why {
        Some(why) => Ok(format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed), and Kiln could not \
            confirm whether the world changed since ({why}): its world stays as it is now; {before}", marker.backup)),
        None => Ok(format!("the restore of the backup {} was cut short (a power cut, or Kiln was closed), and the world changed \
            since (the server ran without Kiln, or files were changed): its world stays as it is now; {before}", marker.backup)),
    }
}

/// Removes the folders at `dir` that hold nothing, `dir` too.
fn remove_empty(dir: &Path) {
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten().filter(|e| real_dir(&e.path())) {
        remove_empty(&e.path());
    }
    let _ = std::fs::remove_dir(dir);
}

/// Makes every swap, or none: after a failure what was done is undone, newest first.
fn swap_all(server: &Path, swaps: &[Swap], aside: &Path) -> Result<()> {
    let mut did = Vec::new();
    let done = swap_in(swaps, &mut did);
    let forget = || forget_restore(server, swaps.iter().flat_map(|s| [s.live.as_path(), s.aside.as_path()]));
    let Err(failed) = done else { return forget() };
    #[cfg(test)]
    if restore_tests::is_power_cut(&failed) {
        return Err(failed);
    }
    let stuck = put_back(swaps, &did);
    let message = if stuck.is_empty() {
        // in this order: a record whose folder is gone means a disk that is not connected
        forget()?;
        let _ = std::fs::remove_dir(aside);
        format!("{}; everything was put back, nothing was changed", failed.message)
    } else {
        // the marker stays: the next start tries it again
        format!("{}; NOT everything could be put back: {}. What was there before is in {}; the next start puts it back, or is \
                 refused", failed.message, stuck.join("; "), aside.display())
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
        #[cfg(test)]
        restore_tests::step();
    }
    Ok(())
}

/// Undoes `did`, newest first. Returns what could not be put back, as sentences. When a part of the world is stuck, the
/// rest of the old one stays aside with it: a save without its records, or beside the backup's, must not be there for a
/// server that somebody starts by hand.
fn put_back(swaps: &[Swap], did: &[Did]) -> Vec<String> {
    let mut stuck = Vec::new();
    // by path: Kiln's records of the world leave and arrive in two swaps
    let mut in_the_way: Vec<&Path> = Vec::new();
    let mut world_stuck = false;
    for d in did.iter().rev() {
        match d {
            Did::Placed(i) => {
                if let Err(e) = take_out(&swaps[*i]) {
                    in_the_way.push(&swaps[*i].live);
                    world_stuck |= swaps[*i].world;
                    stuck.push(format!("{} still holds the backup's copy ({e})", swaps[*i].live.display()));
                }
            }
            Did::Aside(i) => {
                let s = &swaps[*i];
                let back = if in_the_way.contains(&s.live.as_path()) || (s.world && world_stuck) {
                    false
                } else if s.live.symlink_metadata().is_ok() {
                    // the move aside stopped while `live` was being removed: filled up again from the whole copy
                    let filled = copy_entry(&s.aside, &s.live).is_ok();
                    if filled {
                        let _ = remove_whole(&s.aside);
                    }
                    filled
                } else {
                    !matches!(move_entry(&s.aside, &s.live), Err((_, false)))
                };
                if !back {
                    world_stuck |= s.world;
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

/// Takes a copy of the backup out of its place: whole, in one step, back to where it was unpacked (deleted with that), or
/// to a name of its own and deleted there. One in use stays in its place whole: with half of it deleted, the next start
/// would take it for a world that changed since, and keep it instead of the one from before.
fn take_out(s: &Swap) -> std::io::Result<()> {
    if !there(&s.live) {
        return Ok(());
    }
    if let Some(staged) = s.staged.as_ref().filter(|p| !there(p)) && rename_here(&s.live, staged).is_ok() {
        return Ok(());
    }
    let part = partial(&s.live);
    remove_entry(&part)?;
    rename_here(&s.live, &part)?;
    // (a backup's folders can be read-only) what cannot be deleted yet keeps nothing from its place
    let _ = crate::util::make_tree_writable(&part);
    let _ = remove_entry(&part);
    Ok(())
}

fn rename(from: &Path, to: &Path) -> std::io::Result<()> {
    #[cfg(test)]
    restore_tests::before_rename()?;
    rename_here(from, to)?;
    #[cfg(test)]
    restore_tests::step();
    Ok(())
}

/// [`rename`] on one disk.
fn rename_here(from: &Path, to: &Path) -> std::io::Result<()> {
    #[cfg(test)]
    restore_tests::before_any_rename(from)?;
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
/// original removed, each under the name [`partial`] while it is not whole: after a power cut, what has its own name is
/// all there. `Err((_, false))`: `from` is whole and `to` holds nothing; `Err((_, true))`: `to` holds the whole
/// copy, but `from` could not be removed whole.
fn move_entry(from: &Path, to: &Path) -> std::result::Result<(), (Error, bool)> {
    match rename(from, to) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::CrossesDevices => {
            let part = partial(to);
            let copied = remove_entry(&part).map_err(crate::util::io_at(&part, "removing")).and_then(|()| copy_entry(from, &part));
            #[cfg(test)]
            restore_tests::step();
            if let Err(e) = copied.and_then(|()| rename_here(&part, to).map_err(crate::util::io_at(to, "renaming to"))) {
                let _ = remove_entry(&part);
                return Err((e, false));
            }
            if let Some(folder) = to.parent() {
                let _ = crate::durable::flush_dir(folder);
            }
            #[cfg(test)]
            restore_tests::step();
            remove_whole(from).map_err(|e| (crate::util::io_at(from, "removing")(e), true))
        }
        Err(e) => Err((crate::util::io_at(from, "moving")(e), false)),
    }
}

/// The end of the names of [`partial`].
const PARTIAL: &str = ".kiln-partial";

/// The name of `p` while it is being copied or removed.
fn partial(p: &Path) -> PathBuf {
    let mut name = std::ffi::OsString::from(".");
    name.push(p.file_name().unwrap_or_default());
    name.push(PARTIAL);
    p.with_file_name(name)
}

/// Removes a file, folder or link, renamed first so that no part of it is ever left under its name by a power cut. What
/// cannot be removed gets its name back.
fn remove_whole(p: &Path) -> std::io::Result<()> {
    let part = partial(p);
    rename_here(p, &part)?;
    #[cfg(test)]
    restore_tests::step();
    remove_entry(&part).inspect_err(|_| {
        let _ = rename_here(&part, p);
    })
}

/// Puts an unpacked backup on the disk itself: only then does what it replaces move.
fn flush_all(dir: &Path) -> Result<()> {
    for p in entries(dir)?.into_iter().map(|e| e.path()) {
        if real_dir(&p) {
            flush_all(&p)?;
        // Windows flushes through a writable handle only
        } else if real_file(&p) && !(cfg!(windows) && p.metadata().is_ok_and(|m| m.permissions().readonly())) {
            crate::durable::flush_file(&p)?;
        }
    }
    crate::durable::flush_dir(dir)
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
    } else if crate::util::is_link_path(from, &meta) {
        return Err(Error::new(ErrorCode::Refused, format!("{} is an unsupported link or reparse point", from.display())));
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
        // a copy is as old as the file: older markers without content hashes still see its original timestamp
        if let Ok(time) = meta.modified() {
            let _ = std::fs::File::options().write(true).open(to).and_then(|f| f.set_modified(time));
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
    #[cfg(test)]
    restore_tests::before_removing(p)?;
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

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = dir_stopped(&g.path).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
