//! (0.2.0-dev.32.37) Reset world: a local server's world deleted so that its next start makes a fresh one (modpack
//! testing, Pawz's ask). Never without a backup: the world goes into a kilnctl tarball first (backup.rs, the Backups
//! tab lists and restores it), the tarball is checked to hold every file that is then deleted, and only then are the
//! savegame folder's contents and Kiln's world records (crate::saves::server_backup_dirs) removed.
//!
//! Only with the server stopped (the launcher's flow stops it first), only for a server whose folder is on this
//! machine: a rented server is reset from the host's panel (the launcher may write only inside kiln/ and mods/ there),
//! a remote one on its own machine. A savegame folder that is the server folder, one of its parents, a root or home
//! folder, inside the server's `kiln/` or `mods/`, the backup folder or one that holds it, or that holds the server's own
//! files is refused, and so is a world folder that is a link or junction (the tarball would hold the link, not the
//! world): a server folder is never deleted, nor a backup.
//!
//! Crash safety: the world's folders are first moved aside into the backup folder (`.world-reset-<stamp>/`, a rename
//! each, so the server folder is never left half deleted while files are removed one by one), then deleted there. What a
//! crash leaves there is deleted by the next reset. A folder that cannot be moved (another disk, a file held open) is
//! emptied where it is. The saves' lock of the server (crate::saves) is held throughout, so no backup or restore of
//! the save runs meanwhile.

use super::backup::ServerBackup;
use super::instance::{ServerInstance, ServerRunner};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};
use std::path::{Path, PathBuf};

/// What [`reset_world`] did.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WorldReset {
    /// The backup of the world, made first (source `kilnctl`, on the Backups list).
    pub backup: ServerBackup,
    /// What was emptied, as crate::saves::server_backup_dirs labels it: `savegame`, `kiln-worlds`, `kiln-worldtables`,
    /// `kiln-build-regions`, `kiln-terrain` (only those that had something in them).
    pub removed: Vec<String>,
    /// Files deleted.
    pub files: u64,
}

/// The words of a refusal for a server whose world the launcher cannot reset (None: it can, its folder is here).
pub fn unsupported(instance: &ServerInstance) -> Option<&'static str> {
    match instance.runner {
        ServerRunner::Rented => Some("a rented server's world is reset from the host's panel (the launcher may change only \
                                      kiln/ and mods/ there)"),
        ServerRunner::Remote => Some("a remote server's world is reset on that machine"),
        ServerRunner::Control => Some("a remote Kiln server's world is reset on that machine (its control port has no world reset)"),
        _ if instance.dir.is_none() => Some("this server's folder is not on this PC"),
        _ => None,
    }
}

/// Backs the world up (a tarball, checked), then deletes it: the savegame folder's contents and Kiln's world records.
/// Refused while the server runs (Conflict), for a rented or remote server (Unsupported), without a world (NotFound),
/// and for a savegame folder that is (or holds) the server folder (Invalid). Nothing is deleted when the backup fails.
pub fn reset_world(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<WorldReset> {
    if let Some(why) = unsupported(instance) {
        return Err(Error::new(ErrorCode::Unsupported, why));
    }
    let server = instance.local_dir()?.to_path_buf();
    running(instance)?;
    let save = save_dir(instance)?;
    let backups = instance.backups().ok_or_else(|| Error::new(ErrorCode::Unsupported, "this server has no backup folder"))?;
    let stopped = || running(instance);
    // else the backup would hold half a world, and the next start would bring the old one back
    if let Some(line) = super::backup::settle_restore_checked(&server, &backups, super::backup::mods_off_id(instance), &stopped)? {
        progress.report(None, &line);
    }
    check_save_dir(&server, &save, &backups)?;
    let dirs = crate::saves::server_backup_dirs(&server, &save);
    check_links(&server, &dirs)?;
    std::fs::create_dir_all(&backups).map_err(crate::util::io_at(&backups, "creating"))?;
    let _lock = crate::saves::server_lock(&backups, super::backup::mods_off_id(instance))?;
    let _world = crate::saves::server_world_write_lock(&backups, super::backup::mods_off_id(instance))?;
    let _core = crate::saves::new_build_lock(&server)?;
    running(instance)?;
    super::backup::check_no_native_restore_active(&server)?;
    clear_leftovers(&backups, progress);
    let files = snapshot(&dirs)?;
    let entries = |label: &str| files.iter().find(|(l, _)| l == label).map(|(_, f)| f.len()).unwrap_or(0);
    let has = |p: &Path| p.read_dir().is_ok_and(|mut r| r.next().is_some());
    if !dirs.iter().any(|d| has(&d.path)) {
        return Err(Error::not_found(format!("no world yet: the savegame folder {} is empty, so there is nothing to reset",
                                            save.display())));
    }
    if !save.is_dir() {
        // Kiln's records of a world without its save: the tarball needs the folder, the game makes it anyway
        std::fs::create_dir_all(&save).map_err(crate::util::io_at(&save, "creating"))?;
    }
    progress.report(Some(0.05), &format!("backing up the world first ({} save files, {} files of Kiln's world records)",
                                         entries("savegame"), files.iter().filter(|(l, _)| l != "savegame").map(|(_, f)| f.len()).sum::<usize>()));
    let backup = super::backup::tarball(instance, &save, true, progress)?;
    let file = backups.join(&backup.name);
    check_backup(&file, &server, &save, &files)?;
    progress.report(Some(0.7), &format!("backup {} checked: it holds the whole world", backup.name));
    // Another window or a supervisor can change the world while tar runs. Recheck all folders before moving any.
    check_links(&server, &dirs)?;
    if save_dir(instance)? != save || snapshot(&dirs)? != files {
        return Err(Error::new(ErrorCode::Conflict, "the world changed during the backup. Nothing was deleted. Try the reset again."));
    }
    running(instance)?;
    let in_backup = |e: Error| Error::new(e.code, format!("{}; the world is backed up in {} (restore it from the Backups tab)", e.message, backup.name));
    // first every folder out of the server's way (a rename each: Kiln's records first, the save last, so a crash between
    // two leaves the old world without some of Kiln's records rather than a new world with the old one's), then deleted
    let trash = backups.join(format!("{TRASH_PREFIX}{}", crate::util::stamp(std::time::SystemTime::now())));
    let mut removed = Vec::new();
    let count = files.iter().map(|(_, f)| f.len() as u64).sum();
    let mut moved: Vec<PathBuf> = Vec::new();
    for d in dirs.iter().rev() {
        if !has(&d.path) {
            continue;
        }
        progress.report(None, &format!("deleting {} ({})", d.label, d.path.display()));
        match move_aside(&d.path, &trash.join(&d.label)) {
            Ok(to) => moved.push(to),
            Err(_) => {
                empty_dir(&d.path).map_err(in_backup)?;
            }
        }
        removed.insert(0, d.label.clone());
    }
    for m in &moved {
        if let Err(e) = std::fs::remove_dir_all(m) {
            progress.report(None, &format!("{} could not be deleted yet ({e}); the next reset deletes it", m.display()));
        }
    }
    let _ = std::fs::remove_dir(&trash);
    progress.report(Some(1.0), &format!("world reset: {count} files deleted; the old world is in the backup {}; the next start \
                                         makes a fresh one", backup.name));
    Ok(WorldReset { backup, removed, files: count })
}

/// The name of the folders a reset moves the world into before deleting it (in the backup folder).
const TRASH_PREFIX: &str = ".world-reset-";

/// Moves `dir` to `to` (a rename on the same disk) and makes `dir` again, empty: the folder stays where the game expects
/// it. Err: nothing moved (another disk, a file held open, a mount point), the caller empties it in place.
fn move_aside(dir: &Path, to: &Path) -> std::io::Result<PathBuf> {
    if let Some(p) = to.parent() {
        std::fs::create_dir_all(p)?;
    }
    std::fs::rename(dir, to)?;
    if let Err(e) = std::fs::create_dir_all(dir) {
        // put it back rather than leave the server without the folder
        let _ = std::fs::rename(to, dir);
        return Err(e);
    }
    Ok(to.to_path_buf())
}

/// What an earlier reset left in the backup folder (a crash between moving the world aside and deleting it): deleted.
fn clear_leftovers(backups: &Path, progress: &mut dyn Progress) {
    for e in std::fs::read_dir(backups).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with(TRASH_PREFIX) && e.file_type().is_ok_and(|t| t.is_dir()) {
            progress.report(None, &format!("deleting {name}, left by an earlier reset that did not finish"));
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
}

fn running(instance: &ServerInstance) -> Result<()> {
    match super::run::pid_for_change(instance)? {
        Some(p) => Err(Error::new(ErrorCode::Conflict, format!("stop the server to reset its world (it runs, pid {p})"))),
        None => Ok(()),
    }
}

/// Unlike a status read, a reset must never guess a save folder when an existing config cannot be read. It reads the
/// whole file: a config being written or with a bad port stops it.
pub(super) fn save_dir(instance: &ServerInstance) -> Result<PathBuf> {
    config_save_folder(instance, |text| super::game::parse_config(text).map(|c| c.save_dir))
}

/// The save folder of a restore (backup.rs): saveDirectory alone, as the game finds its world, and never a guess when an
/// existing config cannot be read.
pub(super) fn world_save_dir(instance: &ServerInstance) -> Result<PathBuf> {
    config_save_folder(instance, super::game::config_save_dir)
}

fn config_save_folder(instance: &ServerInstance, rel_of: impl Fn(&str) -> Result<String>) -> Result<PathBuf> {
    let server = instance.local_dir()?;
    let config = server.join(super::game::CONFIG);
    match std::fs::symlink_metadata(&config) {
        Ok(_) => {
            let text = std::fs::read_to_string(&config).map_err(crate::util::io_at(&config, "reading"))?;
            let rel = rel_of(&text).map_err(|e| Error::new(e.code, format!("{}: {}", config.display(), e.message)))?;
            Ok(super::game::host_path(server, instance.prefix.as_deref().unwrap_or(Path::new("")), &rel))
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(server.join("savegame")),
        Err(e) => Err(crate::util::io_at(&config, "reading")(e)),
    }
}

fn real(p: &Path) -> PathBuf {
    std::fs::canonicalize(p).unwrap_or_else(|_| crate::util::clean(p))
}

/// The savegame folder may not be the server folder, one of its parents, a root, a home folder or one that holds it,
/// inside the server's `kiln/` or `mods/`, the backup folder, inside it or holding it, or hold the server's files.
pub(crate) fn check_save_dir(server: &Path, save: &Path, backups: &Path) -> Result<()> {
    let (srv, sv, bk) = (real(server), real(save), real(backups));
    let refuse = |why: &str| Err(Error::invalid(format!(
        "the savegame folder {} {why}, so the world is not reset there (never a server folder): set saveDirectory in \
         enshrouded_server.json to a folder of its own", save.display())));
    if srv == sv {
        return refuse("is the server folder");
    }
    if srv.starts_with(&sv) {
        return refuse("holds the server folder");
    }
    if sv.parent().is_none() || sv.components().count() < 2 {
        return refuse("is a drive or the file system's root");
    }
    for home in [std::env::var_os("HOME"), std::env::var_os("USERPROFILE")].into_iter().flatten() {
        let home = real(Path::new(&home));
        if home == sv {
            return refuse("is the home folder");
        }
        if home.starts_with(&sv) {
            return refuse("holds the home folder");
        }
    }
    for own in ["kiln", "mods"] {
        if sv.starts_with(srv.join(own)) {
            return refuse(&format!("is inside the server's {own} folder"));
        }
    }
    if sv == bk || sv.starts_with(&bk) {
        return refuse("is in the backup folder");
    }
    if bk.starts_with(&sv) {
        return refuse("holds the backup folder (the reset would delete its own backup)");
    }
    for name in [super::game::EXE, super::game::CONFIG, "kiln"] {
        if sv.join(name).exists() {
            return refuse(&format!("holds {name}"));
        }
    }
    Ok(())
}

/// A world folder (or kiln/data) that is a link, junction, or non-storage reparse point: refused, the tarball would
/// hold the link, not the world. Safe storage/cloud reparse points (OneDrive, dedup, WOF) are reset as any folder.
fn check_links(server: &Path, dirs: &[crate::saves::SaveDir]) -> Result<()> {
    let data = server.join(crate::paths::game::DATA);
    for p in dirs.iter().map(|d| d.path.as_path()).chain([data.as_path()]) {
        if std::fs::symlink_metadata(p).is_ok_and(|m| crate::util::is_link_path(p, &m)) {
            return Err(Error::invalid(format!(
                "{} is a link to another folder, so its world is not reset (the backup would hold the link, not the world): \
                 point saveDirectory in enshrouded_server.json at the folder itself", p.display())));
        }
    }
    Ok(())
}

#[derive(PartialEq, Eq)]
enum Contents {
    File(String),
    Link(PathBuf),
}

type Files = BTreeMap<PathBuf, Contents>;

/// Check bytes, even if a save was replaced under the same name with the same length and timestamp.
fn snapshot(dirs: &[crate::saves::SaveDir]) -> Result<Vec<(String, Files)>> {
    dirs.iter().map(|d| {
        let mut files = Files::new();
        if d.path.try_exists().map_err(crate::util::io_at(&d.path, "checking"))? {
            walk(&d.path, &mut files)?;
        }
        Ok((d.label.clone(), files))
    }).collect()
}

fn walk(dir: &Path, out: &mut Files) -> Result<()> {
    for e in std::fs::read_dir(dir).map_err(crate::util::io_at(dir, "reading"))? {
        let e = e.map_err(crate::util::io_at(dir, "reading"))?;
        let p = e.path();
        let meta = std::fs::symlink_metadata(&p).map_err(crate::util::io_at(&p, "reading"))?;
        let kind = meta.file_type();
        let contents = if kind.is_symlink() {
            Contents::Link(std::fs::read_link(&p).map_err(crate::util::io_at(&p, "reading"))?)
        } else if crate::util::is_link_path(&p, &meta) {
            return Err(Error::new(ErrorCode::Refused, format!("{} is an unsupported link or reparse point", p.display())));
        } else if kind.is_dir() {
            walk(&p, out)?;
            continue;
        } else if kind.is_file() {
            Contents::File(crate::hash::sha256_file_io(&p).map_err(crate::util::io_at(&p, "reading"))?.0)
        } else {
            return Err(Error::invalid(format!("cannot back up {} as a save file", p.display())));
        };
        out.insert(p, contents);
    }
    Ok(())
}

/// A file's name in the tarball: `<savegame folder name>/...` or `kiln/data/...` (tar's own form, '/').
fn archive_name(server: &Path, save: &Path, label: &str, file: &Path) -> Option<String> {
    let rel = |base: &Path, prefix: &str| -> Option<String> {
        let r = file.strip_prefix(base).ok()?;
        let mut s = prefix.to_string();
        for c in r.components() {
            s.push('/');
            s.push_str(&c.as_os_str().to_string_lossy());
        }
        Some(s)
    };
    if label == "savegame" {
        rel(save, &save.file_name()?.to_string_lossy())
    } else {
        rel(&server.join("kiln").join("data"), "kiln/data")
    }
}

/// The tarball is there, not empty, and lists every file about to be deleted.
fn check_backup(file: &Path, server: &Path, save: &Path, files: &[(String, Files)]) -> Result<()> {
    let bad = |why: String| Err(Error::new(ErrorCode::Io, format!("the backup {} {why}, so nothing was deleted", file.display())));
    match std::fs::metadata(file) {
        Ok(m) if m.len() > 0 => {}
        Ok(_) => return bad("is empty".into()),
        Err(e) => return bad(format!("is missing ({e})")),
    }
    let out = crate::hostenv::command("tar").arg("-tzf").arg(file).output()
        .map_err(|e| Error::new(ErrorCode::Io, format!("running tar -tzf: {e}; nothing was deleted")))?;
    if !out.status.success() {
        return bad(format!("cannot be read back (tar -tzf: {})", out.status));
    }
    let listed: HashSet<String> = String::from_utf8_lossy(&out.stdout).lines()
        .map(|l| l.trim_end().replace('\\', "/").trim_start_matches("./").trim_end_matches('/').to_string()).collect();
    for (label, list) in files {
        for f in list.keys() {
            let Some(name) = archive_name(server, save, label, f) else { return bad(format!("cannot account for {}", f.display())) };
            if !listed.contains(&name) {
                return bad(format!("does not hold {name}"));
            }
        }
    }
    Ok(())
}

/// Deletes what is in `dir` (the folder stays).
fn empty_dir(dir: &Path) -> Result<()> {
    for e in std::fs::read_dir(dir).map_err(crate::util::io_at(dir, "reading"))? {
        let e = e.map_err(crate::util::io_at(dir, "reading"))?;
        let p = e.path();
        if e.file_type().map_err(crate::util::io_at(&p, "reading"))?.is_dir() {
            std::fs::remove_dir_all(&p).map_err(crate::util::io_at(&p, "deleting"))?;
        } else {
            // a link to a folder is a folder to Windows' remove calls
            std::fs::remove_file(&p).or_else(|e| std::fs::remove_dir(&p).map_err(|_| e)).map_err(crate::util::io_at(&p, "deleting"))?;
        }
    }
    Ok(())
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = running(&super::instance::steam_instance("test", &g.path, None)).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
