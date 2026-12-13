//! Kiln Doctor for the dedicated servers this launcher runs on this PC (owner 2026-12-12: "Yes" to local dedicated
//! servers; docs/kiln/launcher/doctor.md "Servers on this PC"). When a server's game files are not what its Steam
//! record says (app 2278520), the Doctor offers SteamCMD's check (`app_update 2278520 validate`): the same run the
//! server's own "Update game" does ([`crate::server::steamcmd::update`]), never another way to touch the folder.
//!
//! - Only servers on this PC whose files SteamCMD keeps ([`eligible`]): not a Steam library install (Steam updates it),
//!   not a remote or rented one.
//! - [`check`] reads only: the depot manifests of the installed build (the server folder's `steamapps`, its
//!   `depotcache` or SteamCMD's own) against the files' **sizes** (no hashing). The data files may carry mods while
//!   their clean copy (`.bak`) is Steam's, as on a client ([`super::DATA_FILES`]). Without a readable record, a missing
//!   `enshrouded_server.exe` or an unfinished SteamCMD run (`StateFlags` not 4) still tells.
//! - [`repair`] refuses while the server runs (the page offers the server's own Stop first, with its own confirm), runs
//!   only the plan its preview showed ([`ServerCheck::token`]), holds the folder's Kiln lock, reports SteamCMD's
//!   progress and checks again afterwards. SteamCMD changes only the files Steam lists: Kiln's files are not among
//!   them. The server's "Update game" installs no Kiln afterwards, so neither does this; when the check after it finds
//!   Kiln's files missing, it says so ([`ServerRepair::kiln_files_missing`]) and the page offers the server's own
//!   "Install Kiln".
//! - What ran is kept in the launcher's data folder (`doctor/servers/<id>.json`, the same records as a game's history),
//!   not in the server folder.

use super::{Change, ChangeOp, History, RecordState, RepairRecord, HISTORY_MAX};
use crate::paths::DataDirs;
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::steam::SteamRoot;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};

/// The dedicated server's Steam app.
pub const APP: u32 = crate::SERVER_APP_ID;
/// The server's program, which SteamCMD installs.
pub const EXE: &str = crate::server::game::EXE;
/// Files that differ, as many as a check lists by name (the count says how many there are).
pub const LIST_MAX: usize = 20;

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
    /// Kiln was installed in the server, and files of its install are gone now: the server's "Install Kiln" puts them
    /// back.
    pub kiln_files_missing: bool,
}

/// The servers the Doctor checks: on this PC, with files SteamCMD keeps (kilnctl and Windows runners, a folder).
pub fn eligible(s: &ServerInstance) -> bool {
    matches!(s.runner, ServerRunner::Kilnctl | ServerRunner::Windows) && s.dir.is_some()
}

/// Folders SteamCMD may keep its depot manifests in besides the server folder's own: SteamCMD's program folder (Valve's
/// steamcmd.exe / steamcmd.sh keep `depotcache` beside themselves), then the Steam roots (a distribution's steamcmd
/// shares the Steam client's folder).
pub fn steamcmd_roots(program: &Path, steam: &[SteamRoot]) -> Vec<SteamRoot> {
    let mut v: Vec<SteamRoot> = Vec::new();
    if program.is_absolute()
        && let Some(dir) = program.parent()
    {
        v.push(SteamRoot { path: dir.to_path_buf(), flavor: crate::steam::SteamFlavor::Native });
    }
    v.extend(steam.iter().cloned());
    v
}

/// Finds `key` (lower case, '/' separated, as a depot manifest lists it) under `dir`, whatever the case of its parts on
/// disk. `listing` remembers each folder's names.
fn find_ci(dir: &Path, key: &str, listing: &mut HashMap<PathBuf, Vec<String>>) -> Option<PathBuf> {
    let exact = super::rel_join(dir, key);
    if std::fs::symlink_metadata(&exact).is_ok() {
        return Some(exact);
    }
    let mut at = dir.to_path_buf();
    for part in key.split('/').filter(|p| !p.is_empty()) {
        let names = listing.entry(at.clone()).or_insert_with(|| {
            std::fs::read_dir(&at).map(|r| r.flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect()).unwrap_or_default()
        });
        let name = names.iter().find(|n| n.eq_ignore_ascii_case(part))?.clone();
        at.push(name);
    }
    Some(at)
}

/// `StateFlags` of the server's appmanifest (4: fully installed), None without one.
fn state_flags(dir: &Path) -> Option<u32> {
    let text = std::fs::read_to_string(dir.join(format!("steamapps/appmanifest_{APP}.acf"))).ok()?;
    let v = crate::vdf::parse(&text).ok()?;
    v.get("AppState")?.str_at(&["StateFlags"])?.trim().parse().ok()
}

/// Compares the server folder `dir` with Steam's record of its installed build. Reads only.
pub fn compare(dir: &Path, roots: &[SteamRoot]) -> (ServerFiles, Vec<ServerFile>, usize, Option<String>) {
    let files = match super::depot::installed(dir, APP, roots) {
        super::depot::Installed::Known { files, .. } => files,
        super::depot::Installed::Unknown(why) => {
            // no record to compare with: the program and SteamCMD's own word still tell
            if !dir.join(EXE).is_file() {
                let f = ServerFile { path: EXE.to_lowercase(), size: None, steam_size: 0 };
                return (ServerFiles::Differs, vec![f], 1, Some(format!("{EXE} is missing")));
            }
            if let Some(flags) = state_flags(dir).filter(|f| *f != 4) {
                return (ServerFiles::Differs, Vec::new(), 0, Some(format!("SteamCMD's last run did not finish (StateFlags {flags})")));
            }
            return (ServerFiles::Unknown, Vec::new(), 0, Some(format!("Kiln can't compare the files: {why}")));
        }
    };
    let mut listing = HashMap::new();
    let size_of = |key: &str, listing: &mut HashMap<PathBuf, Vec<String>>| -> Option<u64> {
        let p = find_ci(dir, key, listing)?;
        std::fs::metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len())
    };
    // a data pair that carries mods beside a clean copy that is Steam's is as it should be (EML on the server)
    let data_keys: Vec<String> = super::DATA_FILES.iter().map(|f| super::depot::key(f)).collect();
    let clean_copy = data_keys.iter().zip(super::BACKUP_FILES).all(|(k, bak)| {
        files.get(k).is_some_and(|l| size_of(&super::depot::key(bak), &mut listing) == Some(l.size))
    });
    let mut differ = Vec::new();
    for (key, listed) in &files {
        // folders (and empty files) are listed with size 0: nothing to compare
        if listed.size == 0 || (clean_copy && data_keys.contains(key)) {
            continue;
        }
        let now = size_of(key, &mut listing);
        if now != Some(listed.size) {
            differ.push(ServerFile { path: key.clone(), size: now, steam_size: listed.size });
        }
    }
    if differ.is_empty() {
        if let Some(flags) = state_flags(dir).filter(|f| *f != 4) {
            return (ServerFiles::Differs, Vec::new(), 0, Some(format!("SteamCMD's last run did not finish (StateFlags {flags})")));
        }
        return (ServerFiles::Ok, Vec::new(), 0, None);
    }
    let count = differ.len();
    let missing = differ.iter().filter(|f| f.size.is_none()).count();
    let reason = match (missing, count - missing) {
        (m, 0) => format!("{m} of the server's files {} missing", if m == 1 { "is" } else { "are" }),
        (0, c) => format!("{c} of the server's files {} other sizes than Steam's", if c == 1 { "has" } else { "have" }),
        (m, c) => format!("{m} of the server's files {} missing and {c} {} other sizes than Steam's",
            if m == 1 { "is" } else { "are" }, if c == 1 { "has" } else { "have" }),
    };
    differ.truncate(LIST_MAX);
    (ServerFiles::Differs, differ, count, Some(reason))
}

/// Checks one server folder (`running`: the server's process runs now). Reads only.
pub fn check(dirs: &DataDirs, id: &str, name: &str, dir: &Path, running: bool, roots: &[SteamRoot]) -> ServerCheck {
    let (state, files, count, reason) = compare(dir, roots);
    let mut parts = vec!["steamcmd-validate".to_string(), id.to_string(), dir.display().to_string(), format!("{state:?}")];
    parts.extend(files.iter().map(|f| format!("{} {:?} {}", f.path, f.size, f.steam_size)));
    ServerCheck {
        server_id: id.to_string(),
        name: name.to_string(),
        dir: dir.display().to_string(),
        state,
        running,
        files,
        count,
        reason,
        token: super::token_of(&parts),
        last: history(dirs, id).into_iter().next(),
    }
}

/// Who runs SteamCMD's check: the launcher's [`crate::server::steamcmd::update`] (tests give their own).
pub type Validate<'a> = dyn FnMut(&Path, &mut dyn Progress) -> Result<Option<String>> + 'a;

/// SteamCMD's check of the server `id` in `dir`, the one the preview showed with `token`. Refused while `running()`
/// says the server runs. Records what ran in the launcher's data folder.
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
    if running() {
        return Err(Error::new(ErrorCode::Conflict, format!("{name} is running: stop the server first.")));
    }
    // the folder's Kiln lock when Kiln is in it (Kiln's installer and the start hold it too)
    let _lock = crate::state::lock_game(dir, std::time::Duration::from_secs(3), &|| false)?;
    let before = check(dirs, id, name, dir, false, roots);
    if before.token != token {
        return Err(Error::new(ErrorCode::Conflict, "The server's files changed since the check: check again, then look at the repair before you say yes."));
    }
    let kiln_before = kiln_files_missing(dir);
    let now = crate::util::now_unix();
    let mut rec = RepairRecord {
        id: format!("{}-steamcmd-validate", crate::util::ts_compact(now)),
        action: "steamcmd-validate".into(),
        finding: format!("server-files-{id}"),
        at: crate::util::rfc3339(now),
        by: if by == super::By::Mcp { "mcp" } else { "launcher" }.into(),
        state: RecordState::Done,
        summary: String::new(),
        changes: vec![Change { op: ChangeOp::SteamVerify, path: String::new(), to: Some(format!("app_update {APP} validate")), size: None, line: None }],
        files: Vec::new(),
        chain_before: None,
        chain_after: None,
        undone_at: None,
        error: None,
    };
    progress.report(Some(0.0), &format!("SteamCMD checks {name}'s files (app_update {APP} validate)"));
    let ran = validate(dir, progress);
    let after = check(dirs, id, name, dir, false, roots);
    // only what SteamCMD's run took away counts (a Kiln that was already incomplete is not this repair's doing)
    let kiln_gone = kiln_files_missing(dir) && !kiln_before;
    let build = match ran {
        Ok(b) => {
            rec.summary = match after.state {
                ServerFiles::Differs => format!(
                    "SteamCMD checked {name}'s files, but they still differ from Steam's record ({}).",
                    after.reason.as_deref().unwrap_or("check again")
                ),
                _ => format!("SteamCMD checked {name}'s files and put back the ones that differed."),
            };
            if after.state == ServerFiles::Differs {
                rec.state = RecordState::Failed;
                rec.error = after.reason.clone();
            }
            b
        }
        Err(e) => {
            rec.state = RecordState::Failed;
            rec.error = Some(e.message.clone());
            rec.summary = format!("SteamCMD's check of {name}'s files did not finish.");
            push(dirs, id, rec)?;
            return Err(e);
        }
    };
    if kiln_gone {
        rec.summary.push_str(" Kiln's files in the server are missing now: install Kiln again from the server's page.");
    }
    push(dirs, id, rec.clone())?;
    progress.report(Some(1.0), &rec.summary);
    Ok(ServerRepair { record: rec, after, build, kiln_files_missing: kiln_gone })
}

/// Kiln is installed in the server (its receipt) and files of that install are not there.
fn kiln_files_missing(dir: &Path) -> bool {
    let Ok(Some(receipt)) = crate::install::read_receipt(dir) else { return false };
    receipt.files.iter().filter(|f| !f.config).any(|f| !dir.join(&f.path).exists())
}

// ---------------------------------------------------------------- records

/// `<data>/doctor/servers/<id>.json`: the Doctor's repairs of one server (a game's [`super::HISTORY`] format).
pub fn history_path(dirs: &DataDirs, id: &str) -> PathBuf {
    let safe: String = id.chars().map(|c| if c.is_ascii_alphanumeric() || c == '-' || c == '_' { c } else { '_' }).collect();
    dirs.root.join("doctor").join("servers").join(format!("{safe}.json"))
}

/// The Doctor's repairs of server `id`, newest first.
pub fn history(dirs: &DataDirs, id: &str) -> Vec<RepairRecord> {
    crate::util::read_json::<History>(&history_path(dirs, id)).ok().flatten().map(|h| h.records).unwrap_or_default()
}

fn push(dirs: &DataDirs, id: &str, rec: RepairRecord) -> Result<()> {
    let p = history_path(dirs, id);
    let mut records = history(dirs, id);
    records.retain(|r| r.id != rec.id);
    records.insert(0, rec);
    records.truncate(HISTORY_MAX);
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    crate::util::write_json_atomic(&p, &History { format: 1, records })
}

#[cfg(test)]
#[path = "server_tests.rs"]
mod tests;
