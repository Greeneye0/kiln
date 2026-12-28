//! (0.2.0-dev.31.31) The supervisor of a dedicated server: what brings a server back after it stops, shared by the
//! Kiln Launcher (while it is open) and `kilnctl supervise <server folder>` (a plain Windows server). kilnctl's systemd
//! unit (`kiln@.service`) is its own supervisor and only reads the request below.
//!
//! - **A requested restart** (Kiln.Admin's `server_restart`, a Web Admin schedule): the server saves, writes
//!   `kiln/data/kiln-admin/restart.json` with this run's id ([`super::run::take_restart_request`]) and exits 0; the
//!   supervisor starts it again.
//! - **A crash**: the process is gone without any of the signs of a stop (no stop asked for here, no marker, no
//!   `Trigger gameflow shutdown` in the game log since the run started): the supervisor starts it again, with a backoff
//!   and a limit (default 3 restarts in 10 minutes, waiting 10, 30, then 60 s), then gives up and says why.
//! - **Never after a deliberate stop**: a Stop, Restart, game update or Kiln install of the launcher (or a stop of the
//!   supervise console) calls [`Watch::deliberate`] first; a stop from anywhere else that lets the game save (kilnctl,
//!   a web panel's stop, Ctrl-C) logs the game's shutdown line. Either wins over a marker and over a crash.
//! - The limit and the backoff count every restart the supervisor makes, requested or after a crash, so nothing loops.
//! - **Update before a restart**: when `supervisor.json` says `updateOnRestart`, or the marker says `update`, SteamCMD
//!   updates the game (`app_update`, no validate) before the start; a failed update is logged and the old build starts.
//!
//! Files in the server folder (Kiln.Admin's data folder; docs/kiln/launcher/servers.md "Supervision"):
//! - `kiln/data/kiln-admin/supervisor.json` ([`SupervisorConfig`]): the settings. Kiln.Admin's KAP op `supervisor_set`
//!   writes it (Web Admin's page); a hand edit works too. It never names a program or a path: the SteamCMD location is
//!   the supervisor's own setting (the launcher's Settings, kilnctl's instance file), so a web user can never make the
//!   host run another program.
//! - `kiln/data/kiln-admin/supervisor-state.json` ([`SupervisorState`]): what the supervisor sees and did, with a
//!   heartbeat every [`HEARTBEAT_EVERY_S`] s while it runs. Kiln.Admin returns it with `supervisor_get`, and counts a
//!   restart as supported for a launcher or supervise run only while the heartbeat is younger than
//!   [`HEARTBEAT_FRESH_S`] s and names this run (the launcher may be closed).

use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex};

pub const CONFIG_FILE: &str = "supervisor.json";
pub const STATE_FILE: &str = "supervisor-state.json";
/// How often a supervisor writes its heartbeat while it watches a server.
pub const HEARTBEAT_EVERY_S: i64 = 20;
/// How old a heartbeat may be for Kiln.Admin to count on the supervisor (Kiln.Admin's RestartSupport reads the same).
pub const HEARTBEAT_FRESH_S: i64 = 60;
/// Lines kept in the state file's log.
pub const LOG_MAX: usize = 30;

/// Kiln.Admin's data folder in a server folder.
pub fn admin_dir(server: &Path) -> PathBuf {
    server.join("kiln").join("data").join("kiln-admin")
}
pub fn config_path(server: &Path) -> PathBuf {
    admin_dir(server).join(CONFIG_FILE)
}
pub fn state_path(server: &Path) -> PathBuf {
    admin_dir(server).join(STATE_FILE)
}

// ---------------------------------------------------------------- settings

/// Crash restarts: on by default for a server a supervisor started, at most `limit` restarts in `windowMinutes`,
/// waiting `backoffSeconds[n]` before the n-th of them (the last entry repeats).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CrashRestart {
    pub enabled: bool,
    pub limit: u32,
    pub window_minutes: u32,
    pub backoff_seconds: Vec<u32>,
}

impl Default for CrashRestart {
    fn default() -> Self {
        CrashRestart { enabled: true, limit: 3, window_minutes: 10, backoff_seconds: vec![10, 30, 60] }
    }
}

/// `supervisor.json` (format 1). Unknown keys are dropped by a write through Kiln.Admin; a missing file is the defaults.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SupervisorConfig {
    pub format: u32,
    pub crash_restart: CrashRestart,
    /// SteamCMD updates the game before every restart the supervisor makes (requested or after a crash).
    pub update_on_restart: bool,
}

impl Default for SupervisorConfig {
    fn default() -> Self {
        SupervisorConfig { format: 1, crash_restart: CrashRestart::default(), update_on_restart: false }
    }
}

impl SupervisorConfig {
    pub const LIMIT_MAX: u32 = 10;
    pub const WINDOW_MAX: u32 = 1440;
    pub const BACKOFF_MAX: u32 = 3600;
    pub const BACKOFF_STEPS: usize = 8;

    /// The ranges Kiln.Admin's `supervisor_set` checks too.
    pub fn check(&self) -> Result<()> {
        let c = &self.crash_restart;
        let mut bad = Vec::new();
        if self.format != 1 {
            bad.push(format!("format {} (this Kiln knows 1)", self.format));
        }
        if !(1..=Self::LIMIT_MAX).contains(&c.limit) {
            bad.push(format!("crashRestart.limit: 1 to {}", Self::LIMIT_MAX));
        }
        if !(1..=Self::WINDOW_MAX).contains(&c.window_minutes) {
            bad.push(format!("crashRestart.windowMinutes: 1 to {}", Self::WINDOW_MAX));
        }
        if c.backoff_seconds.is_empty() || c.backoff_seconds.len() > Self::BACKOFF_STEPS || c.backoff_seconds.iter().any(|&s| s > Self::BACKOFF_MAX) {
            bad.push(format!("crashRestart.backoffSeconds: 1 to {} waits of 0 to {} s", Self::BACKOFF_STEPS, Self::BACKOFF_MAX));
        }
        if bad.is_empty() { Ok(()) } else { Err(Error::invalid(bad.join("; "))) }
    }

    /// The server's settings; the defaults, and why, when the file is there but can't be used (unreadable, not JSON,
    /// out of range: a supervisor never acts on half a file).
    pub fn read(server: &Path) -> (SupervisorConfig, Option<String>) {
        let p = config_path(server);
        match std::fs::read(&p) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => (SupervisorConfig::default(), None),
            Err(e) => (SupervisorConfig::default(), Some(format!("{}: {e}; using the defaults", p.display()))),
            Ok(b) => match serde_json::from_slice::<SupervisorConfig>(&b) {
                Ok(c) => match c.check() {
                    Ok(()) => (c, None),
                    Err(e) => (SupervisorConfig::default(), Some(format!("{}: {}; using the defaults", p.display(), e.message))),
                },
                Err(e) => (SupervisorConfig::default(), Some(format!("{}: {e}; using the defaults", p.display()))),
            },
        }
    }
}

// ---------------------------------------------------------------- what the state file says

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum ExitKind {
    /// A stop: asked for here, or from elsewhere with the game's save (its shutdown line).
    Stopped,
    /// Kiln.Admin's restart marker of this run.
    Restart,
    /// Gone without a sign of a stop.
    Crash,
    /// Gone before its world ran, on a start somebody else made (a failed start is that start's error, not a crash).
    FailedStart,
    /// Another supervisor runs it (kilnctl's systemd unit): nothing to do here.
    Elsewhere,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExitRecord {
    pub at: String,
    pub kind: ExitKind,
    pub why: String,
    /// The newest Kiln crash report written during the run (`kiln/crash-reports/<file>`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub report: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Outcome {
    pub at: String,
    pub ok: bool,
    pub message: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LogLine {
    pub at: String,
    pub text: String,
}

/// `supervisor-state.json` (format 1), written by the supervisor.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SupervisorState {
    pub format: u32,
    /// "launcher", "supervise" (kilnctl supervise) or "kilnctl" (kilnctl run under systemd).
    pub via: String,
    #[serde(default)]
    pub run_id: Option<String>,
    #[serde(default)]
    pub pid: Option<u32>,
    /// RFC 3339; the supervisor rewrites the file at least every HEARTBEAT_EVERY_S s while it watches.
    pub heartbeat: String,
    /// "running", "waiting" (a restart is due at nextRestart), "restarting", "stopped", "gaveUp", "elsewhere".
    pub phase: String,
    #[serde(default)]
    pub next_restart: Option<String>,
    #[serde(default)]
    pub gave_up: Option<String>,
    /// Restarts the supervisor made within the window (requested and after crashes).
    pub restarts_in_window: u32,
    pub crash_restart: CrashRestart,
    pub update_on_restart: bool,
    /// Why supervisor.json was not used (the defaults are then).
    #[serde(default)]
    pub config_error: Option<String>,
    /// The SteamCMD the supervisor runs (its own setting; read-only everywhere else).
    pub steamcmd: String,
    #[serde(default)]
    pub last_exit: Option<ExitRecord>,
    #[serde(default)]
    pub last_restart: Option<Outcome>,
    #[serde(default)]
    pub last_update: Option<Outcome>,
    #[serde(default)]
    pub log: Vec<LogLine>,
}

/// Writes the state file (atomically; the folder is made when missing).
pub fn write_state(server: &Path, s: &SupervisorState) -> Result<()> {
    let dir = admin_dir(server);
    std::fs::create_dir_all(&dir).map_err(crate::util::io_at(&dir, "creating"))?;
    crate::util::write_json_atomic(&state_path(server), s)
}

pub fn read_state(server: &Path) -> Option<SupervisorState> {
    crate::util::read_json(&state_path(server)).ok().flatten()
}

/// The heartbeat names `run_id` and is younger than HEARTBEAT_FRESH_S at `now` (Kiln.Admin's check, in C#).
pub fn heartbeat_fresh(s: &SupervisorState, run_id: &str, now: i64) -> bool {
    s.run_id.as_deref() == Some(run_id)
        && crate::util::parse_rfc3339(&s.heartbeat).is_some_and(|t| t <= now + 5 && now - t < HEARTBEAT_FRESH_S)
}

// ---------------------------------------------------------------- the runs a supervisor starts

/// The variables a supervised start puts into the server's environment, by server folder: `KILN_RUN_ID` (Kiln.Admin
/// copies it into restart.json) and `KILN_RESTART` (who brings a requested restart back). Every local start
/// (run.rs: kilnctl instance, Steam install, Windows) adds them; a folder nobody registered gets none.
static RUNS: LazyLock<Mutex<HashMap<PathBuf, (String, String)>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

fn key(dir: &Path) -> PathBuf {
    std::fs::canonicalize(dir).unwrap_or_else(|_| dir.to_path_buf())
}

/// A new run of the server in `dir`, supervised by `via` ("launcher", "supervise"): its id, from now on in the
/// environment of every start of that folder from this process.
pub fn begin_run(dir: &Path, server_name: &str, via: &str) -> String {
    let id = super::run::new_run_id(server_name);
    RUNS.lock().unwrap_or_else(|e| e.into_inner()).insert(key(dir), (id.clone(), via.to_string()));
    id
}

/// No more supervised starts of that folder from this process (a removed server).
pub fn end_runs(dir: &Path) {
    RUNS.lock().unwrap_or_else(|e| e.into_inner()).remove(&key(dir));
}

/// The variables for a start of `dir` (none when no supervisor registered it).
pub fn launch_env(dir: &Path) -> Vec<(String, String)> {
    match current_run(dir) {
        Some((id, via)) => vec![("KILN_RUN_ID".into(), id), ("KILN_RESTART".into(), via)],
        None => Vec::new(),
    }
}

/// (0.2.0-dev.32.14) The run a supervisor of this process registered for `dir`: (run id, via). What a start's run record
/// names (adopt.rs).
pub fn current_run(dir: &Path) -> Option<(String, String)> {
    RUNS.lock().unwrap_or_else(|e| e.into_inner()).get(&key(dir)).cloned()
}

// ---------------------------------------------------------------- the decisions (pure)

/// What the driver found once the process was gone (only looked at then).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ExitSeen {
    /// This run's fresh restart marker (run::take_restart_request).
    pub marker: Option<super::run::RestartRequest>,
    /// The game's shutdown line was logged during the run: it saved and stopped on a Ctrl-C from somewhere.
    pub shutdown_logged: bool,
    pub crash_report: Option<String>,
    /// Another supervisor owns the server (kilnctl's systemd unit is active).
    pub elsewhere: Option<String>,
}

/// What to do now.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    /// Start the server again (SteamCMD first when `update`).
    Restart { update: bool, reason: String },
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Phase {
    /// Not watching: never seen running, or stopped on purpose.
    Idle,
    Running,
    /// A restart is due at `due` (unix s).
    Waiting { due: i64, update: bool, reason: String },
    /// The supervisor's restart runs.
    Restarting,
    GaveUp { reason: String },
}

impl Phase {
    pub fn word(&self) -> &'static str {
        match self {
            Phase::Idle => "stopped",
            Phase::Running => "running",
            Phase::Waiting { .. } => "waiting",
            Phase::Restarting => "restarting",
            Phase::GaveUp { .. } => "gaveUp",
        }
    }
}

/// One server's supervision: fed what the driver sees, it says when to restart. No I/O, no clock of its own.
#[derive(Debug, Clone)]
pub struct Watch {
    pub phase: Phase,
    pub pid: Option<u32>,
    world_ran: bool,
    stop_requested: bool,
    /// The current run is the supervisor's own restart.
    own_run: bool,
    /// When the supervisor restarted the server (unix s), within the window.
    restarts: Vec<i64>,
    pub last_exit: Option<ExitRecord>,
    pub last_restart: Option<Outcome>,
    pub last_update: Option<Outcome>,
    pub log: Vec<LogLine>,
}

impl Default for Watch {
    fn default() -> Self {
        Watch::new()
    }
}

impl Watch {
    pub fn new() -> Watch {
        Watch { phase: Phase::Idle, pid: None, world_ran: false, stop_requested: false, own_run: false, restarts: Vec::new(),
            last_exit: None, last_restart: None, last_update: None, log: Vec::new() }
    }

    pub fn note(&mut self, now: i64, text: impl Into<String>) {
        self.log.push(LogLine { at: crate::util::rfc3339(now), text: text.into() });
        if self.log.len() > LOG_MAX {
            self.log.drain(..self.log.len() - LOG_MAX);
        }
    }

    /// Restarts within the window ending at `now`.
    pub fn restarts_in_window(&self, now: i64, cfg: &SupervisorConfig) -> u32 {
        let from = now - i64::from(cfg.crash_restart.window_minutes) * 60;
        self.restarts.iter().filter(|&&t| t > from).count() as u32
    }

    /// A stop asked for on purpose (the launcher's Stop, Restart, update, Kiln install, remove; the supervise
    /// console's stop): the next exit is no crash and a pending restart is called off. Always wins.
    pub fn deliberate(&mut self, now: i64) {
        self.stop_requested = true;
        match self.phase {
            Phase::Waiting { .. } | Phase::Restarting | Phase::GaveUp { .. } => {
                self.note(now, "stopped on purpose: no restart");
                self.phase = Phase::Idle;
            }
            Phase::Idle | Phase::Running => {}
        }
    }

    /// The stop asked for on purpose did not happen (refused: players online on a Steam install, a timeout) and the
    /// server still runs: its next exit is looked at again as usual.
    pub fn stop_failed(&mut self, now: i64) {
        if self.phase == Phase::Running && self.stop_requested {
            self.stop_requested = false;
            self.note(now, "the stop did not happen: the server runs and is watched as before");
        }
    }

    /// A start made by the user or another tool (not the supervisor): a give-up ends, and so does a pending restart
    /// (the server runs again); the window starts over. A new run: whatever ran before is not looked at any more (a
    /// Restart's stop and start can both end between two looks).
    pub fn user_started(&mut self, now: i64) {
        if matches!(self.phase, Phase::GaveUp { .. } | Phase::Waiting { .. }) {
            self.note(now, "started by hand: watching it again");
        }
        self.restarts.clear();
        self.stop_requested = false;
        self.own_run = false;
        self.world_ran = false;
        self.pid = None;
        self.phase = Phase::Idle;
    }

    /// The server runs as `pid`; `world_up`: its world runs.
    pub fn running(&mut self, now: i64, pid: u32, world_up: bool) {
        match self.phase {
            Phase::Running if self.pid == Some(pid) => {}
            Phase::Running => {
                // another process: a run nobody here started (a restart from elsewhere)
                self.pid = Some(pid);
                self.world_ran = false;
                self.own_run = false;
                self.stop_requested = false;
            }
            Phase::Restarting => {
                self.pid = Some(pid);
                self.own_run = true;
                self.world_ran = false;
                self.stop_requested = false;
                self.phase = Phase::Running;
            }
            Phase::Idle | Phase::Waiting { .. } | Phase::GaveUp { .. } => {
                self.user_started(now);
                self.pid = Some(pid);
                self.phase = Phase::Running;
            }
        }
        self.world_ran |= world_up;
    }

    /// The process is gone (the driver calls this once, when it sees no pid any more while Running).
    pub fn exited(&mut self, now: i64, seen: &ExitSeen, cfg: &SupervisorConfig) {
        if self.phase != Phase::Running {
            return;
        }
        self.pid = None;
        let at = crate::util::rfc3339(now);
        let (kind, why) = if self.stop_requested {
            (ExitKind::Stopped, "stopped on purpose".to_string())
        } else if let Some(e) = &seen.elsewhere {
            (ExitKind::Elsewhere, format!("{e} runs this server: it decides about a restart"))
        } else if let Some(m) = &seen.marker {
            (ExitKind::Restart, format!("restart asked for by {}", m.by))
        } else if seen.shutdown_logged {
            (ExitKind::Stopped, "stopped from elsewhere (the game saved and shut down)".to_string())
        } else if !self.world_ran && !self.own_run {
            (ExitKind::FailedStart, "exited before its world ran".to_string())
        } else {
            (ExitKind::Crash, if self.world_ran { "the server process ended without a stop".to_string() } else { "the restart ended before its world ran".to_string() })
        };
        let report = if kind == ExitKind::Crash { seen.crash_report.clone() } else { None };
        self.last_exit = Some(ExitRecord { at, kind: kind.clone(), why: why.clone(), report: report.clone() });
        self.note(now, match &report {
            Some(r) => format!("{why} (crash report {r})"),
            None => why.clone(),
        });
        self.stop_requested = false;
        self.world_ran = false;
        match kind {
            ExitKind::Restart => {
                let update = seen.marker.as_ref().is_some_and(|m| m.update) || cfg.update_on_restart;
                self.schedule(now, cfg, update, why);
            }
            ExitKind::Crash if cfg.crash_restart.enabled => self.schedule(now, cfg, cfg.update_on_restart, why),
            ExitKind::Crash => {
                self.note(now, "crash restart is off for this server (supervisor.json)");
                self.phase = Phase::Idle;
            }
            ExitKind::Stopped | ExitKind::FailedStart | ExitKind::Elsewhere => self.phase = Phase::Idle,
        }
        self.own_run = false;
    }

    fn schedule(&mut self, now: i64, cfg: &SupervisorConfig, update: bool, reason: String) {
        let c = &cfg.crash_restart;
        let from = now - i64::from(c.window_minutes) * 60;
        self.restarts.retain(|&t| t > from);
        let n = self.restarts.len();
        if n >= c.limit as usize {
            let reason = format!("restarted {n} times in {} minutes: not again until it is started by hand", c.window_minutes);
            self.note(now, format!("gave up: {reason}"));
            self.phase = Phase::GaveUp { reason };
            return;
        }
        let wait = c.backoff_seconds.get(n).or(c.backoff_seconds.last()).copied().unwrap_or(0);
        self.note(now, format!("restarting in {wait} s{}", if update { " (SteamCMD update first)" } else { "" }));
        self.phase = Phase::Waiting { due: now + i64::from(wait), update, reason };
    }

    /// A restart that is due now; the phase becomes Restarting and the restart counts toward the limit.
    pub fn due(&mut self, now: i64) -> Option<Action> {
        let Phase::Waiting { due, update, reason } = &self.phase else { return None };
        if now < *due {
            return None;
        }
        let a = Action::Restart { update: *update, reason: reason.clone() };
        self.restarts.push(now);
        self.phase = Phase::Restarting;
        Some(a)
    }

    /// The supervisor's restart ended: Ok once the world runs, else why not (it counts; another may follow).
    pub fn restarted(&mut self, now: i64, result: std::result::Result<(), String>, cfg: &SupervisorConfig) {
        let at = crate::util::rfc3339(now);
        match result {
            Ok(()) => {
                self.last_restart = Some(Outcome { at, ok: true, message: "the server runs again".into() });
                self.note(now, "restarted: the world runs");
                if self.phase == Phase::Restarting {
                    self.phase = Phase::Running;
                    self.own_run = true;
                    self.world_ran = true;
                    self.stop_requested = false;
                }
            }
            Err(why) => {
                self.last_restart = Some(Outcome { at, ok: false, message: why.clone() });
                self.note(now, format!("the restart failed: {why}"));
                if self.stop_requested || self.phase != Phase::Restarting {
                    // a stop on purpose meanwhile, or the server runs (started by hand): nothing more
                    self.stop_requested = false;
                    if self.phase == Phase::Restarting {
                        self.phase = Phase::Idle;
                    }
                    return;
                }
                self.schedule(now, cfg, cfg.update_on_restart, format!("the last restart failed: {why}"));
            }
        }
    }

    /// The state file's view of this watch.
    pub fn state(&self, now: i64, via: &str, run_id: Option<&str>, cfg: &SupervisorConfig, config_error: Option<&str>, steamcmd: &str) -> SupervisorState {
        SupervisorState {
            format: 1,
            via: via.to_string(),
            run_id: run_id.map(str::to_string),
            pid: self.pid,
            heartbeat: crate::util::rfc3339(now),
            phase: self.phase.word().to_string(),
            next_restart: match &self.phase {
                Phase::Waiting { due, .. } => Some(crate::util::rfc3339(*due)),
                _ => None,
            },
            gave_up: match &self.phase {
                Phase::GaveUp { reason } => Some(reason.clone()),
                _ => None,
            },
            restarts_in_window: self.restarts_in_window(now, cfg),
            crash_restart: cfg.crash_restart.clone(),
            update_on_restart: cfg.update_on_restart,
            config_error: config_error.map(str::to_string),
            steamcmd: steamcmd.to_string(),
            last_exit: self.last_exit.clone(),
            last_restart: self.last_restart.clone(),
            last_update: self.last_update.clone(),
            log: self.log.clone(),
        }
    }
}

// ---------------------------------------------------------------- what the driver reads from disk

/// The game's line when its shutdown begins (Ctrl-C, SIGINT, Kiln.Admin's restart): it saves and exits.
pub const SHUTDOWN_LINE: &str = "Trigger gameflow shutdown";
/// Kiln's own line for the same moment (kiln/logs/kiln.log, docs/kiln/modding/lifecycle.md).
const KILN_SHUTDOWN_LINE: &str = "lifecycle: the game began its shutdown";

fn tail_contains(path: &Path, since: std::time::SystemTime, needle: &str) -> bool {
    use std::io::{Read, Seek, SeekFrom};
    let Ok(md) = std::fs::metadata(path) else { return false };
    if md.modified().map_or(true, |m| m + std::time::Duration::from_secs(1) < since) {
        return false;
    }
    let Ok(mut f) = std::fs::File::open(path) else { return false };
    let len = md.len();
    let from = len.saturating_sub(256 * 1024);
    if f.seek(SeekFrom::Start(from)).is_err() {
        return false;
    }
    let mut buf = Vec::new();
    f.read_to_end(&mut buf).is_ok() && String::from_utf8_lossy(&buf).contains(needle)
}

/// The game (or Kiln) logged the start of a shutdown since `since` (the run's start): a stop that saved.
pub fn shutdown_logged(game_log: &Path, kiln_log: &Path, since: std::time::SystemTime) -> bool {
    tail_contains(game_log, since, SHUTDOWN_LINE) || tail_contains(kiln_log, since, KILN_SHUTDOWN_LINE)
}

/// The newest Kiln crash report written since `since` (`kiln/crash-reports/<file>`).
pub fn crash_report_since(server: &Path, since: std::time::SystemTime) -> Option<String> {
    let dir = server.join("kiln").join("crash-reports");
    std::fs::read_dir(&dir)
        .ok()?
        .flatten()
        .filter_map(|e| {
            let md = e.metadata().ok()?;
            let t = md.modified().ok()?;
            (md.is_file() && t + std::time::Duration::from_secs(1) >= since).then(|| (t, e.file_name().to_string_lossy().to_string()))
        })
        .max()
        .map(|(_, n)| format!("kiln/crash-reports/{n}"))
}

/// A short word for the state file's log when an update ran.
pub fn update_outcome(now: i64, r: &Result<Option<String>>) -> Outcome {
    let at = crate::util::rfc3339(now);
    match r {
        Ok(Some(b)) => Outcome { at, ok: true, message: format!("updated to build {b}") },
        Ok(None) => Outcome { at, ok: true, message: "already up to date".into() },
        Err(e) => Outcome { at, ok: false, message: format!("{}; starting the build it has", e.message) },
    }
}

// ---------------------------------------------------------------- kilnctl run under systemd

fn kilnctl_state(run_id: &str, phase: &str, cfg: &SupervisorConfig, cfg_err: Option<&str>) -> SupervisorState {
    let now = crate::util::now_unix();
    let mut st = Watch::new().state(now, "kilnctl", Some(run_id), cfg, cfg_err, &super::steamcmd::program_label());
    st.phase = phase.into();
    st
}

/// `kilnctl run` as kiln@.service's main process, at the start: systemd restarts this server (crash restarts are
/// systemd's: Restart=on-failure, RestartSec=15, 5 starts in 10 minutes; a requested restart exits 75).
pub fn write_kilnctl_started(server: &Path, run_id: &str, cfg: &SupervisorConfig, cfg_err: Option<&str>) {
    let mut st = kilnctl_state(run_id, "running", cfg, cfg_err);
    if let Some(old) = read_state(server).filter(|o| o.via == "kilnctl") {
        st.last_exit = old.last_exit;
        st.last_update = old.last_update;
        st.log = old.log;
    }
    let _ = write_state(server, &st);
}

/// `kilnctl run` under systemd, after the server exited: why, and the update before a requested restart.
pub fn write_kilnctl_state(server: &Path, run_id: &str, restarting: bool, code: i32, cfg: &SupervisorConfig, cfg_err: Option<&str>,
                           last_update: Option<Outcome>) {
    let now = crate::util::now_unix();
    let mut st = kilnctl_state(run_id, if restarting { "restarting" } else { "stopped" }, cfg, cfg_err);
    let old = read_state(server).filter(|o| o.via == "kilnctl");
    let (kind, why) = if restarting {
        (ExitKind::Restart, "a restart asked for through Kiln.Admin: systemd starts it again".to_string())
    } else if code == 0 {
        (ExitKind::Stopped, "stopped (exit 0)".to_string())
    } else {
        (ExitKind::Crash, format!("exited {code}: systemd restarts it unless the exit code says not to (kiln@.service)"))
    };
    st.last_exit = Some(ExitRecord { at: crate::util::rfc3339(now), kind, why: why.clone(), report: None });
    st.last_update = last_update.or(old.as_ref().and_then(|o| o.last_update.clone()));
    st.log = old.map(|o| o.log).unwrap_or_default();
    st.log.push(LogLine { at: crate::util::rfc3339(now), text: why });
    if st.log.len() > LOG_MAX {
        st.log.drain(..st.log.len() - LOG_MAX);
    }
    let _ = write_state(server, &st);
}

// ---------------------------------------------------------------- the driver (launcher, kilnctl supervise)

/// One server a supervisor watches: its instance, the decisions, this run. The launcher keeps one per server it
/// started (or found running with its own state file); `kilnctl supervise` has one.
#[derive(Debug, Clone)]
pub struct Supervised {
    pub instance: super::instance::ServerInstance,
    pub watch: Watch,
    /// "launcher" or "supervise".
    pub via: String,
    pub run_id: Option<String>,
    /// When this run started (markers, shutdown lines and crash reports count from here).
    pub run_started: Option<std::time::SystemTime>,
    last_beat: i64,
    last_written: Option<(String, usize, Option<u32>)>,
}

impl Supervised {
    pub fn new(instance: super::instance::ServerInstance, via: &str) -> Supervised {
        Supervised { instance, watch: Watch::new(), via: via.into(), run_id: None, run_started: None, last_beat: i64::MIN, last_written: None }
    }

    fn dir(&self) -> Option<&Path> {
        self.instance.dir.as_deref()
    }

    /// Before any start of this server through the supervisor (the launcher's Start, the supervisor's restart): a new
    /// run id in the start's environment (KILN_RUN_ID, KILN_RESTART=<via>).
    pub fn begin_run(&mut self) -> Option<String> {
        let dir = self.dir()?.to_path_buf();
        let id = begin_run(&dir, &self.instance.id, &self.via);
        self.run_id = Some(id.clone());
        self.run_started = Some(std::time::SystemTime::now() - std::time::Duration::from_secs(1));
        Some(id)
    }

    /// Takes over a run this supervisor started that still runs (a launcher started again, after a self-update, a crash
    /// or a quit, while its servers kept running): the run its record names (adopt.rs: pid, program and process start
    /// all still the same, so a pid the system reused is never taken), or one an earlier launcher's state file names.
    /// False when what runs is not this supervisor's run (another supervisor's, a start from elsewhere, nothing).
    pub fn adopt(&mut self, now: i64) -> bool {
        let Some(dir) = self.dir().map(Path::to_path_buf) else { return false };
        let super::adopt::Found::Ours { pid, record, .. } = super::adopt::identify(&self.instance) else { return false };
        if record.via.as_deref() != Some(self.via.as_str()) || record.run_id.is_none() {
            return false;
        }
        self.run_id = record.run_id.clone();
        self.run_started = crate::proc::start_time(pid);
        self.watch.running(now, pid, super::run::world_up(&self.instance));
        // what the state file kept of this run (its last exit, restart, update and log lines)
        if let Some(st) = read_state(&dir).filter(|s| s.via == self.via && s.run_id == record.run_id) {
            self.watch.last_exit = st.last_exit;
            self.watch.last_restart = st.last_restart;
            self.watch.last_update = st.last_update;
            self.watch.log = st.log;
        }
        self.watch.note(now, format!("{} watches it again (pid {pid})", self.via));
        true
    }

    /// (0.2.0-dev.32.14) Before this supervisor goes (the launcher's self-update or quit): the run record names the
    /// server process of this supervisor's run, so the next one takes it back ([`Supervised::adopt`]). The start wrote
    /// it once the process was there; this writes it when that could not happen then (the process came up after the
    /// start's wait, or the state folder refused the write). A process that started before this run began is never
    /// taken for it. Some(pid) when a run of this supervisor runs.
    pub fn leaving(&self) -> Result<Option<u32>> {
        let (Some(run_id), Some(began)) = (self.run_id.clone(), self.run_started) else { return Ok(None) };
        let pid = match super::adopt::identify(&self.instance) {
            super::adopt::Found::Ours { pid, record, .. } if record.run_id.as_deref() == Some(run_id.as_str()) => return Ok(Some(pid)),
            super::adopt::Found::Other { pid, .. } if crate::proc::start_time(pid).is_some_and(|t| t >= began)
                && super::adopt::Facts::run_matches(&super::adopt::System, pid, &run_id, &self.via) => pid,
            _ => return Ok(None),
        };
        super::adopt::ensure_record(&self.instance, pid, Some((run_id, self.via.clone())), "leaving")?;
        Ok(Some(pid))
    }

    /// What there is to see once the process is gone.
    pub fn seen(&self) -> ExitSeen {
        let Some(dir) = self.dir() else { return ExitSeen::default() };
        let since = self.run_started.unwrap_or(std::time::UNIX_EPOCH);
        ExitSeen {
            marker: self.run_id.as_deref().and_then(|id| super::run::take_restart_request(dir, id, since)),
            shutdown_logged: super::run::log_path(&self.instance).is_ok_and(|g| shutdown_logged(&g, &dir.join("kiln/logs/kiln.log"), since)),
            crash_report: crash_report_since(dir, since),
            elsewhere: systemd_owner(&self.instance),
        }
    }

    /// One look (every few seconds): the process, then what is due. Writes the state file when something changed and
    /// at least every HEARTBEAT_EVERY_S s while there is something to watch.
    pub fn poll(&mut self, now: i64) -> Option<Action> {
        let dir = self.dir()?.to_path_buf();
        let (cfg, cfg_err) = SupervisorConfig::read(&dir);
        match super::run::pid(&self.instance) {
            Some(p) => {
                let up = self.watch.world_ran() && self.watch.pid == Some(p) || super::run::world_up(&self.instance);
                self.watch.running(now, p, up);
            }
            None if self.watch.phase == Phase::Running => {
                let seen = self.seen();
                self.watch.exited(now, &seen, &cfg);
            }
            None => {}
        }
        let due = self.watch.due(now);
        self.beat(now, &cfg, cfg_err.as_deref());
        due
    }

    /// Writes the state file when it changed or the heartbeat is due (not for a server nobody watches any more).
    pub fn beat(&mut self, now: i64, cfg: &SupervisorConfig, cfg_err: Option<&str>) {
        let Some(dir) = self.dir().map(Path::to_path_buf) else { return };
        let key = (self.watch.phase.word().to_string(), self.watch.log.len(), self.watch.pid);
        let changed = self.last_written.as_ref() != Some(&key);
        let watching = !matches!(self.watch.phase, Phase::Idle | Phase::GaveUp { .. });
        if !changed && !(watching && now - self.last_beat >= HEARTBEAT_EVERY_S) {
            return;
        }
        let st = self.watch.state(now, &self.via, self.run_id.as_deref(), cfg, cfg_err, &super::steamcmd::program_label());
        if write_state(&dir, &st).is_ok() {
            self.last_beat = now;
            self.last_written = Some(key);
        }
    }

    /// The settings the supervisor uses now.
    pub fn config(&self) -> SupervisorConfig {
        self.dir().map(|d| SupervisorConfig::read(d).0).unwrap_or_default()
    }
}

impl Watch {
    /// The world of the current run was seen running.
    pub fn world_ran(&self) -> bool {
        self.world_ran
    }
}

/// kilnctl's systemd unit runs this server (`kiln@<name>` active or restarting): systemd decides about restarts.
pub fn systemd_owner(instance: &super::instance::ServerInstance) -> Option<String> {
    if !cfg!(unix) || instance.runner != super::instance::ServerRunner::Kilnctl {
        return None;
    }
    let name = instance.kilnctl.as_deref()?;
    let unit = format!("kiln@{name}.service");
    let out = crate::hostenv::command("systemctl").args(["--user", "is-active", &unit]).stderr(std::process::Stdio::null()).output().ok()?;
    let state = String::from_utf8_lossy(&out.stdout).trim().to_string();
    matches!(state.as_str(), "active" | "activating" | "reloading" | "deactivating").then(|| format!("{unit} (systemd)"))
}

/// The supervisor's restart, after its backoff: SteamCMD first when `update` (not for a Steam install: Steam updates
/// it; a failed update is reported and the build there starts), then the start. The caller registered the run
/// ([`Supervised::begin_run`]) and records the result ([`Watch::restarted`]). `update_done` gets the update's outcome.
pub fn restart_run(instance: &super::instance::ServerInstance, update: bool, progress: &mut dyn crate::task::Progress,
                   update_done: &mut dyn FnMut(Outcome)) -> Result<super::ServerStatus> {
    if super::run::pid_for_change(instance)?.is_some() {
        return Err(Error::new(crate::ErrorCode::Conflict, format!("{} runs already", instance.id)));
    }
    if update {
        let now = crate::util::now_unix();
        if instance.runner == super::instance::ServerRunner::Steam {
            update_done(Outcome { at: crate::util::rfc3339(now), ok: true, message: "a Steam install: Steam updates it".into() });
        } else {
            progress.stage("updating");
            let dir = instance.local_dir()?.to_path_buf();
            let _operation = super::run::lock_operation(&dir)?;
            let r = super::steamcmd::update_quick(&dir, &mut |l: &str| {
                if !l.trim().is_empty() {
                    progress.report(super::steamcmd::parse_progress(l), l.trim());
                }
            });
            update_done(update_outcome(crate::util::now_unix(), &r));
        }
    }
    super::run::start(instance, progress)
}

/// `kilnctl supervise <server folder>`: the folder as a Windows server (its id from the folder's name).
pub fn folder_instance(dir: &Path) -> Result<super::instance::ServerInstance> {
    let dir = std::fs::canonicalize(dir).map_err(crate::util::io_at(dir, "opening"))?;
    if !dir.join(super::game::EXE).is_file() {
        return Err(Error::not_found(format!("{} has no {}", dir.display(), super::game::EXE)));
    }
    let base = dir.file_name().map(|n| n.to_string_lossy().to_lowercase()).unwrap_or_default();
    let mut id: String = base.chars().map(|c| if c.is_ascii_alphanumeric() || c == '_' || c == '-' { c } else { '-' }).take(48).collect();
    if !id.chars().next().is_some_and(|c| c.is_ascii_alphanumeric()) {
        id = format!("s{}", id.chars().take(47).collect::<String>());
    }
    let name = dir.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_else(|| id.clone());
    Ok(super::instance::windows_instance(&id, &name, &dir))
}

/// A stop asked for in this console (Ctrl-C, Ctrl-Break; SIGINT, SIGTERM, SIGHUP): `kilnctl supervise` stops the
/// server with its save and ends. A Ctrl-C this process sends to the server's console (it reaches this process too)
/// does not count.
pub mod console_stop {
    use std::sync::atomic::{AtomicBool, Ordering};

    static ASKED: AtomicBool = AtomicBool::new(false);

    pub fn asked() -> bool {
        ASKED.load(Ordering::SeqCst)
    }

    #[cfg(unix)]
    extern "C" fn on_signal(_sig: libc::c_int) {
        ASKED.store(true, Ordering::SeqCst);
    }

    // A detached start waits in the terminal only until the world is up. Restore the original handlers
    // afterwards, including when that start is just one step of an update or a gate run.
    #[cfg(unix)]
    pub struct Waiting(Vec<(libc::c_int, libc::sigaction)>);

    #[cfg(unix)]
    impl Drop for Waiting {
        fn drop(&mut self) {
            for (sig, old) in &self.0 {
                // SAFETY: old is the action saved for this signal by while_waiting.
                unsafe { libc::sigaction(*sig, old, std::ptr::null_mut()); }
            }
            ASKED.store(false, Ordering::SeqCst);
        }
    }

    #[cfg(unix)]
    pub fn while_waiting() -> Waiting {
        let mut guard = Waiting(Vec::new());
        for sig in [libc::SIGINT, libc::SIGTERM, libc::SIGHUP] {
            // SAFETY: the handler only stores into an atomic, which is async-signal-safe.
            unsafe {
                let mut sa: libc::sigaction = std::mem::zeroed();
                let mut old = std::mem::zeroed();
                sa.sa_sigaction = on_signal as extern "C" fn(libc::c_int) as libc::sighandler_t;
                libc::sigemptyset(&mut sa.sa_mask);
                sa.sa_flags = libc::SA_RESTART;
                if libc::sigaction(sig, &sa, &mut old) == 0 { guard.0.push((sig, old)); }
            }
        }
        guard
    }

    #[cfg(unix)]
    pub fn install() {
        let mut guard = while_waiting();
        guard.0.clear();
    }

    #[cfg(windows)]
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn SetConsoleCtrlHandler(handler: Option<unsafe extern "system" fn(u32) -> i32>, add: i32) -> i32;
    }

    #[cfg(windows)]
    unsafe extern "system" fn on_ctrl(event: u32) -> i32 {
        // 0 Ctrl-C, 1 Ctrl-Break: handled here; the close of the window goes on to the default (the server keeps running)
        if event <= 1 {
            if !super::super::run::swallowing_ctrl_c() {
                ASKED.store(true, Ordering::SeqCst);
            }
            return 1;
        }
        0
    }

    #[cfg(windows)]
    pub fn install() {
        // SAFETY: a static handler that only touches atomics.
        unsafe {
            SetConsoleCtrlHandler(Some(on_ctrl), 1);
        }
    }

    #[cfg(not(any(unix, windows)))]
    pub fn install() {}
}

#[cfg(test)]
#[path = "supervise_tests.rs"]
mod tests;
