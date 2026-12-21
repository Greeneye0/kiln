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
//! Restore with the server stopped: the current savegame (and kiln/data/worlds) move aside to
//! `<backup_dir>/before-restore-<stamp>/` first; a `mods-off` backup is put back file by file, all or nothing, after a
//! backup of what it replaces into its own set (crate::saves::restore_server). While it runs: a kiln backup is staged
//! for the next start (Kiln.Saves `backup_restore`); the others are refused.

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
    }
    args.extend(["-C".into(), parent.into(), base.into()]);
    if server.join("kiln/data").is_dir() {
        args.extend(["-C".into(), server.into(), Path::new("kiln").join("data").into()]);
    }
    progress.report(None, &format!("tar -czf {}", file.display()));
    for attempt in 1..=3 {
        let st = crate::hostenv::command("tar").args(&args).status().map_err(|e| Error::new(ErrorCode::Io, format!("running tar: {e}")))?;
        match st.code() {
            Some(0) => {
                let md = std::fs::metadata(&file)?;
                progress.report(Some(1.0), &format!("backup {} ({})", file.display(), crate::util::human_size(md.len())));
                return Ok(ServerBackup { name: file.file_name().unwrap().to_string_lossy().into(), created: crate::util::now_rfc3339(), bytes: md.len(), source: "kilnctl".into() });
            }
            Some(1) if attempt < 3 => std::thread::sleep(Duration::from_secs(2)),  // a file changed while read: again
            _ => {
                let _ = std::fs::remove_file(&file);
                return Err(Error::new(ErrorCode::Io, format!("tar failed ({st})")));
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
        let before = crate::saves::restore_server(&dir, mods_off_id(instance), &crate::saves::server_backup_dirs(&server, &save), id, &stopped)?;
        progress.report(Some(1.0), &format!("restored {name}; what it replaced is backed up in {}",
            crate::saves::server_store_dir(&dir, mods_off_id(instance)).join(&before.id).display()));
        return Ok(());
    }
    if b.by_core() {
        let id = [NEW_BUILD_RESTORE, NEW_BUILD, MISSING_CONTENT].iter().find_map(|p| name.strip_prefix(p)).unwrap_or(name);
        progress.report(Some(0.1), &format!("restoring {name}: the save and Kiln's world records, file by file"));
        let stopped = || match super::run::pid(instance) {
            Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to restore this backup (it runs again, pid {p})"))),
            None => Ok(()),
        };
        let before = crate::saves::restore_server_new_build(&server, &crate::saves::server_backup_dirs(&server, &save), id, &stopped)?;
        progress.report(Some(1.0), &format!("restored {name}; what it replaced is backed up in {}",
            crate::saves::new_build_dir(&server).join(&before.id).display()));
        return Ok(());
    }
    let aside = backup_dir(instance)?.join(format!("before-restore-{}", crate::util::stamp(std::time::SystemTime::now())));
    std::fs::create_dir_all(&aside).map_err(crate::util::io_at(&aside, "creating"))?;
    progress.report(Some(0.1), &format!("moving the current save to {}", aside.display()));
    if save.exists() {
        crate::util::rename_replace(&save, &aside.join("savegame"))?;
    }
    let worlds = server.join("kiln/data/worlds");
    if worlds.exists() {
        std::fs::create_dir_all(aside.join("kiln-data"))?;
        crate::util::rename_replace(&worlds, &aside.join("kiln-data/worlds"))?;
    }
    if b.source == "kilnctl" {
        let file = backup_dir(instance)?.join(name);
        let parent = save.parent().ok_or_else(|| Error::invalid("savegame folder has no parent"))?;
        // the tarball holds <savegame folder name>/ then kiln/data/: extract both where they belong
        let st = crate::hostenv::command("tar").arg("-xzf").arg(&file).arg("-C").arg(parent).arg("--exclude=kiln").status()?;
        if !st.success() {
            return Err(Error::new(ErrorCode::Io, format!("tar -x failed ({st}); the previous save is in {}", aside.display())));
        }
        let _ = crate::hostenv::command("tar").arg("-xzf").arg(&file).arg("-C").arg(&server).arg("kiln/data").status();
    } else {
        let src = server.join("kiln/backups").join(name);
        crate::util::copy_tree(&src.join("savegame"), &save)?;
        if src.join("worlds").is_dir() {
            crate::util::copy_tree(&src.join("worlds"), &worlds)?;
        }
    }
    progress.report(Some(1.0), &format!("restored {name}; the previous save is in {}", aside.display()));
    Ok(())
}
