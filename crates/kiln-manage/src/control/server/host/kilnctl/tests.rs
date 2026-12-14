//! The kilnctl backend with fake `systemctl` and `kilnctl` programs (given by path: `PATH` is the whole process's).

use super::*;
use std::os::unix::fs::PermissionsExt;

fn temp(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("km-ctl-kilnctl-{tag}-{}-{}", std::process::id(), crate::hash::hex(&crate::control::scram::random::<4>().unwrap())));
    std::fs::create_dir_all(&d).unwrap();
    d
}

/// A program that appends its arguments to `log` and prints `out` for `show -p LoadState`; `fail`: exit 1.
fn fake(dir: &Path, name: &str, log: &Path, unit_state: &str, fail: bool) -> PathBuf {
    let p = dir.join(name);
    let script = format!(
        "#!/bin/sh\necho \"{name} $*\" >> '{}'\ncase \"$*\" in *'show -p LoadState'*) echo {unit_state}; exit 0 ;; esac\necho 'last line of {name}'\nexit {}\n",
        log.display(),
        if fail { 1 } else { 0 }
    );
    std::fs::write(&p, script).unwrap();
    std::fs::set_permissions(&p, std::fs::Permissions::from_mode(0o755)).unwrap();
    p
}

struct Setup {
    dir: PathBuf,
    log: PathBuf,
    b: Kilnctl,
}

impl Drop for Setup {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

fn setup(tag: &str, unit_state: &str, fail: bool) -> Setup {
    let dir = temp(tag);
    let server = dir.join("server");
    std::fs::create_dir_all(server.join("kiln/mods")).unwrap();
    let log = dir.join("calls.log");
    let cfg = KilnctlConfig {
        name: "srv".into(),
        state: dir.join("state"),
        systemctl: fake(&dir, "systemctl", &log, unit_state, false),
        kilnctl: fake(&dir, "kilnctl", &log, unit_state, fail),
        run_log: Some(dir.join("srv.run.log")),
    };
    std::fs::create_dir_all(&cfg.state).unwrap();
    let mut si = crate::server::instance::windows_instance("srv", "srv", &server);
    si.runner = crate::server::instance::ServerRunner::Kilnctl;
    si.kilnctl = Some("srv".into());
    si.backup_dir = Some(dir.join("backups"));
    Setup { dir, log, b: Kilnctl::new(cfg, si) }
}

fn calls(s: &Setup) -> Vec<String> {
    std::fs::read_to_string(&s.log).unwrap_or_default().lines().map(str::to_string).collect()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_systemd_unit_and_the_hold() {
    let s = setup("unit", "loaded", false);
    s.b.stop("ann (control port)".into()).await.unwrap();
    let i = s.b.poll().await;
    assert_eq!(i.snapshot.state, HostState::Held, "a stop from the control port holds");
    assert_eq!(i.snapshot.held_by.as_deref(), Some("ann (control port)"));
    s.b.start("ann (control port)".into()).await.unwrap();
    assert_eq!(s.b.poll().await.snapshot.state, HostState::Stopped, "a start clears the hold (the fake starts nothing)");
    s.b.restart_down("bo (control port)".into()).await.unwrap();
    let c = calls(&s);
    let acts: Vec<&String> = c.iter().filter(|l| !l.contains("show -p LoadState")).collect();
    assert_eq!(acts, vec!["systemctl --user stop kiln@srv.service", "systemctl --user start kiln@srv.service", "systemctl --user start kiln@srv.service"]);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn without_the_unit_kilnctl_itself() {
    let s = setup("nounit", "not-found", false);
    s.b.start("x".into()).await.unwrap();
    s.b.stop("x".into()).await.unwrap();
    match s.b.update(true, "x".into()).await {
        TaskEnd::Done(v) => assert_eq!(v["output"], "last line of kilnctl"),
        other => panic!("{other:?}"),
    }
    let c = calls(&s);
    let acts: Vec<&String> = c.iter().filter(|l| l.starts_with("kilnctl ")).collect();
    assert_eq!(acts, vec!["kilnctl start srv", "kilnctl stop srv", "kilnctl update srv --dry-run"]);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_failing_program_says_so() {
    let s = setup("fail", "not-found", true);
    let e = s.b.start("x".into()).await.unwrap_err();
    assert_eq!(e.code, code::OP_FAILED);
    assert_eq!(e.detail.unwrap()["output"], "last line of kilnctl");
    match s.b.update(false, "x".into()).await {
        TaskEnd::Failed(e) => assert_eq!(e.code, code::OP_FAILED),
        other => panic!("{other:?}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn areas_logs_and_settings() {
    let s = setup("areas", "loaded", false);
    assert_eq!(s.b.kind(), "kilnctl");
    let run = s.b.log_file("run").unwrap();
    assert_eq!((run.root, run.file.as_str()), (s.dir.clone(), "srv.run.log"));
    assert!(s.b.log_file("manager").is_none(), "no manager on a kilnctl host");
    assert_eq!(s.b.area_root(Area::Config, None), Some(s.dir.join("server/kiln/config")));
    assert_eq!(s.b.area_root(Area::Backups, None), Some(s.dir.join("backups")));
    assert_eq!(s.b.settings_locks().await.unwrap(), ("file".to_string(), vec!["queryPort".to_string()]), "the instance file's query port");
    assert!(s.b.settings_sources("file").is_empty(), "the server's own file is the only one");
    assert_eq!(s.b.config_owner("network.json".into()).await.unwrap(), ConfigOwner::server());
    assert_eq!(s.b.mods().await.unwrap()["mods"], json!([]));
    assert_eq!(s.b.backups().unwrap(), Vec::<Value>::new());
}

/// A restore makes its safety backup first: when that fails, nothing is replaced.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_restore_without_its_safety_backup_replaces_nothing() {
    let s = setup("restore", "not-found", false);
    let server = s.dir.join("server");
    std::fs::write(server.join("enshrouded_server.json"), r#"{"name": "x", "saveDirectory": "./savegame", "logDirectory": "./logs", "queryPort": 15637}"#).unwrap();
    std::fs::create_dir_all(server.join("savegame")).unwrap();
    std::fs::write(server.join("savegame/world"), b"now").unwrap();
    // the backups folder cannot be made: a file stands where it goes
    std::fs::write(s.dir.join("backups"), b"not a folder").unwrap();
    let e = s.b.backup_restore("srv-savegame-x.tar.gz".into(), "ann (control port)".into()).await.unwrap_err();
    assert!(e.message.contains("safety backup"), "{}", e.message);
    assert_eq!(std::fs::read(server.join("savegame/world")).unwrap(), b"now", "the save is untouched");
    assert!(calls(&s).iter().all(|l| !l.contains(" stop") && !l.contains(" start")), "a stopped server is left alone: {:?}", calls(&s));
}
