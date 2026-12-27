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

/// The world is gone and only its empty folder is left: the safety backup has no save to keep, and must not stop the restore.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_restore_over_an_empty_save_folder_brings_the_world_back() {
    let s = setup("restore-empty", "not-found", false);
    let server = s.dir.join("server");
    std::fs::write(server.join("enshrouded_server.json"), r#"{"name": "x", "saveDirectory": "./savegame", "logDirectory": "./logs", "queryPort": 15637}"#).unwrap();
    std::fs::create_dir_all(server.join("savegame")).unwrap();
    std::fs::write(server.join("savegame/3ad85aea"), b"the world").unwrap();
    let kept = crate::server::backup::create(&s.b.si, &mut crate::task::NoProgress).unwrap().name;
    std::fs::remove_file(server.join("savegame/3ad85aea")).unwrap();
    s.b.backup_restore(kept, "ann (control port)".into()).await.unwrap();
    assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"the world");
}

/// Restoring the `before-restore-` folder a cut restore left behind settles it cleanly over the control port
/// instead of failing NotFound after the pre-restore safety backup settles it.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_restore_of_what_a_cut_restore_put_aside_succeeds_over_control_port() {
    let s = setup("restore-cut", "not-found", false);
    let server = s.dir.join("server");
    let aside_name = "before-restore-20261224T000000Z";
    let aside = s.dir.join("backups").join(aside_name);
    std::fs::write(server.join("enshrouded_server.json"), r#"{"name": "x", "saveDirectory": "./savegame", "logDirectory": "./logs", "queryPort": 15637}"#).unwrap();
    std::fs::create_dir_all(aside.join("savegame")).unwrap();
    std::fs::write(aside.join("savegame/3ad85aea"), b"world from before cut").unwrap();
    let marker = json!({
        "backup": "old.tar.gz",
        "save": "savegame",
        "aside": aside,
        "began": crate::util::now_unix(),
        "paths": [{"at": "savegame", "was": true}]
    });
    std::fs::write(server.join(".kiln-restore.json"), marker.to_string()).unwrap();

    let res = s.b.backup_restore(aside_name.into(), "ann (control port)".into()).await.unwrap();
    assert_eq!(res["restored"], aside_name);
    assert_eq!(std::fs::read(server.join("savegame/3ad85aea")).unwrap(), b"world from before cut");
    assert!(!server.join(".kiln-restore.json").exists());
}

/// A world that a restore put aside is no rotating backup of Kiln's: the refusal to delete it says what it is, and it stays.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn deleting_a_world_a_restore_put_aside_is_refused_as_what_it_is() {
    let s = setup("delete-aside", "not-found", false);
    let name = "before-restore-20261224T000000Z";
    let world = s.dir.join("backups").join(name).join("savegame/3ad85aea");
    std::fs::create_dir_all(world.parent().unwrap()).unwrap();
    std::fs::write(&world, b"world").unwrap();
    let e = s.b.backup_delete(name.into()).await.unwrap_err();
    assert_eq!(e.code, code::REFUSED);
    assert!(e.message.contains("that a restore replaced") && !e.message.contains("rotates"), "{}", e.message);
    assert_eq!(std::fs::read(&world).unwrap(), b"world");
}

/// A cut restore that cannot be settled (its folder is on a disk that is not there) ends the restore before it began: the
/// server that ran, and was stopped for it, is started again.
#[cfg(target_os = "linux")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_restore_that_cannot_begin_starts_the_server_again() {
    use std::os::unix::process::CommandExt;
    let s = setup("restore-unsettled", "not-found", false);
    let server = s.dir.join("server");
    std::fs::write(server.join("enshrouded_server.json"), r#"{"name": "x", "saveDirectory": "./savegame", "logDirectory": "./logs", "queryPort": 15637}"#).unwrap();
    let marker = json!({
        "backup": "old.tar.gz",
        "save": "savegame",
        "aside": s.dir.join("unplugged/before-restore-20261224T000000Z"),
        "began": crate::util::now_unix(),
        "paths": [{"at": "savegame", "was": true}]
    });
    std::fs::write(server.join(".kiln-restore.json"), marker.to_string()).unwrap();
    // a server that runs until kilnctl is asked to stop it
    let mut child = std::process::Command::new("sh").arg0(crate::server::game::EXE)
        .arg("-c").arg(format!("until grep -q 'kilnctl stop' '{}' 2>/dev/null; do sleep 0.05; done", s.log.display()))
        .current_dir(&server).spawn().unwrap();
    let reaper = std::thread::spawn(move || child.wait());
    let up = std::time::Instant::now();
    while crate::server::run::pid(&s.b.si).is_none() {
        assert!(up.elapsed() < Duration::from_secs(5), "the server that stands in was never seen");
        std::thread::sleep(Duration::from_millis(20));
    }
    // the stand-in for kilnctl does not wait for the end of the server
    let wait = s.dir.join("kilnctl");
    let script = std::fs::read_to_string(&wait).unwrap().replace("echo 'last line", "sleep 1\necho 'last line");
    std::fs::write(&wait, script).unwrap();
    let e = s.b.backup_restore("srv-savegame-x.tar.gz".into(), "ann (control port)".into()).await.unwrap_err();
    assert!(e.message.contains("is its disk connected"), "{}", e.message);
    reaper.join().unwrap().unwrap();
    let acts: Vec<String> = calls(&s).into_iter().filter(|l| l.starts_with("kilnctl ")).collect();
    assert_eq!(acts, ["kilnctl stop srv", "kilnctl start srv"], "{}", e.message);
}
