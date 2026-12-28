//! Start / stop / restart / status per runner (instance.rs). Every local start is windowless: the server's stdout and
//! stderr go to its capture file (console.rs, the launcher's Console view), never to a console window, and the server
//! outlives the launcher.
//! - kilnctl: Wine started directly in its own session (`setsid`), output to kilnctl's run log (the capture file);
//!   stop through systemd when `kiln@<name>` runs, else SIGINT, the save, `wineserver -w`.
//! - steam (Linux): the build's own wine in Steam's Proton prefix, like kilnctl (proton.rs: the Proton build Steam
//!   would use, its launch options; never `steam://`, whose Proton `steam.exe` opens a console window); stop SIGINT
//!   to the server process, refused while players are online. On Windows a Steam install starts like `windows`.
//! - windows: the exe with `CREATE_NO_WINDOW` (its own console, without a window) and its output in the capture file;
//!   stop = Ctrl-C into that console (the game saves and exits), else the admin `save_now` op, then terminate.
//! - remote: `kilnctl start|stop <instance>` over SSH.
//! On Linux no Wine process the launcher or kilnctl starts can reach a display: `DISPLAY` is unset and
//! `WAYLAND_DISPLAY` names a socket that does not exist (console::NO_DISPLAY), so not even a crash dialog opens.
//! A start returns when the game log says the world runs (`LoadEcsScene to Run`) or fails.

use super::game::LogWatch;
use super::instance::{ServerInstance, ServerRunner};
use super::save_proof::Saved;
#[cfg(unix)]
use super::save_proof::{self, End, Watch};
use super::{ServerState, ServerStatus};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

/// How long a start waits for the world.
pub const START_TIMEOUT: Duration = Duration::from_secs(600);

/// The game log of a local server (enshrouded_server.json logDirectory).
pub fn log_path(instance: &ServerInstance) -> Result<PathBuf> {
    let dir = instance.local_dir()?;
    let cfg = super::game::read_config(&dir.join(super::game::CONFIG)).ok();
    let rel = cfg.map(|c| c.log_dir).unwrap_or_else(|| "./logs".into());
    let pfx = instance.prefix.clone().unwrap_or_default();
    Ok(super::game::host_path(dir, &pfx, &rel).join(super::game::LOG))
}

/// The savegame folder of a local server (enshrouded_server.json saveDirectory).
pub fn save_dir(instance: &ServerInstance) -> Result<PathBuf> {
    let save = super::reset::world_save_dir(instance)?;
    let backups = instance.backups().ok_or_else(|| Error::new(ErrorCode::Unsupported, "this server has no backup folder"))?;
    super::reset::check_save_dir(instance.local_dir()?, &save, &backups)?;
    match save.symlink_metadata() {
        Ok(_) if !save.is_dir() => Err(Error::invalid(format!("{} is not a readable save folder", save.display()))),
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(crate::util::io_at(&save, "checking")(e)),
        _ => Ok(save),
    }
}

/// Local changes need an answer even when Wine has no process list. Remote
/// and rented servers use their own host, never the launcher machine.
pub fn check_local(instance: &ServerInstance) -> Result<()> {
    if matches!(instance.runner, ServerRunner::Kilnctl | ServerRunner::Steam | ServerRunner::Windows) {
        crate::proc::check_local_programs()?;
    }
    Ok(())
}

pub fn pid_for_change(instance: &ServerInstance) -> Result<Option<u32>> {
    check_local(instance)?;
    Ok(pid(instance))
}

/// The server process on this machine, from its run record or a fresh scan.
pub fn pid(instance: &ServerInstance) -> Option<u32> {
    super::adopt::identify(instance).pid()
}

/// A server process of the instance's folder by its runner's rules, whoever started it: Wine's by prefix or working
/// folder, Windows' by image path (a process this user may not look into is left out instead of hiding the others,
/// 0.2.0-dev.32.14). adopt.rs decides whether it is this server's run.
pub fn scan(instance: &ServerInstance) -> Option<u32> {
    let dir = instance.dir.as_deref()?;
    match instance.runner {
        ServerRunner::Kilnctl => instance
            .prefix
            .as_deref()
            .and_then(super::procs::find_server)
            .or_else(|| super::procs::servers_in_dir(dir).into_iter().next()),
        ServerRunner::Steam if cfg!(unix) => super::procs::servers_in_dir(dir)
            .into_iter()
            .next()
            .or_else(|| instance.prefix.as_deref().and_then(super::procs::find_server)),
        ServerRunner::Steam | ServerRunner::Windows => crate::proc::find_exe_readable(dir, super::game::EXE).map(|p| p.pid),
        ServerRunner::Remote | ServerRunner::Rented | ServerRunner::Control => None,
    }
}

fn uptime(pid: u32) -> Option<Duration> {
    #[cfg(unix)]
    {
        super::procs::uptime(pid)
    }
    #[cfg(not(unix))]
    {
        // Windows: GetProcessTimes' creation time
        SystemTime::now().duration_since(crate::proc::start_time(pid)?).ok()
    }
}

pub fn status(instance: &ServerInstance) -> Result<ServerStatus> {
    if matches!(instance.runner, ServerRunner::Rented | ServerRunner::Control) {
        // a rented host's process is not visible through its file access: the launcher can't tell. A control-port
        // server's state comes from its port (the launcher asks `host.status`; kiln-manage alone does not sign in)
        return Ok(ServerStatus { id: instance.id.clone(), state: ServerState::Unknown, pid: None, uptime_s: None, last_start_s: None, cook: None,
            players: None, kiln: None, installed: None, boot: None, capabilities: None, build: None, endpoint: None, still_running: None, pack: None,
            kiln_silent: None, pending_materials: None });
    }
    if instance.runner == ServerRunner::Remote {
        return remote_status(instance);
    }
    local_status(instance, super::console::capture_path(instance).as_deref())
}

fn local_status(instance: &ServerInstance, capture: Option<&Path>) -> Result<ServerStatus> {
    let dir = instance.local_dir()?;
    let found = super::adopt::identify(instance);
    let pid = found.pid();
    // boot.json stays after the server exits (and survives an uninstall), endpoint.json after a crash: they describe
    // this run only while the server runs, and on Windows only when their pid is the server's (both are Windows pids).
    // boot.json must also be newer than the process (under Wine its pid says nothing): a restart shows no old boot.
    let current = |file_pid: u32| pid.is_some_and(|p| !cfg!(windows) || p == file_pid);
    let started = pid.and_then(crate::proc::start_time);
    let boot_written = std::fs::metadata(dir.join(crate::paths::game::BOOT_JSON)).and_then(|m| m.modified()).ok();
    let boot = crate::state::read_boot(dir)
        .ok()
        .flatten()
        .filter(|b| current(b.pid) && crate::launch::written_after_start(boot_written, started));
    let endpoint = crate::admin::discover::endpoint(dir).ok().flatten().filter(|e| current(e.pid));
    let up = pid.and_then(uptime);
    let mut cook = super::autocook::status(dir);
    let state = match pid {
        None if crate::proc::local_programs().is_err() => ServerState::Unknown,
        None if cook.as_ref().is_some_and(super::autocook::Status::cooking) => ServerState::Starting,
        None => ServerState::Stopped,
        Some(_) if world_runs(instance, dir, started) => ServerState::Running,
        Some(_) => ServerState::Starting,
    };
    if state == ServerState::Starting && let Some(mut live) = pid.and_then(|p| super::autocook::in_server(dir, p)) {
        if let Some(before) = cook { live.warnings = before.warnings; }
        cook = Some(live);
    }
    let players = if state == ServerState::Running {
        super::query::query(&format!("127.0.0.1:{}", instance.query_port), Duration::from_millis(600)).ok().map(|q| q.players)
    } else {
        None
    };
    let installed = installed_kiln(dir);
    let proxy_log = std::fs::metadata(dir.join(crate::paths::game::PROXY_LOG)).and_then(|m| m.modified()).ok();
    let kiln_silent = match (pid, installed.as_deref()) {
        (Some(p), Some(v)) if matches!(&found, super::adopt::Found::Ours { record, .. } if record.kiln_expected == Some(true))
            && kiln_silent_of(state, up, boot.is_some() || endpoint.is_some(), proxy_log, started) => Some(super::KilnSilent {
            pid: p,
            installed: v.to_string(),
            started: started.map(rfc3339_of),
            proxy_log: proxy_log.map(rfc3339_of),
            server_prefers_system32: server_prefers_system32(p),
            launcher_prefers_system32: launcher_prefers_system32(),
        }),
        _ => None,
    };
    let pending_materials = super::pending_materials::read(dir, instance.prefix.as_deref(), state, pid, started, boot.as_ref());
    Ok(ServerStatus {
        id: instance.id.clone(),
        state,
        pid,
        uptime_s: up.map(|d| d.as_secs()),
        last_start_s: capture.and_then(|p| read_last_start(p, dir)),
        cook,
        players,
        kiln: boot.as_ref().map(|b| b.kiln.clone()),
        installed,
        build: local_build(dir),
        capabilities: boot.as_ref().and_then(|b| crate::state::read_capabilities_for(dir, b)),
        boot,
        endpoint,
        still_running: super::adopt::still_running(instance, &found),
        pack: pack_note(dir),
        kiln_silent,
        pending_materials,
    })
}

fn rfc3339_of(t: SystemTime) -> String {
    crate::util::rfc3339(t.duration_since(SystemTime::UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0))
}

/// (0.2.0-dev.32.17) How long a starting server may run before a proxy.log missing from this run counts (Kiln's
/// dinput8.dll writes it within the first second; a running world counts at once).
pub const KILN_SILENT_AFTER_S: u64 = 45;

/// Whether a running local server with Kiln in its folder runs without Kiln (ServerStatus.kiln_silent): no boot.json
/// or endpoint of this run (`kiln_seen`), and no proxy.log written since the process `started` (Kiln's proxy writes it
/// in every start before anything else can fail), once its world runs or it ran [`KILN_SILENT_AFTER_S`]. An unknown start
/// time says nothing.
pub fn kiln_silent_of(state: ServerState, uptime: Option<Duration>, kiln_seen: bool, proxy_log: Option<SystemTime>, started: Option<SystemTime>) -> bool {
    if kiln_seen || started.is_none() || crate::launch::written_after_start(proxy_log, started) {
        return false;
    }
    state == ServerState::Running || (state == ServerState::Starting && uptime.is_some_and(|u| u.as_secs() >= KILN_SILENT_AFTER_S))
}

#[cfg(windows)]
fn server_prefers_system32(pid: u32) -> Option<bool> {
    spawn_windows::pid_prefers_system32(pid)
}
#[cfg(not(windows))]
fn server_prefers_system32(_pid: u32) -> Option<bool> {
    None
}
#[cfg(windows)]
pub fn launcher_prefers_system32() -> Option<bool> {
    spawn_windows::prefers_system32()
}
#[cfg(not(windows))]
pub fn launcher_prefers_system32() -> Option<bool> {
    None
}

/// (0.2.0-dev.32.17) The report's finding for a server `name` that runs without the Kiln in its folder
/// (`server-kiln-silent`, launcher side: `ReportInput::findings`).
pub fn kiln_silent_finding(name: &str, s: &super::KilnSilent) -> crate::report::Finding {
    let why = if s.server_prefers_system32 == Some(true) {
        " The server process has Windows' \"prefer system images\" rule, inherited from what started the launcher (often its \
         installer), so it loaded Windows' own dinput8.dll: close the launcher, start it again from the Start menu, then \
         repair or restart the server."
    } else if s.launcher_prefers_system32 == Some(true) {
        " The launcher has Windows' \"prefer system images\" rule, inherited from what started it (often its installer): \
         close it and start it again from the Start menu, then repair or restart the server."
    } else {
        " Its dinput8.dll did not load: Repair on the server page installs Kiln again and checks every file."
    };
    crate::report::Finding {
        id: "server-kiln-silent".into(),
        level: crate::report::Level::Problem,
        text: format!(
            "Kiln {} is installed on the server {name}, but the server (pid {}) runs without it: Kiln's proxy wrote no proxy.log \
             in this start{}.{why}",
            s.installed, s.pid,
            s.proxy_log.as_deref().map(|t| format!(" (the last one is from {t})")).unwrap_or_default()),
    }
}

// The server may be stopped or Steam may have replaced its exe since boot.json was written.
// Read the same record field as the core; filecache avoids hashing an unchanged exe on every poll.
// Without an installed records folder the status is unknown, not an unverified record verdict.
fn local_build(dir: &Path) -> Option<crate::direct::BuildCheck> {
    let sha = crate::filecache::sha256(&dir.join(super::game::EXE)).ok()?.to_ascii_lowercase();
    let policy = std::fs::read_to_string(dir.join("kiln/kiln.json"))
        .map(|text| crate::config::build_policy(&text, "server")).unwrap_or_default();
    let short: String = sha.chars().take(12).collect();
    // no records folder: the status is unknown, as direct::build_check without a bundle (fu-3215)
    let known = crate::direct::known_in_game(dir, "server", &sha)?;
    // a build pack standing in for Kiln's data of this exe: as direct::build_check judges a game's (pr-s2)
    let pack = pack_note(dir);
    if !known && pack.as_ref().is_some_and(|p| p.used.is_some()) {
        let verified = pack.as_ref().is_some_and(|p| p.verified);
        return Some(crate::direct::BuildCheck { short, known: verified, sha256: sha, from: "pack".into(), policy, pack });
    }
    Some(crate::direct::BuildCheck { short, known, sha256: sha, from: "game".into(), policy, pack })
}

#[derive(Deserialize, Serialize)]
struct LastStart {
    // A detected Steam server id can be reassigned to a different install.
    dir: PathBuf,
    duration_s: u64,
}

fn last_start_path(capture: &Path) -> PathBuf {
    capture.with_extension("start.json")
}

pub(super) fn read_last_start(capture: &Path, dir: &Path) -> Option<u64> {
    let saved = crate::util::read_json::<LastStart>(&last_start_path(capture)).ok()??;
    (saved.dir == dir).then_some(saved.duration_s)
}

/// The build packs of a server folder's exe (only when it has a packs folder: the status runs every few seconds; the
/// exe's sha256 is remembered while the file is unchanged).
fn pack_note(dir: &Path) -> Option<crate::buildpacks::PackNote> {
    if !dir.join(crate::buildpacks::PACKS_DIR).is_dir() {
        return None;
    }
    let sha = crate::filecache::sha256(&dir.join(crate::game::SERVER_EXE)).ok()?.to_ascii_lowercase();
    let kiln = crate::install::read_receipt(dir).ok().flatten().map(|r| r.runtime.version);
    crate::buildpacks::note(dir, "server", &sha, kiln.as_deref())
}

/// Kiln in a server folder: its install receipt's runtime version, else the version of a Kiln proxy put there without
/// the installer (a deploy script; `"unknown"` when the proxy names none). None: no Kiln.
pub fn installed_kiln(dir: &Path) -> Option<String> {
    if let Ok(Some(r)) = crate::install::read_receipt(dir) {
        return Some(r.runtime.version);
    }
    let c = crate::pe::classify_proxy(&dir.join(crate::install::PROXY)).ok()?;
    (c.kind == crate::pe::ProxyKind::Kiln).then(|| c.version.unwrap_or_else(|| "unknown".into()))
}

/// Kiln's log in a server folder; Kiln renames the last run's to kiln.prev.log when it starts.
const KILN_LOG: &str = "kiln/logs/kiln.log";

/// Kiln's own line once the server world ticks (`tick: server world 0x… started (session 1, thread 388)`).
fn kiln_world_started(log: &str) -> bool {
    log.lines().any(|l| l.contains("tick: server world") && l.contains(" started"))
}

/// The world of a running local server runs (the same two signs a start waits for, [`wait_ready`]): the game log says so,
/// or this run's kiln.log does. Kiln's line can reach disk well before the game flushes its log (on Windows especially),
/// and a start that ended on it must not read as starting again afterwards. A kiln.log not written since the process
/// started (`started`; None: unknown) is the last run's and counts for nothing.
pub(super) fn world_runs(instance: &ServerInstance, dir: &Path, started: Option<SystemTime>) -> bool {
    let log = log_path(instance).ok().and_then(|p| {
        // A previous run's ready line is not evidence about the new process (nor a reason to warn before 45 s).
        let written = std::fs::metadata(&p).and_then(|m| m.modified()).ok();
        if started.is_some_and(|s| written.is_none_or(|w| w < s)) { return None; }
        super::game::read_log(&p)
    });
    if log.as_deref().and_then(super::game::last_state).is_some_and(|s| s.contains("Run"))
        || log.as_deref().is_some_and(|t| t.contains(super::game::READY))
    {
        return true;
    }
    let kiln = dir.join(KILN_LOG);
    let written = std::fs::metadata(&kiln).and_then(|m| m.modified()).ok();
    started.zip(written).is_some_and(|(s, w)| w >= s) && super::game::read_log(&kiln).is_some_and(|t| kiln_world_started(&t))
}

/// The world of a running local server runs (the status' `running`, without its A2S query): the supervisor's look.
pub fn world_up(instance: &ServerInstance) -> bool {
    let (Some(p), Some(dir)) = (pid(instance), instance.dir.as_deref()) else { return false };
    world_runs(instance, dir, crate::proc::start_time(p))
}

fn remote_status(instance: &ServerInstance) -> Result<ServerStatus> {
    let r = instance.remote.as_ref().ok_or_else(|| Error::invalid("remote server without ssh details"))?;
    let ep = crate::admin::discover::remote_endpoint(r).ok().flatten();
    Ok(ServerStatus {
        id: instance.id.clone(),
        state: if ep.is_some() { ServerState::Running } else { ServerState::Unknown },
        pid: None,
        uptime_s: None,
        last_start_s: None, cook: None,
        players: None,
        kiln: ep.as_ref().and_then(|e| e.kiln.clone()),
        installed: None,
        boot: None,
        capabilities: None,
        build: None,
        endpoint: ep,
        still_running: None,
        pack: None,
        kiln_silent: None,
        pending_materials: None,
    })
}

/// Log positions captured before the runner starts a local server.
pub struct StartLogs {
    game: LogWatch,
    kiln: LogWatch,
    capture: Option<super::autocook::Capture>,
}

impl StartLogs {
    fn capture(&mut self, instance: &ServerInstance, notes: &[String]) -> Result<super::autocook::Capture> {
        use std::io::Write;
        let Some((path, mut file)) = self.capture.take() else { return super::console::open_capture(instance, notes) };
        for note in notes { writeln!(file, "kiln-launcher: {note}")?; }
        Ok((path, file))
    }
}

/// Waits for a new readiness line, reporting progress from the game log. Stage "world" once the process writes a log
/// (the game's, or Kiln's from inside it): until then the start is at "process", the process spawned and Wine (or
/// Windows) bringing it up.
fn wait_ready(instance: &ServerInstance, mut logs: StartLogs, spawned: Instant, progress: &mut dyn Progress, exited: &mut dyn FnMut() -> Option<String>) -> Result<Duration> {
    let mut clock = super::autocook::ReadyClock::new(spawned);
    let mut cooking = false;
    let mut loading = false;
    let mut recorded = false;
    loop {
        // (0.2.0-dev.32.14) the run record as soon as the server's own process is there (Wine starts it a moment after
        // its launcher): a launcher restarted from now on, even before the world runs, knows this run as its own
        let pid = scan(instance);
        if !recorded && let Some(p) = pid {
            recorded = true;
            if let Err(e) = super::adopt::record_start(instance, p) {
                progress.report(None, &format!("could not record the server's process (pid {p}): {}", e.message));
            }
        }
        let dir = instance.local_dir()?;
        let live = pid.and_then(|p| super::autocook::in_server(dir, p));
        let elapsed = clock.poll(Instant::now(), live.is_some());
        if progress.canceled() {
            if live.is_some() {
                stop_local(instance, progress, pid)?;
                return Err(Error::new(ErrorCode::Canceled, "server start canceled while preparing mods"));
            }
            return Err(Error::new(ErrorCode::Canceled, "stopped waiting (the server keeps starting)"));
        }
        // Kiln's own readiness line can reach disk before the game flushes its log, especially on Windows.
        let kiln = logs.kiln.poll();
        if kiln.as_deref().is_some_and(kiln_world_started) {
            return Ok(elapsed);
        }
        let game = logs.game.poll();
        let was_loading = loading;
        loading |= [&kiln, &game].into_iter().any(|t| t.as_deref().is_some_and(|t| !t.trim().is_empty()));
        if cooking != live.is_some() || (!cooking && loading != was_loading) {
            cooking = live.is_some();
            progress.stage(if cooking { "cooking" } else if loading { "world" } else { "process" });
        }
        if let Some(text) = game {
            if text.contains(super::game::READY) {
                return Ok(elapsed);
            }
            if let Some(last) = text.lines().rev().find(|l| !l.trim().is_empty()) {
                let secs = elapsed.as_secs_f32();
                progress.report(Some((secs / 60.0).min(0.95)), last.trim().chars().take(140).collect::<String>().as_str());
            }
        }
        if let Some(why) = exited() {
            return Err(Error::new(ErrorCode::Io, format!("{} exited during the start: {why}", instance.id)));
        }
        if !cooking && elapsed > START_TIMEOUT {
            return Err(Error::new(ErrorCode::Timeout, format!("no \"{}\" in {} after {} s; the server keeps running", super::game::READY, logs.game.path().display(), START_TIMEOUT.as_secs())));
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

/// Shared by all local runners once the child has spawned and its pid is known.
pub(super) fn await_start(instance: &ServerInstance, logs: StartLogs, capture: &Path, spawned: Instant, message: &str,
                          progress: &mut dyn Progress, exited: &mut dyn FnMut() -> Option<String>) -> Result<ServerStatus> {
    progress.stage("process");
    progress.report(Some(0.02), message);
    let elapsed = wait_ready(instance, logs, spawned, progress, exited)?;
    // the run record, when the wait did not see the server's process yet (adopt.rs)
    if let Some(p) = scan(instance) {
        let _ = super::adopt::record_start(instance, p);
    }
    let mut status = local_status(instance, Some(capture))?;
    let record = LastStart { dir: instance.local_dir()?.to_path_buf(), duration_s: elapsed.as_secs() };
    let saved = serde_json::to_vec(&record)
        .map_err(Error::from)
        .and_then(|bytes| crate::util::write_atomic_exclusive(&last_start_path(capture), &bytes));
    let mut message = format!("{} runs ({:.0} s)", instance.id, elapsed.as_secs_f64());
    match saved {
        Ok(()) => status.last_start_s = Some(record.duration_s),
        Err(e) => message.push_str(&format!("; could not save start duration: {}", e.message)),
    }
    progress.stage("running");
    progress.report(Some(1.0), &message);
    Ok(status)
}

/// A rented server is started, stopped and restarted from its host's panel: its file access has no process control. A
/// control-port server is started and stopped through its port (`host.start`, `host.stop`: the launcher's server page),
/// never by a process here.
pub fn refuse_rented(instance: &ServerInstance) -> Result<()> {
    match instance.runner {
        ServerRunner::Rented => Err(Error::new(ErrorCode::Unsupported, format!("{} is a rented server: start, stop and restart it from your host's panel", instance.name))),
        ServerRunner::Control => Err(Error::new(ErrorCode::Unsupported, format!("{} is a remote Kiln server: start, stop and restart it from its page in the launcher (its control port)", instance.name))),
        _ => Ok(()),
    }
}

/// Independent of Kiln's optional cook lock. Key by real folder, so two records pointing at
/// the same installation cannot start/update it concurrently, even before Kiln is installed.
pub fn lock_operation(dir: &Path) -> Result<crate::state::HeldLock> {
    let real = std::fs::canonicalize(dir).map_err(crate::util::io_at(dir, "opening"))?;
    let mut key = real.to_string_lossy().into_owned();
    if cfg!(windows) { key = key.to_lowercase(); }
    let path = std::env::temp_dir().join("kiln-server-locks").join(format!("{}.lock", crate::hash::sha256_hex(key.as_bytes())));
    crate::state::lock_file(&path, Duration::ZERO, &|| false, "This server is starting or its files are being checked. Wait until it finishes.")
}

/// Returns when the world runs (or fails).
pub fn start(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<ServerStatus> {
    // the start's preparation, then the runner
    start_via(None, instance, progress, &mut |instance, logs, notes, progress| match instance.runner {
        ServerRunner::Kilnctl => start_kilnctl(instance, logs, notes, progress),
        ServerRunner::Steam if cfg!(windows) => start_windows(instance, logs, notes, progress),
        ServerRunner::Steam => start_steam(instance, logs, notes, progress),
        ServerRunner::Windows => start_windows(instance, logs, notes, progress),
        ServerRunner::Remote => unreachable!("a remote start runs kilnctl there"),
        ServerRunner::Rented | ServerRunner::Control => unreachable!("refused before"),
    })
}

/// What starts a local server: its runner, given the log positions before launch, capture notes and progress.
pub type Spawn<'a> = dyn FnMut(&ServerInstance, StartLogs, &[String], &mut dyn Progress) -> Result<ServerStatus> + 'a;

/// [`start`] with the data folder (None: located when a start needs it) and what starts the server (tests pass a fake
/// runner). A local start of a folder whose kiln.json asks for Kiln's interpreter writes its active profile again first
/// and says every warning the check before Play would show ([`prepare_local`]). A remote start stays `kilnctl start <name>`
/// over SSH: the kilnctl on that machine prepares its own folder in its `kilnctl run` (a kilnctl older than this, or one
/// built without its `sfi` feature, starts as before), and nothing here reads or writes the remote folder.
pub fn start_via(dirs: Option<&crate::paths::DataDirs>, instance: &ServerInstance, progress: &mut dyn Progress,
                 spawn: &mut Spawn<'_>) -> Result<ServerStatus> {
    progress.stage("preparing");
    refuse_rented(instance)?;
    if instance.runner == ServerRunner::Remote {
        remote_kilnctl(instance, "start")?;
        progress.stage("running");
        return status(instance);
    }
    check_local(instance)?;
    let _operation = lock_operation(instance.local_dir()?)?;
    // never a second server into a folder whose server runs: its own run, one started elsewhere, or one this user may
    // not look into (adopt.rs says which, plainly)
    if let Some(e) = super::adopt::refusal(instance, &super::adopt::identify(instance)) {
        return Err(e);
    }
    let dir = instance.local_dir()?;
    if !dir.join(super::game::EXE).exists() {
        return Err(Error::not_found(format!("{} has no {} (install it first)", dir.display(), super::game::EXE)));
    }
    // an install stopped there and could not put every file back (or the launcher closed meanwhile): a world loaded with
    // half of one Kiln and half of another can lose its mods' blocks and items at its next save. A start without Kiln
    // (KILN_DISABLE=1 in what this start passes the server: adopt.rs) loads none of it and goes on, as Vanilla does.
    if let Some(mut e) = crate::install::half_refusal(dir)
        && super::adopt::expected_at_start(instance) != Some(false)
    {
        // a server's Kiln is installed again from the server's own page (the Runtime page's Repair is the game's folder)
        let kilnctl = instance.kilnctl.as_deref()
            .map(|n| format!(", or kilnctl deploy {n} --bundle <kiln-runtime zip> on its machine")).unwrap_or_default();
        e.message = format!("Kiln is only partly installed in this server's folder: an install stopped before it finished and \
            could not put every file back, or the program installing it was closed meanwhile. Install Kiln on this server again \
            (Install Kiln or Update Kiln on its page{kilnctl}), then start again. Nothing was started.");
        return Err(e);
    }
    // user group rights an older Kiln wrote under keys the game does not read: moved before the game reads the file
    if let Some(line) = super::settings::repair_legacy_rights(&dir.join(super::game::CONFIG)) {
        progress.report(None, &line);
    }
    // launcher-synced EML mods still in kiln/eml/mods on a server where ShroudForge runs: moved to ShroudForge's folder
    // before the server starts (never overwriting an existing folder or touching hand-placed / modified copies)
    for line in super::control::reconcile_eml_for_shroudforge(dirs, dir)? {
        progress.report(None, &line);
    }
    // (0.2.0-dev.32.9) a world loaded without Kiln's mods loses their blocks and items at its next save: backed up first
    let backups = instance.backups().ok_or_else(|| Error::new(ErrorCode::Unsupported, "this server has no backup folder"))?;
    if let Some(line) = super::backup::before_start(dir, &save_dir(instance)?, &backups, super::backup::mods_off_id(instance))? {
        progress.report(None, &line);
    }
    let mut prepared = prepare_local(dirs, dir)?;
    let notes = prepared.as_ref().map(|h| h.lines()).unwrap_or_default();
    for n in &notes {
        progress.report(None, n);
    }
    let disabled = dir.join(crate::install::PROXY).is_file() && super::adopt::expected_at_start(instance) == Some(false);
    let capture = super::autocook::prepare(dirs, instance, disabled, prepared.is_some(), progress, true)?;
    // A server started outside Kiln while we waited must not get a second process.
    if let Some(e) = super::adopt::refusal(instance, &super::adopt::identify(instance)) { return Err(e); }
    // the game's cook lock goes before the runner: a runner makes the Wine prefix and waits for the world (minutes),
    // which must not keep every cook of this folder refused (`kilnctl run`, which only spawns, keeps it until then)
    if let Some(h) = prepared.as_mut() {
        h.release();
    }
    let logs = StartLogs {
        capture,
        game: LogWatch::new(log_path(instance)?),
        kiln: LogWatch::new(dir.join(KILN_LOG)),
    };
    // the runner and its prefix: only where a Wine runs the server (not a Windows server, nor a Steam install on Windows)
    if uses_wine(instance.runner) {
        progress.stage("wine");
    }
    spawn(instance, logs, &notes, progress)
}

/// A local start of this runner goes through Wine (the "wine" stage).
pub fn uses_wine(runner: ServerRunner) -> bool {
    matches!(runner, ServerRunner::Kilnctl) || (matches!(runner, ServerRunner::Steam) && cfg!(unix))
}

/// Before a local start of the server folder `dir`: None when its kiln.json asks for no Kiln interpreter
/// (hosted, installed, no setting: nothing more is read or written). Otherwise the folder's install record is made
/// (`game::inspect`) and [`crate::sfi_launch::prepare_headless`] writes the active profile again and answers the
/// warnings; an error there (the lock, a profile that cannot be applied) refuses the start.
pub fn prepare_local(dirs: Option<&crate::paths::DataDirs>, dir: &Path) -> Result<Option<crate::sfi_launch::Headless>> {
    if !crate::sfi_launch::requests_interpreter(dir, crate::manifest::RunSide::Server) {
        return Ok(None);
    }
    let located;
    let dirs = match dirs {
        Some(d) => d,
        None => {
            located = crate::paths::DataDirs::locate()?;
            &located
        }
    };
    let install = crate::game::inspect(dir)?;
    crate::sfi_launch::prepare_headless(dirs, &install)
}

#[cfg(all(unix, feature = "server"))]
// the notes of the start's preparation
fn start_kilnctl(instance: &ServerInstance, mut logs: StartLogs, pre: &[String], progress: &mut dyn Progress) -> Result<ServerStatus> {
    let inst = instance.kilnctl_instance()?;
    let runner = crate::wine::resolve(&inst.wine, &crate::util::home())?;
    if !inst.prefix.join("system.reg").exists() {
        progress.report(None, "creating the Wine prefix");
        make_prefix(&inst)?;
    }
    unix_runner::wait_for_old_wineserver(&inst.prefix, crate::wine::effective(&inst, crate::wine_sync::FSYNC_ENV).as_deref(), &inst.name, OLD_WINESERVER_WAIT)?;
    let note = format!("{} ./{} in {} (prefix {}, wine {})", runner.wine.display(), super::game::EXE, inst.dir.display(), inst.prefix.display(), runner.label);
    let sync = crate::wine_sync::expected(&runner, &inst).text();
    let notes: Vec<String> = [note, sync].into_iter().chain(pre.iter().cloned()).collect();
    let (run_log, log) = logs.capture(instance, &notes)?;
    std::fs::create_dir_all(inst.dir.join("logs")).ok();
    let mut cmd = runner.command(&inst);
    headless(&mut cmd);
    // a supervised start (the launcher): this run's id and who brings a requested restart back (supervise.rs)
    cmd.envs(super::supervise::launch_env(&inst.dir));
    cmd.arg(format!("./{}", super::game::EXE)).current_dir(&inst.dir);
    let mut child = spawn_detached(&mut cmd, log).map_err(|e| Error::new(ErrorCode::Io, format!("starting {}: {e}", runner.wine.display())))?;
    let spawned = Instant::now();
    let message = format!("started {} ./{} (wine pid {}), output in {}", runner.label, super::game::EXE, child.id(), run_log.display());
    let prefix = inst.prefix.clone();
    let r = await_start(instance, logs, &run_log, spawned, &message, progress, &mut || {
        // wine's launcher exits once the server runs on its own; only "no server process at all" is a failure
        if let Ok(Some(st)) = child.try_wait() {
            if spawned.elapsed() > Duration::from_secs(20) && super::procs::find_server(&prefix).is_none() {
                return Some(format!("wine exited ({st}), no server process; see the Console (or {})", run_log.display()));
            }
        }
        None
    });
    std::thread::spawn(move || {
        let _ = child.wait();  // reap the wine launcher when it exits
    });
    r
}

#[cfg(not(all(unix, feature = "server")))]
fn start_kilnctl(_instance: &ServerInstance, _logs: StartLogs, _pre: &[String], _progress: &mut dyn Progress) -> Result<ServerStatus> {
    Err(Error::new(ErrorCode::Unsupported, "kilnctl instances run on Linux"))
}

/// How long a start waits for the wineserver of an earlier run; Wine's own ends about 3 s after the last program.
#[cfg(unix)]
const OLD_WINESERVER_WAIT: Duration = Duration::from_secs(10);

/// No display for a Wine process (module docs): `DISPLAY` unset, `WAYLAND_DISPLAY` a socket that does not exist.
pub fn headless(cmd: &mut std::process::Command) -> &mut std::process::Command {
    cmd.env_remove("DISPLAY").env_remove("WAYLAND_SOCKET").env("WAYLAND_DISPLAY", super::console::NO_DISPLAY)
}

/// Spawns the server's launcher process in its own session (it outlives the launcher), stdin /dev/null, stdout and
/// stderr into `output` (not a terminal: Wine gives the server a console without a window).
#[cfg(unix)]
fn spawn_detached(cmd: &mut std::process::Command, output: std::fs::File) -> std::io::Result<std::process::Child> {
    use std::os::unix::process::CommandExt;
    cmd.stdin(std::process::Stdio::null()).stdout(output.try_clone()?).stderr(output);
    // SAFETY: setsid and signal are async-signal-safe; the server gets its own session and outlives the launcher.
    unsafe {
        cmd.pre_exec(|| {
            if libc::setsid() < 0 {
                return Err(std::io::Error::last_os_error());
            }
            libc::signal(libc::SIGTTOU, libc::SIG_IGN);
            Ok(())
        });
    }
    cmd.spawn()
}

/// Inherited variables that would mix Steam, another Wine or a display into a Steam install's start.
#[cfg(unix)]
const STEAM_SCRUB: &[&str] = &[
    "WINEPREFIX", "WINESERVER", "WINELOADER", "WINEDLLPATH", "WINEARCH", "WINEDLLOVERRIDES", "WINEDEBUG", "WINEESYNC", "WINEFSYNC",
    "STEAM_COMPAT_DATA_PATH", "STEAM_COMPAT_CLIENT_INSTALL_PATH", "STEAM_COMPAT_APP_ID", "SteamAppId", "SteamGameId", "LD_PRELOAD",
    "KILN_DISABLE",
];

/// A Steam install started without Steam (proton.rs): the build's wine, Steam's prefix, the launch options.
#[cfg(unix)]
fn start_steam(instance: &ServerInstance, mut logs: StartLogs, pre: &[String], progress: &mut dyn Progress) -> Result<ServerStatus> {
    let dir = instance.local_dir()?.to_path_buf();
    let mut plan = super::proton::plan(instance)?;
    // as for kilnctl: Steam's own start of this server has fsync on, a Kiln before 0.2.0-dev.33.34 had it off
    let set = plan.env.iter().rev().find(|(k, _)| k == crate::wine_sync::FSYNC_ENV).map(|(_, v)| v.clone());
    unix_runner::wait_for_old_wineserver(&plan.prefix, set.as_deref(), &instance.name, OLD_WINESERVER_WAIT)?;
    let sync = crate::wine_sync::expected_in(&plan.wineserver, &plan.prefix, set.as_deref()).text();
    if let Some(j) = crate::wine_sync::joined(&plan.prefix) {
        plan.env.push((crate::wine_sync::FSYNC_ENV.into(), j.fsync().into()));
    }
    let mut notes = vec![format!(
        "{} ./{} in {} (Steam install; {} at {}, prefix {})",
        plan.wine.display(),
        super::game::EXE,
        dir.display(),
        plan.tool,
        plan.tool_dir.display(),
        plan.prefix.display()
    )];
    notes.push(sync);
    notes.extend(plan.notes.iter().cloned());
    notes.extend(pre.iter().cloned());
    let (cap, out) = logs.capture(instance, &notes)?;
    std::fs::create_dir_all(dir.join("logs")).ok();
    let mut cmd = crate::hostenv::command(&plan.wine);
    for k in STEAM_SCRUB {
        cmd.env_remove(k);
    }
    cmd.envs(plan.env.iter().map(|(k, v)| (k.as_str(), v.as_str())));
    headless(&mut cmd);
    cmd.envs(super::supervise::launch_env(&dir));
    cmd.arg(format!("./{}", super::game::EXE)).args(&plan.args).current_dir(&dir);
    let mut child = spawn_detached(&mut cmd, out).map_err(|e| Error::new(ErrorCode::Io, format!("starting {}: {e}", plan.wine.display())))?;
    let spawned = Instant::now();
    let message = format!("started {} ./{} with {} (wine pid {}), output in {}", plan.wine.display(), super::game::EXE, plan.tool, child.id(), cap.display());
    let prefix = plan.prefix.clone();
    let r = await_start(instance, logs, &cap, spawned, &message, progress, &mut || {
        if let Ok(Some(st)) = child.try_wait() {
            if spawned.elapsed() > Duration::from_secs(20) && super::procs::find_server(&prefix).is_none() && super::procs::servers_in_dir(&dir).is_empty() {
                return Some(format!("wine exited ({st}), no server process; see the Console (or {})", cap.display()));
            }
        }
        None
    });
    std::thread::spawn(move || {
        let _ = child.wait();
    });
    r
}

#[cfg(not(unix))]
fn start_steam(_instance: &ServerInstance, _logs: StartLogs, _pre: &[String], _progress: &mut dyn Progress) -> Result<ServerStatus> {
    Err(Error::new(ErrorCode::Unsupported, "a Steam install starts like a Windows server here"))
}

/// `CREATE_NO_WINDOW`: the server gets a console of its own without a window (not `DETACHED_PROCESS`, which leaves it
/// none and cannot be combined), so the launcher's Ctrl-C never reaches it, while `stop` can still send it one
/// (ctrl_c). Never `CREATE_NEW_PROCESS_GROUP`: that turns the server's Ctrl-C handling off (windows worker, verified
/// under Wine with build 26430253: no shutdown in 60 s).
#[cfg(windows)]
pub const WINDOWS_START_FLAGS: u32 = 0x0800_0000;
/// Leaves the launcher's job object when there is one (the server must outlive the launcher); retried without when
/// the job does not allow it.
#[cfg(windows)]
const CREATE_BREAKAWAY_FROM_JOB: u32 = 0x0100_0000;

#[cfg(windows)]
#[path = "spawn_windows.rs"]
pub mod spawn_windows;

/// A Windows server process [`spawn_windowless`] started: through std's `Command`, or through [`spawn_windows`] when
/// this process prefers System32's DLLs.
#[cfg(windows)]
pub enum WindowsChild {
    Std(std::process::Child),
    Own(spawn_windows::Spawned),
}

#[cfg(windows)]
impl WindowsChild {
    pub fn id(&self) -> u32 {
        match self {
            WindowsChild::Std(c) => c.id(),
            WindowsChild::Own(c) => c.id(),
        }
    }

    pub fn try_wait(&mut self) -> std::io::Result<Option<std::process::ExitStatus>> {
        match self {
            WindowsChild::Std(c) => c.try_wait(),
            WindowsChild::Own(c) => c.try_wait(),
        }
    }
}

/// Starts `exe` windowless with stdout and stderr into `output` (Windows; the launcher and a Wine test use it).
/// (0.2.0-dev.32.17) When this process has Windows' "prefer system images" rule, which every process it starts
/// inherits, the server would load System32's dinput8.dll instead of Kiln's proxy next to it and run without Kiln: such
/// a start goes through [`spawn_windows::spawn`] as a child of the desktop's shell, which has no such rule
/// ([`spawn_windows::shell_process`]); without one, the start goes as usual and says that Kiln may not load.
#[cfg(windows)]
pub fn spawn_windowless(exe: &Path, dir: &Path, args: &[String], output: std::fs::File) -> std::io::Result<WindowsChild> {
    spawn_windowless_noted(exe, dir, args, output, &mut Vec::new())
}

/// [`spawn_windowless`], with what the start has to say about it in `notes`.
#[cfg(windows)]
pub fn spawn_windowless_noted(exe: &Path, dir: &Path, args: &[String], output: std::fs::File, notes: &mut Vec<String>) -> std::io::Result<WindowsChild> {
    spawn_windowless_with(exe, dir, args, output, notes, spawn_windows::prefers_system32() == Some(true), &spawn_windows::shell_process)
}

/// [`spawn_windowless_noted`] with what it looks up given: whether this process `prefers_system32`, and the process
/// that becomes the server's parent then (`clean_parent`; the tests pass their own).
#[cfg(windows)]
pub fn spawn_windowless_with(exe: &Path, dir: &Path, args: &[String], output: std::fs::File, notes: &mut Vec<String>, prefers_system32: bool,
                             clean_parent: &dyn Fn() -> Option<std::os::windows::io::OwnedHandle>) -> std::io::Result<WindowsChild> {
    use std::os::windows::process::CommandExt;
    // a supervised start (the launcher, kilnctl supervise): this run's id and who brings a requested restart back
    let launch = super::supervise::launch_env(dir);
    if prefers_system32 {
        let failed = match clean_parent() {
            Some(parent) => {
                let mut env = crate::hostenv::changes(std::env::vars_os());
                env.extend(launch.iter().map(|(k, v)| (std::ffi::OsString::from(k), Some(std::ffi::OsString::from(v)))));
                let own = spawn_windows::spawn(exe, dir, args, &env, &output, WINDOWS_START_FLAGS | CREATE_BREAKAWAY_FROM_JOB, Some(&parent))
                    .or_else(|_| spawn_windows::spawn(exe, dir, args, &env, &output, WINDOWS_START_FLAGS, Some(&parent)));
                match own {
                    Ok(c) => {
                        notes.push(PREFERS_SYSTEM32_STARTED.into());
                        return Ok(WindowsChild::Own(c));
                    }
                    Err(e) => format!("starting it from the desktop failed ({e})"),
                }
            }
            None => "no desktop shell without that rule was there to start it from".to_string(),
        };
        notes.push(format!("{PREFERS_SYSTEM32_SILENT}; {failed}"));
    }
    let mut cmd = crate::hostenv::command(exe);
    cmd.current_dir(dir).args(args).stdin(std::process::Stdio::null()).stdout(output.try_clone()?).stderr(output);
    cmd.envs(launch);
    match cmd.creation_flags(WINDOWS_START_FLAGS | CREATE_BREAKAWAY_FROM_JOB).spawn() {
        Ok(c) => Ok(WindowsChild::Std(c)),
        Err(_) => cmd.creation_flags(WINDOWS_START_FLAGS).spawn().map(WindowsChild::Std),
    }
}

/// What a start says when this launcher has "prefer system images" and the server starts from the desktop's shell.
#[cfg(windows)]
pub const PREFERS_SYSTEM32_STARTED: &str = "this launcher has Windows' \"prefer system images\" rule from the program that \
    started it (often an installer), which would make the server load Windows' own dinput8.dll instead of Kiln's: the \
    server starts from the desktop instead, without that rule";

/// What a start says when this launcher has "prefer system images" and the server could not start without it.
#[cfg(windows)]
pub const PREFERS_SYSTEM32_SILENT: &str = "this launcher has Windows' \"prefer system images\" rule from the program that \
    started it (often an installer), so the server may load Windows' own dinput8.dll and run without Kiln: close the \
    launcher and start it again from the Start menu";

#[cfg(windows)]
fn start_windows(instance: &ServerInstance, mut logs: StartLogs, pre: &[String], progress: &mut dyn Progress) -> Result<ServerStatus> {
    let dir = instance.local_dir()?;
    let exe = dir.join(super::game::EXE);
    let notes: Vec<String> = std::iter::once(format!("{} in {} (no window)", exe.display(), dir.display())).chain(pre.iter().cloned()).collect();
    let (cap, out) = logs.capture(instance, &notes)?;
    let mut said = Vec::new();
    let mut child = spawn_windowless_noted(&exe, dir, &[], out, &mut said).map_err(|e| Error::new(ErrorCode::Io, format!("starting {}: {e}", super::game::EXE)))?;
    for n in &said {
        progress.report(None, n);
    }
    let spawned = Instant::now();
    let message = format!("started {} (pid {}), output in {}", super::game::EXE, child.id(), cap.display());
    await_start(instance, logs, &cap, spawned, &message, progress, &mut || {
        child.try_wait().ok().flatten().map(|st| format!("exited ({st}); see the Console"))
    })
}

#[cfg(not(windows))]
fn start_windows(_instance: &ServerInstance, _logs: StartLogs, _pre: &[String], _progress: &mut dyn Progress) -> Result<ServerStatus> {
    Err(Error::new(ErrorCode::Unsupported, "a Windows server runs on Windows"))
}

fn remote_kilnctl(instance: &ServerInstance, verb: &str) -> Result<String> {
    let r = instance.remote.as_ref().ok_or_else(|| Error::invalid("remote server without ssh details"))?;
    let name = r.instance.as_deref().ok_or_else(|| Error::new(ErrorCode::Unsupported, "this remote server has no kilnctl instance name"))?;
    super::instance::validate_name(name)?;
    super::remote::run(r, &["kilnctl", verb, name])
}

/// Players online (A2S, else the admin players op): a steam server's stop refuses while there are any.
fn players_online(instance: &ServerInstance) -> u32 {
    if let Ok(q) = super::query::query(&format!("127.0.0.1:{}", instance.query_port), Duration::from_millis(800)) {
        return q.players;
    }
    instance
        .dir
        .as_deref()
        .and_then(|d| crate::admin::client::AdminClient::connect_dir(d, &instance.id, crate::admin::client::Transport::Auto).ok())
        .and_then(|c| c.call("players", Default::default()).ok())
        .and_then(|v| v.as_array().map(|a| a.len() as u32))
        .unwrap_or(0)
}

#[path = "stop_process.rs"]
mod stop_process;
use stop_process::Process as StopProcess;

/// Graceful stop (the game saves), then waits for the process to end.
pub fn stop(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<ServerStatus> {
    refuse_rented(instance)?;
    if instance.runner == ServerRunner::Remote {
        remote_kilnctl(instance, "stop")?;
        return status(instance);
    }
    stop_local(instance, progress, None)
}

fn stop_local(instance: &ServerInstance, progress: &mut dyn Progress, expected: Option<u32>) -> Result<ServerStatus> {
    check_local(instance)?;
    let found = super::adopt::identify(instance);
    if expected.is_some() && found.pid() != expected {
        return Err(Error::new(ErrorCode::Canceled, "the starting server is gone"));
    }
    if found.pid().is_none() {
        progress.report(Some(1.0), &format!("{} is not running", instance.id));
        return status(instance);
    }
    let process = StopProcess::capture(instance, found)?;
    let p = process.pid();
    let run_id = super::procs::env_value(p, "KILN_RUN_ID");
    let timeout = Duration::from_secs(instance.stop_timeout_s.clamp(10, 900));
    let save_before = save_dir(instance).ok().and_then(|d| super::game::newest_file(&d)).map(|(_, t, _)| t);
    let stopped = match instance.runner {
        ServerRunner::Steam => {
            let n = players_online(instance);
            if n > 0 {
                return Err(Error::new(ErrorCode::Conflict, format!("{n} player(s) are online: {} is not stopped", instance.id)));
            }
            if cfg!(windows) {
                stop_windows(instance, &process, timeout, progress).map(|()| None)
            } else {
                stop_steam(instance, &process, timeout, progress)
            }
        }
        ServerRunner::Kilnctl => stop_kilnctl(instance, &process, timeout, progress),
        ServerRunner::Windows => stop_windows(instance, &process, timeout, progress).map(|()| None),
        ServerRunner::Remote | ServerRunner::Rented | ServerRunner::Control => unreachable!(),
    };
    let hung = match stopped {
        Ok(h) => h,
        Err(e) => {
            // (0.2.0-dev.32.14) a server this user may not end (Windows: it runs as administrator, this launcher does not):
            // the system refuses the Ctrl-C and the end, Kiln.Admin inside the server can still save and stop it
            if process.alive() && crate::proc::can_end(p) == Some(false) {
                admin_stop(instance, &process, timeout, &e, progress)?;
                None
            } else {
                return Err(e);
            }
        }
    };
    if let Some(s) = &hung {
        if let (Some(prefix), Some(id)) = (&instance.prefix, &run_id) {
            super::procs::end_wine_leftovers(prefix, id);
        }
        progress.report(Some(1.0), &format!("{} stopped: {}", instance.id, s.hung_text()));
    } else {
        let saved = save_dir(instance).ok().and_then(|d| super::game::newest_file(&d)).is_some_and(|(_, t, _)| save_before.is_none_or(|b| t > b));
        progress.report(Some(1.0), &format!("{} stopped{}", instance.id, if saved { ", world saved" } else { "" }));
    }
    let st = status(instance)?;
    if st.pid.is_none() {
        // the run ended: its record goes (a later process with its pid is never taken for it anyway)
        super::adopt::forget(instance);
    }
    Ok(st)
}

/// Who asks Kiln.Admin for a stop ([`admin_stop`]): Kiln.Admin's restart says it in the server's chat and log.
pub const ADMIN_STOP_BY: &str = "Kiln Launcher (Stop)";

/// The stop of a server this user may not end (`refused`: what the system said): Kiln.Admin's `server_restart` with no
/// countdown saves the world and stops the server from inside, as a Ctrl-C does (admin-protocol.md section 11; nothing
/// brings it back: the caller's supervisor counts it as a stop on purpose). Waits up to `timeout` for the process to end.
fn admin_stop(instance: &ServerInstance, process: &StopProcess, timeout: Duration, refused: &Error, progress: &mut dyn Progress) -> Result<()> {
    let p = process.pid();
    let rights = |why: String| Error::new(ErrorCode::Permission, format!(
        "{} (pid {p}) runs with rights this launcher does not have (on Windows: it was started by a launcher run as \
         administrator), so the system did not let it stop the server ({}); {why}. Stop it from its web panel or \
         console, start the launcher as administrator once to stop it, or end enshrouded_server.exe in Task Manager.",
        instance.id, refused.message)).with_detail(serde_json::json!({ "pid": p, "why": "rights" }));
    progress.report(Some(0.5), &format!("pid {p} runs with other rights than this launcher: asking Kiln.Admin to save and stop it"));
    let mut args = serde_json::Map::new();
    args.insert("seconds".into(), 0.into());
    args.insert("by".into(), ADMIN_STOP_BY.into());
    stop_admin_call(instance, process, "server_restart", args)
        .map_err(|e| rights(format!("Kiln.Admin could not be verified, reached, or refused the stop ({})", e.message)))?;
    let t0 = Instant::now();
    while process.alive() {
        if t0.elapsed() > timeout {
            return Err(rights(format!("Kiln.Admin's stop did not end it in {} s", timeout.as_secs())));
        }
        std::thread::sleep(Duration::from_millis(250));
    }
    Ok(())
}

// Never send a destructive op through Auto's file-bridge fallback: its configured directory can be shared with
// another server. Use the exact TCP endpoint whose native pid and startup identify the held process.
fn stop_admin_call(instance: &ServerInstance, process: &StopProcess, op: &str, args: serde_json::Map<String, serde_json::Value>) -> Result<serde_json::Value> {
    use crate::admin::{client::{AdminClient, TcpTarget, Transport}, discover};
    process.act(|| {
        let dir = discover::live_admin_dir_in(instance.local_dir()?, instance.prefix.as_deref());
        let ep = discover::endpoint_at(&dir)?.ok_or_else(|| Error::new(ErrorCode::AdminUnavailable, "no Kiln.Admin endpoint for a verified stop"))?;
        if !stop_endpoint_matches(&ep, process.pid(), process.started(), cfg!(windows)) {
            return Err(Error::new(ErrorCode::Conflict, "Kiln.Admin's endpoint does not identify this server process; no stop was sent"));
        }
        let token = discover::token_at(&dir)?;
        let client = AdminClient::connect_tcp(TcpTarget { host: ep.host.clone(), port: ep.port, token, server_id: instance.id.clone(), tunnel: None, transport: Transport::Tcp })?;
        process.act(|| {
            if !stop_process::owns_endpoint(&ep, process.pid()) {
                return Err(Error::new(ErrorCode::Conflict, "Kiln.Admin's listener is not owned by this server process; no stop was sent"));
            }
            client.call(op, args)
        })
    })
}

fn stop_endpoint_matches(ep: &crate::admin::protocol::Endpoint, pid: u32, started: Option<i64>, native: bool) -> bool {
    // A Wine endpoint contains a Windows pid, not its Linux host pid. Until there is a positive mapping, decline
    // admin-driven stops there (SIGINT via the held host process is still supported).
    native && ep.pid == pid && started.zip(crate::util::parse_rfc3339(&ep.started)).is_some_and(|(process, endpoint)| endpoint >= process)
        && matches!(ep.host.as_str(), "127.0.0.1" | "::1")
}

/// Ends a server that hangs after its save. First the note for the status, the report and `kilnctl run`, and the same line
/// in the Console. A server that ended by itself just now is as good.
#[cfg(unix)]
fn end_hung(instance: &ServerInstance, process: &StopProcess, save: &Saved) -> Result<()> {
    if let Some(log) = super::console::capture_path(instance) {
        save_proof::write_note(&log, save);
        if let Ok(mut f) = std::fs::OpenOptions::new().append(true).open(&log) {
            use std::io::Write;
            let _ = writeln!(f, "kiln-launcher: {}: {}", instance.id, save.hung_text());
        }
    }
    match process.signal(libc::SIGKILL) {
        Err(e) if process.alive() => Err(e),
        _ => Ok(()),
    }
}

/// SIGINT, then the wait for the end. The save and a hang after it: save_proof.rs.
#[cfg(unix)]
fn sigint_and_wait(instance: &ServerInstance, process: &StopProcess, timeout: Duration, progress: &mut dyn Progress) -> Result<End> {
    let mut watch = Watch::new(instance.local_dir()?, save_dir(instance)?, log_path(instance)?);
    process.signal(libc::SIGINT)?;
    progress.report(Some(0.2), &format!("SIGINT -> pid {}; waiting up to {} s for the save", process.pid(), timeout.as_secs()));
    Ok(save_proof::wait_end(process.pid(), &|| process.alive(), &mut watch, timeout))
}

/// A Steam install on Linux. Returns the save of a stop that hung after it.
#[cfg(unix)]
fn stop_steam(instance: &ServerInstance, process: &StopProcess, timeout: Duration, progress: &mut dyn Progress) -> Result<Option<Saved>> {
    let late = |more: String| Err(Error::new(ErrorCode::Timeout, format!("pid {} still runs after {} s{more}", process.pid(), timeout.as_secs())));
    match sigint_and_wait(instance, process, timeout, progress)? {
        End::Itself => Ok(None),
        End::Late(None) => late(String::new()),
        // still busy with something: not ended here, as before
        End::Late(Some(s)) => late(format!("; the world is saved ({})", s.text())),
        End::Hung(s) => end_hung(instance, process, &s).map(|()| Some(s)),
    }
}

#[cfg(not(unix))]
fn stop_steam(_instance: &ServerInstance, _process: &StopProcess, _timeout: Duration, _progress: &mut dyn Progress) -> Result<Option<Saved>> {
    Err(Error::new(ErrorCode::Unsupported, "SIGINT is a Unix feature"))
}

#[cfg(all(unix, feature = "server"))]
fn stop_kilnctl(instance: &ServerInstance, process: &StopProcess, timeout: Duration, progress: &mut dyn Progress) -> Result<Option<Saved>> {
    let inst = instance.kilnctl_instance()?;
    let unit = inst.unit();
    let active = crate::hostenv::command("systemctl")
        .args(["--user", "is-active", "--quiet", &unit])
        .status()
        .is_ok_and(|s| s.success());
    if active {
        // through systemd, so Restart=on-failure does not bring it back
        progress.report(Some(0.2), &format!("systemctl --user stop {unit}"));
        process.act(|| crate::util::run_status(crate::hostenv::command("systemctl").args(["--user", "stop", &unit]), "systemctl --user stop"))?;
        // `kilnctl run` ended a hang itself and left the note
        return Ok(save_proof::read_note(&inst.run_log(), &log_path(instance)?).map(|n| n.save));
    }
    let end = sigint_and_wait(instance, process, timeout, progress)?;
    let runner = crate::wine::resolve(&inst.wine, &crate::util::home())?;
    let hung = match end {
        // `kilnctl run` may have been the first to end it
        End::Itself => save_proof::read_note(&inst.run_log(), &log_path(instance)?).map(|n| n.save),
        End::Hung(s) | End::Late(Some(s)) => {
            end_hung(instance, process, &s)?;
            Some(s)
        }
        End::Late(None) => {
            process.signal(libc::SIGKILL)?;
            return Err(Error::new(ErrorCode::Timeout, format!("{} did not stop in {} s: killed; the save may be incomplete", inst.name, timeout.as_secs())));
        }
    };
    progress.report(Some(0.9), "waiting for wineserver");
    let waited = wineserver_wait(&runner, &inst, Duration::from_secs(30));
    if hung.is_none() {
        waited?;
    }
    Ok(hung)
}

#[cfg(not(all(unix, feature = "server")))]
fn stop_kilnctl(_instance: &ServerInstance, _process: &StopProcess, _timeout: Duration, _progress: &mut dyn Progress) -> Result<Option<Saved>> {
    Err(Error::new(ErrorCode::Unsupported, "kilnctl instances run on Linux"))
}

/// Windows: Ctrl-C into the server's console (the game saves and exits, as on SIGINT under Wine; works without
/// Kiln.Admin); when that cannot be sent or the server is still there after the timeout: the admin save_now op, then
/// terminate.
fn stop_windows(instance: &ServerInstance, process: &StopProcess, timeout: Duration, progress: &mut dyn Progress) -> Result<()> {
    let p = process.pid();
    match process.act(|| ctrl_c(p)) {
        Ok(()) => {
            progress.report(Some(0.2), &format!("Ctrl-C -> pid {p}; waiting up to {} s for the save", timeout.as_secs()));
            let t0 = Instant::now();
            while process.alive() && t0.elapsed() < timeout {
                std::thread::sleep(Duration::from_millis(200));
            }
            if !process.alive() {
                return Ok(());
            }
            progress.report(Some(0.6), &format!("pid {p} still runs after Ctrl-C"));
        }
        Err(e) => progress.report(Some(0.1), &format!("no Ctrl-C ({}); saving through Kiln.Admin", e.message)),
    }
    progress.report(Some(0.7), "saving the world (admin save_now)");
    let saved = stop_admin_call(instance, process, "save_now", Default::default());
    if let Err(e) = &saved {
        return Err(Error::new(ErrorCode::AdminUnavailable, format!("could not save before stopping ({}); stop it from its console instead", e.message)));
    }
    process.terminate()?;
    let t0 = Instant::now();
    while process.alive() {
        if t0.elapsed() > timeout {
            return Err(Error::new(ErrorCode::Timeout, format!("pid {p} still runs")));
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    Ok(())
}

// kernel32's console calls (the crate's windows-sys features have no Win32_System_Console).
#[cfg(windows)]
#[link(name = "kernel32")]
unsafe extern "system" {
    fn AttachConsole(pid: u32) -> i32;
    fn FreeConsole() -> i32;
    fn GenerateConsoleCtrlEvent(event: u32, group: u32) -> i32;
    fn SetConsoleCtrlHandler(handler: Option<unsafe extern "system" fn(u32) -> i32>, add: i32) -> i32;
    fn GetConsoleCP() -> u32;
    fn GetStdHandle(which: u32) -> *mut core::ffi::c_void;
    fn SetStdHandle(which: u32, handle: *mut core::ffi::c_void) -> i32;
}

/// Until when (ms since the epoch) `swallow_ctrl_c` eats a Ctrl-C: ctrl_c is attached to the server's console when it
/// sends one, and the event reaches this process too (the default handler would end it). A handler, not
/// `SetConsoleCtrlHandler(NULL, TRUE)`: that ignore flag is inherited by every process started meanwhile, and a
/// server started by another task in that moment would never react to Ctrl-C.
#[cfg(windows)]
static SWALLOW_UNTIL: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

#[cfg(windows)]
fn now_ms() -> u64 {
    SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_millis() as u64).unwrap_or(0)
}

/// A Ctrl-C this process sends to a server's console is on its way (it reaches this process too): a console
/// program's own Ctrl-C handler (kilnctl supervise) ignores it.
#[cfg(windows)]
pub(super) fn swallowing_ctrl_c() -> bool {
    now_ms() < SWALLOW_UNTIL.load(std::sync::atomic::Ordering::SeqCst)
}

#[cfg(windows)]
unsafe extern "system" fn swallow_ctrl_c(event: u32) -> i32 {
    (event == 0 && now_ms() < SWALLOW_UNTIL.load(std::sync::atomic::Ordering::SeqCst)) as i32
}

/// The program that sends a Ctrl-C for this process: `<helper> --kiln-ctrl-c <pid>`. The launcher sets itself
/// (`set_ctrl_c_helper`), so it never attaches to a server's console: in-process, the Ctrl-C it sends also reached the
/// launcher, whose default handler ended it (exit 0xC000013A on every Stop of a Windows server, 0.2.0-dev.11).
pub const CTRL_C_HELPER_ARG: &str = "--kiln-ctrl-c";

#[cfg(windows)]
static CTRL_C_HELPER: std::sync::OnceLock<std::path::PathBuf> = std::sync::OnceLock::new();

/// Makes `ctrl_c` send through `exe --kiln-ctrl-c <pid>` (a GUI program calls this with its own path).
pub fn set_ctrl_c_helper(exe: std::path::PathBuf) {
    #[cfg(windows)]
    let _ = CTRL_C_HELPER.set(exe);
    #[cfg(not(windows))]
    let _ = exe;
}

/// The helper's whole job, in its own short-lived process: attach to `pid`'s console, ignore Ctrl-C here (this
/// process starts nothing, so the inherited ignore flag goes nowhere), signal the console, detach. Exit 0 = sent,
/// 2 = cannot attach, 3 = sending failed.
#[cfg(windows)]
pub fn ctrl_c_helper_main(pid: u32) -> i32 {
    const CTRL_C_EVENT: u32 = 0;
    // SAFETY: plain kernel32 calls in a process that does nothing else.
    unsafe {
        FreeConsole();
        if AttachConsole(pid) == 0 {
            return 2;
        }
        SetConsoleCtrlHandler(None, 1);
        let sent = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
        std::thread::sleep(Duration::from_millis(300));
        FreeConsole();
        if sent == 0 { 3 } else { 0 }
    }
}

#[cfg(not(windows))]
pub fn ctrl_c_helper_main(pid: u32) -> i32 {
    let _ = pid;
    1
}

#[cfg(windows)]
fn ctrl_c_via_helper(exe: &Path, pid: u32) -> Result<()> {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let mut child = crate::hostenv::command(exe)
        .arg(CTRL_C_HELPER_ARG)
        .arg(pid.to_string())
        .stdin(std::process::Stdio::null())
        .stdout(std::process::Stdio::null())
        .stderr(std::process::Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|e| Error::new(ErrorCode::Io, format!("starting the Ctrl-C helper {}: {e}", exe.display())))?;
    let t0 = Instant::now();
    loop {
        if let Some(st) = child.try_wait().map_err(|e| Error::new(ErrorCode::Io, format!("Ctrl-C helper: {e}")))? {
            return match st.code() {
                Some(0) => Ok(()),
                Some(2) => Err(Error::new(ErrorCode::Unsupported, format!("cannot attach to the console of pid {pid}"))),
                c => Err(Error::new(ErrorCode::Io, format!("Ctrl-C to pid {pid} failed (helper exit {c:?})"))),
            };
        }
        if t0.elapsed() > Duration::from_secs(10) {
            let _ = child.kill();
            return Err(Error::new(ErrorCode::Timeout, "the Ctrl-C helper did not finish in 10 s"));
        }
        std::thread::sleep(Duration::from_millis(50));
    }
}

/// Sends Ctrl-C to the console of `pid` (a server started with CREATE_NO_WINDOW has its own). With a helper set
/// (`set_ctrl_c_helper`: the launcher), a helper process does it. Otherwise (kilnctl, a console program): attach to it, swallow
/// the Ctrl-C in this process (`swallow_ctrl_c`), signal the whole console (group 0), detach. One at a time: the console a process
/// is attached to is process-wide. The caller's standard handles are put back afterwards (AttachConsole rebinds them
/// to the attached console and FreeConsole closes those: a redirected stdout would go dead), and a caller that had a
/// console of its own re-attaches to its parent's (the launcher, a GUI program, has none).
#[cfg(windows)]
pub fn ctrl_c(pid: u32) -> Result<()> {
    if let Some(exe) = CTRL_C_HELPER.get() {
        return ctrl_c_via_helper(exe, pid);
    }
    static ONE: std::sync::Mutex<()> = std::sync::Mutex::new(());
    let _g = ONE.lock().unwrap_or_else(|e| e.into_inner());
    const CTRL_C_EVENT: u32 = 0;
    const STD: [u32; 3] = [-10i32 as u32, -11i32 as u32, -12i32 as u32]; // input, output, error
    const ATTACH_PARENT_PROCESS: u32 = u32::MAX;
    static HANDLER: std::sync::Once = std::sync::Once::new();
    use windows_sys::Win32::Foundation::{GENERIC_READ, GENERIC_WRITE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_TYPE_CHAR, GetFileType, OPEN_EXISTING};
    // SAFETY: plain kernel32 calls; the standard handles are restored before returning; the handler is a static
    // function that only reads an atomic.
    unsafe {
        HANDLER.call_once(|| {
            SetConsoleCtrlHandler(Some(swallow_ctrl_c), 1);
        });
        let saved = STD.map(|w| GetStdHandle(w));
        // console handles die with FreeConsole: those are opened again on the console we go back to (CONIN$,
        // CONOUT$); redirected ones (files, pipes) are put back as they were
        let on_console = saved.map(|h| !h.is_null() && h != INVALID_HANDLE_VALUE && GetFileType(h) == FILE_TYPE_CHAR);
        let had_console = GetConsoleCP() != 0;
        let restore = |saved: &[*mut core::ffi::c_void; 3]| {
            let back = had_console && AttachConsole(ATTACH_PARENT_PROCESS) != 0;
            for ((w, h), console) in STD.iter().zip(saved).zip(on_console) {
                if console && back {
                    let name: Vec<u16> = if *w == STD[0] { "CONIN$" } else { "CONOUT$" }.encode_utf16().chain([0]).collect();
                    let fresh = CreateFileW(name.as_ptr(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        std::ptr::null(), OPEN_EXISTING, 0, std::ptr::null_mut());
                    if fresh != INVALID_HANDLE_VALUE {
                        SetStdHandle(*w, fresh);
                        continue;
                    }
                }
                SetStdHandle(*w, *h);
            }
        };
        FreeConsole();
        if AttachConsole(pid) == 0 {
            let err = std::io::Error::last_os_error();
            restore(&saved);
            return Err(Error::new(ErrorCode::Unsupported, format!("cannot attach to the console of pid {pid}: {err}")));
        }
        SWALLOW_UNTIL.store(now_ms() + 5_000, std::sync::atomic::Ordering::SeqCst);
        let sent = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
        let err = std::io::Error::last_os_error();
        // the event reaches every attached process on a new thread, this one too: stay attached a moment
        std::thread::sleep(Duration::from_millis(300));
        FreeConsole();
        restore(&saved);
        if sent == 0 {
            return Err(Error::new(ErrorCode::Io, format!("Ctrl-C to pid {pid} failed: {err}")));
        }
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn ctrl_c(pid: u32) -> Result<()> {
    let _ = pid;
    Err(Error::new(ErrorCode::Unsupported, "Ctrl-C into a console is for Windows servers (SIGINT elsewhere)"))
}

pub fn restart(instance: &ServerInstance, progress: &mut dyn Progress) -> Result<ServerStatus> {
    progress.stage("stopping");
    stop(instance, &mut super::instance::Scaled { inner: progress, from: 0.0, to: 0.4 })?;
    start(instance, &mut super::instance::Scaled { inner: progress, from: 0.4, to: 1.0 })
}

/// `wineboot -i` + the null display driver, as `kilnctl prefix` does.
#[cfg(all(unix, feature = "server"))]
pub fn make_prefix(inst: &super::instance::Instance) -> Result<()> {
    let runner = crate::wine::resolve(&inst.wine, &crate::util::home())?;
    if let Some(parent) = inst.prefix.parent() {
        std::fs::create_dir_all(parent)?;
    }
    crate::util::run_status(headless(&mut runner.command(inst)).args(["wineboot", "-i"]).stdin(std::process::Stdio::null()), "wineboot -i")?;
    crate::util::run_status(
        headless(&mut runner.command(inst))
            .args(["reg", "add", "HKCU\\Software\\Wine\\Drivers", "/v", "Graphics", "/d", "null", "/f"])
            .stdin(std::process::Stdio::null()),
        "wine reg add (Graphics=null)",
    )?;
    wineserver_wait(&runner, inst, Duration::from_secs(60))
}

#[allow(dead_code)]
fn _unused(_: &Path) {}

// ---- the foreground runner (Unix only) -----------------------
// - `wine ./enshrouded_server.exe` in the server folder, own process group, stdin /dev/null.
// - SIGINT, SIGTERM and SIGHUP become one SIGINT to the server process (the game saves and exits on Ctrl-C).
// - After the launcher exits: wait for the server process, then `wineserver -w`; exit with the launcher's status, or
//   with 75 when Kiln.Admin asked for a restart (restart.json; docs/kiln/launcher/admin-protocol.md, "Restart").

/// What `kilnctl run` exits with when the server stopped because Kiln.Admin's `server_restart` asked for it
/// (EX_TEMPFAIL). kiln@.service lists it in `SuccessExitStatus=` (a clean exit, no failed state) and
/// `RestartForceExitStatus=`, so the unit starts the server again.
pub const RESTART_EXIT_CODE: i32 = 75;

/// `<server>/kiln/data/kiln-admin/restart.json`: Kiln.Admin writes it right before it raises the server's stop for a
/// restart (`{format: 1, runId, pid, at, by, message}`).
pub fn restart_marker(server_dir: &Path) -> PathBuf {
    server_dir.join("kiln").join("data").join("kiln-admin").join("restart.json")
}

/// Takes the restart marker after a run: it is deleted whatever it says, and it asks for a restart (Some(who asked))
/// only when its `runId` is this run's and the file was written after the run started. A marker of another run (an
/// earlier server, a copied folder) is stale: a later normal stop must never turn into a restart.
pub fn take_restart(server_dir: &Path, run_id: &str, started: SystemTime) -> Option<String> {
    take_restart_request(server_dir, run_id, started).map(|r| r.by)
}

/// A restart this run's marker asked for: who asked, and (0.2.0-dev.31.31) whether the game is to be updated with
/// SteamCMD before the start (`"update": true`, server_restart's `update`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RestartRequest {
    pub by: String,
    pub update: bool,
}

/// [`take_restart`] with the whole request.
pub fn take_restart_request(server_dir: &Path, run_id: &str, started: SystemTime) -> Option<RestartRequest> {
    let p = restart_marker(server_dir);
    let bytes = std::fs::read(&p).ok()?;
    let written = std::fs::metadata(&p).and_then(|m| m.modified()).ok();
    let _ = std::fs::remove_file(&p);
    let v: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
    let ours = v.get("runId").and_then(|r| r.as_str()) == Some(run_id);
    // a second of slack for file systems that keep coarse times
    let fresh = written.is_some_and(|w| w + Duration::from_secs(1) >= started);
    (ours && fresh).then(|| RestartRequest {
        by: v.get("by").and_then(|b| b.as_str()).unwrap_or("Kiln.Admin").to_string(),
        update: v.get("update").and_then(|u| u.as_bool()).unwrap_or(false),
    })
}

/// True when this process is a systemd unit's main process (kiln@.service's `kilnctl run`): `SYSTEMD_EXEC_PID` is our
/// pid (systemd 248+), else `INVOCATION_ID` is set. Kiln.Admin then reports restarts as supported.
pub fn systemd_main_process(exec_pid: Option<&str>, invocation_id: Option<&str>, me: u32) -> bool {
    match exec_pid {
        Some(p) => p.trim().parse::<u32>().ok() == Some(me),
        None => invocation_id.is_some_and(|v| !v.trim().is_empty()),
    }
}

/// An id for one `kilnctl run` (`KILN_RUN_ID` in the server's environment; Kiln.Admin copies it into restart.json).
pub fn new_run_id(name: &str) -> String {
    use sha2::{Digest, Sha256};
    let now = SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default();
    let h = Sha256::digest(format!("{name}\n{}\n{}\n{:?}", std::process::id(), now.as_nanos(), Instant::now()).as_bytes());
    h.iter().take(16).map(|b| format!("{b:02x}")).collect()
}

#[cfg(unix)]
pub use unix_runner::*;

#[cfg(unix)]
mod unix_runner {
    use super::super::instance::Instance;
    use super::super::procs;
    use super::super::save_proof::{self, End, Watch};
    use crate::util;
    use crate::wine::{self, Runner};
    use crate::{Error, ErrorCode, Result};
    use std::os::unix::process::{CommandExt, ExitStatusExt};
    use std::process::{Child, ExitStatus, Stdio};
    use std::sync::atomic::{AtomicI32, Ordering};
    use std::time::{Duration, Instant, SystemTime};

    static PENDING: AtomicI32 = AtomicI32::new(0);

    extern "C" fn on_signal(sig: libc::c_int) {
        PENDING.store(sig, Ordering::SeqCst);
    }

    fn install_handlers() {
        for sig in [libc::SIGINT, libc::SIGTERM, libc::SIGHUP] {
            // SAFETY: the handler only stores into an atomic, which is async-signal-safe.
            unsafe {
                let mut sa: libc::sigaction = std::mem::zeroed();
                sa.sa_sigaction = on_signal as extern "C" fn(libc::c_int) as libc::sighandler_t;
                libc::sigemptyset(&mut sa.sa_mask);
                sa.sa_flags = libc::SA_RESTART;
                libc::sigaction(sig, &sa, std::ptr::null_mut());
            }
        }
    }

    pub fn signame(sig: i32) -> String {
        match sig {
            libc::SIGINT => "SIGINT".into(),
            libc::SIGTERM => "SIGTERM".into(),
            libc::SIGHUP => "SIGHUP".into(),
            libc::SIGKILL => "SIGKILL".into(),
            n => format!("signal {n}"),
        }
    }

    /// Shell-style exit code: the code, or 128 + signal.
    pub fn exit_code(st: ExitStatus) -> i32 {
        st.code().or_else(|| st.signal().map(|s| 128 + s)).unwrap_or(1)
    }

    fn log(msg: impl AsRef<str>) {
        eprintln!("kilnctl: {}", msg.as_ref());
    }

    /// `wineserver -w` for the instance's prefix, bounded: on timeout `wineserver -k`, unless a server runs in it (the caller's
    /// has ended, so somebody started that one meanwhile).
    pub fn wineserver_wait(runner: &Runner, inst: &Instance, timeout: Duration) -> Result<()> {
        let mut child = runner
            .wineserver(inst)
            .arg("-w")
            .stdin(Stdio::null())
            .spawn()
            .map_err(|e| Error::new(ErrorCode::Io, format!("starting wineserver -w: {e}")))?;
        let t0 = Instant::now();
        loop {
            if child.try_wait()?.is_some() {
                return Ok(());
            }
            if t0.elapsed() >= timeout {
                let _ = child.kill();
                let _ = child.wait();
                let did = match procs::find_server(&inst.prefix) {
                    Some(p) => format!("left it alone: another server (pid {p}) runs in the prefix"),
                    None => {
                        let _ = runner.wineserver(inst).arg("-k").status();
                        "ran wineserver -k".into()
                    }
                };
                return Err(Error::new(ErrorCode::Timeout, format!("wineserver -w still waiting after {} s; {did}", timeout.as_secs())));
            }
            std::thread::sleep(Duration::from_millis(200));
        }
    }

    /// Before a start: the wineserver of an earlier run (a crash, a killed kilnctl) ends by itself seconds after the last
    /// program in the prefix. Joining one with the other fsync setting (an older Kiln's) would keep the server slow, so
    /// this waits for its end. One that stays belongs to a program that still runs, and `wineserver -k` would end that
    /// program too, without its save: never done here. The server then joins it with its setting ([`Runner::command`]).
    pub(super) fn wait_for_old_wineserver(prefix: &std::path::Path, want: Option<&str>, name: &str, wait: Duration) -> Result<()> {
        use crate::wine_sync::{fsync_on, joined};
        let other = || joined(prefix).filter(|j| j.has_fsync != fsync_on(want));
        let Some(old) = other() else { return Ok(()) };
        log(format!("wineserver pid {} of an earlier run is still there, with another fsync setting: waiting for its end", old.pid));
        let t0 = Instant::now();
        while other().is_some() {
            if let Some(p) = procs::find_server(prefix) {
                return Err(Error::new(ErrorCode::Conflict, format!("{name} is already running (pid {p})")));
            }
            if t0.elapsed() >= wait {
                let by = procs::programs_in(prefix);
                log(format!(
                    "wineserver pid {} stays{}; the server joins it, so it runs {} fsync too. To change that, end what else runs in {} and restart the server",
                    old.pid,
                    if by.is_empty() { String::new() } else { format!(" for {}", by.join(", ")) },
                    if old.has_fsync { "with" } else { "without" },
                    prefix.display()
                ));
                break;
            }
            std::thread::sleep(Duration::from_millis(200));
        }
        Ok(())
    }

    fn spawn(runner: &Runner, inst: &Instance) -> Result<Child> {
        let mut cmd = runner.command(inst);
        super::headless(&mut cmd);
        cmd.arg(format!("./{}", super::super::game::EXE)).current_dir(&inst.dir).stdin(Stdio::null()).process_group(0);
        // SAFETY: only async-signal-safe calls between fork and exec. The launcher runs in its own process group so a
        // terminal's Ctrl-C reaches the server once (through us); SIGTTOU is ignored so Wine touching the terminal from
        // the background cannot stop it.
        unsafe {
            cmd.pre_exec(|| {
                libc::signal(libc::SIGTTOU, libc::SIG_IGN);
                Ok(())
            });
        }
        cmd.spawn().map_err(|e| Error::new(ErrorCode::Io, format!("starting {}: {e}", runner.wine.display())))
    }

    /// `kilnctl run`: the server in the foreground, the way systemd runs it (module docs). Returns the launcher's exit
    /// code.
    pub fn run_foreground(inst: &Instance) -> Result<i32> {
        run_foreground_via(None, inst, &mut |runner, inst| spawn(runner, inst))
    }

    /// [`run_foreground`] with the data folder (None: located when the start needs it) and what starts Wine (tests pass a
    /// fake runner). A folder whose kiln.json asks for Kiln's interpreter has its active profile written again first, and
    /// every warning goes to the log (stderr, the journal under systemd) before Wine starts (super::prepare_local).
    pub fn run_foreground_via(dirs: Option<&crate::paths::DataDirs>, inst: &Instance,
                              spawn: &mut dyn FnMut(&Runner, &Instance) -> Result<Child>) -> Result<i32> {
        run_foreground_with(dirs, inst, spawn, super::systemd_main_process(
            std::env::var("SYSTEMD_EXEC_PID").ok().as_deref(), std::env::var("INVOCATION_ID").ok().as_deref(), std::process::id()))
    }

    /// [`run_foreground_via`], told whether a systemd unit runs it (then `KILN_RESTART=kilnctl` for Kiln.Admin).
    pub fn run_foreground_with(dirs: Option<&crate::paths::DataDirs>, inst: &Instance,
                               spawn: &mut dyn FnMut(&Runner, &Instance) -> Result<Child>, unit: bool) -> Result<i32> {
        crate::proc::check_local_programs()?;
        let runner = wine::resolve(&inst.wine, &util::home())?;
        let operation = super::lock_operation(&inst.dir)?;
        if let Some(p) = procs::find_server(&inst.prefix) {
            return Err(Error::new(ErrorCode::Conflict, format!("{} is already running (pid {p})", inst.name)));
        }
        if let Some(p) = procs::servers_in_dir(&inst.dir).first() {
            return Err(Error::new(ErrorCode::Conflict, format!("a server with another prefix runs in {} (pid {p})", inst.dir.display())));
        }
        if !inst.exe().exists() {
            return Err(Error::not_found(format!("{} missing (kilnctl install {})", inst.exe().display(), inst.name)));
        }
        // An install stopped in this folder and could not put every file back, or the program installing was closed
        // meanwhile (install::half_refusal): kilnctl start, the systemd unit and its restarts, the control port, the Docker
        // image and a start over SSH all come here, so none loads a world with half of one Kiln and half of another (it can
        // lose its mods' blocks and items at its next save). Nothing is started; kilnctl exits 1, which the unit does not
        // restart (RestartPreventExitStatus) and the Docker image takes as a refusal. A start without Kiln (KILN_DISABLE=1,
        // the Docker image's KILN_ENABLE=false: the proxy loads nothing) goes on, as the launcher's Vanilla start does.
        if let Some(mut e) = crate::install::half_refusal(&inst.dir)
            && inst.env.get("KILN_DISABLE").map(String::as_str) != Some("1")
        {
            e.message = format!("Kiln is only partly installed in {}: an install stopped before it finished and could not put every \
                file back, or the program installing it was closed meanwhile. Install Kiln there again (kilnctl deploy {} --bundle \
                <kiln-runtime zip>, or Repair in the Kiln Launcher; an up-to-date Docker image does it at its next start), then \
                start again. Nothing was started.", inst.dir.display(), inst.name);
            return Err(e);
        }
        // user group rights an older Kiln wrote under keys the game does not read: moved before the game reads the file
        if let Some(line) = super::super::settings::repair_legacy_rights(&inst.dir.join(super::super::game::CONFIG)) {
            log(line);
        }
        // (0.2.0-dev.32.9) a world loaded without Kiln's mods loses their blocks and items at its next save: backed up
        // first (an error ends this run before Wine starts; kilnctl exits 1, which the unit does not restart)
        let save = super::save_dir(&super::super::instance::from_kilnctl(inst))?;
        if let Some(line) = super::super::backup::before_start(&inst.dir, &save, &inst.backup_dir, &inst.name)? {
            log(line);
        }
        install_handlers();
        let instance = super::super::instance::from_kilnctl(inst);
        // the interpreter's lock is held until Wine was started
        let prepared = super::prepare_local(dirs, &inst.dir)?;
        for n in prepared.as_ref().map(|h| h.lines()).unwrap_or_default() {
            log(n);
        }
        struct Journal;
        impl crate::task::Progress for Journal {
            fn report(&mut self, _: Option<f32>, message: &str) { log(message); }
            fn canceled(&self) -> bool { PENDING.load(Ordering::SeqCst) != 0 }
        }
        let disabled = inst.env.get("KILN_DISABLE").is_some_and(|s| s == "1");
        super::super::autocook::prepare(dirs, &instance, disabled, prepared.is_some(), &mut Journal, false)?;
        if super::scan(&instance).is_some() {
            return Err(Error::new(ErrorCode::Conflict, "the server started while its mods were being prepared"));
        }
        std::fs::create_dir_all(inst.dir.join("logs")).ok();
        // this run's id, and whether a stop for a restart comes back (Kiln.Admin's server_restart; restart.json)
        let run_id = super::new_run_id(&inst.name);
        let started = SystemTime::now();
        let _ = std::fs::remove_file(super::restart_marker(&inst.dir));  // an earlier run's
        save_proof::clear_note(&inst.run_log());
        let log_rel = super::super::game::read_config(&inst.server_json()).map(|c| c.log_dir).unwrap_or_else(|_| "./logs".into());
        let game_log = super::super::game::host_path(&inst.dir, &inst.prefix, &log_rel).join(super::super::game::LOG);
        let mut watch = Watch::new(&inst.dir, save, game_log.clone());
        let mut launched = inst.clone();
        launched.env.insert("KILN_RUN_ID".into(), run_id.clone());
        // (0.2.0-dev.33.3) the control port's TCP port, for Kiln (control-port.md section 9)
        if let Some(p) = inst.control_port {
            launched.env.insert("KILN_CONTROL_PORT".into(), p.to_string());
        }
        if unit {
            launched.env.insert("KILN_RESTART".into(), "kilnctl".into());
            // (0.2.0-dev.31.31) for admin tools: systemd and kilnctl run supervise this run (supervisor-state.json)
            let (cfg, cfg_err) = super::super::supervise::SupervisorConfig::read(&inst.dir);
            super::super::supervise::write_kilnctl_started(&inst.dir, &run_id, &cfg, cfg_err.as_deref());
        }
        wait_for_old_wineserver(&inst.prefix, wine::effective(inst, crate::wine_sync::FSYNC_ENV).as_deref(), &inst.name, super::OLD_WINESERVER_WAIT)?;
        if PENDING.load(Ordering::SeqCst) != 0 {
            return Err(Error::new(ErrorCode::Canceled, "server start canceled before Wine"));
        }
        log(format!(
            "starting {}: {} ./{} in {} (prefix {}, UDP {}, wine {})",
            inst.name,
            runner.wine.display(),
            super::super::game::EXE,
            inst.dir.display(),
            inst.prefix.display(),
            inst.query_port,
            runner.label
        ));
        log(crate::wine_sync::expected(&runner, inst).text());
        let spawned = spawn(&runner, &launched);
        drop(prepared);
        drop(operation);
        let mut child = spawned?;
        let t_start = Instant::now();
        let mut server: Option<u32> = None;
        let mut stop_at: Option<Instant> = None;
        let mut forwarded = false;
        let mut fallback = false;
        // a server that hangs after its save is ended (save_proof.rs), here or by `kilnctl stop` or the launcher, whose note
        // says so
        let mut hung: Option<save_proof::Saved> = None;
        let note = || save_proof::read_note(&inst.run_log(), &game_log).map(|n| n.save);
        let end_hung = |p: u32, save: &save_proof::Saved| {
            log(format!("server pid {p} hangs after its save; SIGKILL"));
            save_proof::write_note(&inst.run_log(), save);
            let _ = procs::signal(p, libc::SIGKILL);
        };
        // since when the server is gone while Wine's launcher stays, whether its save is proven, and whether Wine's own
        // server process was seen to be gone too: the launcher waits for that one for ever then
        let mut gone: Option<(Instant, bool, bool)> = None;
        let mut launcher_ended = false;
        let status = loop {
            if let Some(st) = child.try_wait()? {
                break st;
            }
            if hung.is_none() && let Some(p) = server.filter(|&p| procs::alive(p)) {
                let late = stop_at.is_some_and(|t| t.elapsed() >= inst.stop_timeout);
                hung = watch.poll(p, late).filter(|_| procs::alive(p));
                if let Some(save) = &hung {
                    end_hung(p, save);
                }
            }
            if let Some(p) = server.filter(|&p| !procs::alive(p)) {
                let (since, _, no_wineserver) = gone.get_or_insert_with(|| {
                    // now: a next start replaces the logs and the note
                    watch.look(p);
                    hung = hung.take().or_else(note);
                    (Instant::now(), watch.proven().is_some(), false)
                });
                *no_wineserver |= procs::wineserver(&inst.prefix).is_none();
                let patience = if *no_wineserver { 2 } else if hung.is_some() { 10 } else { u64::MAX };
                if since.elapsed().as_secs() >= patience {
                    log(format!("the server is gone, but Wine's launcher (pid {}) still waits for Wine's own server process; SIGKILL", child.id()));
                    let _ = child.kill();
                    launcher_ended = true;
                    break child.wait()?;
                }
            } else {
                gone = None;
            }
            if !server.is_some_and(procs::alive) {
                // this run's only: another run in the prefix has its own `kilnctl run`
                let ours = |p: &u32| procs::env_value(*p, "KILN_RUN_ID").is_none_or(|id| id == run_id);
                let found = procs::find_servers(&inst.prefix).into_iter().find(ours);
                if let Some(p) = found
                    && server != Some(p)
                {
                    log(format!("server pid {p} ({:.1} s after launch)", t_start.elapsed().as_secs_f64()));
                }
                server = found.or(server);
            }
            let sig = PENDING.swap(0, Ordering::SeqCst);
            if sig != 0 {
                if stop_at.is_none() {
                    stop_at = Some(Instant::now());
                    log(format!("{} received: stopping {} (the server saves, then exits)", signame(sig), inst.name));
                } else {
                    log(format!("{} received again: already stopping, waiting for the save", signame(sig)));
                }
            }
            if let Some(t0) = stop_at
                && !forwarded
            {
                match server.filter(|&p| procs::alive(p)) {
                    Some(p) => {
                        match procs::signal(p, libc::SIGINT) {
                            Ok(()) => log(format!("SIGINT -> server pid {p}")),
                            Err(e) => log(format!("SIGINT -> server pid {p} failed: {e}")),
                        }
                        forwarded = true;
                    }
                    None if !fallback && t0.elapsed() > Duration::from_secs(10) => {
                        // No server process appeared (still booting Wine): interrupt the launcher instead.
                        log("no server process yet; SIGINT -> launcher process group");
                        // SAFETY: plain syscall; negative pid = process group.
                        unsafe { libc::kill(-(child.id() as libc::pid_t), libc::SIGINT) };
                        fallback = true;
                    }
                    None => {}
                }
            }
            std::thread::sleep(Duration::from_millis(200));
        };
        if let Some(p) = server
            && procs::alive(p)
        {
            log(format!("launcher exited; waiting up to {} s for server pid {p}", inst.stop_timeout.as_secs()));
            match save_proof::wait_end(p, &|| procs::alive(p), &mut watch, inst.stop_timeout) {
                End::Itself => {}
                End::Hung(save) | End::Late(Some(save)) => {
                    end_hung(p, &save);
                    hung = Some(save);
                }
                End::Late(None) => {
                    log(format!("server pid {p} still running; SIGKILL"));
                    let _ = procs::signal(p, libc::SIGKILL);
                }
            }
        }
        hung = hung.or_else(note);
        if let Err(e) = wineserver_wait(&runner, inst, Duration::from_secs(30)) {
            log(format!("{e:#}"));
        }
        if let Some(save) = &hung {
            log(format!("{}: {}", inst.name, save.hung_text()));
        }
        if hung.is_some() || launcher_ended {
            let left = procs::end_wine_leftovers(&inst.prefix, &run_id);
            if !left.is_empty() {
                log(format!("ended what Wine left without its server process: {}", left.join(", ")));
            }
        }
        // a save on disk is a clean stop: systemd and restart scripts must not read it as a crash. A launcher that had to be
        // ended says nothing about its server, so the save decides there too
        let saved = hung.is_some() || launcher_ended && gone.is_some_and(|(_, proven, _)| proven);
        let code = if saved { 0 } else { exit_code(status) };
        log(format!(
            "{} exited after {} ({}{})",
            inst.name,
            util::human_duration(t_start.elapsed()),
            status,
            stop_at.map(|t| format!(", {:.1} s after the stop request", t.elapsed().as_secs_f64())).unwrap_or_default()
        ));
        let request = super::take_restart_request(&inst.dir, &run_id, started);
        let (cfg, cfg_err) = super::super::supervise::SupervisorConfig::read(&inst.dir);
        let mut last_update = None;
        let out = match request {
            Some(r) if code == 0 => {
                // (0.2.0-dev.31.31) the update before the restart: asked by the request or by supervisor.json
                if r.update || cfg.update_on_restart {
                    log("SteamCMD update before the restart (app_update, no validate)".to_string());
                    let res = super::super::steamcmd::update_quick(&inst.dir, &mut |l: &str| {
                        if !l.trim().is_empty() {
                            log(format!("  {}", l.trim()));
                        }
                    });
                    let o = super::super::supervise::update_outcome(util::now_unix(), &res);
                    log(format!("SteamCMD: {}", o.message));
                    last_update = Some(o);
                }
                log(format!("{} stopped for a restart ({} asked through Kiln.Admin): exit {} so its unit starts it again",
                    inst.name, r.by, super::RESTART_EXIT_CODE));
                super::RESTART_EXIT_CODE
            }
            Some(r) => {
                log(format!("{} asked for a restart, but the server exited {code}: passing that on", r.by));
                code
            }
            None => code,
        };
        if unit {
            super::super::supervise::write_kilnctl_state(&inst.dir, &run_id, out == super::RESTART_EXIT_CODE, code, &cfg,
                cfg_err.as_deref(), last_update);
        }
        Ok(out)
    }
}

#[cfg(test)]
mod installed_tests {
    use super::{installed_kiln, local_build};

    #[test]
    fn local_build_is_unknown_without_a_records_folder() {
        let dir = std::env::temp_dir().join(format!("km-server-build-unknown-{}", crate::util::uuid_v4().unwrap()));
        std::fs::create_dir(&dir).unwrap();
        // Fixture bytes only: never a runnable executable.
        std::fs::write(dir.join(super::super::game::EXE), b"fixture build without records").unwrap();
        let unknown = local_build(&dir);
        std::fs::create_dir_all(dir.join("kiln/sigdb/builds/server")).unwrap();
        let unverified = local_build(&dir);
        std::fs::remove_dir_all(&dir).unwrap();
        assert!(unknown.is_none(), "a missing records folder is unknown, not unverified: {unknown:?}");
        assert!(!unverified.unwrap().known, "an existing records folder without a matching record is unverified");
    }

    #[test]
    fn local_build_checks_the_exe_now_not_the_previous_boot() {
        let dir = std::env::temp_dir().join(format!("km-server-build-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("kiln/sigdb/builds/server")).unwrap();
        assert!(local_build(&dir).is_none());
        // Fixture bytes only: never a runnable executable.
        let exe = dir.join(super::super::game::EXE);
        std::fs::write(&exe, b"old fixture build").unwrap();
        let sha = crate::filecache::sha256(&exe).unwrap();
        std::fs::write(dir.join(format!("kiln/sigdb/builds/server/{sha}.json")),
            serde_json::json!({"sha256":sha,"side":"server","verified":true}).to_string()).unwrap();
        assert!(local_build(&dir).unwrap().known);
        std::fs::write(&exe, b"a different fixture build after an update").unwrap();
        assert!(!local_build(&dir).unwrap().known);
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn kiln_in_a_server_folder_from_the_receipt_or_the_proxy() {
        let dir = std::env::temp_dir().join(format!("km-installed-kiln-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("kiln")).unwrap();
        assert_eq!(installed_kiln(&dir), None, "an empty folder");
        // another proxy is no Kiln
        let emf = crate::pe::build_test_dll(&["DirectInput8Create", "emf_loader_identity"], b"EMF loader");
        std::fs::write(dir.join("dinput8.dll"), emf).unwrap();
        assert_eq!(installed_kiln(&dir), None, "EMF's proxy");
        // a Kiln proxy put there by a deploy script, without a receipt
        let kiln = crate::pe::build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev+20261106\0");
        std::fs::write(dir.join("dinput8.dll"), kiln).unwrap();
        assert_eq!(installed_kiln(&dir).as_deref(), Some("0.2.0-dev+20261106"));
        // the installer's receipt wins
        let receipt = serde_json::json!({
            "format": 1, "installId": "4b8e2c1a-0000-4000-8000-000000000001", "installed": "2026-11-06T12:00:00Z",
            "runtime": { "version": "0.2.1+20261106.0d9662b", "components": ["core", "admin"] }, "side": "server", "files": [],
        });
        std::fs::write(dir.join("kiln/.install.json"), receipt.to_string()).unwrap();
        assert_eq!(installed_kiln(&dir).as_deref(), Some("0.2.1+20261106.0d9662b"));
        let _ = std::fs::remove_dir_all(&dir);
    }
}

#[cfg(all(test, unix, feature = "server"))]
mod restart_tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use std::time::{Duration, SystemTime};

    fn temp(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("km-restart-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    fn mark(dir: &Path, run_id: &str) {
        let p = restart_marker(dir);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        let v = serde_json::json!({"format": 1, "runId": run_id, "pid": 32, "at": "2026-11-23T16:00:00Z", "by": "web:alice"});
        std::fs::write(p, v.to_string()).unwrap();
    }

    #[test]
    fn a_marker_of_this_run_asks_for_a_restart_once() {
        let dir = temp("ours");
        let started = SystemTime::now() - Duration::from_secs(5);
        assert_eq!(take_restart(&dir, "run-1", started), None, "no marker");
        mark(&dir, "run-1");
        assert_eq!(take_restart(&dir, "run-1", started).as_deref(), Some("web:alice"));
        assert!(!restart_marker(&dir).exists(), "taken");
        assert_eq!(take_restart(&dir, "run-1", started), None, "once");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_stale_marker_is_deleted_and_never_restarts() {
        let dir = temp("stale");
        // another run's
        mark(&dir, "run-0");
        assert_eq!(take_restart(&dir, "run-1", SystemTime::now() - Duration::from_secs(5)), None);
        assert!(!restart_marker(&dir).exists(), "deleted anyway");
        // ours by id, but written before this run started (a copied folder, a clock that went back)
        mark(&dir, "run-1");
        let f = std::fs::File::options().write(true).open(restart_marker(&dir)).unwrap();
        f.set_modified(SystemTime::now() - Duration::from_secs(3600)).unwrap();
        drop(f);
        assert_eq!(take_restart(&dir, "run-1", SystemTime::now() - Duration::from_secs(60)), None);
        assert!(!restart_marker(&dir).exists());
        // not JSON
        std::fs::write(restart_marker(&dir), b"{").unwrap();
        assert_eq!(take_restart(&dir, "run-1", SystemTime::now() - Duration::from_secs(5)), None);
        assert!(!restart_marker(&dir).exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn only_a_systemd_units_main_process_says_restarts_come_back() {
        assert!(systemd_main_process(Some("4242"), Some("abc"), 4242));
        assert!(!systemd_main_process(Some("17"), Some("abc"), 4242), "a child of the unit's main process");
        assert!(systemd_main_process(None, Some("abc"), 4242), "systemd before 248");
        assert!(!systemd_main_process(None, None, 4242));
        assert!(!systemd_main_process(None, Some(" "), 4242));
        assert_ne!(new_run_id("a"), new_run_id("a"));
        assert_eq!(new_run_id("a").len(), 32);
    }

    /// A stand-in for Wine's wineserver of `prefix`: a process that holds the lock Wine finds it by, with or without the
    /// shared memory of fsync open.
    #[cfg(target_os = "linux")]
    struct FakeWineserver {
        child: std::process::Child,
        dir: PathBuf,
    }

    #[cfg(target_os = "linux")]
    impl FakeWineserver {
        fn start(prefix: &Path, fsync: bool, seconds: &str) -> Self {
            use std::os::unix::fs::{DirBuilderExt, MetadataExt};
            use std::os::unix::process::CommandExt;
            std::fs::create_dir_all(prefix).unwrap();
            let md = std::fs::metadata(prefix).unwrap();
            let dir = PathBuf::from(format!("/tmp/.wine-{}/server-{:x}-{:x}", unsafe { libc::getuid() }, md.dev(), md.ino()));
            std::fs::DirBuilder::new().recursive(true).mode(0o700).create(&dir).unwrap(); // Wine refuses any other mode
            let c = |p: PathBuf| std::ffi::CString::new(p.into_os_string().into_encoded_bytes()).unwrap();
            let (lock, shm) = (c(dir.join("lock")), c(dir.join("wine-test-fsync")));
            let mut cmd = std::process::Command::new("sleep");
            cmd.arg(seconds).env("WINEPREFIX", prefix);
            // SAFETY: only open and fcntl between fork and exec. The files stay open over the exec, and so does the lock.
            unsafe {
                cmd.pre_exec(move || {
                    let fd = libc::open(lock.as_ptr(), libc::O_RDWR | libc::O_CREAT, 0o600);
                    let mut l: libc::flock = std::mem::zeroed();
                    l.l_type = libc::F_WRLCK as libc::c_short;
                    l.l_len = 1;
                    if fd < 0 || libc::fcntl(fd, libc::F_SETLK, &l) != 0 || (fsync && libc::open(shm.as_ptr(), libc::O_RDWR | libc::O_CREAT, 0o600) < 0) {
                        return Err(std::io::Error::last_os_error());
                    }
                    Ok(())
                });
            }
            Self { child: cmd.spawn().unwrap(), dir }
        }
    }

    #[cfg(target_os = "linux")]
    impl Drop for FakeWineserver {
        fn drop(&mut self) {
            let _ = self.child.kill();
            let _ = self.child.wait();
            let _ = std::fs::remove_dir_all(&self.dir);
        }
    }

    /// Whatever runs in the prefix, a start ends nothing: it waits for a wineserver with the other fsync setting, and joins
    /// one that stays with that one's setting.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_start_never_ends_a_wineserver_and_joins_one_that_stays_with_its_setting() {
        use super::super::procs;
        let root = temp("old-wineserver");
        let inst = super::super::instance::Instance {
            name: "srv".into(),
            file: root.join("srv.toml"),
            dir: root.join("server"),
            prefix: root.join("pfx"),
            wine: crate::wine::WineSpec::Path(root.join("wine")),
            query_port: 15997,
            backup_dir: root.join("backups"),
            stop_timeout: Duration::from_secs(5),
            kiln: super::super::instance::Kiln {
                source: root.join("src"),
                build: root.join("out"),
                policy: Default::default(),
                policy_explicit: false,
                samples: false,
            },
            env: [("WINEFSYNC".to_string(), "1".to_string())].into(),
            steamcmd: None,
            control_port: None,
        };
        // no Wine call here ends anything: this one would leave a file behind
        let called = root.join("called");
        let runner = crate::wine::Runner { wine: root.join("wine"), wineserver: root.join("wineserver"), label: String::new() };
        std::fs::write(&runner.wineserver, format!("#!/bin/sh\ntouch '{}'\n", called.display())).unwrap();
        std::fs::set_permissions(&runner.wineserver, std::fs::Permissions::from_mode(0o755)).unwrap();
        let given = |inst: &super::super::instance::Instance| {
            let c = runner.command(inst);
            c.get_envs().find(|(k, _)| *k == "WINEFSYNC").and_then(|(_, v)| v).unwrap().to_string_lossy().into_owned()
        };
        let wait = |want: &str, ms: u64| {
            let t0 = Instant::now();
            unix_runner::wait_for_old_wineserver(&inst.prefix, Some(want), "srv", Duration::from_millis(ms)).unwrap();
            t0.elapsed()
        };
        let long = Duration::from_millis(400);
        std::fs::create_dir_all(&inst.prefix).unwrap();
        let other = FakeWineserver::start(&root.join("other"), false, "60");
        assert_eq!(procs::wineserver(&inst.prefix), None, "another prefix's is not ours");
        assert!(wait("1", 400) < long && given(&inst) == "1");

        // an older Kiln's, without fsync, held by something
        let ws = FakeWineserver::start(&inst.prefix, false, "60");
        assert_eq!(procs::wineserver(&inst.prefix), Some(ws.child.id()));
        std::os::unix::fs::symlink(&inst.prefix, root.join("link")).unwrap();
        assert_eq!(procs::wineserver(&root.join("link")), Some(ws.child.id()), "the same folder by another path");
        assert!(wait("1", 400) >= long, "waits for its end");
        assert!(procs::alive(ws.child.id()) && procs::alive(other.child.id()), "and ends nothing");
        assert_eq!(given(&inst), "0", "joins it with its setting");
        let line = crate::wine_sync::expected(&runner, &inst);
        assert!(line.slow() || matches!(line, crate::wine_sync::Sync::Ntsync), "and says so: {line:?}");
        assert!(wait("0", 400) < long, "the same setting: nothing to wait for");
        assert_eq!(procs::programs_in(&inst.prefix), [format!("sleep (pid {})", ws.child.id())]);
        drop(ws);

        // one with fsync, for a start that wants none
        let ws = FakeWineserver::start(&inst.prefix, true, "60");
        assert!(wait("1", 400) < long);
        assert!(wait("0", 400) >= long && procs::alive(ws.child.id()));
        let mut off = inst.clone();
        off.env.insert("WINEFSYNC".into(), "0".into());
        assert_eq!(given(&off), "1");
        drop(ws);

        // one that is on its way out
        let mut ws = FakeWineserver::start(&inst.prefix, false, "1");
        let reaper = std::thread::spawn(move || (ws.child.wait().unwrap(), ws));
        assert!(wait("1", 20_000) < Duration::from_secs(15));
        assert_eq!(given(&inst), "1", "the setting asked for");
        drop(reaper.join().unwrap());
        assert!(!called.exists(), "wineserver was never called");
        drop(other);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A program that waits as long as its Child is there, with the name /proc knows it by (its file's) and a prefix, like
    /// one of Wine's.
    #[cfg(target_os = "linux")]
    fn named(name: &str, root: &Path, prefix: &Path, run: &str) -> std::process::Child {
        let link = root.join(crate::util::uuid_v4().unwrap()).join(name);
        std::fs::create_dir_all(link.parent().unwrap()).unwrap();
        std::os::unix::fs::symlink("/bin/sh", &link).unwrap();
        let mut c = std::process::Command::new(link);
        c.args(["-c", "read x"]).stdin(std::process::Stdio::piped()).env("WINEPREFIX", prefix).env("KILN_RUN_ID", run);
        c.spawn().unwrap()
    }

    #[cfg(target_os = "linux")]
    fn instance(root: &Path, dir: &Path) -> super::super::instance::Instance {
        let bin = root.join("wine/bin");
        std::fs::create_dir_all(&bin).unwrap();
        std::fs::create_dir_all(root.join("pfx")).unwrap();
        for f in ["wine", "wineserver"] {
            std::fs::write(bin.join(f), b"#!/bin/sh\nexit 0\n").unwrap();
            std::fs::set_permissions(bin.join(f), std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        super::super::instance::Instance {
            name: format!("km-hung-{}", crate::util::uuid_v4().unwrap()),
            file: root.join("srv.toml"),
            dir: dir.to_path_buf(),
            prefix: root.join("pfx"),
            wine: crate::wine::WineSpec::Path(bin.join("wine")),
            query_port: 15996,
            backup_dir: root.join("backups"),
            stop_timeout: Duration::from_secs(5),
            kiln: super::super::instance::Kiln {
                source: root.join("src"),
                build: root.join("out"),
                policy: Default::default(),
                policy_explicit: false,
                samples: false,
            },
            env: Default::default(),
            steamcmd: None,
            control_port: None,
        }
    }

    /// How `kilnctl run` ends when Wine's launcher doesn't, as in the hangs of 2026-12-25. A game that hangs after its save is
    /// ended, and the exit code is 0 (75 when Kiln.Admin asked for a restart), so no unit or script takes it for a crash.
    /// Without a proven save nothing changes: the server is left alone, and its end by a signal is passed on.
    #[cfg(target_os = "linux")]
    #[test]
    fn the_foreground_runner_ends_a_server_that_hangs_after_its_save() {
        use super::super::procs;
        use super::super::save_proof::{self, tests as sp};
        // (what, the save is written, somebody else ends the server after so many seconds, Wine's own server process lives,
        // the exit code, Kiln's note)
        type Case = (&'static str, bool, Option<u64>, bool, i32, bool);
        let cases: [Case; 4] = [
            ("it hangs after its save, and a restart was asked for", true, None, false, RESTART_EXIT_CODE, true),
            ("it hangs without its save", false, Some(6), false, 137, false),
            ("it ended after its save, and the next run begins at once", true, Some(0), false, 0, false),
            ("it ended after its save, and Wine still works", true, Some(0), true, 7, false),
        ];
        for (what, saved, ended, wine_works, want, noted) in cases {
            let root = temp("hung-run");
            let s = std::sync::Arc::new(sp::Server::new("run"));
            std::fs::write(s.dir.join(super::super::game::EXE), b"MZ").unwrap();
            let inst = instance(&root, &s.dir);
            let wine = wine_works.then(|| FakeWineserver::start(&inst.prefix, true, "60"));
            let (mut server, mut play) = (None, None);
            let code = unix_runner::run_foreground_with(None, &inst, &mut |_, launched| {
                let run = &launched.env["KILN_RUN_ID"];
                let game = named("enshrouded_server.exe", &root, &inst.prefix, run);
                let pid = game.id();
                server = Some(game);
                if want == RESTART_EXIT_CODE {
                    mark(&launched.dir, run);
                }
                let (s, folder, prefix) = (s.clone(), root.clone(), inst.prefix.clone());
                play = Some(std::thread::spawn(move || {
                    std::thread::sleep(Duration::from_millis(1500));
                    s.stop(saved);
                    ended.map(|after| {
                        std::thread::sleep(Duration::from_secs(after));
                        assert!(procs::alive(pid), "{what}: nothing but the test ends it");
                        procs::signal(pid, libc::SIGKILL).unwrap();
                        // the next run in this prefix is not this run's server, and its logs say nothing about this one
                        std::thread::sleep(Duration::from_millis(1000));
                        std::fs::write(s.log(), b"").unwrap();
                        named("enshrouded_server.exe", &folder, &prefix, "another-run")
                    })
                }));
                // Wine's launcher: with Wine at work it ends by itself in the end, without it never
                let mut launcher = named("start.exe", &root, &inst.prefix, run);
                if wine_works {
                    let _ = launcher.kill();
                    let _ = launcher.wait();
                    launcher = std::process::Command::new("/bin/sh").args(["-c", "sleep 6; exit 7"]).spawn().unwrap();
                }
                Ok(launcher)
            }, false).unwrap();
            let next = play.unwrap().join().unwrap();
            assert_eq!(code, want, "{what}");
            let mut server = server.unwrap();
            assert!(!procs::alive(server.id()), "{what}: the server is gone");
            server.wait().unwrap();
            if let Some(mut n) = next {
                assert!(procs::alive(n.id()), "{what}: the next run's server is left alone");
                n.kill().unwrap();
                n.wait().unwrap();
            }
            let note = save_proof::read_note(&inst.run_log(), &s.log());
            assert_eq!(note.map(|n| n.save.revision), noted.then_some(18), "{what}: the note for the status");
            save_proof::clear_note(&inst.run_log());
            drop(wine);
            let _ = std::fs::remove_dir_all(&root);
        }
    }

    /// What a dead wineserver leaves: Wine's own helpers of this run are ended, nothing else, and nothing at all while a
    /// wineserver is there. And a wait for Wine's end that takes too long ends nothing while a server runs in the prefix.
    #[cfg(target_os = "linux")]
    #[test]
    fn only_this_runs_helpers_without_a_wineserver_are_ended() {
        use super::super::procs;
        let root = temp("leftovers");
        let inst = instance(&root, &root.join("server"));
        let (pfx, elsewhere) = (inst.prefix.clone(), root.join("other"));
        std::fs::create_dir_all(&elsewhere).unwrap();
        let mut helper = named("start.exe", &root, &pfx, "run");
        let mut others = [
            ("another run's", named("start.exe", &root, &pfx, "another-run")),
            ("no program of Wine's", named("mytool.exe", &root, &pfx, "run")),
            ("another prefix's", named("services.exe", &root, &elsewhere, "run")),
        ];
        let ws = FakeWineserver::start(&pfx, true, "60");
        assert!(procs::end_wine_leftovers(&pfx, "run").is_empty(), "a wineserver is there: Wine ends them itself");
        drop(ws);
        let mut hidden = named("wineserver", &root, &pfx, "run"); // its lock is in another /tmp
        assert!(procs::end_wine_leftovers(&pfx, "run").is_empty(), "and one that is only seen by its name");
        hidden.kill().unwrap();
        hidden.wait().unwrap();
        assert_eq!(procs::end_wine_leftovers(&pfx, "run"), [format!("start.exe (pid {})", helper.id())]);
        helper.wait().unwrap();
        for (what, c) in &mut others {
            assert!(procs::alive(c.id()), "{what} is left alone");
            c.kill().unwrap();
            c.wait().unwrap();
        }

        let called = root.join("called");
        let runner = crate::wine::Runner { wine: root.join("wine/bin/wine"), wineserver: root.join("wine/bin/wineserver"), label: String::new() };
        std::fs::write(&runner.wineserver, format!("#!/bin/sh\n[ \"$1\" = -k ] && exec touch '{}'\nexec sleep 30\n", called.display())).unwrap();
        let mut next = named("enshrouded_server.exe", &root, &pfx, "another-run");
        let e = unix_runner::wineserver_wait(&runner, &inst, Duration::from_millis(300)).unwrap_err();
        assert!(!called.exists() && e.message.contains(&format!("another server (pid {}) runs", next.id())), "{}", e.message);
        next.kill().unwrap();
        next.wait().unwrap();
        unix_runner::wineserver_wait(&runner, &inst, Duration::from_millis(300)).unwrap_err();
        assert!(called.exists(), "no server there: as before");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// (0.2.0-dev.32.9) `kilnctl run` of a server whose world loads without Kiln's mods backs it up before Wine starts,
    /// into `<backup_dir>/<name>-before-mods-off/`; a backup that fails ends the run before Wine starts.
    #[test]
    fn the_foreground_runner_backs_up_a_world_that_loads_without_kilns_mods() {
        let root = temp("mods-off");
        let dir = root.join("server");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join(super::super::game::EXE), b"MZ").unwrap();
        super::super::tests::fake_kiln(&dir, false, "verified-only");
        super::super::tests::fake_world(&dir, b"world with mod blocks");
        let bin = root.join("wine/bin");
        std::fs::create_dir_all(&bin).unwrap();
        for f in ["wine", "wineserver"] {
            std::fs::write(bin.join(f), b"#!/bin/false\n").unwrap();
            std::fs::set_permissions(bin.join(f), std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        let mut inst = super::super::instance::Instance {
            name: "srv".into(),
            file: root.join("srv.toml"),
            dir: dir.clone(),
            prefix: root.join("pfx"),
            wine: crate::wine::WineSpec::Path(bin.join("wine")),
            query_port: 15998,
            backup_dir: root.join("backups"),
            stop_timeout: Duration::from_secs(5),
            kiln: super::super::instance::Kiln {
                source: root.join("src"),
                build: root.join("out"),
                policy: Default::default(),
                policy_explicit: false,
                samples: false,
            },
            env: Default::default(),
            steamcmd: None,
            control_port: None,
        };
        let set = root.join("backups/srv-before-mods-off");
        let code = unix_runner::run_foreground_with(None, &inst, &mut |_, _| {
            let made = std::fs::read_dir(&set).unwrap().flatten().filter(|e| e.path().join("backup.json").is_file()).count();
            assert_eq!(made, 1, "the backup is there before Wine starts");
            Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
        }, false).unwrap();
        assert_eq!(code, 0);
        let b = crate::saves::server_backups(&inst.backup_dir, "srv");
        assert_eq!(b.len(), 1);
        assert!(b[0].0.join("savegame/3ad85aea").is_file() && b[0].0.join("kiln-worlds/3ad85aea/7/world.json").is_file());
        // the backup cannot be made: no Wine
        std::fs::write(root.join("file"), b"").unwrap();
        inst.backup_dir = root.join("file");
        let mut spawned = false;
        let e = unix_runner::run_foreground_with(None, &inst, &mut |_, _| {
            spawned = true;
            Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
        }, false).unwrap_err();
        assert!(!spawned && e.message.contains("so the server was not started"), "{}", e.message);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// `kilnctl run` with a fake Wine: the server gets KILN_RUN_ID (and KILN_RESTART under a unit); a stop Kiln.Admin
    /// asked for with this run's id exits 75, anything else passes the server's status on.
    #[test]
    fn the_foreground_runner_exits_75_after_a_restart_kiln_admin_asked_for() {
        let root = temp("run");
        let dir = root.join("server");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join(super::super::game::EXE), b"MZ").unwrap();
        let bin = root.join("wine/bin");
        std::fs::create_dir_all(&bin).unwrap();
        for f in ["wine", "wineserver"] {
            std::fs::write(bin.join(f), b"#!/bin/false\n").unwrap();
            std::fs::set_permissions(bin.join(f), std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        let inst = super::super::instance::Instance {
            name: "srv".into(),
            file: root.join("srv.toml"),
            dir: dir.clone(),
            prefix: root.join("pfx"),
            wine: crate::wine::WineSpec::Path(bin.join("wine")),
            query_port: 15999,
            backup_dir: root.join("backups"),
            stop_timeout: Duration::from_secs(5),
            kiln: super::super::instance::Kiln {
                source: root.join("src"),
                build: root.join("out"),
                policy: Default::default(),
                policy_explicit: false,
                samples: false,
            },
            env: Default::default(),
            steamcmd: None,
            control_port: Some(16001),
        };
        // the server asks for a restart with this run's id, then exits 0 (the Ctrl-C stop)
        let run = |unit: bool, marker: Option<&str>, exit: i32| {
            let mut env = Vec::new();
            let code = unix_runner::run_foreground_with(None, &inst, &mut |_, launched| {
                env = launched.env.iter().map(|(k, v)| (k.clone(), v.clone())).collect();
                let id = launched.env.get("KILN_RUN_ID").cloned().unwrap_or_default();
                match marker {
                    Some("this run") => mark(&launched.dir, &id),
                    Some(other) => mark(&launched.dir, other),
                    None => {}
                }
                Ok(std::process::Command::new("/bin/sh").arg("-c").arg(format!("exit {exit}")).spawn().unwrap())
            }, unit).unwrap();
            (code, env)
        };
        let (code, env) = run(true, Some("this run"), 0);
        assert_eq!(code, RESTART_EXIT_CODE);
        assert!(env.iter().any(|(k, v)| k == "KILN_RESTART" && v == "kilnctl"), "{env:?}");
        assert!(env.iter().any(|(k, v)| k == "KILN_RUN_ID" && v.len() == 32), "{env:?}");
        assert!(env.iter().any(|(k, v)| k == "KILN_CONTROL_PORT" && v == "16001"), "{env:?}");
        assert!(!restart_marker(&dir).exists(), "taken");
        assert!(inst.env.is_empty(), "the instance itself is not changed");
        // no unit: no KILN_RESTART (Kiln.Admin says "unknown"), the marker still decides kilnctl's own exit
        let (code, env) = run(false, None, 0);
        assert_eq!(code, 0);
        assert!(!env.iter().any(|(k, _)| k == "KILN_RESTART"));
        // another run's marker, a server that failed on the way out
        assert_eq!(run(true, Some("run-0"), 0).0, 0);
        assert_eq!(run(true, Some("this run"), 3).0, 3);
        // a marker left over from before the start is removed before the server starts
        mark(&dir, "old");
        assert_eq!(run(true, None, 0).0, 0);
        assert!(!restart_marker(&dir).exists());
        // (0.2.0-dev.31.31) a restart that asks for the update: SteamCMD (a stand-in that writes its arguments) runs
        // without validate before kilnctl exits 75, and the state file says so; without the request it does not run
        let _one = crate::server::steamcmd::PROGRAM_TEST.lock().unwrap_or_else(|e| e.into_inner());
        let fake = root.join("steamcmd.sh");
        let args = root.join("steamcmd-args.txt");
        std::fs::write(&fake, format!("#!/bin/sh\necho \"$@\" > {}\necho \"Success! App '2278520' already up to date.\"\n", args.display())).unwrap();
        std::fs::set_permissions(&fake, std::fs::Permissions::from_mode(0o755)).unwrap();
        crate::server::steamcmd::set_program(Some(crate::server::steamcmd::check_program(fake.to_str().unwrap()).unwrap()));
        let run_update = |update: bool| {
            unix_runner::run_foreground_with(None, &inst, &mut |_, launched| {
                let id = launched.env.get("KILN_RUN_ID").cloned().unwrap_or_default();
                let p = restart_marker(&launched.dir);
                std::fs::create_dir_all(p.parent().unwrap()).unwrap();
                std::fs::write(&p, format!(r#"{{"format":1,"runId":"{id}","by":"Kilnwarden","update":{update}}}"#)).unwrap();
                Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
            }, true).unwrap()
        };
        assert_eq!(run_update(true), RESTART_EXIT_CODE);
        let a = std::fs::read_to_string(&args).expect("SteamCMD ran");
        assert!(a.contains("+app_update 2278520 +quit") && !a.contains("validate"), "{a}");
        let st = crate::server::supervise::read_state(&dir).unwrap();
        assert_eq!((st.via.as_str(), st.phase.as_str()), ("kilnctl", "restarting"));
        assert_eq!(st.last_update.map(|o| (o.ok, o.message)), Some((true, "already up to date".to_string())));
        std::fs::remove_file(&args).unwrap();
        assert_eq!(run_update(false), RESTART_EXIT_CODE);
        assert!(!args.exists(), "no update asked: no SteamCMD");
        crate::server::steamcmd::set_program(None);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// An install stopped in a kilnctl instance's folder and could not put every file back, or the program that installed
    /// was closed meanwhile (`kiln/.install.changing`, install::half_refusal): `kilnctl run`, which kilnctl start, the
    /// systemd unit and its restarts, the control port and the Docker image all start the server through, does not start
    /// Wine with half of one Kiln and half of another. It says how to install again with kilnctl, and an install that went
    /// through (a receipt written since) ends the refusal.
    #[test]
    fn the_foreground_runner_refuses_a_half_installed_kiln() {
        let root = temp("half");
        let dir = root.join("server");
        std::fs::create_dir_all(dir.join("kiln")).unwrap();
        std::fs::write(dir.join(super::super::game::EXE), b"MZ").unwrap();
        std::fs::write(dir.join(crate::install::CHANGING), r#"{"receipt":null}"#).unwrap();
        let bin = root.join("wine/bin");
        std::fs::create_dir_all(&bin).unwrap();
        for f in ["wine", "wineserver"] {
            std::fs::write(bin.join(f), b"#!/bin/false\n").unwrap();
            std::fs::set_permissions(bin.join(f), std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        let inst = super::super::instance::Instance {
            name: "srv".into(),
            file: root.join("srv.toml"),
            dir: dir.clone(),
            prefix: root.join("pfx"),
            wine: crate::wine::WineSpec::Path(bin.join("wine")),
            query_port: 15997,
            backup_dir: root.join("backups"),
            stop_timeout: Duration::from_secs(5),
            kiln: super::super::instance::Kiln {
                source: root.join("src"),
                build: root.join("out"),
                policy: Default::default(),
                policy_explicit: false,
                samples: false,
            },
            env: Default::default(),
            steamcmd: None,
            control_port: None,
        };
        let mut spawned = false;
        let e = unix_runner::run_foreground_with(None, &inst, &mut |_, _| {
            spawned = true;
            Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
        }, true).expect_err("kilnctl run started Wine with a half-installed Kiln");
        assert!(!spawned);
        assert_eq!((e.code, e.detail.as_ref().map(|d| d["halfInstalled"].clone())), (crate::ErrorCode::Refused, Some(true.into())), "{e}");
        assert!(e.message.contains("kilnctl deploy srv --bundle") && !e.message.contains("Runtime page"), "{e}");
        // KILN_DISABLE=1 (the Docker image's KILN_ENABLE=false): the proxy loads nothing and the server runs without Kiln,
        // as the launcher's Vanilla start does, so the half-installed Kiln does not keep it from starting (the mark stays)
        let mut vanilla = inst.clone();
        vanilla.env.insert("KILN_DISABLE".into(), "1".into());
        let mut spawned = false;
        let code = unix_runner::run_foreground_with(None, &vanilla, &mut |_, _| {
            spawned = true;
            Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
        }, false).expect("a start without Kiln was refused for a half-installed Kiln");
        assert_eq!((code, spawned), (0, true));
        assert!(dir.join(crate::install::CHANGING).exists());
        // an install went through since (it wrote a receipt): the start goes on
        std::fs::write(dir.join("kiln/.install.json"), b"{}").unwrap();
        let code = unix_runner::run_foreground_with(None, &inst, &mut |_, _| {
            Ok(std::process::Command::new("/bin/sh").arg("-c").arg("exit 0").spawn().unwrap())
        }, false).unwrap();
        assert_eq!(code, 0);
        let _ = std::fs::remove_dir_all(&root);
    }
}

/// (0.2.0-dev.32.17, lane win-deploy) A running server whose start left no proxy.log runs without the Kiln in its
/// folder: the server page's warning and the report's `server-kiln-silent`.
#[cfg(test)]
mod kiln_silent_tests {
    use super::{kiln_silent_finding, kiln_silent_of, KILN_SILENT_AFTER_S};
    use crate::server::{KilnSilent, ServerState};
    use std::time::{Duration, SystemTime};

    #[test]
    fn a_run_that_never_wrote_proxy_log_is_silent() {
        let start = SystemTime::UNIX_EPOCH + Duration::from_secs(1_796_340_000);
        let before = Some(start - Duration::from_secs(1800)); // the last start's proxy.log (the player's: 32.12's)
        let now_ = Some(start + Duration::from_millis(300)); // this start's
        let up = |s: u64| Some(Duration::from_secs(s));
        // the player's case: the world runs, proxy.log is the previous start's, no boot.json
        assert!(kiln_silent_of(ServerState::Running, up(20), false, before, Some(start)));
        assert!(kiln_silent_of(ServerState::Running, up(20), false, None, Some(start)), "no proxy.log at all");
        // Kiln's proxy wrote it in this start, or Kiln answered (boot.json, Kiln.Admin): not silent
        assert!(!kiln_silent_of(ServerState::Running, up(20), false, now_, Some(start)));
        assert!(!kiln_silent_of(ServerState::Running, up(20), true, before, Some(start)));
        // still starting: only after the grace
        assert!(!kiln_silent_of(ServerState::Starting, up(KILN_SILENT_AFTER_S - 1), false, before, Some(start)));
        assert!(kiln_silent_of(ServerState::Starting, up(KILN_SILENT_AFTER_S), false, before, Some(start)));
        // no start time: nothing can be said; stopped: nothing to say
        assert!(!kiln_silent_of(ServerState::Running, up(20), false, before, None));
        assert!(!kiln_silent_of(ServerState::Stopped, None, false, before, Some(start)));
    }

    #[test]
    fn the_finding_says_why_when_windows_tells() {
        let mut s = KilnSilent { pid: 4242, installed: "0.2.0-dev.32.16+20261204.1b89acb".into(), started: Some("2026-12-04T03:20:22Z".into()),
            proxy_log: Some("2026-12-04T02:51:38Z".into()), server_prefers_system32: None, launcher_prefers_system32: None };
        let f = kiln_silent_finding("steam", &s);
        assert_eq!((f.id.as_str(), f.level), ("server-kiln-silent", crate::report::Level::Problem));
        assert!(f.text.starts_with("Kiln 0.2.0-dev.32.16+20261204.1b89acb is installed on the server steam, but the server (pid 4242) runs without it"), "{}", f.text);
        assert!(f.text.contains("(the last one is from 2026-12-04T02:51:38Z)") && f.text.contains("Repair on the server page"), "{}", f.text);
        s.server_prefers_system32 = Some(true);
        let f = kiln_silent_finding("steam", &s);
        assert!(f.text.contains("The server process has Windows' \"prefer system images\" rule") && f.text.contains("Start menu"), "{}", f.text);
        s.server_prefers_system32 = Some(false);
        s.launcher_prefers_system32 = Some(true);
        assert!(kiln_silent_finding("steam", &s).text.contains("The launcher has Windows' \"prefer system images\" rule"));
        // the status JSON the launcher reads
        let json = serde_json::to_value(&s).unwrap();
        assert_eq!(json["proxyLog"], "2026-12-04T02:51:38Z");
        assert_eq!(json["launcherPrefersSystem32"], true);
    }
}
