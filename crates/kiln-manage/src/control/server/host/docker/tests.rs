//! The Docker backend against a fake `manager.sock` speaking the PLAN's contract (one JSON line each way).

use super::*;
use crate::control::server::host::Consent;
use std::sync::{Arc, Mutex};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt};

fn temp(tag: &str) -> PathBuf {
    // short: a Unix socket's path has at most 107 bytes
    let d = PathBuf::from(format!("/tmp/kcd-{tag}-{}-{}", std::process::id(), crate::hash::hex(&crate::control::scram::random::<4>().unwrap())));
    std::fs::create_dir_all(&d).unwrap();
    d
}

type Seen = Arc<Mutex<Vec<Value>>>;

/// A manager that answers each request line with `answer(request)` and records the requests.
fn fake_manager(sock: &Path, answer: impl Fn(&Value) -> Value + Send + Sync + 'static) -> (Seen, tokio::task::JoinHandle<()>) {
    std::fs::create_dir_all(sock.parent().unwrap()).unwrap();
    let l = tokio::net::UnixListener::bind(sock).unwrap();
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let answer = Arc::new(answer);
    let s2 = seen.clone();
    let task = tokio::spawn(async move {
        loop {
            let Ok((c, _)) = l.accept().await else { return };
            let (seen, answer) = (s2.clone(), answer.clone());
            tokio::spawn(async move {
                let (r, mut w) = c.into_split();
                let mut r = tokio::io::BufReader::new(r);
                let mut line = String::new();
                if r.read_line(&mut line).await.unwrap_or(0) == 0 {
                    return;
                }
                let req: Value = serde_json::from_str(&line).unwrap_or(Value::Null);
                seen.lock().unwrap().push(req.clone());
                let mut out = serde_json::to_vec(&answer(&req)).unwrap();
                out.push(b'\n');
                let _ = w.write_all(&out).await;
            });
        }
    });
    (seen, task)
}

fn docker(root: &Path) -> Docker {
    let p = DockerPaths::under(root);
    std::fs::create_dir_all(&p.server).unwrap();
    std::fs::create_dir_all(&p.backups).unwrap();
    std::fs::create_dir_all(&p.state).unwrap();
    Docker::new(p)
}

#[test]
fn answers_and_codes() {
    assert_eq!(answer("state", json!({"ok": true, "state": "running"})).unwrap()["state"], "running");
    let e = answer("restore", json!({"ok": false, "code": "not_found", "error": "no backup x"})).unwrap_err();
    assert_eq!((e.code.as_str(), e.message.as_str()), (code::NOT_FOUND, "no backup x"));
    // a code the core does not pass on is op_failed
    assert_eq!(answer("stop", json!({"ok": false, "code": "weird", "error": "?"})).unwrap_err().code, code::OP_FAILED);
    // lane C's refusals: {ok: false, why, error, detail?}
    let e = answer("mods_change", json!({"ok": false, "why": "disk-full", "error": "no room", "detail": {"need": 5, "free": 1}})).unwrap_err();
    assert_eq!((e.code.as_str(), e.detail.as_ref().unwrap()["need"].as_u64()), (code::DISK_FULL, Some(5)));
    for (why, c) in [("invalid", code::INVALID_ARGUMENT), ("not-found", code::NOT_FOUND), ("exists", code::CONFLICT), ("busy", code::BUSY), ("kilnwarden", code::REFUSED), ("host-folder-read-only", code::REFUSED), ("server", code::REFUSED), ("io-error", code::OP_FAILED)] {
        let e = answer("mods_change", json!({"ok": false, "why": why, "error": "x"})).unwrap_err();
        assert_eq!((e.code.as_str(), e.detail.unwrap()["why"].as_str()), (c, Some(why)));
    }
    // today's manager: it does not know the new commands
    let e = answer("mods_owner", json!({"ok": false, "error": "unknown command 'mods_owner'"})).unwrap_err();
    assert_eq!(e.detail.unwrap()["why"], "manager-too-old");
    assert!(e.message.contains("update the image"));
}

#[test]
fn state_file_names() {
    let i = info_of(&json!({"state": "stopped", "held": true, "heldBy": "ann (control port)", "since": "2026-12-14T00:00:00Z", "task": "update", "stage": "steamcmd", "message": "m", "lastExit": {"code": 75}})).unwrap();
    assert_eq!(i.snapshot.state, HostState::Held);
    assert_eq!(i.snapshot.held_by.as_deref(), Some("ann (control port)"));
    assert_eq!(i.snapshot.since.as_deref(), Some("2026-12-14T00:00:00Z"));
    assert_eq!((i.task.as_deref(), i.stage.as_deref()), (Some("update"), Some("steamcmd")));
    assert_eq!(i.last_exit["code"], 75);
    assert_eq!(info_of(&json!({"state": "updating"})).unwrap().snapshot.state, HostState::Updating);
    assert!(info_of(&json!({"state": "exploded"})).is_none());
}

#[test]
fn backups_and_archive_checks() {
    let d = temp("backups");
    std::fs::write(d.join("enshrouded-kiln-20261213T100000Z-manual.tar.zst"), b"x").unwrap();
    std::fs::write(d.join("enshrouded-kiln-20261214T090000Z.tar.gz"), b"yy").unwrap();
    std::fs::write(
        d.join("enshrouded-kiln-20261214T090000Z.tar.gz.manifest.json"),
        serde_json::to_vec(&json!({"format": 1, "timestamp": "2026-12-14T09:00:00Z", "reason": "pre-update", "sizeBytes": 2, "sha256": "ab", "gameBuild": "123", "kilnVersion": "0.2.0-dev.33.3"})).unwrap(),
    )
    .unwrap();
    std::fs::write(d.join("notes.txt"), b"not a backup").unwrap();
    let l = list_backups(&d);
    assert_eq!(l.len(), 2);
    assert_eq!(l[0]["name"], "enshrouded-kiln-20261214T090000Z.tar.gz");
    assert_eq!((l[0]["reason"].as_str(), l[0]["kiln"].as_str(), l[0]["gameBuild"].as_str()), (Some("pre-update"), Some("0.2.0-dev.33.3"), Some("123")));
    assert_eq!(l[1]["at"], "2026-12-13T10:00:00Z", "the stamp in the name when there is no manifest");
    assert_eq!(delete_backup(&d, "notes.txt", &l).unwrap_err().code, code::NOT_FOUND);
    assert_eq!(delete_backup(&d, "../x", &l).unwrap_err().code, code::NOT_FOUND);
    delete_backup(&d, "enshrouded-kiln-20261214T090000Z.tar.gz", &l).unwrap();
    assert!(!d.join("enshrouded-kiln-20261214T090000Z.tar.gz.manifest.json").exists());
    assert!(d.join("notes.txt").exists());
    assert_eq!(compression(&[0x1f, 0x8b, 8, 0]), Some("gz"));
    assert_eq!(compression(&[0x28, 0xb5, 0x2f, 0xfd]), Some("zst"));
    assert_eq!(compression(b"PK\x03\x04"), None);
    let ok = "drwxr-xr-x a/a 0 2026-12-14 09:00 server/\n-rw-r--r-- a/a 12 2026-12-14 09:00 server/savegame/x\n-rw-r--r-- a/a 1 2026-12-14 09:00 ./config/my file.json\n";
    assert_eq!(check_listing(ok).unwrap(), vec!["server".to_string(), "config".to_string()]);
    assert!(check_listing("lrwxrwxrwx a/a 0 2026-12-14 09:00 server/l -> /etc\n").is_err());
    assert!(check_listing("hrw-r--r-- a/a 0 2026-12-14 09:00 server/h link to x\n").is_err());
    assert!(check_listing("-rw-r--r-- a/a 1 2026-12-14 09:00 ../evil\n").is_err());
    assert!(check_listing("-rw-r--r-- a/a 1 2026-12-14 09:00 /etc/passwd\n").is_err());
    assert!(check_listing("").is_err());
    // the layout of a backup: the save folder and kiln/data, nothing else of the server's
    let paths = |l: &str| listing_paths(l).unwrap();
    let good = "drwxr-xr-x a/a 0 2026-12-14 09:00 savegame/\n-rw-r--r-- a/a 12 2026-12-14 09:00 savegame/x\ndrwxr-xr-x a/a 0 2026-12-14 09:00 kiln/\ndrwxr-xr-x a/a 0 2026-12-14 09:00 kiln/data/\n-rw-r--r-- a/a 1 2026-12-14 09:00 kiln/data/worlds/w.json\n";
    assert_eq!(check_layout(&paths(good), "savegame"), Ok(()));
    for bad in ["enshrouded_server.json", "dinput8.dll", "kiln/mods/evil.dll", "kiln/config/kiln.json", "savegame2/x", "logs/x.log"] {
        let l = format!("-rw-r--r-- a/a 1 2026-12-14 09:00 {bad}\n");
        assert!(check_layout(&paths(&l), "savegame").is_err(), "{bad}");
    }
    assert!(check_layout(&paths("-rw-r--r-- a/a 1 2026-12-14 09:00 MySaves/x\n"), "MySaves").is_ok(), "the save folder by its own name");
    assert!(check_layout(&paths("-rw-r--r-- a/a 1 2026-12-14 09:00 kiln/mods/x\n"), "kiln").is_err(), "a save folder named kiln opens nothing more");
    assert_eq!(save_name(Some(Path::new("/data/server/savegame"))), "savegame");
    assert_eq!(save_name(None), "savegame");
    let _ = std::fs::remove_dir_all(&d);
}

/// The mods folder's writability is asked of the kernel (a read-only mount has 0755 bits and still refuses).
#[test]
fn writable_asks_the_kernel() {
    let d = temp("writable");
    assert!(writable(&d));
    assert!(!writable(&d.join("missing")));
    // /proc/self is the kernel's: never writable as a folder, whatever the bits say
    assert!(!writable(Path::new("/proc/self/fdinfo")) || unsafe { libc::geteuid() } == 0);
    let _ = std::fs::remove_dir_all(&d);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn lifecycle_commands_carry_who_and_the_hold() {
    let d = temp("life");
    let b = docker(&d);
    let (seen, _m) = fake_manager(&b.paths.socket(), |req| match req["cmd"].as_str() {
        Some("update") => json!({"ok": true, "held": true, "message": "unverified build: held"}),
        Some("state") => json!({"ok": true, "state": "running", "held": false}),
        _ => json!({"ok": true}),
    });
    b.start("ann (control port)".into()).await.unwrap();
    b.stop("ann (control port)".into()).await.unwrap();
    b.restart_down("bo (control port)".into()).await.unwrap();
    match b.update(true, "ann (control port)".into()).await {
        TaskEnd::Held(_, why) => assert!(why.contains("unverified")),
        other => panic!("{other:?}"),
    }
    b.backup_restore("enshrouded-kiln-20261214T090000Z.tar.gz".into(), "ann (control port)".into()).await.unwrap();
    let s = seen.lock().unwrap().clone();
    assert_eq!(s[0], json!({"cmd": "start", "by": "ann (control port)"}));
    assert_eq!(s[1], json!({"cmd": "stop", "by": "ann (control port)", "hold": true}));
    assert_eq!(s[2], json!({"cmd": "restart", "by": "bo (control port)"}));
    assert_eq!(s[3], json!({"cmd": "update", "dryRun": true, "by": "ann (control port)"}));
    assert_eq!(s[4]["cmd"], "restore");
    // no state file: the state command
    assert_eq!(b.poll().await.snapshot.state, HostState::Running);
    // the state file wins
    std::fs::write(b.paths.state_file(), br#"{"state": "stopped", "held": true, "heldBy": "ann (control port)"}"#).unwrap();
    let i = b.poll().await;
    assert_eq!((i.snapshot.state, i.snapshot.held_by.as_deref()), (HostState::Held, Some("ann (control port)")));
    let _ = std::fs::remove_dir_all(&d);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_manager_that_does_not_answer() {
    let d = temp("down");
    let b = docker(&d);
    let i = b.poll().await;
    assert_eq!(i.snapshot.state, HostState::Stopped);
    assert!(i.message.unwrap().contains("does not answer"));
    let e = b.start("x".into()).await.unwrap_err();
    assert_eq!(e.code, code::OP_FAILED);
    // a manager that takes the line and never answers: the command's own deadline
    let l = tokio::net::UnixListener::bind(b.paths.socket()).unwrap();
    let _hold = tokio::spawn(async move {
        let mut kept = Vec::new();
        while let Ok((c, _)) = l.accept().await {
            kept.push(c);
        }
    });
    let e = b.manager(json!({"cmd": "state"}), Duration::from_millis(300)).await.unwrap_err();
    assert_eq!(e.code, code::TIMEOUT);
    let _ = std::fs::remove_dir_all(&d);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn mods_go_to_their_owner() {
    let d = temp("mods");
    let b = docker(&d);
    let (seen, _m) = fake_manager(&b.paths.socket(), |req| match (req["cmd"].as_str(), req["dest"].as_str()) {
        (Some("mods_owner"), Some("kiln/mods/from-folder")) => json!({"ok": true, "origin": "folder", "src": "from-folder", "writable": true}),
        (Some("mods_owner"), Some("kiln/mods/read-only")) => json!({"ok": true, "origin": "folder", "src": "read-only", "writable": false, "why": "host-folder-read-only"}),
        (Some("mods_owner"), Some("kiln/mods/in-a-pack")) => json!({"ok": true, "origin": "modpack", "writable": false}),
        (Some("mods_owner"), Some("kiln/mods/switched-off")) => json!({"ok": true, "origin": "folder", "srcRel": "switched-off", "writable": true, "exists": false, "disabled": true}),
        (Some("mods_owner"), Some("kiln/mods/gone")) => json!({"ok": true, "origin": "folder", "srcRel": "gone", "writable": true}),
        // a source already gone: nothing moved, the sync removed the copy; a success
        (Some("mods_change"), Some("kiln/mods/gone")) => json!({"ok": true, "changed": false, "synced": true}),
        (Some("mods_change"), _) => json!({"ok": true, "changed": true, "synced": true}),
        (Some("settings_locks"), _) => json!({"ok": true, "mode": "merge", "locked": ["name", "gameSettings.playerHealthFactor"]}),
        (Some("config_owner"), _) if req["file"] == "kiln/config/network.json" => json!({"ok": true, "origin": "config", "src": "/data/config/network.json", "srcRel": "network.json", "writable": true}),
        _ => json!({"ok": false, "error": "unknown command"}),
    });
    let c = Consent::default();
    b.mods_remove("kiln/mods/from-folder".into(), c, "ann (control port)".into()).await.unwrap();
    b.mods_set_enabled("kiln/mods/from-folder".into(), false, c, "ann (control port)".into()).await.unwrap();
    let e = b.mods_remove("kiln/mods/read-only".into(), c, "ann (control port)".into()).await.unwrap_err();
    assert_eq!((e.code.as_str(), e.detail.as_ref().unwrap()["why"].as_str()), (code::REFUSED, Some("host-folder-read-only")));
    let e = b.mods_set_enabled("kiln/mods/in-a-pack".into(), true, c, "ann (control port)".into()).await.unwrap_err();
    assert_eq!(e.detail.as_ref().unwrap()["why"], "modpack");
    b.mods_put_back("20261214T000000Z/from-folder".into(), "ann (control port)".into()).await.unwrap();
    // lane C: a switched-off folder unit comes back on by its own name
    b.mods_set_enabled("kiln/mods/switched-off".into(), true, c, "ann (control port)".into()).await.unwrap();
    let r = b.mods_set_enabled("kiln/mods/switched-off".into(), false, c, "ann (control port)".into()).await.unwrap();
    assert_eq!(r["changed"], false, "off already: nothing asked");
    b.mods_remove("kiln/mods/gone".into(), c, "ann (control port)".into()).await.unwrap();
    let (mode, locked) = b.settings_locks().await.unwrap();
    assert_eq!((mode.as_str(), locked.len()), ("merge", 2));
    assert!(b.settings_sources("merge").is_empty());
    assert_eq!(b.settings_sources("file"), vec![b.paths.config.clone()]);
    let o = b.config_owner("network.json".into()).await.unwrap();
    assert_eq!((o.origin.as_str(), o.src), ("config", Some((b.paths.config.clone(), "network.json".to_string()))));
    let s: Vec<Value> = seen.lock().unwrap().iter().filter(|r| r["cmd"] == "mods_change").cloned().collect();
    assert_eq!(s[0], json!({"cmd": "mods_change", "action": "remove", "dest": "kiln/mods/from-folder", "by": "ann (control port)"}));
    assert_eq!(s[1]["action"], "disable");
    assert_eq!(s[2], json!({"cmd": "mods_change", "action": "put_back", "name": "20261214T000000Z/from-folder", "by": "ann (control port)"}));
    assert_eq!(s[3], json!({"cmd": "mods_change", "action": "enable", "dest": "kiln/mods/switched-off", "by": "ann (control port)"}));
    assert_eq!(s[4]["dest"], "kiln/mods/gone");
    assert_eq!(s.len(), 5, "nothing was asked of the manager for the refused units");
    let _ = std::fs::remove_dir_all(&d);
}

#[test]
fn logs_stay_in_the_server_folder() {
    let d = temp("logs");
    let b = docker(&d);
    std::fs::write(b.paths.server.join("enshrouded_server.json"), r#"{"logDirectory": "/etc", "saveDirectory": "./savegame"}"#).unwrap();
    assert_eq!(b.log_file("game").unwrap().root, b.paths.server.join("logs"));
    assert_eq!(b.log_file("manager").unwrap().root, b.paths.state.join("logs"));
    assert!(b.log_file("run").is_none());
    assert_eq!(b.area_root(Area::Backups, None), Some(b.paths.backups.clone()));
    let _ = std::fs::remove_dir_all(&d);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn switched_off_and_removed_sources() {
    let d = temp("off");
    let b = docker(&d);
    let off = b.paths.mods.join(".kiln-disabled");
    std::fs::create_dir_all(off.join("native/night-owl")).unwrap();
    std::fs::write(off.join("cool.kiln"), b"k").unwrap();
    let gone = b.paths.mods.join(".kiln-removed/20261214T000000Z");
    std::fs::create_dir_all(gone.join("kiln/old-mod")).unwrap();
    std::fs::write(gone.join("x.dll"), b"d").unwrap();
    assert_eq!(sources_in(&off), vec!["cool.kiln".to_string(), "native/night-owl".to_string()]);
    let (seen, _m) = fake_manager(&b.paths.socket(), |_| json!({"ok": true, "changed": true}));
    let mods = b.mods().await.unwrap();
    let units: Vec<&str> = mods["mods"].as_array().unwrap().iter().map(|m| m["unit"].as_str().unwrap()).collect();
    assert_eq!(units, vec![".kiln-disabled/cool.kiln", ".kiln-disabled/native/night-owl"]);
    assert_eq!(mods["mods"][1]["enabled"], false);
    b.mods_set_enabled(".kiln-disabled/native/night-owl".into(), true, Consent::default(), "ann (control port)".into()).await.unwrap();
    assert_eq!(seen.lock().unwrap().last().unwrap(), &json!({"cmd": "mods_change", "action": "enable", "src": "native/night-owl", "by": "ann (control port)"}));
    assert!(b.mods_set_enabled(".kiln-disabled/../x".into(), true, Consent::default(), "a".into()).await.is_err());
    let r = b.mods_removed().await.unwrap();
    let names: Vec<&str> = r["removed"].as_array().unwrap().iter().map(|m| m["name"].as_str().unwrap()).collect();
    assert_eq!(names, vec!["20261214T000000Z/kiln/old-mod", "20261214T000000Z/x.dll"]);
    let _ = std::fs::remove_dir_all(&d);
}
