//! (0.2.0-dev.32.14) Which running process is a local server's run, also after the launcher (or `kilnctl supervise`)
//! that started it was closed, restarted, crashed or updated itself; docs/kiln/launcher/servers.md "After a restart".
//!
//! - **The run record** `<state>/<name>.run.proc.json`, beside the console's capture file (console.rs): every local
//!   start writes it once the server's own process is there ([`record_start`]): the pid, the server's exe, the process's
//!   start ([`crate::proc::start_stamp`]: Linux boot id and start ticks, Windows creation time) and the supervised run's
//!   id. A process is this server's run only while all of it still holds ([`identify`]): a pid the system gave to
//!   another process since, another program, or the folder's server started again by something else never match.
//! - **Runs an earlier launcher started** (before 0.2.0-dev.32.14 nothing was recorded): the server's
//!   `supervisor-state.json` (supervise.rs) names its pid and run; the process the scan finds is that run when it has
//!   that pid, started before the heartbeat that named it, and carries the same KILN_RUN_ID / KILN_RESTART in its
//!   initial environment (Linux). A heartbeat alone is not provenance; Windows legacy runs show the notice instead.
//!   Its record is written then, so the next restart finds it exactly.
//! - **Not this launcher's run**: a server process runs from the folder that no record names (Steam's Play, a start by
//!   hand, kilnctl), or the recorded one ended and another runs in its place. The status says so plainly
//!   ([`StillRunning`]) and the page offers Stop (the server's normal stop) or Keep running ([`keep`]: recorded as kept,
//!   it is this server's run from then on, without supervision). A start is refused with the same words
//!   ([`refusal`]), never tried into a folder whose server runs.
//! - **Rights**: a run this user may not end (Windows: started elevated, by a launcher run as administrator, while this
//!   one is not: a self-update starts the new launcher as the plain user) is said too (`why: "rights"`), and its stop
//!   asks Kiln.Admin when the system refuses (run.rs `stop`).
//!
//! Nothing here starts, stops or signals a process; the decisions ([`identify_with`]) read the system through [`Facts`]
//! so the tests give them a process table of their own.

use super::instance::{ServerInstance, ServerRunner};
use super::supervise::SupervisorState;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

pub const FORMAT: u32 = 1;
/// Legacy heartbeats never accept a process that started later. Matching process run provenance is also required.
pub const LEGACY_SLACK_S: i64 = 0;

/// `<state>/<name>.run.proc.json`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunRecord {
    pub format: u32,
    /// The server (its id).
    pub server: String,
    /// The server folder the run started in.
    pub dir: PathBuf,
    /// The server's program (`<dir>/enshrouded_server.exe`).
    pub exe: PathBuf,
    /// Host pid of the server's process (Linux: the Wine process named after the exe; Windows: the process).
    pub pid: u32,
    /// [`crate::proc::start_stamp`] of that process.
    pub start: String,
    /// The process's start, RFC 3339 UTC (for people).
    #[serde(default)]
    pub started: Option<String>,
    /// The supervised run (KILN_RUN_ID) and its supervisor ("launcher", "supervise"); None: nobody supervises it.
    #[serde(default)]
    pub run_id: Option<String>,
    #[serde(default)]
    pub via: Option<String>,
    /// The player chose Keep running for this process: no notice about it any more.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub kept: bool,
    /// (0.2.0-dev.32.17) Whether this start expected Kiln: false for an intentional KILN_DISABLE=1. None for older
    /// records and starts outside the manager, whose environment is unknown. Bound to the same pid/start as the run.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln_expected: Option<bool>,
    /// What wrote the record: "start", "supervisor-state.json", "kept".
    pub by: String,
    /// When (RFC 3339 UTC).
    pub at: String,
}

/// What the Servers page says about a running local server that is not plainly this launcher's own run.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StillRunning {
    pub pid: u32,
    /// When the process started (RFC 3339 UTC), when it can be read.
    pub started: Option<String>,
    /// "noRecord": nothing says Kiln started it (Steam's Play, a start by hand, kilnctl, an older launcher whose
    /// supervisor file does not name it); "otherProcess": the run Kiln started ended and this process runs in its place;
    /// "rights": Kiln's run, but this user may not end it (Windows: it runs as administrator and this launcher does not);
    /// "hidden": the process Kiln started still runs, but this user may not look into it any more.
    pub why: String,
}

/// What runs of a local server.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Found {
    /// No server process runs from the folder.
    Stopped,
    /// The run a record names: same pid, same program, same start. `legacy`: found through an earlier launcher's
    /// `supervisor-state.json` (its record not written yet).
    Ours { pid: u32, record: RunRecord, legacy: bool },
    /// A server process runs from the folder that no record names. `ended`: a record named another run, which ended.
    Other { pid: u32, ended: bool },
    /// The recorded pid is a process named after the server's exe that this user may not look into: it may be the run.
    Hidden { pid: u32, record: RunRecord },
}

impl Found {
    /// The server's process, when one runs (or may: [`Found::Hidden`]).
    pub fn pid(&self) -> Option<u32> {
        match self {
            Found::Stopped => None,
            Found::Ours { pid, .. } | Found::Other { pid, .. } | Found::Hidden { pid, .. } => Some(*pid),
        }
    }
}

/// What the decisions read about processes ([`System`]: this machine).
pub trait Facts {
    /// [`crate::proc::start_stamp`].
    fn start_stamp(&self, pid: u32) -> Option<String>;
    /// [`crate::proc::start_time`].
    fn started(&self, pid: u32) -> Option<SystemTime>;
    /// [`crate::proc::runs_exe`] for the server's exe in `dir`.
    fn runs_server(&self, pid: u32, dir: &Path) -> Option<bool>;
    /// [`crate::proc::can_end`].
    fn can_end(&self, pid: u32) -> Option<bool>;
    /// The scan: a server process of this instance's folder by its runner's rules ([`super::run::scan`]).
    fn scan(&self, instance: &ServerInstance) -> Option<u32>;
    /// Positive provenance for a legacy run, not merely a pid in a heartbeat. Unreadable is not a match.
    fn run_matches(&self, _pid: u32, _run_id: &str, _via: &str) -> bool { false }
}

/// This machine's processes.
pub struct System;

impl Facts for System {
    fn start_stamp(&self, pid: u32) -> Option<String> {
        crate::proc::start_stamp(pid)
    }
    fn started(&self, pid: u32) -> Option<SystemTime> {
        crate::proc::start_time(pid)
    }
    fn runs_server(&self, pid: u32, dir: &Path) -> Option<bool> {
        crate::proc::runs_exe(pid, dir, super::game::EXE)
    }
    fn can_end(&self, pid: u32) -> Option<bool> {
        crate::proc::can_end(pid)
    }
    fn scan(&self, instance: &ServerInstance) -> Option<u32> {
        super::run::scan(instance)
    }
    fn run_matches(&self, pid: u32, run_id: &str, via: &str) -> bool {
        #[cfg(target_os = "linux")]
        {
            let Ok(env) = std::fs::read(format!("/proc/{pid}/environ")) else { return false };
            super::procs::parse_environ(&env, "KILN_RUN_ID") == Some(run_id.as_bytes())
                && super::procs::parse_environ(&env, "KILN_RESTART") == Some(via.as_bytes())
        }
        #[cfg(not(target_os = "linux"))]
        {
            // Windows has no supported limited-query API for another process's environment. A legacy heartbeat
            // alone cannot prove ownership: keep the explicit Stop / Keep running notice instead of guessing.
            let _ = (pid, run_id, via);
            false
        }
    }
}

/// The record's file: beside the capture file (None for a server without a local folder).
pub fn record_path(instance: &ServerInstance) -> Option<PathBuf> {
    super::console::capture_path(instance).map(|c| c.with_extension("proc.json"))
}

pub fn read_record(instance: &ServerInstance) -> Option<RunRecord> {
    crate::util::read_json::<RunRecord>(&record_path(instance)?).ok().flatten().filter(|r| r.format == FORMAT)
}

fn write_record(instance: &ServerInstance, r: &RunRecord) -> Result<()> {
    let p = record_path(instance).ok_or_else(|| Error::invalid(format!("{} has no local folder", instance.id)))?;
    if let Some(d) = p.parent() {
        std::fs::create_dir_all(d).map_err(crate::util::io_at(d, "creating"))?;
    }
    // Status polling, start completion and leaving can write concurrently in the same process. A pid-named temp
    // file (write_json_atomic) is shared by those writers; use an exclusively created temp for this record.
    let text = serde_json::to_vec_pretty(r)?;
    crate::util::write_atomic_durable_exclusive(&p, &text)
}

/// The record goes (a stop that ended the run, a removed server).
pub fn forget(instance: &ServerInstance) {
    if let Some(p) = record_path(instance) {
        let _ = std::fs::remove_file(p);
    }
}

fn same_dir(a: &Path, b: &Path) -> bool {
    crate::steam::same_path(a, b)
        || std::fs::canonicalize(a).ok().zip(std::fs::canonicalize(b).ok()).is_some_and(|(a, b)| crate::steam::same_path(&a, &b))
}

/// A run record of `pid` as `facts` read it now. None: the process is gone (no start to record).
pub fn record_of(instance: &ServerInstance, pid: u32, run: Option<(String, String)>, by: &str, facts: &dyn Facts) -> Option<RunRecord> {
    let dir = instance.dir.clone()?;
    let start = facts.start_stamp(pid)?;
    if !matches_process(pid, &dir, &start, facts) { return None; }
    Some(RunRecord {
        format: FORMAT,
        server: instance.id.clone(),
        exe: dir.join(super::game::EXE),
        dir,
        pid,
        start,
        started: facts.started(pid).map(|t| crate::util::rfc3339(crate::util::unix(t))),
        run_id: run.as_ref().map(|(id, _)| id.clone()),
        via: run.map(|(_, via)| via),
        kept: false,
        kiln_expected: None,
        by: by.into(),
        at: crate::util::now_rfc3339(),
    })
}

/// A stable identity read: do not combine the program of a process that just ended with its replacement's stamp.
pub(crate) fn matches_process(pid: u32, dir: &Path, start: &str, facts: &dyn Facts) -> bool {
    facts.start_stamp(pid).as_deref() == Some(start)
        && facts.runs_server(pid, dir) == Some(true)
        && facts.start_stamp(pid).as_deref() == Some(start)
}

/// The decisions, from what is on disk (`record`, the folder's supervisor state, read only when it is needed) and
/// `facts`. No I/O of its own.
pub fn identify_with(instance: &ServerInstance, record: Option<RunRecord>, state: &dyn Fn() -> Option<SupervisorState>,
                     facts: &dyn Facts) -> Found {
    let Some(dir) = instance.dir.as_deref() else { return Found::Stopped };
    let had_record = record.is_some();
    let record = record.filter(|r| r.format == FORMAT && r.server == instance.id
        && same_dir(&r.dir, dir) && same_dir(&r.exe, &dir.join(super::game::EXE)));
    if let Some(r) = &record {
        match facts.runs_server(r.pid, dir) {
            Some(true) if matches_process(r.pid, dir, &r.start, facts) => {
                return Found::Ours { pid: r.pid, record: r.clone(), legacy: false };
            }
            // a process named after the exe that this user may not look into, under the recorded pid: unless the
            // scan finds the folder's server elsewhere, it may be the run
            None if facts.scan(instance).is_none_or(|p| p == r.pid) => return Found::Hidden { pid: r.pid, record: r.clone() },
            _ => {}
        }
    }
    let Some(pid) = facts.scan(instance) else { return Found::Stopped };
    // A mismatching record is evidence that this is not the recorded run, not a reason to retry the weaker legacy
    // heuristic. Legacy is only for installations that have never written a record.
    if !had_record && let Some(r) = legacy(instance, pid, &state(), facts) {
        return Found::Ours { pid, record: r, legacy: true };
    }
    Found::Other { pid, ended: record.is_some() }
}

/// An earlier launcher's (or `kilnctl supervise`'s) run, by its `supervisor-state.json`: `pid` is the pid it names, of
/// a run it names, the process started before that heartbeat, and its initial environment proves that run's origin.
fn legacy(instance: &ServerInstance, pid: u32, state: &Option<SupervisorState>, facts: &dyn Facts) -> Option<RunRecord> {
    let st = state.as_ref()?;
    if !matches!(st.via.as_str(), "launcher" | "supervise") || st.pid != Some(pid) || st.run_id.is_none() {
        return None;
    }
    let beat = crate::util::parse_rfc3339(&st.heartbeat)?;
    let started = crate::util::unix(facts.started(pid)?);
    if started > beat + LEGACY_SLACK_S || !facts.run_matches(pid, st.run_id.as_deref()?, &st.via) {
        return None;
    }
    record_of(instance, pid, st.run_id.clone().map(|id| (id, st.via.clone())), "supervisor-state.json", facts)
}

/// What runs of `instance` on this machine. A run found through an earlier launcher's state file gets its record now.
pub fn identify(instance: &ServerInstance) -> Found {
    let dir = instance.dir.clone();
    // A corrupt/unreadable record also fails closed; read_record intentionally returns None for those.
    let absent = record_path(instance).is_some_and(|p| !p.try_exists().unwrap_or(true));
    let found = identify_with(instance, read_record(instance), &|| {
        absent.then(|| dir.as_deref().and_then(super::supervise::read_state)).flatten()
    }, &System);
    if let Found::Ours { record, legacy: true, .. } = &found {
        let _ = write_record(instance, record);
    }
    found
}

/// The notice for the status (None: nothing to say). `elsewhere`: another supervisor runs the server (kilnctl's
/// systemd unit), asked only when it matters.
pub fn still_running_with(found: &Found, facts: &dyn Facts, elsewhere: &dyn Fn() -> bool) -> Option<StillRunning> {
    let say = |pid: u32, why: &str| StillRunning {
        pid,
        started: facts.started(pid).map(|t| crate::util::rfc3339(crate::util::unix(t))),
        why: why.into(),
    };
    match found {
        Found::Stopped => None,
        Found::Ours { pid, record, .. } => (!record.kept && facts.can_end(*pid) == Some(false)).then(|| say(*pid, "rights")),
        Found::Hidden { pid, record } => (!record.kept).then(|| say(*pid, "hidden")),
        Found::Other { .. } if elsewhere() => None,
        Found::Other { pid, ended } => Some(say(*pid, if *ended { "otherProcess" } else { "noRecord" })),
    }
}

/// [`still_running_with`] on this machine.
pub fn still_running(instance: &ServerInstance, found: &Found) -> Option<StillRunning> {
    still_running_with(found, &System, &|| instance.runner == ServerRunner::Kilnctl && super::supervise::systemd_owner(instance).is_some())
}

/// Why a start is refused while something of the server runs (None: nothing runs).
pub fn refusal(instance: &ServerInstance, found: &Found) -> Option<Error> {
    let id = &instance.id;
    let (message, why) = match found {
        Found::Stopped => return None,
        Found::Ours { pid, .. } => (format!("{id} is running already (pid {pid})"), "running"),
        Found::Other { pid, ended } => (format!(
            "A server is still running from this folder (pid {pid}){}: stop it first, or keep it running",
            if *ended { ", not the one this launcher started" } else { ", started outside this launcher" }), if *ended { "otherProcess" } else { "noRecord" }),
        Found::Hidden { pid, .. } => (format!(
            "The server this launcher started (pid {pid}) may still run, but this user may not look into it (it runs with \
             other rights): stop it first, or end enshrouded_server.exe yourself"), "hidden"),
    };
    Some(Error::new(ErrorCode::Conflict, message).with_detail(serde_json::json!({ "pid": found.pid(), "why": why })))
}

/// Once a start's server process is there (`pid`, found by the scan): its record, with the run the supervisor
/// registered for the folder ([`super::supervise::current_run`]). Kept as it is when it names this process already.
pub fn record_start(instance: &ServerInstance, pid: u32) -> Result<()> {
    ensure_record(instance, pid, instance.dir.as_deref().and_then(super::supervise::current_run), "start")?;
    let Some(mut record) = read_record(instance) else { return Ok(()) };
    if record.kiln_expected.is_none() {
        record.kiln_expected = expected_at_start(instance);
        write_record(instance, &record)?;
    }
    Ok(())
}

// The same environment choices as run.rs and wine::apply_env; never infer a live server's environment from a
// later launcher's. Windows inherits it, Steam-on-Unix scrubs it, kilnctl uses only its explicit instance setting.
pub(super) fn expected_at_start(instance: &ServerInstance) -> Option<bool> {
    if instance.runner == ServerRunner::Windows || (cfg!(windows) && instance.runner == ServerRunner::Steam) {
        return Some(std::env::var_os("KILN_DISABLE").as_deref() != Some(std::ffi::OsStr::new("1")));
    }
    #[cfg(unix)]
    if instance.runner == ServerRunner::Steam {
        // Inherited KILN_DISABLE is scrubbed, but an explicit Steam launch-option assignment is applied afterwards.
        return super::proton::plan(instance).ok().map(|p| !p.env.iter().any(|(k, v)| k == "KILN_DISABLE" && v == "1"));
    }
    #[cfg(all(unix, feature = "server"))]
    if instance.runner == ServerRunner::Kilnctl {
        return instance.kilnctl_instance().ok().map(|i| i.env.get("KILN_DISABLE").map(String::as_str) != Some("1"));
    }
    None
}

/// The record names `pid` as it runs now, else it is written (`run`: the supervised run; `by`: what writes it). For a
/// launcher about to restart: what the next one needs to know its runs.
pub fn ensure_record(instance: &ServerInstance, pid: u32, run: Option<(String, String)>, by: &str) -> Result<()> {
    let start = crate::proc::start_stamp(pid);
    if read_record(instance).is_some_and(|r| r.server == instance.id && instance.dir.as_deref().is_some_and(|d|
        same_dir(&r.dir, d) && same_dir(&r.exe, &d.join(super::game::EXE)) && matches_process(pid, d, &r.start, &System))
        && r.pid == pid && Some(&r.start) == start.as_ref() && r.run_id == run.as_ref().map(|(id, _)| id.clone())) {
        return Ok(());
    }
    let r = record_of(instance, pid, run, by, &System)
        .ok_or_else(|| Error::new(ErrorCode::NotFound, format!("pid {pid} is gone")))?;
    write_record(instance, &r)
}

/// Keep running: the player keeps the process `pid` that runs from the server's folder (a run Kiln did not start, or
/// one this launcher may not end). It is this server's run from then on, without supervision, and the notice goes.
/// Refused when `pid` is not what runs from the folder now (it ended, or another took its place: look again).
pub fn keep(instance: &ServerInstance, pid: u32) -> Result<()> {
    keep_with(instance, pid, identify(instance), &System)
}

pub fn keep_with(instance: &ServerInstance, pid: u32, found: Found, facts: &dyn Facts) -> Result<()> {
    let mut r = match found {
        Found::Other { pid: p, .. } if p == pid => {
            record_of(instance, pid, None, "kept", facts).ok_or_else(|| Error::new(ErrorCode::NotFound, format!("pid {pid} is gone")))?
        }
        Found::Ours { pid: p, record, .. } | Found::Hidden { pid: p, record } if p == pid => record,
        Found::Stopped => return Err(Error::new(ErrorCode::NotFound, format!("{} is not running any more", instance.id))),
        other => {
            return Err(Error::new(ErrorCode::Conflict, format!(
                "the server process of {} is pid {} now, not {pid}: look again", instance.id, other.pid().unwrap_or_default())));
        }
    };
    r.kept = true;
    r.at = crate::util::now_rfc3339();
    write_record(instance, &r)
}

#[cfg(test)]
#[path = "adopt_tests.rs"]
mod tests;
