//! Which process is a server's run after a launcher restart (adopt.rs), on a process table of the test's own: the
//! recorded run (pid, program, start), a pid given to another process, another program, an earlier launcher's run by its
//! supervisor-state.json, a process this user may not look into, and what the status says about each.

use super::*;
use crate::server::instance::{InstanceKind, ServerInstance, ServerRunner};
use std::collections::HashMap;
use std::time::{Duration, UNIX_EPOCH};

const T0: i64 = 1_800_000_000;

#[derive(Clone)]
struct P {
    stamp: &'static str,
    started: i64,
    /// runs the server's exe from the instance's folder (None: may not be looked into)
    server: Option<bool>,
    can_end: Option<bool>,
}

#[derive(Default)]
struct Table {
    procs: HashMap<u32, P>,
    /// what the folder scan finds
    scan: Option<u32>,
    run: Option<(&'static str, &'static str)>,
}

impl Table {
    fn with(mut self, pid: u32, p: P) -> Table {
        self.procs.insert(pid, p);
        self
    }
    fn scanning(mut self, pid: u32) -> Table {
        self.scan = Some(pid);
        self
    }
}

impl Facts for Table {
    fn start_stamp(&self, pid: u32) -> Option<String> {
        self.procs.get(&pid).filter(|p| p.server.is_some()).map(|p| p.stamp.to_string())
    }
    fn started(&self, pid: u32) -> Option<SystemTime> {
        self.procs.get(&pid).filter(|p| p.server.is_some()).map(|p| UNIX_EPOCH + Duration::from_secs(p.started as u64))
    }
    fn runs_server(&self, pid: u32, _dir: &Path) -> Option<bool> {
        match self.procs.get(&pid) {
            None => Some(false),
            Some(p) => p.server,
        }
    }
    fn can_end(&self, pid: u32) -> Option<bool> {
        self.procs.get(&pid).and_then(|p| p.can_end)
    }
    fn scan(&self, _instance: &ServerInstance) -> Option<u32> {
        self.scan
    }
    fn run_matches(&self, _pid: u32, run_id: &str, via: &str) -> bool {
        self.run == Some((run_id, via))
    }
}

fn server(stamp: &'static str, started: i64) -> P {
    P { stamp, started, server: Some(true), can_end: Some(true) }
}

fn instance(dir: &str) -> ServerInstance {
    ServerInstance {
        id: "lab".into(),
        name: "Lab".into(),
        kind: InstanceKind::Local,
        dir: Some(PathBuf::from(dir)),
        port: 15637,
        query_port: 15637,
        wine: None,
        policy: "any".into(),
        source: "launcher".into(),
        remote: None,
        runner: ServerRunner::Windows,
        prefix: None,
        backup_dir: None,
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

fn record(dir: &str, pid: u32, start: &str) -> RunRecord {
    RunRecord {
        format: FORMAT,
        server: "lab".into(),
        dir: PathBuf::from(dir),
        exe: PathBuf::from(dir).join("enshrouded_server.exe"),
        pid,
        start: start.into(),
        started: None,
        run_id: Some("run-1".into()),
        via: Some("launcher".into()),
        kept: false, kiln_expected: None,
        by: "start".into(),
        at: crate::util::rfc3339(T0),
    }
}

fn state(via: &str, pid: Option<u32>, heartbeat: i64) -> SupervisorState {
    let mut st = super::super::supervise::Watch::new().state(heartbeat, via, Some("run-old"), &Default::default(), None, "steamcmd");
    st.pid = pid;
    st
}

fn no_state() -> Option<SupervisorState> {
    None
}

const DIR: &str = "/srv/enshrouded/lab";

#[test]
fn the_recorded_run_is_adopted_by_its_pid_program_and_start() {
    let t = Table::default().with(4242, server("linux:b:100", T0));
    let found = identify_with(&instance(DIR), Some(record(DIR, 4242, "linux:b:100")), &no_state, &t);
    let Found::Ours { pid, record, legacy } = found else { panic!("{found:?}") };
    assert_eq!((pid, legacy), (4242, false));
    assert_eq!(record.run_id.as_deref(), Some("run-1"), "the supervised run comes back with it");
    assert_eq!(still_running_with(&Found::Ours { pid, record, legacy }, &t, &|| false), None, "its own run: nothing to say");
}

#[test]
fn a_reused_pid_is_never_adopted() {
    // the recorded run ended; the folder's server runs again under the same pid, started by something else
    let t = Table::default().with(4242, server("linux:b:900", T0 + 600)).scanning(4242);
    let found = identify_with(&instance(DIR), Some(record(DIR, 4242, "linux:b:100")), &no_state, &t);
    assert_eq!(found, Found::Other { pid: 4242, ended: true });
    let say = still_running_with(&found, &t, &|| false).unwrap();
    assert_eq!((say.pid, say.why.as_str()), (4242, "otherProcess"));
    assert_eq!(say.started, Some(crate::util::rfc3339(T0 + 600)));
    // another program got the pid, and no server runs from the folder: stopped (not "running already")
    let t = Table::default().with(4242, P { server: Some(false), ..server("linux:b:100", T0) });
    assert_eq!(identify_with(&instance(DIR), Some(record(DIR, 4242, "linux:b:100")), &no_state, &t), Found::Stopped);
    // the same start text on another boot is another process (the boot id is part of the stamp)
    let t = Table::default().with(4242, server("linux:c:100", T0));
    assert_eq!(identify_with(&instance(DIR), Some(record(DIR, 4242, "linux:b:100")), &no_state, &t), Found::Stopped);
}

#[test]
fn a_record_of_another_folder_or_format_counts_for_nothing() {
    let t = Table::default().with(4242, server("linux:b:100", T0)).scanning(4242);
    let found = identify_with(&instance(DIR), Some(record("/srv/enshrouded/other", 4242, "linux:b:100")), &no_state, &t);
    assert_eq!(found, Found::Other { pid: 4242, ended: false });
    assert_eq!(still_running_with(&found, &t, &|| false).unwrap().why, "noRecord");
    let mut newer = record(DIR, 4242, "linux:b:100");
    newer.format = FORMAT + 1;
    assert_eq!(identify_with(&instance(DIR), Some(newer), &no_state, &t), Found::Other { pid: 4242, ended: false });
}

#[test]
fn a_run_an_earlier_launcher_supervises_is_adopted_by_its_state_file() {
    // 32.13 wrote no record: its supervisor-state.json names the pid and run, the process started before that heartbeat
    let t = Table { run: Some(("run-old", "launcher")), ..Default::default() }.with(77, server("windows:133", T0 - 30)).scanning(77);
    let st = || Some(state("launcher", Some(77), T0));
    let Found::Ours { pid, record, legacy } = identify_with(&instance(DIR), None, &st, &t) else { panic!() };
    assert_eq!((pid, legacy), (77, true));
    assert_eq!((record.run_id.as_deref(), record.via.as_deref(), record.start.as_str()), (Some("run-old"), Some("launcher"), "windows:133"));
    assert_eq!(record.by, "supervisor-state.json");
    // Matching process provenance is required in addition to the heartbeat.
    let t2 = Table { run: Some(("run-old", "launcher")), ..Default::default() }.with(77, server("windows:133", T0)).scanning(77);
    assert!(matches!(identify_with(&instance(DIR), None, &st, &t2), Found::Ours { legacy: true, .. }));
}

#[test]
fn a_process_that_started_after_the_heartbeat_is_not_that_run() {
    // the heartbeat named pid 77; the process with pid 77 now started a minute after it: the pid was given out again
    let t = Table::default().with(77, server("windows:999", T0 + 60)).scanning(77);
    let st = || Some(state("launcher", Some(77), T0));
    assert_eq!(identify_with(&instance(DIR), None, &st, &t), Found::Other { pid: 77, ended: false });
    // another pid than the file's, a state without a pid (kilnctl's unit), another kind of supervisor: not adopted
    let t = Table::default().with(78, server("windows:1", T0 - 30)).scanning(78);
    assert_eq!(identify_with(&instance(DIR), None, &st, &t), Found::Other { pid: 78, ended: false });
    let t = Table::default().with(77, server("windows:1", T0 - 30)).scanning(77);
    assert_eq!(identify_with(&instance(DIR), None, &|| Some(state("launcher", None, T0)), &t), Found::Other { pid: 77, ended: false });
    assert_eq!(identify_with(&instance(DIR), None, &|| Some(state("kilnctl", Some(77), T0)), &t), Found::Other { pid: 77, ended: false });
    let mut no_run = state("launcher", Some(77), T0);
    no_run.run_id = None;
    assert_eq!(identify_with(&instance(DIR), None, &|| Some(no_run.clone()), &t), Found::Other { pid: 77, ended: false });
}

#[test]
fn the_state_file_is_read_only_when_no_record_names_the_run() {
    let t = Table::default().with(4242, server("s", T0)).scanning(4242);
    let read = std::cell::Cell::new(0);
    let st = || {
        read.set(read.get() + 1);
        None
    };
    assert!(matches!(identify_with(&instance(DIR), Some(record(DIR, 4242, "s")), &st, &t), Found::Ours { .. }));
    assert_eq!(read.get(), 0, "a status poll of the launcher's own run reads one small file");
    let _ = identify_with(&instance(DIR), None, &st, &t);
    assert_eq!(read.get(), 1);
    assert_eq!(identify_with(&instance(DIR), None, &st, &Table::default()), Found::Stopped);
    assert_eq!(read.get(), 1, "nothing runs: nothing to read");
}

#[test]
fn a_recorded_run_this_user_may_not_look_into_still_counts_as_running() {
    // the recorded pid is a process named after the exe that this user may not open (rights): it may be the run, so a
    // start must not put a second server into the folder; the status says why
    let t = Table::default().with(4242, P { server: None, can_end: Some(false), ..server("s", T0) });
    let found = identify_with(&instance(DIR), Some(record(DIR, 4242, "s")), &no_state, &t);
    assert!(matches!(&found, Found::Hidden { pid: 4242, .. }), "{found:?}");
    assert_eq!(found.pid(), Some(4242));
    assert_eq!(still_running_with(&found, &t, &|| false).unwrap().why, "hidden");
    let e = refusal(&instance(DIR), &found).unwrap();
    assert_eq!(e.code, ErrorCode::Conflict);
    assert!(e.message.contains("may not look into"), "{}", e.message);
    // the folder's server readable elsewhere: that one is what runs
    let t = t.with(5000, server("s2", T0)).scanning(5000);
    assert_eq!(identify_with(&instance(DIR), Some(record(DIR, 4242, "s")), &no_state, &t), Found::Other { pid: 5000, ended: true });
}

#[test]
fn a_run_this_user_may_not_end_is_said_once_and_kept_quiet() {
    let t = Table::default().with(4242, P { can_end: Some(false), ..server("s", T0) });
    let found = identify_with(&instance(DIR), Some(record(DIR, 4242, "s")), &no_state, &t);
    assert_eq!(still_running_with(&found, &t, &|| false).unwrap().why, "rights");
    let Found::Ours { record: mut r, .. } = found else { panic!() };
    r.kept = true;
    assert_eq!(still_running_with(&Found::Ours { pid: 4242, record: r, legacy: false }, &t, &|| false), None, "Keep running: no notice");
}

#[test]
fn a_server_another_supervisor_runs_is_no_notice() {
    let t = Table::default().with(9, server("s", T0)).scanning(9);
    let found = identify_with(&instance(DIR), None, &no_state, &t);
    assert_eq!(still_running_with(&found, &t, &|| true), None, "kilnctl's systemd unit runs it");
    assert_eq!(still_running_with(&Found::Stopped, &t, &|| unreachable!("not asked for a stopped server")), None);
}

#[test]
fn a_start_is_refused_plainly_while_anything_of_the_server_runs() {
    let inst = instance(DIR);
    assert!(refusal(&inst, &Found::Stopped).is_none());
    let ours = refusal(&inst, &Found::Ours { pid: 1, record: record(DIR, 1, "s"), legacy: false }).unwrap();
    assert_eq!(ours.message, "lab is running already (pid 1)");
    let other = refusal(&inst, &Found::Other { pid: 2, ended: false }).unwrap();
    assert_eq!(other.code, ErrorCode::Conflict);
    assert!(other.message.starts_with("A server is still running from this folder (pid 2), started outside this launcher"), "{}", other.message);
    assert_eq!(other.detail.as_ref().unwrap()["why"], "noRecord");
    let ended = refusal(&inst, &Found::Other { pid: 3, ended: true }).unwrap();
    assert_eq!(ended.detail.as_ref().unwrap()["why"], "otherProcess");
}

#[test]
fn keep_running_takes_only_the_process_that_was_shown() {
    let inst = instance(DIR);
    let t = Table::default().with(9, server("s9", T0)).scanning(9);
    // another process runs now than the one the page showed: look again
    let e = keep_with(&inst, 8, Found::Other { pid: 9, ended: false }, &t).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    assert!(e.message.contains("pid 9 now, not 8"), "{}", e.message);
    let e = keep_with(&inst, 9, Found::Stopped, &t).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound);
}

#[test]
fn the_record_on_disk() {
    let r = record(DIR, 4242, "windows:133");
    let v = serde_json::to_value(&r).unwrap();
    for k in ["format", "server", "dir", "exe", "pid", "start", "started", "runId", "via", "by", "at"] {
        assert!(v.get(k).is_some(), "{k} in {v}");
    }
    assert!(v.get("kept").is_none(), "kept only when the player chose it");
    let back: RunRecord = serde_json::from_value(v).unwrap();
    assert_eq!(back, r);
    let mut kept = r.clone();
    kept.kept = true;
    assert_eq!(serde_json::to_value(&kept).unwrap()["kept"], true);
    // what the status carries: camelCase, absent when there is nothing to say
    let say = StillRunning { pid: 7, started: None, why: "noRecord".into() };
    assert_eq!(serde_json::to_value(&say).unwrap(), serde_json::json!({ "pid": 7, "started": null, "why": "noRecord" }));
}

#[test]
fn a_mismatching_record_cannot_be_overridden_by_a_legacy_heartbeat() {
    let t = Table::default().with(77, server("windows:999", T0)).scanning(77);
    let st = || Some(state("launcher", Some(77), T0 + 30));
    assert_eq!(identify_with(&instance(DIR), Some(record(DIR, 77, "windows:133")), &st, &t),
        Found::Other { pid: 77, ended: true });
}

#[test]
fn a_legacy_pid_reused_in_the_heartbeat_rounding_window_is_not_adopted() {
    let t = Table::default().with(77, server("windows:999", T0 + 1)).scanning(77);
    let st = || Some(state("launcher", Some(77), T0));
    assert_eq!(identify_with(&instance(DIR), None, &st, &t), Found::Other { pid: 77, ended: false });
}

#[test]
fn a_legacy_heartbeat_does_not_prove_who_started_a_process() {
    // Another tool's server can predate a stale heartbeat naming a reused pid. No run provenance: show the notice.
    let t = Table::default().with(77, server("windows:999", T0 - 30)).scanning(77);
    let st = || Some(state("launcher", Some(77), T0));
    assert_eq!(identify_with(&instance(DIR), None, &st, &t), Found::Other { pid: 77, ended: false });
}

#[test]
fn every_record_identity_field_must_match() {
    let t = Table::default().with(77, server("s", T0)).scanning(77);
    for field in ["server", "exe"] {
        let mut r = record(DIR, 77, "s");
        if field == "server" { r.server = "another-server".into(); }
        else { r.exe = PathBuf::from("/other/enshrouded_server.exe"); }
        assert!(matches!(identify_with(&instance(DIR), Some(r), &no_state, &t), Found::Other { .. }), "{field}");
    }
}

#[test]
fn concurrent_record_writers_leave_one_complete_record() {
    let mut inst = instance(DIR);
    inst.id = format!("atomic-record-{}", crate::util::uuid_v4().unwrap());
    let mut r = record(DIR, 77, "s");
    r.server = inst.id.clone();
    write_record(&inst, &r).unwrap();
    std::thread::scope(|scope| {
        let mut writers = Vec::new();
        for n in 0..4 {
            let (inst, mut r) = (inst.clone(), r.clone());
            writers.push(scope.spawn(move || {
                for i in 0..16 {
                    r.by = format!("writer-{n}-{i}");
                    // Windows may refuse a contested rename; it must leave the last complete record intact.
                    let _ = write_record(&inst, &r);
                }
            }));
        }
        for _ in 0..100 {
            let got = read_record(&inst).expect("a record is never missing or partial during replacement");
            assert_eq!(got.server, inst.id);
            assert_eq!(got.start, "s");
        }
        for w in writers { w.join().unwrap(); }
    });
    assert!(read_record(&inst).unwrap().by.starts_with("writer-"));
    forget(&inst);
}

#[test]
fn stamps_name_one_process_lifetime() {
    let stat = "4242 (enshrouded_serv) S 1 4242 4242 0 -1 4194560 0 0 0 0 0 0 0 0 20 0 1 0 12345 0 0";
    assert_eq!(crate::proc::linux_start_stamp("5f2c\n", stat).as_deref(), Some("linux:5f2c:12345"));
    assert_eq!(crate::proc::linux_start_stamp("", stat), None, "no boot id: no stamp");
    assert_eq!(crate::proc::linux_start_stamp("a b", stat), None);
    assert_eq!(crate::proc::linux_start_stamp("5f2c", "garbage"), None);
    assert_eq!(crate::proc::windows_start_stamp(133_000_000_000_000_000), "windows:133000000000000000");
}

/// This machine: the test's own process has a stamp that stays the same, a pid nobody has none, and it may end itself.
#[test]
#[cfg_attr(target_os = "macos", ignore = "the server's own stamp uses process start times, read on Linux and Windows only; macOS isn't a Kiln target")]
fn own_stamp_is_stable() {
    let me = std::process::id();
    let a = crate::proc::start_stamp(me).expect("own stamp");
    assert_eq!(crate::proc::start_stamp(me), Some(a.clone()));
    assert!(a.starts_with(if cfg!(windows) { "windows:" } else { "linux:" }), "{a}");
    assert_eq!(crate::proc::start_stamp(u32::MAX - 3), None);
    assert_eq!(crate::proc::can_end(me), Some(true));
    assert_eq!(crate::proc::can_end(u32::MAX - 3), None);
}
