//! Kiln Doctor for the dedicated servers this launcher runs on this PC (owner 2026-12-12: "Yes" to local dedicated
//! servers; docs/kiln/launcher/doctor.md "Servers on this PC"). When a server's game files are not what its Steam
//! record says (app 2278520), the Doctor offers SteamCMD's check (`app_update 2278520 validate`): the same run the
//! server's own "Update game" does ([`crate::server::steamcmd::update`]), never another way to touch the folder.
//!
//! - Only servers on this PC whose files SteamCMD keeps ([`eligible`]): not a Steam library install (Steam updates it),
//!   not a remote or rented one. Each server is checked and repaired on its own: the page names the server and its
//!   folder in the confirm.
//! - [`check`] reads only: the depot manifests of the installed build (the server folder's `steamapps`, its
//!   `depotcache` or SteamCMD's own) against the files' **sizes** (no hashing of the game's files). The server's data
//!   files may carry mods while their clean copy (`.bak`) is Steam's ([`DATA_FILES`]). Without a readable record, a
//!   missing `enshrouded_server.exe` or an unfinished SteamCMD run (`StateFlags` not 4) still tells; anything else is
//!   [`ServerFiles::Unknown`].
//! - [`repair`] runs only the plan its preview showed ([`ServerCheck::token`]). It takes the Doctor's lock of the server
//!   and the folder lock shared with starts and updates, plus Kiln’s lock if installed. It checks that
//!   the server is stopped under them, and again right before SteamCMD runs. The page offers the server's own Stop
//!   first, with its own confirm.
//! - What SteamCMD may change: only files Steam lists. Kiln's files in the `kiln` folder, the world saves, logs and
//!   settings are not Steam's, and SteamCMD leaves them alone. Kiln's own files next to the server program (its install
//!   receipt, outside `kiln/`: [`ServerCheck::kept`]) could share a name with one of Steam's, so they are copied to the
//!   launcher's data folder first (`doctor/servers/<id>/<record id>/files/`), each copy checked by SHA-256. The data
//!   files are not copied (they are Steam's, several GB): when they carry mods ([`ServerCheck::data_mods`]) SteamCMD may
//!   restore the originals. The mod writer must check the base again at the next modded start.
//! - There is no Undo: SteamCMD's downloads cannot be taken back. The server's "Update game" installs no Kiln
//!   afterwards, so neither does this; when Kiln's files are missing or replaced afterwards, it says so
//!   ([`ServerRepair::kiln_files_missing`]) and the page offers the server's own "Install Kiln".
//! - Done only on a positive check afterwards: when Kiln cannot compare the files after SteamCMD ran, the record waits
//!   ([`RecordState::Waiting`]) until a later check matches Steam's record.
//! - What ran is kept in the launcher's data folder (`doctor/servers/<id>.json`, the same records as a game's history),
//!   not in the server folder.

use super::{Change, ChangeOp, History, MovedFile, RecordState, RepairRecord, HISTORY_MAX};
use crate::paths::DataDirs;
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::steam::SteamRoot;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

/// The dedicated server's Steam app.
pub const APP: u32 = crate::SERVER_APP_ID;
/// The server's program, which SteamCMD installs.
pub const EXE: &str = crate::server::game::EXE;
/// The server's game data files (EML's `<exe>.kfc`, [`crate::engine_mods::eml_backup`]).
pub const DATA_FILES: [&str; 2] = ["enshrouded_server.kfc", "enshrouded_server.kfc_resources"];
/// Their clean copies.
pub const BACKUP_FILES: [&str; 2] = ["enshrouded_server.kfc.bak", "enshrouded_server.kfc_resources.bak"];
/// Files that differ, as many as a check lists by name (the count says how many there are).
pub const LIST_MAX: usize = 20;
/// The most of an error's words a record keeps.
const ERROR_MAX: usize = 400;
/// How long the repair waits for the locks.
const LOCK_WAIT: Duration = Duration::from_secs(3);
/// The biggest server history the Doctor reads.
const MAX_HISTORY: u64 = 8 << 20;

/// What the check found.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ServerFiles {
    /// The files are what Steam's record lists.
    Ok,
    /// Files are missing or have other sizes than Steam's record (or SteamCMD's last run did not finish).
    Differs,
    /// Nothing to compare with ([`ServerCheck::reason`]); SteamCMD's check can still be run.
    Unknown,
}

/// One file that is not as Steam lists it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerFile {
    /// Server-relative, '/' separated, as Steam lists it (lower case).
    pub path: String,
    /// Its size now (None: missing).
    pub size: Option<u64>,
    /// Steam's size.
    pub steam_size: u64,
}

/// One server's check.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerCheck {
    pub server_id: String,
    pub name: String,
    /// The server folder.
    pub dir: String,
    pub state: ServerFiles,
    /// The server runs now: the repair waits for the server's own Stop.
    pub running: bool,
    /// Files that differ, at most [`LIST_MAX`].
    #[serde(default)]
    pub files: Vec<ServerFile>,
    /// How many files differ.
    pub count: usize,
    /// Why (English): what differs, or why nothing could be compared.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    /// Kiln's own files next to the server program (server-relative, '/' separated): copied to the launcher's data
    /// folder before SteamCMD runs. Empty: nothing of Kiln's is where SteamCMD writes.
    #[serde(default)]
    pub kept: Vec<String>,
    /// The data files carry mods beside Steam's clean copy: SteamCMD may put Steam's back; the next start with mods
    /// writes them again.
    #[serde(default)]
    pub data_mods: bool,
    /// The plan's fingerprint: [`repair`] runs only for this one.
    pub token: String,
    /// The Doctor's last repair of this server (newest first in [`history`]).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last: Option<RepairRecord>,
}

/// What [`repair`] did.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerRepair {
    pub record: RepairRecord,
    /// The check after SteamCMD ran.
    pub after: ServerCheck,
    /// SteamCMD's new build id, when the build changed.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub build: Option<String>,
    /// Files of Kiln's install in the server are gone or replaced now: the server's "Install Kiln" puts them back.
    pub kiln_files_missing: bool,
    /// Which (server-relative).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub kiln_files: Vec<String>,
}

/// The servers the Doctor checks: on this PC, with files SteamCMD keeps (kilnctl and Windows runners, a folder).
pub fn eligible(s: &ServerInstance) -> bool {
    s.kind == crate::server::instance::InstanceKind::Local && s.remote.is_none()
        && matches!(s.runner, ServerRunner::Kilnctl | ServerRunner::Windows) && s.dir.is_some()
}

/// Folders SteamCMD may keep its depot manifests in besides the server folder's own: SteamCMD's program folder (Valve's
/// steamcmd.exe / steamcmd.sh keep `depotcache` beside themselves), then the Steam roots (a distribution's steamcmd
/// shares the Steam client's folder).
pub fn steamcmd_roots(program: &Path, steam: &[SteamRoot]) -> Vec<SteamRoot> {
    let mut v: Vec<SteamRoot> = Vec::new();
    let resolved = if program.is_absolute() {
        Some(program.to_owned())
    } else {
        std::env::var_os("PATH").and_then(|path| std::env::split_paths(&path)
            .filter(|p| p.is_absolute())
            .map(|p| p.join(if cfg!(windows) { "steamcmd.exe" } else { "steamcmd" }))
            .find(|p| p.is_file()))
    };
    if let Some(exe) = resolved {
        for file in std::iter::once(exe.clone()).chain(std::fs::canonicalize(&exe).ok()) {
            if let Some(dir) = file.parent() && !v.iter().any(|r| r.path == dir) {
                v.push(SteamRoot { path: dir.to_path_buf(), flavor: crate::steam::SteamFlavor::Native });
            }
        }
    }
    v.extend(steam.iter().cloned());
    v
}

/// `rel` ('/' or '\\' separated) under `dir`; None for a name that leaves the folder.
fn rel_join(dir: &Path, rel: &str) -> Option<PathBuf> {
    let mut p = dir.to_path_buf();
    for part in rel.split(['/', '\\']).filter(|s| !s.is_empty() && *s != ".") {
        if part == ".." || part.contains(':') {
            return None;
        }
        p.push(part);
    }
    Some(p)
}

/// Finds `key` (lower case, '/' separated, as a depot manifest lists it) under `dir`, whatever the case of its parts on
/// disk. `listing` remembers each folder's names.
fn find_ci(dir: &Path, key: &str, listing: &mut HashMap<PathBuf, Vec<String>>) -> Option<PathBuf> {
    crate::bundle::safe_rel_path(key).ok()?;
    if key.split('/').any(crate::winpath::dos_device_name) { return None; }
    let mut at = dir.to_path_buf();
    for part in key.split('/').filter(|p| !p.is_empty()) {
        let names = listing.entry(at.clone()).or_insert_with(|| {
            std::fs::read_dir(&at).map(|r| r.flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect()).unwrap_or_default()
        });
        let mut matched = names.iter().filter(|n| n.eq_ignore_ascii_case(part));
        at.push(matched.next()?);
        if matched.next().is_some() { return None; }
        crate::engine_mods::refuse_symlink_path(dir, &at).ok()?;
    }
    Some(at)
}

/// `StateFlags` of the server's appmanifest (4: fully installed), None without one.
fn state_flags(dir: &Path) -> Option<u32> {
    let (app, text) = super::depot::app_record(dir, APP).ok()??;
    if app.state_flags == 0 { return None; }
    let v = crate::vdf::parse(&text).ok()?;
    if let Some(result) = v.get("AppState")?.str_at(&["UpdateResult"]) && result.trim() != "0" {
        return Some(0);
    }
    Some(app.state_flags)
}

/// What [`compare`] found.
struct Compared {
    state: ServerFiles,
    files: Vec<ServerFile>,
    count: usize,
    reason: Option<String>,
    data_mods: bool,
}

/// Compares the server folder `dir` with Steam's record of its installed build. Reads only.
fn compare(dir: &Path, roots: &[SteamRoot], strict: bool) -> Compared {
    let unfinished = |flags| Some(if flags == 0 { "SteamCMD reported an update error.".into() }
        else { format!("SteamCMD's last run did not finish (StateFlags {flags})") });
    let files = match super::depot::installed_all(dir, APP, roots) {
        super::depot::Installed::Known { files, .. } => {
            if ![EXE, DATA_FILES[0], DATA_FILES[1]].iter().all(|k| files.get(*k).is_some_and(|m| m.size > 0)) {
                return Compared { state: ServerFiles::Unknown, files: Vec::new(), count: 0,
                    reason: Some("The server file list is incomplete.".into()), data_mods: false };
            }
            files
        }
        super::depot::Installed::Unknown(why) => {
            // no record to compare with: the program and SteamCMD's own word still tell
            if !dir.join(EXE).is_file() {
                let f = ServerFile { path: EXE.to_lowercase(), size: None, steam_size: 0 };
                return Compared { state: ServerFiles::Differs, files: vec![f], count: 1, reason: Some(format!("{EXE} is missing")), data_mods: false };
            }
            if let Some(flags) = state_flags(dir).filter(|f| *f != 4) {
                return Compared { state: ServerFiles::Differs, files: Vec::new(), count: 0, reason: unfinished(flags), data_mods: false };
            }
            return Compared { state: ServerFiles::Unknown, files: Vec::new(), count: 0, reason: Some(format!("Kiln can't compare the files: {why}")), data_mods: false };
        }
    };
    let mut listing = HashMap::new();
    let size_of = |key: &str, listing: &mut HashMap<PathBuf, Vec<String>>| -> Option<u64> {
        let p = find_ci(dir, key, listing)?;
        std::fs::symlink_metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len())
    };
    // a data pair that carries mods beside a clean copy that is Steam's is as it should be (EML on the server)
    let data_keys: Vec<String> = DATA_FILES.iter().map(|f| super::depot::key(f)).collect();
    let clean_copy = data_keys.iter().zip(BACKUP_FILES).all(|(k, bak)| {
        files.get(k).is_some_and(|l| l.size > 0 && size_of(&super::depot::key(bak), &mut listing) == Some(l.size))
    });
    let mut data_mods = false;
    let mut differ = Vec::new();
    for (key, listed) in &files {
        // folders (and empty files) are listed with size 0: nothing to compare
        if listed.size == 0 {
            continue;
        }
        let now = size_of(key, &mut listing);
        if clean_copy && data_keys.contains(key) && now.is_some_and(|size| size > 0) {
            data_mods |= now != Some(listed.size);
            if !strict { continue; }
        }
        if now != Some(listed.size) {
            differ.push(ServerFile { path: key.clone(), size: now, steam_size: listed.size });
        }
    }
    if differ.is_empty() {
        let Some(flags) = state_flags(dir) else {
            return Compared { state: ServerFiles::Unknown, files: Vec::new(), count: 0,
                reason: Some("SteamCMD's installation record is unavailable.".into()), data_mods };
        };
        if flags != 4 {
            return Compared { state: ServerFiles::Differs, files: Vec::new(), count: 0, reason: unfinished(flags), data_mods };
        }
        return Compared { state: ServerFiles::Ok, files: Vec::new(), count: 0, reason: None, data_mods };
    }
    let count = differ.len();
    let missing = differ.iter().filter(|f| f.size.is_none()).count();
    let reason = match (missing, count - missing) {
        (m, 0) => format!("{m} of the server's files {} missing", if m == 1 { "is" } else { "are" }),
        (0, c) => format!("{c} of the server's files {} other sizes than Steam's", if c == 1 { "has" } else { "have" }),
        (m, c) => format!("{m} of the server's files {} missing and {c} {} other sizes than Steam's",
            if m == 1 { "is" } else { "are" }, if c == 1 { "has" } else { "have" }),
    };
    Compared { state: ServerFiles::Differs, files: differ, count, reason: Some(reason), data_mods }
}

fn server_receipt(dir: &Path) -> Result<Option<crate::install::InstallReceipt>> {
    let path = dir.join(crate::paths::game::RECEIPT);
    crate::engine_mods::refuse_symlink_path(dir, &path)?;
    let Some(bytes) = super::read_bounded(&path, 2 << 20)? else { return Ok(None) };
    let receipt: crate::install::InstallReceipt = serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes))?;
    if receipt.format != 1 || receipt.files.len() > 4096 { return Err(changed()); }
    for f in &receipt.files {
        crate::bundle::safe_rel_path(&f.path)?;
        if f.path.split('/').any(crate::winpath::dos_device_name) { return Err(changed()); }
    }
    Ok(Some(receipt))
}

/// Bind the preview to the actual bytes, not just the lengths. A missing receipt is normal on
/// a vanilla server. An unreadable receipt or a link cannot be taken as "nothing to copy".
fn kiln_beside_program(dir: &Path) -> Result<Vec<(String, String, u64)>> {
    let Some(receipt) = server_receipt(dir)? else { return Ok(Vec::new()) };
    let mut out = Vec::new();
    for f in receipt.files {
        let rel = f.path.replace('\\', "/");
        if rel.to_ascii_lowercase().starts_with("kiln/") { continue; }
        let from = rel_join(dir, &rel).ok_or_else(changed)?;
        crate::engine_mods::refuse_symlink_path(dir, &from)?;
        match std::fs::symlink_metadata(&from) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Ok(m) if m.is_file() && m.len() <= 256 << 20 => {}
            _ => return Err(changed()),
        }
        let (sha, size) = crate::hash::sha256_file(&from)?;
        out.push((rel, sha, size));
    }
    out.sort_by_key(|f| f.0.to_lowercase());
    if out.windows(2).any(|w| w[0].0.eq_ignore_ascii_case(&w[1].0)) { return Err(changed()); }
    Ok(out)
}

/// Checks one server folder. No repair is offered with an unreadable backup plan.
pub fn check(dirs: &DataDirs, id: &str, name: &str, dir: &Path, running: bool, roots: &[SteamRoot]) -> ServerCheck {
    check_files(dirs, id, name, dir, running, roots, false)
}

fn check_files(dirs: &DataDirs, id: &str, name: &str, dir: &Path, running: bool, roots: &[SteamRoot], strict: bool) -> ServerCheck {
    let digest = || super::depot::app_record(dir, APP).ok().flatten().map(|(_, text)| crate::hash::sha256_hex(text.as_bytes()));
    let before = digest();
    let mut c = compare(dir, roots, strict);
    let after = digest();
    if before != after || (c.state == ServerFiles::Ok && after.is_none()) || (strict && running) {
        c = Compared { state: ServerFiles::Unknown, files: Vec::new(), count: 0, data_mods: c.data_mods,
            reason: Some("The server or its installed build changed during the check.".into()) };
    }
    let data_mods = c.data_mods || BACKUP_FILES.iter().any(|file| dir.join(file).is_file());
    let backup = kiln_beside_program(dir);
    let safe_to_copy = backup.is_ok();
    let kept = backup.unwrap_or_default();
    let real = std::fs::canonicalize(dir).unwrap_or_else(|_| dir.to_owned());
    let mut parts = vec!["steamcmd-validate".to_string(), id.to_string(), name.to_string(), dir.display().to_string(),
        real.display().to_string(), format!("{:?}", c.state), c.reason.clone().unwrap_or_default()];
    if let Some(hash) = after { parts.push(hash); }
    parts.push(serde_json::to_string(&c.files).expect("file list"));
    c.files.truncate(LIST_MAX);
    parts.push(format!("count {} data mods {}", c.count, data_mods));
    parts.push(serde_json::to_string(&kept).expect("backup list"));
    let target = server_target(id, dir);
    let mut last = history(dirs, id).into_iter().find(|r| r.action == "steamcmd-validate" && r.finding == target);
    // a run Kiln could not compare afterwards counts once a later check matches Steam's record
    if let Some(r) = &mut last
        && r.state == RecordState::Waiting
        && r.action == "steamcmd-validate" && !running && !c.data_mods && c.state == ServerFiles::Ok
    {
        r.state = RecordState::Done;
        r.error = None;
        r.summary = "The server files now match Steam’s list.".into();
    }
    ServerCheck {
        server_id: id.to_string(),
        name: name.to_string(),
        dir: dir.display().to_string(),
        state: c.state,
        running,
        files: c.files,
        count: c.count,
        reason: c.reason,
        kept: kept.into_iter().map(|(p, _, _)| p).collect(),
        data_mods,
        token: if safe_to_copy { super::token_of(&parts) } else { String::new() },
        last,
    }
}

/// Who runs SteamCMD's check: the launcher's [`crate::server::steamcmd::update`] (tests give their own).
pub type Validate<'a> = dyn FnMut(&Path, &mut dyn Progress) -> Result<Option<String>> + 'a;

fn server_target(id: &str, dir: &Path) -> String {
    let real = std::fs::canonicalize(dir).unwrap_or_else(|_| dir.to_owned());
    format!("server-files-{id}-{}", crate::hash::sha256_hex(real.to_string_lossy().as_bytes()))
}

fn changed() -> Error {
    Error::new(ErrorCode::Conflict, "The server's files changed since the check: check again, then look at the repair before you say yes.")
}

fn stopped(name: &str, running: &dyn Fn() -> bool) -> Result<()> {
    if running() {
        return Err(Error::new(ErrorCode::Conflict, format!("{name} is running: stop the server first.")));
    }
    Ok(())
}

/// An error's words for the record: one line, at most [`ERROR_MAX`] characters.
fn short(text: &str) -> String {
    let line: String = text.chars().map(|c| if c.is_control() { ' ' } else { c }).collect();
    let line = line.trim();
    match line.char_indices().nth(ERROR_MAX) {
        Some((i, _)) => format!("{}…", &line[..i]),
        None => line.to_string(),
    }
}

/// SteamCMD's check of the server `id` in `dir`, the one the preview showed with `token`. Refused unless `running()`
/// says the server is stopped, under the Doctor's and the folder's Kiln lock. Records what ran in the launcher's data
/// folder.
#[allow(clippy::too_many_arguments)]
pub fn repair(
    dirs: &DataDirs,
    id: &str,
    name: &str,
    dir: &Path,
    token: &str,
    by: super::By,
    roots: &[SteamRoot],
    running: &dyn Fn() -> bool,
    validate: &mut Validate<'_>,
    progress: &mut dyn Progress,
) -> Result<ServerRepair> {
    // One history writer per server ID, then the shared folder lock, then the optional Kiln lock.
    crate::engine_mods::refuse_symlink_path(&dirs.root, &lock_path(dirs, id))?;
    let _doctor = crate::state::lock_file(&lock_path(dirs, id), LOCK_WAIT, &|| false, "Kiln Doctor is already working on this server.")?;
    let _operation = crate::server::run::lock_operation(dir)?;
    let _kiln = crate::state::lock_game(dir, LOCK_WAIT, &|| false)?;
    stopped(name, running)?;
    // an unreadable history is not overwritten
    read_history(dirs, id)?;
    let before = check(dirs, id, name, dir, false, roots);
    if token.is_empty() || before.token != token {
        return Err(changed());
    }
    if before.state == ServerFiles::Ok {
        return Err(Error::new(ErrorCode::Refused, "The server's files are as Steam lists them: there is nothing to repair."));
    }
    let kiln_before = kiln_missing(dir);
    let now = crate::util::now_unix();
    let mut rec = RepairRecord {
        id: format!("{}-steamcmd-validate-{}", crate::util::ts_compact(now), crate::hash::hex(&crate::util::random_bytes::<8>()?)),
        action: "steamcmd-validate".into(),
        finding: server_target(id, dir),
        at: crate::util::rfc3339(now),
        by: by.word().into(),
        state: RecordState::Done,
        summary: String::new(),
        changes: vec![Change { op: ChangeOp::SteamVerify, path: String::new(), to: Some(format!("app_update {APP} validate")), size: None, line: None }],
        files: Vec::new(),
        undone_at: None,
        error: None,
    };
    let fail = |rec: &mut RepairRecord, e: &Error, summary: String| -> Error {
        rec.state = RecordState::Failed;
        rec.error = Some(short(&e.message));
        rec.summary = summary;
        match push(dirs, id, rec.clone()) {
            Ok(()) => e.clone(),
            Err(log) => Error::new(e.code, format!("{} The repair history could not be saved. {}", e.message, log.message)),
        }
    };
    // Kiln's files next to the program first: a failed copy stops here, before anything changed
    match keep(dirs, id, &rec.id, dir, &before.kept) {
        Ok(files) => rec.files = files,
        Err(e) => return Err(fail(&mut rec, &e, format!("Kiln could not copy its files from {name} first. SteamCMD did not run; nothing changed."))),
    }
    // Rebind the complete list after copying, and keep a recovery record even on interruption.
    let ready = || -> Result<()> {
        if check(dirs, id, name, dir, false, roots).token != token { return Err(changed()); }
        for file in &rec.files {
            let expected = (file.sha256.clone(), file.size);
            if crate::hash::sha256_file(&dirs.root.join(&file.backup))? != expected
                || crate::hash::sha256_file(&dir.join(&file.from))? != expected {
                return Err(changed());
            }
        }
        if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Server check canceled.")); }
        stopped(name, running)
    };
    if let Err(e) = ready() {
        discard_unused(dirs, id, &mut rec);
        return Err(fail(&mut rec, &e, "SteamCMD did not run. Nothing changed.".into()));
    }
    rec.state = RecordState::Failed;
    rec.summary = "SteamCMD did not confirm completion.".into();
    if let Err(e) = push(dirs, id, rec.clone()) {
        discard_unused(dirs, id, &mut rec);
        return Err(e);
    }
    progress.report(Some(0.0), &format!("SteamCMD checks {name}'s files (app_update {APP} validate)"));
    if let Err(e) = stopped(name, running) {
        discard_unused(dirs, id, &mut rec);
        return Err(fail(&mut rec, &e, "SteamCMD did not run. Nothing changed.".into()));
    }
    let ran = validate(dir, progress);
    let mut after = check_files(dirs, id, name, dir, running(), roots, true);
    let build = match ran {
        Ok(b) => b,
        Err(e) => return Err(fail(&mut rec, &e, format!("SteamCMD's check of {name}'s files did not finish."))),
    };
    rec.state = RecordState::Done;
    match after.state {
        ServerFiles::Ok => rec.summary = format!("SteamCMD checked {name}'s files. They match Steam's record now."),
        ServerFiles::Unknown => {
            rec.state = RecordState::Waiting;
            rec.summary = format!(
                "SteamCMD finished checking {name}'s files, but Kiln could not compare them with Steam's record. Check again later."
            );
            rec.error = after.reason.as_deref().map(short);
        }
        ServerFiles::Differs => {
            rec.state = RecordState::Failed;
            rec.summary = format!(
                "SteamCMD checked {name}'s files, but they still differ from Steam's record ({}).",
                after.reason.as_deref().unwrap_or("check again")
            );
            rec.error = after.reason.as_deref().map(short);
        }
    }
    // only what this run took away or replaced counts (a Kiln that was incomplete before is not this repair's doing)
    let mut kiln_files: Vec<String> = kiln_missing(dir).into_iter().filter(|p| !kiln_before.contains(p)).collect();
    for m in &rec.files {
        let same = rel_join(dir, &m.from).and_then(|p| crate::hash::sha256_file(&p).ok()).is_some_and(|(sha, size)| sha == m.sha256 && size == m.size);
        if !same && !kiln_files.iter().any(|f| f.eq_ignore_ascii_case(&m.from)) {
            kiln_files.push(m.from.clone());
        }
    }
    if !kiln_files.is_empty() {
        rec.summary.push_str(&format!(
            " Kiln's files in the server are missing or replaced now ({}): install Kiln again from the server's page.",
            kiln_files.join(", ")
        ));
    }
    push(dirs, id, rec.clone())?;
    after.last = Some(rec.clone());
    progress.report(Some(1.0), &rec.summary);
    Ok(ServerRepair { record: rec, after, build, kiln_files_missing: !kiln_files.is_empty(), kiln_files })
}

/// Only called with a fresh, locally generated record before SteamCMD has started.
fn discard_unused(dirs: &DataDirs, id: &str, rec: &mut RepairRecord) {
    if rec.files.is_empty() { return; }
    let root = dirs.root.join("doctor/servers").join(safe(id)).join(&rec.id);
    if crate::engine_mods::refuse_symlink_path(&dirs.root, &root).is_ok() && std::fs::remove_dir_all(root).is_ok() {
        rec.files.clear();
    }
}

/// Copies Kiln's files `kept` (server-relative) to `doctor/servers/<id>/<record>/files/` in the launcher's data folder,
/// each copy checked by SHA-256 against the file, which must not change while it is copied.
fn keep(dirs: &DataDirs, id: &str, record: &str, dir: &Path, kept: &[String]) -> Result<Vec<MovedFile>> {
    if kept.is_empty() {
        return Ok(Vec::new());
    }
    let rel_root = format!("doctor/servers/{}/{record}", safe(id));
    let root = dirs.root.join(&rel_root);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &root)?;
    if let Some(parent) = root.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    // never a folder an earlier record used
    std::fs::create_dir(&root).map_err(crate::util::io_at(&root, "creating"))?;
    let copied = (|| {
        let mut out = Vec::new();
        for rel in kept {
            crate::bundle::safe_rel_path(rel)?;
            let from = rel_join(dir, rel).ok_or_else(changed)?;
            crate::engine_mods::refuse_symlink_path(dir, &from)?;
            let (sha, size) = crate::hash::sha256_file(&from)?;
            let to = rel_join(&root.join("files"), rel).ok_or_else(changed)?;
            if let Some(parent) = to.parent() {
                std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
            }
            crate::engine_mods::refuse_symlink_path(&root, &to)?;
            let mut source = std::fs::File::open(&from).map_err(crate::util::io_at(&from, "reading"))?;
            let mut dest = std::fs::File::create_new(&to).map_err(crate::util::io_at(&to, "creating"))?;
            std::io::copy(&mut source, &mut dest).map_err(crate::util::io_at(&from, "copying"))?;
            dest.sync_all()?;
            drop(dest);
            if crate::hash::sha256_file(&to)? != (sha.clone(), size) || crate::hash::sha256_file(&from)? != (sha.clone(), size) {
                return Err(changed());
            }
            out.push(MovedFile { from: rel.clone(), backup: format!("{rel_root}/files/{rel}"), size, sha256: sha });
        }
        Ok(out)
    })();
    if copied.is_err() {
        let _ = std::fs::remove_dir_all(&root);
    }
    copied
}

/// Files of Kiln's install in the server (its receipt, config files aside) that are not there.
fn kiln_missing(dir: &Path) -> Vec<String> {
    let Ok(Some(receipt)) = server_receipt(dir) else { return Vec::new() };
    receipt
        .files
        .iter()
        .filter(|f| !f.config)
        .map(|f| f.path.replace('\\', "/"))
        .filter(|p| rel_join(dir, p).is_some_and(|p| std::fs::symlink_metadata(p).is_err()))
        .collect()
}

// ---------------------------------------------------------------- records

fn safe(id: &str) -> String {
    id.chars().map(|c| if c.is_ascii_alphanumeric() || c == '-' || c == '_' { c } else { '_' }).collect()
}

/// `<data>/doctor/servers/<id>.json`: the Doctor's repairs of one server (a game's [`super::HISTORY`] format).
pub fn history_path(dirs: &DataDirs, id: &str) -> PathBuf {
    dirs.root.join("doctor").join("servers").join(format!("{}.json", safe(id)))
}

/// `<data>/doctor/servers/<id>.lock`: held while the Doctor repairs the server.
fn lock_path(dirs: &DataDirs, id: &str) -> PathBuf {
    dirs.root.join("doctor").join("servers").join(format!("{}.lock", safe(id)))
}

fn read_history(dirs: &DataDirs, id: &str) -> Result<History> {
    let unusable = || Error::new(ErrorCode::Refused, "Kiln Doctor cannot read this server's repair history. It will leave the server alone.");
    crate::engine_mods::refuse_symlink_path(&dirs.root, &history_path(dirs, id))?;
    let Some(bytes) = super::read_bounded(&history_path(dirs, id), MAX_HISTORY).map_err(|_| unusable())? else {
        return Ok(History { format: 1, records: Vec::new() });
    };
    let h: History = serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).map_err(|_| unusable())?;
    if h.format != 1 || h.records.len() > HISTORY_MAX {
        return Err(unusable());
    }
    Ok(h)
}

/// The Doctor's repairs of server `id`, newest first (none when the history is unreadable).
pub fn history(dirs: &DataDirs, id: &str) -> Vec<RepairRecord> {
    read_history(dirs, id).map(|h| h.records).unwrap_or_default()
}

fn push(dirs: &DataDirs, id: &str, rec: RepairRecord) -> Result<()> {
    let p = history_path(dirs, id);
    let mut h = read_history(dirs, id)?;
    h.records.retain(|r| r.id != rec.id);
    h.records.insert(0, rec);
    h.records.truncate(HISTORY_MAX);
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    if serde_json::to_vec_pretty(&h)?.len() as u64 >= MAX_HISTORY { return Err(changed()); }
    crate::util::write_json_atomic(&p, &h)
}

#[cfg(test)]
#[path = "server_tests.rs"]
mod tests;
