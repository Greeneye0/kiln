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
    let _ = std::fs::remove_dir_all(&d);
}

/// A listing line of `tar -tv --numeric-owner --quoting-style=escape` (C locale).
fn line(kind: char, size: u64, name: &str) -> String {
    format!("{kind}rw-r--r-- 0/0 {size:>10} 2026-12-14 09:00 {name}\n")
}

fn members(l: &str) -> std::result::Result<Vec<Member>, String> {
    listing_members(l)
}

/// The listing is read field by field: files and folders only, relative, each named once, capped.
#[test]
fn archive_listings_are_read_strictly() {
    let ok = format!("{}{}{}", line('d', 0, "savegame/"), line('-', 12, "savegame/x"), line('-', 1, "savegame//./my\\040file\\303\\251.json"));
    let m = members(&ok).unwrap();
    assert_eq!(m.iter().map(|m| m.path.as_str()).collect::<Vec<_>>(), ["savegame", "savegame/x", "savegame/my file\u{e9}.json"]);
    assert_eq!((m[0].kind, m[1].kind, m[1].size), ('d', '-', 12));
    // links, devices and fifos are not taken, whatever they point at
    assert!(members("lrwxrwxrwx 0/0 0 2026-12-14 09:00 savegame/l -> /etc\n").is_err());
    assert!(members("hrw-r--r-- 0/0 0 2026-12-14 09:00 savegame/h link to x\n").is_err());
    assert!(members("crw-r--r-- 0/0 1,3 2026-12-14 09:00 savegame/null\n").is_err());
    assert!(members("prw-r--r-- 0/0 0 2026-12-14 09:00 savegame/fifo\n").is_err());
    for bad in ["../evil", "savegame/../../evil", "/etc/passwd", "./", ".", "savegame/a\\nb", "savegame/a\\\\b", "savegame/\\001"] {
        assert!(members(&line('-', 1, bad)).is_err(), "{bad}");
    }
    assert!(members("").is_err(), "an empty archive is not a backup");
    // each path once: tar would unpack the second over the first
    assert!(members(&format!("{}{}", line('-', 1, "savegame/x"), line('-', 1, "./savegame/x"))).is_err());
    // the owner field is numeric: a user name (raw in tar's output, line breaks and all) is not read past
    assert!(members("-rw-r--r-- x/x 1 2026-12-14 09:00 savegame/q/g 1 2026-12-14 09:00 dinput8.dll\n").is_err());
    assert!(members("-rw-r--r-- 0/0 1 2026-12-14 09:00\n").is_err(), "no name");
    assert!(members("-rw-r--r-- 0/0 1x 2026-12-14 09:00 savegame/x\n").is_err());
    assert!(members("-rw-r--r-- 0/0 1 1969 09:00 savegame/x\n").is_err());
    // more entries than a backup holds
    let many: String = std::iter::once(line('d', 0, "savegame/")).chain((0..MAX_ENTRIES).map(|i| line('-', 0, &format!("savegame/{i}")))).collect();
    assert!(members(&many).unwrap_err().contains("more than"));
    assert_eq!(unescape("a\\040b\\\\"), None, "a backslash in a name");
    assert_eq!(unescape("a\\040b").as_deref(), Some("a b"));
    assert_eq!(unescape("a\\").as_deref(), None);
    assert_eq!(unescape("\\777").as_deref(), None);
}

/// A backup's layout: the save folder and kiln/data, each a folder, nothing else of the server's.
#[test]
fn backups_hold_the_save_and_kiln_data_only() {
    let m = |l: &str| members(l).unwrap();
    let good = [line('d', 0, "savegame/"), line('-', 12, "savegame/x"), line('d', 0, "kiln/data/"), line('-', 1, "kiln/data/worlds/w.json")].concat();
    assert_eq!(check_layout(&m(&good), "savegame"), Ok(()));
    for bad in ["enshrouded_server.json", "dinput8.dll", "kiln/mods/evil.dll", "kiln/config/kiln.json", "kiln/database", "savegame2/x", "logs/x.log"] {
        assert!(check_layout(&m(&line('-', 1, bad)), "savegame").is_err(), "{bad}");
    }
    // the kiln folder's own entry would give the server's kiln folder its mode
    assert!(check_layout(&m(&line('d', 0, "kiln/")), "savegame").is_err());
    // the save folder and kiln/data are folders
    assert!(check_layout(&m(&line('-', 1, "savegame")), "savegame").is_err());
    assert!(check_layout(&m(&line('-', 1, "kiln/data")), "savegame").is_err());
    assert!(check_layout(&m(&line('-', 1, "MySaves/x")), "MySaves").is_ok(), "the save folder by its own name");
    assert!(check_layout(&m(&line('-', 1, "kiln/mods/x")), "kiln").is_err(), "a save folder named kiln opens nothing more");
    assert_eq!(save_name(Some(Path::new("/data/server/savegame"))), "savegame");
    assert_eq!(save_name(None), "savegame");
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
        // the manager's own answer (manager.py `update`): the plan's action and notes
        Some("update") => json!({"ok": true, "action": "held", "localGameBuild": "1", "remoteGameBuild": "2",
            "notes": ["HOLDING Enshrouded update: local build=1, remote Steam build=2, Kiln=0.2.0. Kiln has not published build support"]}),
        Some("state") => json!({"ok": true, "state": "running", "held": false}),
        _ => json!({"ok": true}),
    });
    b.start("ann (control port)".into()).await.unwrap();
    b.stop("ann (control port)".into()).await.unwrap();
    b.restart_down("bo (control port)".into()).await.unwrap();
    match b.update(true, "ann (control port)".into()).await {
        TaskEnd::Held(_, why) => assert!(why.starts_with("HOLDING Enshrouded update"), "{why}"),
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

#[test]
fn an_update_the_image_held() {
    // lane E review: the manager answers a held update with `action: "held"` and its notes, never `held: true`; the task
    // ended `done` and the launcher said "Updated" for a game update it had held
    let held = held_update(&json!({"ok": true, "action": "held", "notes": ["HOLDING Enshrouded update: a.", "Then b."]}));
    assert_eq!(held.as_deref(), Some("HOLDING Enshrouded update: a. Then b."));
    assert_eq!(held_update(&json!({"ok": true, "held": true, "message": "why"})).as_deref(), Some("why"));
    assert_eq!(held_update(&json!({"ok": true, "action": "held"})).as_deref(), Some("the update is held"));
    for action in ["none", "update", "fresh_install", "forced", "offline_skip"] {
        assert_eq!(held_update(&json!({"ok": true, "action": action, "notes": ["x"]})), None, "{action}");
    }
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

/// A hand change in `/data/mods` shows in the list: an idle manager is asked for `mods_sync` before the list is read
/// (it places a Greeneye mod in `greeneye/`, where the list finds it); a busy one is not asked (the list would wait for
/// it), and an image without the command leaves the list as the server folder has it.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_list_asks_an_idle_manager_to_sync_the_mods_folder() {
    let d = temp("msync");
    let b = docker(&d);
    let ge = b.paths.server.join("greeneye/deshrouded");
    std::fs::create_dir_all(ge.join("voice")).unwrap();
    std::fs::write(ge.join("mod.json"), r#"{"id":"deshrouded","name":"Deshrouded","version":"1.0.7","dll":"deshrouded.dll","side":"both","api":2}"#).unwrap();
    std::fs::write(ge.join("deshrouded.dll"), crate::pe::build_test_dll(&["GreeneyeModStart"], b"")).unwrap();
    std::fs::write(ge.join("voice/song.wav"), b"RIFF").unwrap();
    let old_image = Arc::new(Mutex::new(false));
    let old = old_image.clone();
    let (seen, _m) = fake_manager(&b.paths.socket(), move |req| match req["cmd"].as_str() {
        Some("mods_sync") if *old.lock().unwrap() => json!({"ok": false, "why": "invalid", "error": "unknown command 'mods_sync'"}),
        Some("mods_sync") => json!({"ok": true, "changed": true, "synced": ["greeneye/deshrouded"]}),
        Some("mods_owner") => json!({"ok": true, "origin": "folder", "srcRel": "Deshrouded-1.0.7.zip", "writable": true}),
        _ => json!({"ok": false, "error": "unknown command"}),
    });
    let cmds = |seen: &Seen| -> Vec<String> { seen.lock().unwrap().drain(..).map(|r| r["cmd"].as_str().unwrap_or("").to_string()).collect() };
    let state = b.paths.state_file();
    for (doc, asked) in [
        (r#"{"state":"running"}"#, true),
        (r#"{"state":"held","held":true}"#, true),
        (r#"{"state":"running","task":"update","stage":"steamcmd"}"#, false),
        (r#"{"state":"starting"}"#, false),
    ] {
        std::fs::write(&state, doc).unwrap();
        let mods = b.mods().await.unwrap();
        let list = mods["mods"].as_array().unwrap();
        assert_eq!(list.len(), 1, "{mods}");
        assert_eq!((list[0]["unit"].as_str(), list[0]["kind"].as_str(), list[0]["origin"].as_str()), (Some("greeneye/deshrouded"), Some("greeneye"), Some("folder")));
        let want: &[&str] = if asked { &["mods_sync", "mods_owner"] } else { &["mods_owner"] };
        assert_eq!(cmds(&seen), want, "{doc}");
    }
    // no manager-state.json: not asked
    std::fs::remove_file(&state).unwrap();
    b.mods().await.unwrap();
    assert_eq!(cmds(&seen), ["mods_owner"]);
    // an image older than the command: the list as the server folder has it
    *old_image.lock().unwrap() = true;
    std::fs::write(&state, r#"{"state":"running"}"#).unwrap();
    let mods = b.mods().await.unwrap();
    assert_eq!(mods["mods"][0]["unit"], "greeneye/deshrouded");
    assert_eq!(cmds(&seen), ["mods_sync", "mods_owner"]);
    let _ = std::fs::remove_dir_all(&d);
}

/// The sources of a package laid out as the game folder, unpacked into `/data/mods` and switched off: the game
/// folder's own mod folders in a kind folder name their sources one level down (`mods_sync.py` `mod_sources`).
#[test]
fn switched_off_sources_in_the_game_folder_s_own_folders() {
    let d = temp("nested");
    let off = d.join(".kiln-disabled");
    for dir in ["kiln/mods/deshrouded-controls", "emf/mods/my-emf", "emf/other", "greeneye/deshrouded", "ember/mods/x"] {
        std::fs::create_dir_all(off.join(dir)).unwrap();
    }
    std::fs::write(off.join("kiln/mods/deshrouded-controls/kiln.mod.json"), "{}").unwrap();
    std::fs::create_dir_all(off.join("kiln/plugins")).unwrap();
    std::fs::write(off.join("kiln/plugins/helper.dll"), b"MZ").unwrap();
    // a kind folder that is a mod of its own (its manifest at its top) is one source; native/ has no game folder
    std::fs::create_dir_all(off.join("native/mods")).unwrap();
    std::fs::write(off.join("native/mods/native.json"), "{}").unwrap();
    std::fs::create_dir_all(off.join("set")).unwrap();
    std::fs::write(off.join("set/init.lua"), "").unwrap();
    assert_eq!(
        sources_in(&off),
        ["ember/mods/x", "emf/mods/my-emf", "emf/other", "greeneye/deshrouded", "kiln/mods/deshrouded-controls", "kiln/plugins/helper.dll", "native/mods", "set"]
            .map(String::from)
    );
    let _ = std::fs::remove_dir_all(&d);
}

/// A tar archive built by hand, gzipped with the system's gzip: what `tar -c` would not make (a user name with a line
/// break, an entry for `./`, a link). Each entry: name, type flag, data (a link's target), the user name its pax
/// header sets.
fn raw_tgz(dir: &Path, file: &str, entries: &[(&str, u8, &str, Option<&str>)]) -> PathBuf {
    fn header(name: &str, typ: u8, size: usize, link: &str) -> [u8; 512] {
        let mut h = [0u8; 512];
        h[..name.len()].copy_from_slice(name.as_bytes());
        h[100..108].copy_from_slice(if typ == b'5' { b"0000755\0" } else { b"0000644\0" });
        h[108..116].copy_from_slice(b"0000000\0");
        h[116..124].copy_from_slice(b"0000000\0");
        h[124..136].copy_from_slice(format!("{size:011o}\0").as_bytes());
        h[136..148].copy_from_slice(b"15000000000\0");
        h[156] = typ;
        h[157..157 + link.len()].copy_from_slice(link.as_bytes());
        h[257..263].copy_from_slice(b"ustar\0");
        h[263..265].copy_from_slice(b"00");
        h[265] = b'u';
        h[297] = b'g';
        h[148..156].copy_from_slice(b"        ");
        let sum: u32 = h.iter().map(|&b| u32::from(b)).sum();
        h[148..156].copy_from_slice(format!("{sum:06o}\0 ").as_bytes());
        h
    }
    fn push(out: &mut Vec<u8>, h: [u8; 512], data: &[u8]) {
        out.extend_from_slice(&h);
        out.extend_from_slice(data);
        out.resize(out.len().div_ceil(512) * 512, 0);
    }
    let mut out = Vec::new();
    for &(name, typ, data, uname) in entries {
        if let Some(u) = uname {
            // a pax record: "<length> uname=<value>\n", the length counting itself
            let body = format!(" uname={u}\n");
            let mut n = body.len() + 1;
            while format!("{n}{body}").len() != n {
                n = format!("{n}{body}").len();
            }
            let rec = format!("{n}{body}");
            push(&mut out, header("PaxHeaders/x", b'x', rec.len(), ""), rec.as_bytes());
        }
        let (data, link) = if matches!(typ, b'1' | b'2') { ("", data) } else { (data, "") };
        push(&mut out, header(name, typ, data.len(), link), data.as_bytes());
    }
    out.extend_from_slice(&[0u8; 1024]);
    let tar = dir.join(format!("{file}.tar"));
    std::fs::write(&tar, &out).unwrap();
    assert!(std::process::Command::new("gzip").arg("-nf").arg(&tar).status().unwrap().success());
    dir.join(format!("{file}.tar.gz"))
}

/// Real archives through the system's tar, as an import checks them.
#[test]
fn imported_archives_are_checked_as_tar_reads_them() {
    let d = temp("archives");
    let good = raw_tgz(&d, "good", &[("savegame/", b'5', "", None), ("savegame/x", b'0', "hello", None), ("kiln/data/", b'5', "", None), ("kiln/data/w.json", b'0', "{}\n", None), ("savegame/caf\u{e9} 1", b'0', "", None)]);
    let a = check_archive(&good, "gz", "savegame").unwrap();
    assert_eq!(a.top, ["savegame", "kiln"]);
    assert_eq!(a.unpacked, 8);
    // a user name with a line break: tar prints it raw, so a plain `tar -tv` shows a line of the save folder's here;
    // the member itself is dinput8.dll, beside the server
    let forged = raw_tgz(&d, "forged", &[("savegame/", b'5', "", None), ("dinput8.dll", b'0', "z", Some("x\n-rw-r--r-- x/x 1 2026-12-14 09:00 savegame/q"))]);
    let e = check_archive(&forged, "gz", "savegame").unwrap_err();
    assert!(e.contains("dinput8.dll"), "{e}");
    // `./` would give the server folder its mode; a `kiln/` entry the kiln folder
    let root = raw_tgz(&d, "root", &[("./", b'5', "", None), ("./savegame/", b'5', "", None), ("./savegame/x", b'0', "x", None)]);
    assert!(check_archive(&root, "gz", "savegame").unwrap_err().contains("./"));
    let kiln = raw_tgz(&d, "kiln", &[("savegame/", b'5', "", None), ("kiln/", b'5', "", None), ("kiln/data/", b'5', "", None)]);
    assert!(check_archive(&kiln, "gz", "savegame").is_err());
    for (n, typ, target) in [("hard", b'1', "savegame/x"), ("sym", b'2', "/etc/passwd")] {
        let t = raw_tgz(&d, n, &[("savegame/", b'5', "", None), ("savegame/x", b'0', "x", None), ("savegame/l", typ, target, None)]);
        assert!(check_archive(&t, "gz", "savegame").unwrap_err().contains("link"), "{n}");
    }
    let twice = raw_tgz(&d, "twice", &[("savegame/", b'5', "", None), ("savegame/x", b'0', "a", None), ("savegame/x", b'0', "b", None)]);
    assert!(check_archive(&twice, "gz", "savegame").unwrap_err().contains("twice"));
    let control = raw_tgz(&d, "control", &[("savegame/", b'5', "", None), ("savegame/a\nb", b'0', "", None)]);
    assert!(check_archive(&control, "gz", "savegame").is_err());
    std::fs::write(d.join("junk.tar.gz"), b"\x1f\x8bnot gzip").unwrap();
    assert!(check_archive(&d.join("junk.tar.gz"), "gz", "savegame").is_err());
    let _ = std::fs::remove_dir_all(&d);
}

/// A program's output is read up to the cap; past it the pipe closes and the program ends on it.
#[test]
fn capped_output_ends_the_program() {
    let started = std::time::Instant::now();
    let (out, cut) = run_capped(
        {
            let mut c = std::process::Command::new("yes");
            c.stdout(std::process::Stdio::piped());
            c
        },
        Duration::from_secs(30),
        Some(1000),
    )
    .unwrap();
    assert!(cut);
    assert_eq!(out.stdout.len(), 1000);
    assert!(started.elapsed() < Duration::from_secs(10));
    let (out, cut) = run_capped(
        {
            let mut c = std::process::Command::new("printf");
            c.arg("abc").stdout(std::process::Stdio::piped());
            c
        },
        Duration::from_secs(30),
        Some(3),
    )
    .unwrap();
    assert_eq!((out.stdout.as_slice(), cut, out.status.success()), (&b"abc"[..], false, true));
}
