//! Server unit tests and opt-in lab tests (the labs run SteamCMD and Wine).
//!
//! `KILN_TEST_SERVER_DIR=~/srv/enshrouded/labs/<name> KILN_TEST_SERVER_PORT=26011 [KILN_TEST_REFLINK_FROM=<install>]
//!  XDG_CONFIG_HOME=<scratch> XDG_STATE_HOME=<scratch> KILN_DATA_DIR=<scratch>
//!  cargo test -p kiln-manage --all-features -- --ignored --nocapture lab_instance`

#[cfg(feature = "server")]
use super::instance::{self, ServerSpec};
use super::instance::{InstanceKind, Scaled, ServerInstance, ServerRunner};
use super::run;
#[cfg(feature = "server")]
use super::ServerState;
use crate::ErrorCode;
use crate::task::Progress;
use std::io::Write;
use std::path::PathBuf;
use std::time::{Duration, Instant};

#[derive(Default)]
struct Stages(Vec<String>);

impl Progress for Stages {
    fn report(&mut self, _: Option<f32>, _: &str) {}

    fn stage(&mut self, id: &str) {
        self.0.push(id.to_owned());
    }
}

/// A fake local server folder (an empty exe, a logs folder) under `root`, run by `runner`.
fn fake_instance(root: &std::path::Path, runner: ServerRunner) -> ServerInstance {
    let dir = root.join("server");
    std::fs::create_dir_all(dir.join("logs")).unwrap();
    std::fs::write(dir.join(super::game::EXE), []).unwrap();
    ServerInstance {
        id: "local".into(),
        name: "Fake server".into(),
        kind: InstanceKind::Local,
        dir: Some(dir),
        port: 15637,
        query_port: 15637,
        wine: None,
        policy: "any".into(),
        source: "launcher".into(),
        remote: None,
        runner,
        prefix: None,
        backup_dir: None,
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

fn scratch(what: &str) -> PathBuf {
    std::env::temp_dir().join(format!("kiln-{what}-{}", crate::util::uuid_v4().unwrap()))
}

/// A start of `instance` through a fake runner that writes `game` to the game log and `kiln` to kiln.log, then waits
/// for the world (the runner "exits" at once, so a start without a ready line fails). Returns the result and the stages.
fn fake_start(instance: &ServerInstance, capture: &std::path::Path, game: Option<&str>, kiln: Option<&str>, duration_s: u64)
    -> (crate::Result<super::ServerStatus>, Vec<String>) {
    let dir = instance.dir.clone().unwrap();
    let mut stages = Stages::default();
    // Restart forwards the start through this progress adapter.
    let mut scaled = Scaled { inner: &mut stages, from: 0.4, to: 1.0 };
    let result = run::start_via(None, instance, &mut scaled, &mut |instance, logs, _, progress| {
        if let Some(line) = game {
            let mut log = std::fs::OpenOptions::new().create(true).append(true).open(dir.join("logs").join(super::game::LOG)).unwrap();
            writeln!(log, "{line}").unwrap();
        }
        if let Some(line) = kiln {
            std::fs::create_dir_all(dir.join("kiln/logs")).unwrap();
            std::fs::write(dir.join("kiln/logs/kiln.log"), format!("{line}\n")).unwrap();
        }
        let spawned = Instant::now() - Duration::from_secs(duration_s);
        run::await_start(instance, logs, capture, spawned, "started fake runner (pid 1)", progress, &mut || Some("fake runner exited".into()))
    });
    (result, stages.0)
}

#[test]
fn start_stages_and_last_successful_duration() {
    let root = scratch("start-stages");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    let capture = root.join("local.run.log");

    // spawned, but no log written yet: the start is at "process" (a Windows server has no Wine stage)
    let (failed, stages) = fake_start(&instance, &capture, None, None, 1);
    assert_eq!(failed.unwrap_err().code, ErrorCode::Io);
    assert_eq!(stages, ["preparing", "process"]);
    // the game writes its log: the world loads
    let (failed, stages) = fake_start(&instance, &capture, Some("Loading the world"), None, 2);
    assert_eq!(failed.unwrap_err().code, ErrorCode::Io);
    assert_eq!(stages, ["preparing", "process", "world"]);
    assert!(!capture.with_extension("start.json").exists());

    let (started, stages) = fake_start(&instance, &capture, Some(super::game::READY), None, 4);
    assert_eq!(stages, ["preparing", "process", "world", "running"]);
    let started = started.unwrap();
    let duration = started.last_start_s.unwrap();
    assert!(duration >= 4);
    assert_eq!(run::read_last_start(&capture, &dir), Some(duration));
    assert_eq!(run::read_last_start(&capture, &root.join("different-install")), None);
    let wire = serde_json::to_value(&started).unwrap();
    assert_eq!(wire["lastStartS"].as_u64(), Some(duration));

    // The previous ready line is still present. A new log write followed by failure must preserve the record.
    let record = capture.with_extension("start.json");
    let before = std::fs::read(&record).unwrap();
    let (failed, stages) = fake_start(&instance, &capture, Some("Loading the world"), None, duration + 2);
    assert_eq!(failed.unwrap_err().code, ErrorCode::Io);
    assert_eq!(stages, ["preparing", "process", "world"]);
    assert_eq!(std::fs::read(record).unwrap(), before);
    std::fs::remove_dir_all(root).unwrap();
}

/// What the game reads at a start: user group rights an older Kiln wrote under capitalised keys only (0.2.0-dev.32.1 and
/// before; the game never read them) are under the game's keys by then, and the start's log says so.
#[test]
fn a_start_moves_rights_an_older_kiln_wrote_before_the_game_reads_the_file() {
    struct Lines(Vec<String>);
    impl Progress for Lines {
        fn report(&mut self, _: Option<f32>, m: &str) {
            self.0.push(m.to_owned());
        }
        fn stage(&mut self, _: &str) {}
    }
    let root = scratch("start-rights");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let cfg = instance.dir.clone().unwrap().join(super::game::CONFIG);
    let file = r#"{"name": "Fury", "userGroups": [{"name": "Admin", "password": "adm", "CanKickBan": true, "CanEditBase": true, "reservedSlots": 2}]}"#;
    std::fs::write(&cfg, file).unwrap();
    let mut lines = Lines(Vec::new());
    let mut seen = String::new();
    let r = run::start_via(None, &instance, &mut lines, &mut |_, _, _, _| {
        seen = std::fs::read_to_string(&cfg).unwrap();
        Err(crate::Error::invalid("fake runner"))
    });
    assert!(r.is_err());
    assert_eq!(seen, file.replace("CanKickBan", "canKickBan").replace("CanEditBase", "canEditBase"));
    assert!(lines.0.iter().any(|l| l.contains("(canKickBan, canEditBase)") && l.contains("1 of 1 groups") && !l.contains("adm")), "{:?}", lines.0);
    std::fs::remove_dir_all(root).unwrap();
}

/// An install stopped in the server's folder and could not put every file back (or the launcher closed meanwhile): the
/// server is not started with half of one Kiln and half of another. The way out is said: Kiln installed on the server
/// again from its own page (the Runtime page's Repair is the game's folder), or kilnctl's deploy for a kilnctl instance.
#[test]
fn a_start_refuses_a_half_installed_kiln() {
    let root = scratch("start-half");
    let mut instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    std::fs::create_dir_all(dir.join("kiln")).unwrap();
    std::fs::write(dir.join(crate::install::CHANGING), r#"{"receipt":null}"#).unwrap();
    let start = |instance: &ServerInstance| run::start_via(None, instance, &mut crate::task::NoProgress,
        &mut |_, _, _, _| panic!("started a half-installed Kiln")).unwrap_err();
    let e = start(&instance);
    assert_eq!((e.code, e.detail.as_ref().map(|d| d["halfInstalled"].clone())), (ErrorCode::Refused, Some(true.into())), "{e}");
    assert!(e.message.contains("Install Kiln") && e.message.contains("Update Kiln") && !e.message.contains("Runtime page")
        && !e.message.contains("kilnctl"), "{e}");
    instance.kilnctl = Some("srv".into());
    let e = start(&instance);
    assert!(e.message.contains("kilnctl deploy srv --bundle"), "{e}");
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_wine_start_has_the_wine_stage_and_kilns_line_ends_the_wait() {
    let root = scratch("start-wine");
    let instance = fake_instance(&root, ServerRunner::Kilnctl);
    assert!(run::uses_wine(ServerRunner::Kilnctl) && !run::uses_wine(ServerRunner::Windows) && !run::uses_wine(ServerRunner::Remote));
    let capture = root.join("local.run.log");
    let (failed, stages) = fake_start(&instance, &capture, Some("Loading the world"), None, 1);
    assert_eq!(failed.unwrap_err().code, ErrorCode::Io);
    assert_eq!(stages, ["preparing", "wine", "process", "world"]);
    // Kiln's readiness line before the game wrote anything: the start ends at once
    let (started, stages) = fake_start(&instance, &capture, None, Some("tick: server world 0xb2410080 started (session 1, thread 388)"), 1);
    assert!(started.is_ok(), "{:?}", started.err());
    assert_eq!(stages, ["preparing", "wine", "process", "running"]);
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_running_world_from_the_game_log_or_this_runs_kiln_log() {
    let root = scratch("world-runs");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    let game_log = dir.join("logs").join(super::game::LOG);
    let kiln_log = dir.join("kiln/logs/kiln.log");
    let started = std::time::SystemTime::now() - Duration::from_secs(30);
    assert!(!run::world_runs(&instance, &dir, Some(started)), "no logs yet");
    std::fs::write(&game_log, "Switching state from Init to LoadEcsScene after 2.1 s\n").unwrap();
    assert!(!run::world_runs(&instance, &dir, Some(started)), "the world still loads");
    // the last run's kiln.log (written before this process started) says nothing about this run
    std::fs::create_dir_all(kiln_log.parent().unwrap()).unwrap();
    std::fs::write(&kiln_log, "tick: server world 0x1 started (session 1, thread 2)\n").unwrap();
    std::fs::File::options().write(true).open(&kiln_log).unwrap().set_modified(started - Duration::from_secs(600)).unwrap();
    assert!(!run::world_runs(&instance, &dir, Some(started)), "the last run's kiln.log");
    // this run's: the world runs, as the start that ended on it said (the game log has not caught up)
    std::fs::File::options().write(true).open(&kiln_log).unwrap().set_modified(std::time::SystemTime::now()).unwrap();
    assert!(run::world_runs(&instance, &dir, Some(started)), "this run's kiln.log");
    assert!(!run::world_runs(&instance, &dir, None), "no start time: kiln.log cannot be told apart from the last run's");
    std::fs::remove_file(&kiln_log).unwrap();
    std::fs::write(&game_log, format!("Switching state from LoadEcsScene to Run after 31.0 s\n{}\n", super::game::READY)).unwrap();
    assert!(run::world_runs(&instance, &dir, None), "the game log says so");
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn trying_a_create_again_finishes_only_the_half_made_server_in_the_same_folder() {
    let root = scratch("resume");
    let mut half = fake_instance(&root, ServerRunner::Kilnctl);
    let dir = half.dir.clone().unwrap();
    let spec = |dir: PathBuf| super::instance::ServerSpec {
        id: "local".into(), name: "Fake server".into(), dir, port: 15637, reflink_from: None, policy: None, wine: None, skip_steamcmd: false, resume: true,
    };
    assert!(super::instance::resumable(&half, &spec(dir.clone())).is_ok());
    let other = super::instance::resumable(&half, &spec(root.join("elsewhere"))).unwrap_err();
    assert_eq!(other.code, ErrorCode::AlreadyExists);
    assert!(other.message.contains("same folder"), "{}", other.message);
    for runner in [ServerRunner::Steam, ServerRunner::Windows, ServerRunner::Remote] {
        half.runner = runner;
        assert_eq!(super::instance::resumable(&half, &spec(dir.clone())).unwrap_err().code, ErrorCode::AlreadyExists, "{runner:?}");
    }
    std::fs::remove_dir_all(root).unwrap();
}

// ---------------------------------------------------------------- after a launcher restart (0.2.0-dev.32.14, adopt.rs)

/// A fake Wine-shaped server: a native sleep helper with the server's argv[0] and working folder. Only the native
/// helper is executed, never a game/.exe; its initial environment carries the same run provenance as a real start.
#[cfg(target_os = "linux")]
struct FakeServer { child: std::process::Child }

#[cfg(target_os = "linux")]
impl FakeServer {
    fn start(dir: &std::path::Path) -> FakeServer {
        Self::with_run(dir, super::supervise::current_run(dir))
    }
    fn with_run(dir: &std::path::Path, run: Option<(String, String)>) -> FakeServer {
        use std::os::unix::process::CommandExt;
        let mut cmd = std::process::Command::new("/bin/sleep");
        cmd.arg0("enshrouded_server.exe").arg("300").current_dir(dir);
        cmd.env_remove("KILN_RUN_ID").env_remove("KILN_RESTART");
        if let Some((id, via)) = run { cmd.env("KILN_RUN_ID", id).env("KILN_RESTART", via); }
        let mut server = FakeServer { child: cmd.spawn().unwrap() };
        // spawn can return before /proc exposes the child's new argv. A real start finds the server by a scan;
        // the fixture must reach that same ready identity before a test records its pid directly.
        let end = Instant::now() + Duration::from_secs(5);
        while crate::proc::runs_exe(server.pid(), dir, super::game::EXE) != Some(true) {
            assert!(server.child.try_wait().unwrap().is_none(), "fake server exited before its identity was readable");
            assert!(Instant::now() < end, "fake server identity did not become readable");
            std::thread::sleep(Duration::from_millis(1));
        }
        server
    }
    fn pid(&self) -> u32 { self.child.id() }
}

#[cfg(target_os = "linux")]
impl Drop for FakeServer {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// A fake instance with an id of its own: its run record lives in the state folder beside the capture file
/// (`<state>/<id>.run.proc.json`), removed by [`Cleanup`].
#[cfg(target_os = "linux")]
fn adopt_instance(root: &std::path::Path, runner: ServerRunner) -> ServerInstance {
    let id = format!("adopt-{}", &crate::util::uuid_v4().unwrap()[..8]);
    // a query port nothing answers on (the stop asks it for players online; never a real server's 15637)
    let free = std::net::UdpSocket::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port();
    ServerInstance { id, port: free, query_port: free, ..fake_instance(root, runner) }
}

#[cfg(target_os = "linux")]
struct Cleanup(ServerInstance, PathBuf);

#[cfg(target_os = "linux")]
impl Drop for Cleanup {
    fn drop(&mut self) {
        let state = crate::util::state_dir();
        for ext in ["run.proc.json", "run.log", "run.start.json"] {
            let _ = std::fs::remove_file(state.join(format!("{}.{ext}", self.0.id)));
        }
        let _ = std::fs::remove_dir_all(&self.1);
    }
}

#[cfg(target_os = "linux")]
fn record_file(instance: &ServerInstance) -> PathBuf {
    crate::util::state_dir().join(format!("{}.run.proc.json", instance.id))
}

#[cfg(target_os = "linux")]
#[test]
fn cancel_during_an_in_server_cook_stops_the_started_process() {
    use crate::start_progress::{PROGRESS_JSON, fmt_ms, unix_ms};
    struct Cancel(bool);
    impl Progress for Cancel {
        fn report(&mut self, _: Option<f32>, _: &str) {}
        fn stage(&mut self, id: &str) { self.0 |= id == "cooking"; }
        fn canceled(&self) -> bool { self.0 }
    }
    let root = scratch("cancel-server-cook");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    let mut server = None;
    let result = run::start_via(None, &instance, &mut Cancel(false), &mut |instance, logs, _, progress| {
        let child = FakeServer::start(&dir);
        let started = fmt_ms(unix_ms(std::time::SystemTime::now()));
        let doc = serde_json::json!({"format":1, "pid":child.pid(), "started":started, "atMs":0,
            "side":"server", "state":"booting", "steps":[{"id":"services","ms":0,"detail":"cook: 1/2 sample"}]});
        let path = dir.join(PROGRESS_JSON);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, doc.to_string()).unwrap();
        server = Some(child);
        let start = Instant::now();
        run::await_start(instance, logs, &root.join("cap.log"), start, "started", progress,
            &mut || (start.elapsed() > Duration::from_secs(5)).then(|| "missed cook".into()))
    });
    assert_eq!(result.unwrap_err().code, ErrorCode::Canceled);
    assert!(!crate::proc::alive(server.as_ref().unwrap().pid()));
}

/// The launcher starts a server (a supervised start: its run registered first), the launcher is gone (its memory with
/// it), a new launcher looks: the server is its own run again, supervised with the same run id, its status and stop work.
#[cfg(target_os = "linux")]
#[test]
fn a_server_the_launcher_started_is_its_own_again_after_a_restart() {
    use super::supervise::Supervised;
    let root = scratch("adopt-restart");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    let mut first = Supervised::new(instance.clone(), "launcher");
    let run_id = first.begin_run().unwrap();
    let mut server = None;
    let mut stages = Stages::default();
    let started = run::start_via(None, &instance, &mut stages, &mut |instance, logs, _, progress| {
        // the runner: the server's process comes up, its world runs
        server = Some(FakeServer::start(&dir));
        std::fs::write(dir.join("logs").join(super::game::LOG), format!("{}\n", super::game::READY)).unwrap();
        run::await_start(instance, logs, &root.join("cap.log"), Instant::now(), "started the fake server", progress, &mut || None)
    });
    let server = server.expect("the runner ran");
    let st = started.expect("the start");
    assert_eq!(st.pid, Some(server.pid()));
    assert!(record_file(&instance).is_file(), "the start recorded its run");
    // the launcher restarts: nothing of it in memory any more (its supervisor, the runs it registered)
    drop(first);
    super::supervise::end_runs(&dir);
    let mut again = Supervised::new(instance.clone(), "launcher");
    assert!(again.adopt(crate::util::now_unix()), "the new launcher takes its run back");
    assert_eq!(again.run_id.as_deref(), Some(run_id.as_str()), "with the run id the server has (Kiln.Admin's restart marker names it)");
    assert_eq!(again.watch.pid, Some(server.pid()));
    let st = run::status(&instance).unwrap();
    assert_eq!(st.pid, Some(server.pid()));
    assert!(serde_json::to_value(&st).unwrap().get("stillRunning").is_none(), "its own run: no notice");
    // a second start is refused, not tried
    let e = run::start_via(None, &instance, &mut Stages::default(), &mut |_, _, _, _| panic!("no second server")).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    // the stop reaches it (SIGINT for a Steam install on Linux) and the record goes with the run
    let st = run::stop(&instance, &mut Stages::default()).expect("stop");
    assert_eq!(st.pid, None);
    assert!(!record_file(&instance).exists(), "the ended run's record is gone");
}

/// A server process runs from the folder that this launcher did not start: the status says so plainly, a start is
/// refused with the same words instead of putting a second server into the folder, and the stop still reaches it.
#[cfg(target_os = "linux")]
#[test]
fn a_server_running_from_the_folder_without_a_record_is_said_plainly() {
    let root = scratch("adopt-norecord");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let server = FakeServer::start(instance.dir.as_deref().unwrap());
    let st = run::status(&instance).unwrap();
    assert_eq!(st.pid, Some(server.pid()));
    let v = serde_json::to_value(&st).unwrap();
    assert_eq!(v["stillRunning"]["pid"], server.pid(), "{v}");
    assert_eq!(v["stillRunning"]["why"], "noRecord");
    assert!(v["stillRunning"]["started"].is_string(), "when it started");
    let e = run::start_via(None, &instance, &mut Stages::default(), &mut |_, _, _, _| panic!("no second server")).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    assert!(e.message.starts_with("A server is still running from this folder"), "{}", e.message);
    // the supervisor does not take a run it did not start
    assert!(!super::supervise::Supervised::new(instance.clone(), "launcher").adopt(crate::util::now_unix()));
    let st = run::stop(&instance, &mut Stages::default()).expect("Stop: the normal stop");
    assert_eq!(st.pid, None);
    assert!(serde_json::to_value(&st).unwrap().get("stillRunning").is_none());
}

/// The supervisor-state.json of an earlier launcher (no run record before 0.2.0-dev.32.14) names the pid: the run is
/// taken back only when that process started before the heartbeat; a process that started after it has the pid again.
#[cfg(target_os = "linux")]
#[test]
fn an_earlier_launchers_run_is_taken_back_only_when_it_started_before_the_heartbeat() {
    use super::supervise::{write_state, Supervised, Watch};
    let root = scratch("adopt-legacy");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    let server = FakeServer::with_run(&dir, Some(("run-32-13".into(), "launcher".into())));
    let now = crate::util::now_unix();
    let beat = |at: i64| {
        let mut st = Watch::new().state(at, "launcher", Some("run-32-13"), &Default::default(), None, "steamcmd");
        st.pid = Some(server.pid());
        st.phase = "running".into();
        write_state(&dir, &st).unwrap();
    };
    // an hour-old heartbeat named this pid: the process with it now started after that, so it is not that run
    beat(now - 3600);
    assert!(!Supervised::new(instance.clone(), "launcher").adopt(now), "a reused pid is never taken");
    assert_eq!(serde_json::to_value(run::status(&instance).unwrap()).unwrap()["stillRunning"]["why"], "noRecord");
    // The same heartbeat with positive process run provenance can adopt the legacy run.
    beat(now + 1);
    let mut s = Supervised::new(instance.clone(), "launcher");
    assert!(s.adopt(now + 1), "legacy run id and via in its actual initial environment");
    assert!(record_file(&instance).is_file());
    // A corrupt record must also leave the notice visible, not silently adopt via the state file.
    std::fs::create_dir_all(record_file(&instance).parent().unwrap()).unwrap();
    std::fs::write(record_file(&instance), b"{broken").unwrap();
    assert!(!s.adopt(now + 1));
    assert_eq!(serde_json::to_value(run::status(&instance).unwrap()).unwrap()["stillRunning"]["why"], "noRecord");
}

/// The run Kiln started ended and another server process runs from the folder (Steam's Play, a start by hand): not the
/// launcher's run, said as such; Keep running makes it this server's run without supervision.
#[cfg(target_os = "linux")]
#[test]
fn another_process_in_the_recorded_runs_place_and_keep_running() {
    let root = scratch("adopt-other");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    let first = FakeServer::start(&dir);
    super::adopt::record_start(&instance, first.pid()).unwrap();
    assert!(matches!(super::adopt::identify(&instance), super::adopt::Found::Ours { .. }));
    drop(first);
    let second = FakeServer::start(&dir);
    let v = serde_json::to_value(run::status(&instance).unwrap()).unwrap();
    assert_eq!(v["stillRunning"]["why"], "otherProcess", "{v}");
    assert_eq!(v["stillRunning"]["pid"], second.pid());
    // Keep running for a pid that is not the one running: look again
    assert_eq!(super::adopt::keep(&instance, second.pid() + 100_000).unwrap_err().code, ErrorCode::Conflict);
    super::adopt::keep(&instance, second.pid()).unwrap();
    let st = run::status(&instance).unwrap();
    assert_eq!(st.pid, Some(second.pid()));
    assert!(serde_json::to_value(&st).unwrap().get("stillRunning").is_none(), "kept: no notice");
    assert!(!super::supervise::Supervised::new(instance.clone(), "launcher").adopt(crate::util::now_unix()), "kept, not supervised");
}

/// A launcher about to go (its self-update, a quit) makes sure the next one can take its running server back, also
/// when the start could not record the process: only a process that started after its run began counts as that run.
#[cfg(target_os = "linux")]
#[test]
fn a_launcher_leaving_records_the_run_it_started_for_the_next_one() {
    use super::supervise::Supervised;
    let root = scratch("adopt-leaving");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    // a server process from before the run began (started by hand): never this supervisor's run
    let before = FakeServer::start(&dir);
    std::thread::sleep(Duration::from_millis(1100));
    let mut s = Supervised::new(instance.clone(), "launcher");
    let run_id = s.begin_run().unwrap();
    assert_eq!(s.leaving().unwrap(), None);
    assert!(!record_file(&instance).exists());
    drop(before);
    // A manual start after begin_run is still not this supervisor's process.
    let manual = FakeServer::with_run(&dir, None);
    assert_eq!(s.leaving().unwrap(), None);
    assert!(!record_file(&instance).exists());
    drop(manual);
    // the run's own process, with no record yet, carries the run's initial environment
    let server = FakeServer::start(&dir);
    assert_eq!(s.leaving().unwrap(), Some(server.pid()));
    assert!(record_file(&instance).is_file());
    assert_eq!(s.leaving().unwrap(), Some(server.pid()), "again: nothing more to do");
    drop(s);
    super::supervise::end_runs(&dir);
    let mut next = Supervised::new(instance.clone(), "launcher");
    assert!(next.adopt(crate::util::now_unix()));
    assert_eq!(next.run_id.as_deref(), Some(run_id.as_str()));
}

#[cfg(feature = "server")]
fn print_progress(f: Option<f32>, m: &str) {
    println!("[{}] {m}", f.map(|f| format!("{:3.0}%", f * 100.0)).unwrap_or_else(|| "  ? ".into()));
}

#[test]
#[ignore]
#[cfg(feature = "server")]
fn lab_instance_lifecycle() {
    let dir = PathBuf::from(std::env::var("KILN_TEST_SERVER_DIR").expect("KILN_TEST_SERVER_DIR"));
    let port: u16 = std::env::var("KILN_TEST_SERVER_PORT").expect("KILN_TEST_SERVER_PORT").parse().unwrap();
    let id = dir.file_name().unwrap().to_string_lossy().to_string();
    for v in ["XDG_CONFIG_HOME", "XDG_STATE_HOME", "KILN_DATA_DIR"] {
        let p = std::env::var(v).unwrap_or_else(|_| panic!("{v} must point at a scratch folder"));
        assert!(!p.contains("/.config") && !p.contains("/.local"), "{v}={p}: use a scratch folder, not the user's");
    }
    let mut cb = print_progress;
    let inst = match instance::get(&id) {
        Ok(i) => i,
        Err(_) => instance::create(
            &ServerSpec {
                id: id.clone(),
                name: format!("Kiln launcher test {id}"),
                dir: dir.clone(),
                port,
                reflink_from: std::env::var_os("KILN_TEST_REFLINK_FROM").map(PathBuf::from),
                policy: Some("any".into()),
                wine: None,
                skip_steamcmd: std::env::var_os("KILN_TEST_SKIP_STEAMCMD").is_some(),
                resume: false,
            },
            &mut cb,
        )
        .expect("create"),
    };
    println!("instance: {}", serde_json::to_string(&inst).unwrap());
    assert_eq!(inst.runner, ServerRunner::Kilnctl);
    assert_eq!(inst.query_port, port);
    assert!(instance::list().unwrap().iter().any(|s| s.id == id));
    let st = run::status(&inst).unwrap();
    assert_eq!(st.state, ServerState::Stopped, "{st:?}");
    let t0 = std::time::Instant::now();
    let st = run::start(&inst, &mut cb).expect("start");
    println!("started in {:.1} s: {st:?}", t0.elapsed().as_secs_f64());
    assert_eq!(st.state, ServerState::Running);
    let pid = st.pid.expect("pid");
    let q = super::query::query(&format!("127.0.0.1:{port}"), Duration::from_secs(2)).expect("A2S");
    println!("A2S: {q:?}");
    assert_eq!(q.players, 0);
    assert!(run::start(&inst, &mut cb).is_err(), "a second start is refused");
    let settings = super::settings::read(&inst).unwrap();
    assert!(settings.running && settings.values["queryPort"] == port);
    assert!(super::settings::write(&inst, &serde_json::json!({"slotCount": 3})).is_err(), "no edits while running");
    let st = run::stop(&inst, &mut cb).expect("stop");
    println!("stopped: {st:?}");
    assert_eq!(st.state, ServerState::Stopped);
    assert!(!super::procs::alive(pid));
    let s = super::settings::write(&inst, &serde_json::json!({"slotCount": 3})).expect("edit while stopped");
    assert_eq!(s.values["slotCount"], 3);
    let b = super::backup::create(&inst, &mut cb).expect("backup");
    println!("backup: {b:?}");
    assert!(super::backup::list(&inst).unwrap().iter().any(|x| x.name == b.name));
}

/// Windowless start + console, for any local runner:
/// `KILN_TEST_SERVER_ID=<id> XDG_CONFIG_HOME=<scratch> XDG_STATE_HOME=<scratch> KILN_DATA_DIR=<scratch>
///  [KILN_STEAM_ROOTS=<fake Steam root>] <test binary> --ignored --nocapture lab_console`
/// Starts the server, checks the console shows the run from its start marker with game-log levels, follows it
/// through the stop. Window checks are outside (the server reaches no display: run::headless).
#[test]
#[ignore]
#[cfg(feature = "server")]
fn lab_console_windowless() {
    use super::console::{ConsoleFollower, ConsoleLevel, ConsoleSource, ConsoleUpdate};
    let id = std::env::var("KILN_TEST_SERVER_ID").expect("KILN_TEST_SERVER_ID");
    for v in ["XDG_CONFIG_HOME", "XDG_STATE_HOME", "KILN_DATA_DIR"] {
        let p = std::env::var(v).unwrap_or_else(|_| panic!("{v} must point at a scratch folder"));
        assert!(!p.contains("/.config") && !p.contains("/.local"), "{v}={p}: use a scratch folder, not the user's");
    }
    let mut cb = print_progress;
    let inst = instance::get(&id).expect("instance");
    println!("instance: {} runner {:?} prefix {:?}", inst.id, inst.runner, inst.prefix);
    assert_eq!(run::status(&inst).unwrap().state, ServerState::Stopped, "stop it first");
    let st = run::start(&inst, &mut cb).expect("start");
    assert_eq!(st.state, ServerState::Running);
    let (snap, mut f) = ConsoleFollower::open(&inst, 5000);
    println!("console: {:?} {:?}, {} lines, truncated {}", snap.source, snap.path, snap.lines.len(), snap.truncated);
    for l in snap.lines.iter().take(4) {
        println!("  {:?} {}", l.level, l.text);
    }
    assert_eq!(snap.source, ConsoleSource::Capture);
    assert!(snap.lines[0].text.starts_with("---- kiln-launcher start "), "{:?}", snap.lines[0]);
    assert_eq!(snap.lines[0].level, ConsoleLevel::Meta);
    assert!(snap.lines.iter().any(|l| l.text.contains(super::game::READY)), "the ready line is in the console");
    let warned: Vec<_> = snap.lines.iter().filter(|l| l.level == ConsoleLevel::Warn || l.level == ConsoleLevel::Error).collect();
    println!("{} warn/error lines, e.g. {:?}", warned.len(), warned.first());
    assert!(!warned.is_empty(), "game-log levels reach the captured lines");
    let stopped = run::stop(&inst, &mut cb).expect("stop");
    assert_eq!(stopped.state, ServerState::Stopped);
    let mut after = Vec::new();
    for _ in 0..8 {
        if let ConsoleUpdate::Lines(l) = f.poll() {
            after.extend(l);
        }
        std::thread::sleep(Duration::from_millis(500));
    }
    println!("{} lines followed through the stop, last: {:?}", after.len(), after.last());
    assert!(after.iter().any(|l| l.text.contains("Close Log file")), "the follower saw the shutdown");
}

/// A fake Kiln in a fake server folder (an empty exe): the proxy, the core, the server's symbol definitions, a record of
/// the exe's build (verified or not) and kiln.json with `policy` in its server section.
pub(super) fn fake_kiln(dir: &std::path::Path, verified: bool, policy: &str) {
    std::fs::create_dir_all(dir.join("kiln/sigdb/builds/server")).unwrap();
    std::fs::write(dir.join(crate::install::PROXY), b"proxy").unwrap();
    std::fs::write(dir.join("kiln/kiln-core.dll"), b"core").unwrap();
    std::fs::write(dir.join("kiln/sigdb/server.json"), b"{}").unwrap();
    let sha = crate::hash::sha256_hex(&std::fs::read(dir.join(super::game::EXE)).unwrap());
    let rec = serde_json::json!({"sha256": sha, "side": "server", "verified": verified});
    std::fs::write(dir.join(format!("kiln/sigdb/builds/server/{sha}.json")), rec.to_string()).unwrap();
    std::fs::write(dir.join("kiln/kiln.json"), format!(r#"{{"policy": "ask", "server": {{"policy": "{policy}"}}}}"#)).unwrap();
}

/// A world in the fake server's savegame folder, with Kiln.Saves' sidecar of it.
pub(super) fn fake_world(dir: &std::path::Path, bytes: &[u8]) {
    std::fs::create_dir_all(dir.join("savegame")).unwrap();
    std::fs::write(dir.join("savegame/3ad85aea"), bytes).unwrap();
    std::fs::create_dir_all(dir.join("kiln/data/worlds/3ad85aea/7")).unwrap();
    std::fs::write(dir.join("kiln/data/worlds/3ad85aea/7/world.json"), b"{\"relays\":3}").unwrap();
}

/// (0.2.0-dev.32.9) Which server starts load the world without Kiln's mods: policy verified-only on a build Kiln has not
/// verified, Kiln without the server's symbol definitions, and Kiln's files without its proxy or core when Kiln ran a
/// world there. A server under ask or any continues with mods; a folder Kiln was never in is none of Kiln's business.
#[test]
fn which_server_starts_run_without_kilns_mods() {
    use crate::saves::WithoutMods;
    let root = scratch("server-without-mods");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    assert_eq!(super::backup::without_mods(&dir), None, "no Kiln");
    for (verified, policy, want) in [(true, "verified-only", None), (false, "ask", None), (false, "any", None),
        (false, "verified-only", Some(WithoutMods::Unverified)), (true, "any", None)] {
        fake_kiln(&dir, verified, policy);
        assert_eq!(super::backup::without_mods(&dir), want, "verified {verified}, policy {policy}");
    }
    // a top-level verified-only is the old default and means ask (config::build_policy); the core reads it so too
    fake_kiln(&dir, false, "verified-only");
    std::fs::write(dir.join("kiln/kiln.json"), r#"{"policy": "verified-only"}"#).unwrap();
    assert_eq!(super::backup::without_mods(&dir), None);
    fake_kiln(&dir, false, "verified-only");
    std::fs::remove_file(dir.join("kiln/sigdb/server.json")).unwrap();
    assert_eq!(super::backup::without_mods(&dir), Some(WithoutMods::SafeIdle));
    // Kiln's proxy gone (kilnctl bundle uninstall keeps kiln/): vanilla, counted once Kiln has records of a world
    fake_kiln(&dir, true, "ask");
    std::fs::remove_file(dir.join(crate::install::PROXY)).unwrap();
    assert_eq!(super::backup::without_mods(&dir), None, "no world Kiln ran");
    fake_world(&dir, b"world");
    assert_eq!(super::backup::without_mods(&dir), Some(WithoutMods::Vanilla));
    fake_kiln(&dir, true, "ask");
    std::fs::remove_file(dir.join("kiln/kiln-core.dll")).unwrap();
    assert_eq!(super::backup::without_mods(&dir), Some(WithoutMods::Vanilla));
    std::fs::remove_dir_all(root).unwrap();
}

#[derive(Default)]
struct Lines(Vec<String>);

impl Progress for Lines {
    fn report(&mut self, _: Option<f32>, m: &str) {
        self.0.push(m.to_owned());
    }
    fn stage(&mut self, _: &str) {}
}

/// (0.2.0-dev.32.9) A start whose world loads without Kiln's mods backs the save and Kiln's world records up before the
/// server runs and says where; the Backups list has it and restores it; a start with mods makes none.
#[test]
fn a_start_without_kilns_mods_backs_up_the_world_first_and_says_where() {
    let root = scratch("server-mods-off-backup");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    fake_kiln(&dir, false, "verified-only");
    fake_world(&dir, b"world with mod blocks");
    let set = root.join("server.backups/local-before-mods-off");
    let mut lines = Lines::default();
    let mut ran = 0;
    let r = run::start_via(None, &instance, &mut lines, &mut |_, _, _, _| {
        ran += 1;
        let made = std::fs::read_dir(&set).unwrap().flatten().filter(|e| e.path().join("backup.json").is_file()).count();
        assert_eq!(made, 1, "the backup is there before the server starts");
        Err(crate::Error::invalid("fake runner"))
    });
    assert!(r.is_err() && ran == 1);
    let line = lines.0.iter().find(|l| l.contains("backed up first")).unwrap_or_else(|| panic!("{:?}", lines.0));
    assert!(line.contains("verified-only") && line.contains(&set.display().to_string()) && line.contains("2 files"), "{line}");
    let listed: Vec<_> = super::backup::list(&instance).unwrap().into_iter().filter(|b| b.source == "mods-off").collect();
    assert_eq!(listed.len(), 1);
    assert!(listed[0].name.starts_with("before-mods-off-") && listed[0].bytes > 0, "{:?}", listed[0]);
    // the world saved without its mods' blocks; the restore brings it and Kiln's records back
    std::fs::write(dir.join("savegame/3ad85aea"), b"world without mod blocks").unwrap();
    std::fs::remove_dir_all(dir.join("kiln/data/worlds")).unwrap();
    super::backup::restore(&instance, &listed[0].name, &mut lines).unwrap();
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
    assert!(dir.join("kiln/data/worlds/3ad85aea/7/world.json").is_file());
    assert!(lines.0.last().unwrap().contains("what it replaced is backed up in"), "{:?}", lines.0.last());
    let names: Vec<_> = super::backup::list(&instance).unwrap().into_iter().filter(|b| b.source == "mods-off").map(|b| b.name).collect();
    assert_eq!(names.len(), 2);
    assert!(names.iter().any(|n| n.starts_with("before-restore-")) && names.contains(&listed[0].name), "{names:?}");
    // a start with mods (policy ask): no backup, the set remembers it for the pin
    fake_kiln(&dir, false, "ask");
    let starts = || crate::util::read_json::<serde_json::Value>(&set.join("starts.json")).unwrap().unwrap();
    let recovery = starts();
    assert_eq!(recovery["firstWithoutMods"].as_str(), listed[0].name.strip_prefix("before-mods-off-"));
    assert_eq!(recovery["awaitingFirst"], false);
    let before = std::fs::read_dir(&set).unwrap().count();
    let _ = run::start_via(None, &instance, &mut Lines::default(), &mut |_, _, _, _| Err(crate::Error::invalid("fake runner")));
    assert_eq!(std::fs::read_dir(&set).unwrap().count(), before, "only starts.json changed");
    let modded = starts();
    assert!(modded["lastWithMods"].is_string());
    assert!(modded["firstWithoutMods"].is_null());
    assert_eq!(modded["awaitingFirst"], true);
    std::fs::remove_dir_all(root).unwrap();
}

/// (0.2.0-dev.32.14) The backup Kiln's core made in the server folder before a new game version's first start is on the
/// Backups list ("new-build"), refused while the server runs, and restored when it is stopped; what the restore replaced
/// is listed beside it.
#[test]
fn the_cores_new_build_backup_is_on_the_backups_list_and_restores() {
    let root = scratch("server-new-build-backup");
    let instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    fake_world(&dir, b"world with mod blocks");
    let saves = crate::saves::server_backup_dirs(&dir, &dir.join("savegame"));
    // the core's backup, as save_backup.cpp writes it (the format's own test: saves.rs and the core's host test)
    let id = "20261204T120000Z-27094742abcd";
    let set = crate::saves::new_build_dir(&dir);
    let mut entries = Vec::new();
    for d in &saves {
        for e in walkdir(&d.path) {
            let rel = e.strip_prefix(&d.path).unwrap().to_string_lossy().replace('\\', "/");
            let bytes = std::fs::read(&e).unwrap();
            std::fs::create_dir_all(set.join(id).join(&d.label).join(&rel).parent().unwrap()).unwrap();
            std::fs::write(set.join(id).join(&d.label).join(&rel), &bytes).unwrap();
            entries.push(serde_json::json!({"dir": d.label, "rel": rel, "source": e.display().to_string(), "size": bytes.len(),
                "sha256": crate::hash::sha256_hex(&bytes)}));
        }
    }
    let m = serde_json::json!({"format": 1, "gameId": "server", "id": id, "created": "2026-12-04T12:00:00Z", "reason": "launch",
        "profileId": null, "fingerprint": null, "note": null, "files": entries.len(), "bytes": 1, "newBuild": "ab".repeat(32),
        "entries": entries});
    std::fs::write(set.join(id).join("backup.json"), m.to_string()).unwrap();
    let listed: Vec<_> = super::backup::list(&instance).unwrap().into_iter().filter(|b| b.source == "new-build").collect();
    assert_eq!(listed.len(), 1, "{listed:?}");
    assert_eq!(listed[0].name, format!("new-build-{id}"));
    // not a Kiln.Saves backup, though it is under kiln/backups
    assert!(!super::backup::list(&instance).unwrap().iter().any(|b| b.source == "kiln"));
    std::fs::write(dir.join("savegame/3ad85aea"), b"world without mod blocks").unwrap();
    std::fs::remove_dir_all(dir.join("kiln/data/worlds")).unwrap();
    let mut lines = Lines::default();
    super::backup::restore(&instance, &listed[0].name, &mut lines).unwrap();
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
    assert!(dir.join("kiln/data/worlds/3ad85aea/7/world.json").is_file());
    assert!(lines.0.last().unwrap().contains("what it replaced is backed up in"), "{:?}", lines.0.last());
    let names: Vec<_> = super::backup::list(&instance).unwrap().into_iter().filter(|b| b.source == "new-build").map(|b| b.name).collect();
    assert_eq!(names.len(), 2);
    assert!(names.iter().any(|n| n.starts_with("new-build-before-restore-")) && names.contains(&listed[0].name), "{names:?}");

    // (0.2.0-dev.33.23) the core's copy of a world that was about to lose things from mods: the same folder, its own name
    let lost = "20261220T120000Z-missing-mods";
    std::fs::rename(set.join(id), set.join(lost)).unwrap();
    let mut m = m;
    m["id"] = lost.into();
    m.as_object_mut().unwrap().remove("newBuild");
    m["missingContent"] = serde_json::json!({"worlds": [], "missing": ["chestmod:big_chest"]});
    std::fs::write(set.join(lost).join("backup.json"), m.to_string()).unwrap();
    let listed: Vec<_> = super::backup::list(&instance).unwrap().into_iter().filter(|b| b.source == "missing-content").collect();
    assert_eq!(listed.iter().map(|b| b.name.as_str()).collect::<Vec<_>>(), [format!("missing-content-{lost}")]);
    std::fs::write(dir.join("savegame/3ad85aea"), b"world without the chest").unwrap();
    super::backup::restore(&instance, &listed[0].name, &mut lines).unwrap();
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world with mod blocks");
    std::fs::remove_dir_all(root).unwrap();
}

fn walkdir(dir: &std::path::Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
        if e.file_type().unwrap().is_dir() { out.extend(walkdir(&e.path())); } else { out.push(e.path()); }
    }
    out
}

/// A backup that fails before a start without Kiln's mods refuses the start: the world never loads without a copy.
#[test]
fn a_failed_backup_before_a_start_without_mods_refuses_the_start() {
    let root = scratch("server-mods-off-fail");
    let mut instance = fake_instance(&root, ServerRunner::Windows);
    let dir = instance.dir.clone().unwrap();
    fake_kiln(&dir, false, "verified-only");
    fake_world(&dir, b"world");
    std::fs::write(root.join("not-a-folder"), b"").unwrap();
    instance.backup_dir = Some(root.join("not-a-folder"));
    let mut ran = false;
    let e = run::start_via(None, &instance, &mut Lines::default(), &mut |_, _, _, _| {
        ran = true;
        Err(crate::Error::invalid("fake runner"))
    }).unwrap_err();
    assert!(!ran, "the server was not started");
    assert!(e.message.contains("so the server was not started"), "{}", e.message);
    // the line names the way out: room for the backup or a start with Kiln's mods, and where it is documented
    let backups = root.join("not-a-folder").display().to_string();
    assert!(e.message.contains(&format!("Make room on the disk of {backups}")), "{}", e.message);
    assert!(e.message.contains("the server's policy back to ask") && e.message.contains("dedicated-servers.md"), "{}", e.message);
    std::fs::remove_dir_all(root).unwrap();
}

// ---------------------------------------------------------------- reset world (0.2.0-dev.32.37, reset.rs)

/// A fake server with an id of its own (no run record of another test or a real server), a world in it, Kiln's world
/// records of it, and files that are not the world (a mod, another kiln/data folder).
fn reset_instance(root: &std::path::Path) -> ServerInstance {
    let id = format!("reset-{}", &crate::util::uuid_v4().unwrap()[..8]);
    let instance = ServerInstance { id, ..fake_instance(root, ServerRunner::Windows) };
    let dir = instance.dir.clone().unwrap();
    fake_world(&dir, b"world");
    std::fs::write(dir.join("savegame/3ad85aea_info"), b"info").unwrap();
    std::fs::create_dir_all(dir.join("kiln/data/worldtables/worlds")).unwrap();
    std::fs::write(dir.join("kiln/data/worldtables/worlds/3ad85aea.json"), b"{}").unwrap();
    std::fs::create_dir_all(dir.join("kiln/data/kiln.terrain/3ad85aea")).unwrap();
    std::fs::write(dir.join("kiln/data/kiln.terrain/3ad85aea/t.bin"), b"t").unwrap();
    std::fs::create_dir_all(dir.join("kiln/data/some.mod")).unwrap();
    std::fs::write(dir.join("kiln/data/some.mod/settings.json"), b"{}").unwrap();
    std::fs::create_dir_all(dir.join("kiln/mods/m")).unwrap();
    std::fs::write(dir.join("kiln/mods/m/mod.json"), b"{}").unwrap();
    instance
}

fn world_files(dir: &std::path::Path) -> Vec<PathBuf> {
    let mut f: Vec<_> = ["savegame", "kiln/data/worlds", "kiln/data/worldtables/worlds", "kiln/data/kiln.terrain"].iter()
        .flat_map(|d| walkdir(&dir.join(d))).collect();
    f.sort();
    f
}

/// A reset backs the world up first (a tarball on the Backups list that holds the save and Kiln's records), then
/// deletes the save's contents and Kiln's world records, and nothing else; the backup puts the world back.
#[test]
fn a_world_reset_backs_up_first_then_deletes_only_the_world() {
    let root = scratch("server-reset");
    let instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    let before = world_files(&dir);
    assert_eq!(before.len(), 5);
    let r = super::reset::reset_world(&instance, &mut Lines::default()).expect("reset");
    assert_eq!(r.removed, ["savegame", "kiln-worlds", "kiln-worldtables", "kiln-terrain"]);
    assert_eq!(r.files, 5);
    assert_eq!(r.backup.source, "kilnctl");
    assert!(r.backup.bytes > 0);
    assert!(super::backup::list(&instance).unwrap().iter().any(|b| b.name == r.backup.name), "on the Backups list");
    let tar = std::process::Command::new("tar").arg("-tzf").arg(root.join("server.backups").join(&r.backup.name)).output().unwrap();
    let listed = String::from_utf8_lossy(&tar.stdout).to_string();
    for want in ["savegame/3ad85aea", "savegame/3ad85aea_info", "kiln/data/worlds/3ad85aea/7/world.json", "kiln/data/kiln.terrain/3ad85aea/t.bin"] {
        assert!(listed.lines().any(|l| l == want), "{want} in the backup: {listed}");
    }
    // the world is gone, its folders stay; the rest of the server is untouched
    assert!(world_files(&dir).is_empty(), "{:?}", world_files(&dir));
    assert!(dir.join("savegame").is_dir());
    for keep in [super::game::EXE, "kiln/data/some.mod/settings.json", "kiln/mods/m/mod.json"] {
        assert!(dir.join(keep).is_file(), "{keep} kept");
    }
    // nothing left to reset
    let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound);
    assert!(e.message.starts_with("no world yet"), "{}", e.message);
    // the backup restores the world
    super::backup::restore(&instance, &r.backup.name, &mut Lines::default()).unwrap();
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world");
    assert!(dir.join("kiln/data/worlds/3ad85aea/7/world.json").is_file());
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_world_reset_does_not_guess_the_save_folder_when_the_config_is_broken() {
    let root = scratch("server-reset-config");
    let instance = reset_instance(&root);
    let dir = instance.dir.as_ref().unwrap();
    let before = world_files(dir);
    // A config being written, or with a bad port, must not send the reset to an older world in ./savegame.
    for text in [r#"{"saveDirectory":"another","queryPort":"bad"}"#, "{"] {
        std::fs::write(dir.join(super::game::CONFIG), text).unwrap();
        let err = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
        assert!(err.message.contains(super::game::CONFIG), "{err:?}");
        assert_eq!(world_files(dir), before);
        assert!(!instance.backups().unwrap().exists());
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_world_reset_keeps_every_file_it_deletes_in_the_backup() {
    let root = scratch("server-reset-all");
    let instance = reset_instance(&root);
    let dir = instance.dir.as_ref().unwrap();
    let file = dir.join("savegame/3ad85aea.tmp-recovery");
    std::fs::write(&file, b"recovery").unwrap();
    let r = super::reset::reset_world(&instance, &mut Lines::default()).unwrap();
    assert!(!file.exists());
    super::backup::restore(&instance, &r.backup.name, &mut Lines::default()).unwrap();
    assert_eq!(std::fs::read(file).unwrap(), b"recovery");
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_world_reset_stops_if_the_world_changes_during_backup() {
    let root = scratch("server-reset-changed");
    let instance = reset_instance(&root);
    let dir = instance.dir.as_ref().unwrap();
    for name in ["3ad85aea", "new-file"] {
        let path = dir.join("savegame").join(name);
        let mut progress = |fraction: Option<f32>, _: &str| {
            if fraction == Some(0.7) {
                std::fs::write(&path, b"other").unwrap(); // same length as "world"
            }
        };
        let err = super::reset::reset_world(&instance, &mut progress).unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict, "{err:?}");
        assert_eq!(std::fs::read(&path).unwrap(), b"other");
        assert!(dir.join("kiln/data/worlds/3ad85aea/7/world.json").is_file());
    }
    std::fs::remove_dir_all(root).unwrap();
}

/// A savegame folder that is the server folder, holds it, or holds the server's files is refused before anything is
/// backed up or deleted: a reset never deletes a server folder.
#[test]
fn a_world_reset_refuses_a_savegame_folder_that_is_a_server_folder() {
    let root = scratch("server-reset-guard");
    let instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    let before = walkdir(&root);
    std::fs::create_dir_all(dir.join("saves/kiln")).unwrap();
    for (save_dir, why) in [(".", "is the server folder"), ("./", "is the server folder"), ("..", "holds the server folder"),
                            ("./saves", "holds kiln")] {
        std::fs::write(dir.join(super::game::CONFIG), format!(r#"{{"queryPort": 15637, "saveDirectory": "{save_dir}"}}"#)).unwrap();
        let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
        assert_eq!(e.code, ErrorCode::InvalidArgument, "{save_dir}: {}", e.message);
        assert!(e.message.contains(why), "{save_dir}: {}", e.message);
    }
    std::fs::remove_file(dir.join(super::game::CONFIG)).unwrap();
    std::fs::remove_dir_all(dir.join("saves")).unwrap();
    assert_eq!(walkdir(&root), before, "nothing backed up or deleted");
    std::fs::remove_dir_all(root).unwrap();
}

/// A backup that fails leaves the world as it is.
#[test]
fn a_world_reset_whose_backup_fails_deletes_nothing() {
    let root = scratch("server-reset-fail");
    let mut instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    std::fs::write(root.join("not-a-folder"), b"").unwrap();
    instance.backup_dir = Some(root.join("not-a-folder"));
    let before = world_files(&dir);
    assert!(super::reset::reset_world(&instance, &mut Lines::default()).is_err());
    assert_eq!(world_files(&dir), before);
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world");
    std::fs::remove_dir_all(root).unwrap();
}

/// A rented server (the host's panel) and a remote one (its own machine) are not reset from here.
#[test]
fn a_world_reset_of_a_rented_or_remote_server_is_refused() {
    let root = scratch("server-reset-kinds");
    let mut instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    for (runner, says) in [(ServerRunner::Rented, "host's panel"), (ServerRunner::Remote, "on that machine")] {
        instance.runner = runner;
        let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
        assert_eq!(e.code, ErrorCode::Unsupported, "{runner:?}");
        assert!(e.message.contains(says), "{runner:?}: {}", e.message);
    }
    assert_eq!(world_files(&dir).len(), 5);
    std::fs::remove_dir_all(root).unwrap();
}

/// A running server's world is not reset (the launcher's flow stops it first).
#[cfg(target_os = "linux")]
#[test]
fn a_world_reset_is_refused_while_the_server_runs() {
    let root = scratch("server-reset-running");
    let instance = adopt_instance(&root, ServerRunner::Steam);
    let _clean = Cleanup(instance.clone(), root.clone());
    let dir = instance.dir.clone().unwrap();
    fake_world(&dir, b"world");
    let _server = FakeServer::start(&dir);
    let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert_eq!(std::fs::read(dir.join("savegame/3ad85aea")).unwrap(), b"world");
    assert!(!root.join("server.backups").exists(), "no backup either");
}

/// (review) A savegame folder inside the server's kiln/ or mods/, inside the backup folder or holding it (the reset would
/// delete its own backup) is refused before anything is backed up or deleted.
#[test]
fn a_world_reset_refuses_kiln_mods_and_backup_folders_as_the_savegame_folder() {
    let root = scratch("server-reset-own");
    let mut instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    std::fs::create_dir_all(dir.join("kiln/saves")).unwrap();
    std::fs::write(dir.join("kiln/saves/3ad85aea"), b"w").unwrap();
    std::fs::create_dir_all(dir.join("mods/saves")).unwrap();
    std::fs::write(dir.join("mods/saves/3ad85aea"), b"w").unwrap();
    let before = walkdir(&root);
    for (save_dir, why) in [("./kiln", "kiln folder"), ("./kiln/saves", "kiln folder"), ("./kiln/data", "kiln folder"),
                            ("./mods/saves", "mods folder")] {
        std::fs::write(dir.join(super::game::CONFIG), format!(r#"{{"queryPort": 15637, "saveDirectory": "{save_dir}"}}"#)).unwrap();
        let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
        assert_eq!(e.code, ErrorCode::InvalidArgument, "{save_dir}: {}", e.message);
        assert!(e.message.contains(why), "{save_dir}: {}", e.message);
    }
    std::fs::remove_file(dir.join(super::game::CONFIG)).unwrap();
    // kilnctl's backup_dir inside the savegame folder, or the savegame folder inside the backup folder
    instance.backup_dir = Some(dir.join("savegame/backups"));
    let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
    assert!(e.message.contains("holds the backup folder"), "{}", e.message);
    instance.backup_dir = Some(root.join("bk"));
    std::fs::create_dir_all(root.join("bk/save")).unwrap();
    std::fs::write(root.join("bk/save/3ad85aea"), b"w").unwrap();
    std::fs::write(dir.join(super::game::CONFIG), format!(r#"{{"queryPort": 15637, "saveDirectory": "{}"}}"#,
        root.join("bk/save").display().to_string().replace('\\', "\\\\"))).unwrap();
    let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
    assert!(e.message.contains("is in the backup folder"), "{}", e.message);
    std::fs::remove_dir_all(root.join("bk")).unwrap();
    std::fs::remove_file(dir.join(super::game::CONFIG)).unwrap();
    assert_eq!(walkdir(&root), before, "nothing backed up or deleted");
    std::fs::remove_dir_all(root).unwrap();
}

/// (review) A savegame folder (or one of Kiln's world folders) that is a link is refused: the tarball would hold the link,
/// not the world. A link inside the savegame folder is deleted as a link: what it points to stays.
#[cfg(unix)]
#[test]
fn a_world_reset_refuses_linked_world_folders_and_never_follows_links_inside() {
    let root = scratch("server-reset-links");
    let instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    // the savegame folder as a link to the real one
    std::fs::rename(dir.join("savegame"), root.join("real-save")).unwrap();
    std::os::unix::fs::symlink(root.join("real-save"), dir.join("savegame")).unwrap();
    let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
    assert_eq!(e.code, ErrorCode::InvalidArgument);
    assert!(e.message.contains("is a link"), "{}", e.message);
    assert!(root.join("real-save/3ad85aea").is_file() && !root.join("server.backups").exists());
    std::fs::remove_file(dir.join("savegame")).unwrap();
    std::fs::rename(root.join("real-save"), dir.join("savegame")).unwrap();
    // kiln/data/worlds as a link
    std::fs::rename(dir.join("kiln/data/worlds"), root.join("real-worlds")).unwrap();
    std::os::unix::fs::symlink(root.join("real-worlds"), dir.join("kiln/data/worlds")).unwrap();
    assert!(super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err().message.contains("is a link"));
    std::fs::remove_file(dir.join("kiln/data/worlds")).unwrap();
    std::fs::rename(root.join("real-worlds"), dir.join("kiln/data/worlds")).unwrap();
    // a link inside the save to a folder elsewhere: the link goes, its target stays
    std::fs::create_dir_all(root.join("elsewhere")).unwrap();
    std::fs::write(root.join("elsewhere/precious"), b"keep").unwrap();
    std::os::unix::fs::symlink(root.join("elsewhere"), dir.join("savegame/linked")).unwrap();
    super::reset::reset_world(&instance, &mut Lines::default()).expect("reset");
    assert!(std::fs::symlink_metadata(dir.join("savegame/linked")).is_err(), "the link is deleted");
    assert_eq!(std::fs::read(root.join("elsewhere/precious")).unwrap(), b"keep", "its target is not");
    std::fs::remove_dir_all(root).unwrap();
}

/// (review) The world is moved aside into the backup folder before it is deleted (no half-deleted server folder while
/// files go one by one); what a reset that did not finish left there is deleted by the next one; while another backup
/// or restore of the save holds the server's lock, the reset waits for it (refused, nothing changed).
#[test]
fn a_world_reset_moves_the_world_aside_clears_leftovers_and_respects_the_saves_lock() {
    let root = scratch("server-reset-aside");
    let instance = reset_instance(&root);
    let dir = instance.dir.clone().unwrap();
    let backups = root.join("server.backups");
    std::fs::create_dir_all(backups.join(".world-reset-20261210-000000/savegame")).unwrap();
    std::fs::write(backups.join(".world-reset-20261210-000000/savegame/old"), b"old").unwrap();
    {
        let _held = crate::saves::server_lock(&backups, super::backup::mods_off_id(&instance)).unwrap();
        let e = super::reset::reset_world(&instance, &mut Lines::default()).unwrap_err();
        assert!(e.message.contains("in progress"), "{}", e.message);
        assert_eq!(world_files(&dir).len(), 5, "nothing deleted");
        assert!(!std::fs::read_dir(&backups).unwrap().flatten().any(|e| e.file_name().to_string_lossy().ends_with(".tar.gz")), "no backup");
    }
    let mut lines = Lines::default();
    let r = super::reset::reset_world(&instance, &mut lines).expect("reset");
    assert_eq!(r.files, 5);
    assert!(world_files(&dir).is_empty());
    for d in ["savegame", "kiln/data/worlds", "kiln/data/worldtables/worlds", "kiln/data/kiln.terrain"] {
        assert!(dir.join(d).is_dir(), "{d} stays, empty");
    }
    let left: Vec<String> = std::fs::read_dir(&backups).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| n.starts_with(".world-reset-")).collect();
    assert!(left.is_empty(), "the moved world and the old leftover are deleted: {left:?}");
    assert!(lines.0.iter().any(|l| l.contains("left by an earlier reset")), "{:?}", lines.0);
    std::fs::remove_dir_all(root).unwrap();
}
