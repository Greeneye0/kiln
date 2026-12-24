//! Pre-start ShroudForge asset pass (`kiln_manage::prepass` + `cook_ahead` integration):
//! covers client & server folders, Windows & Linux/Proton command resolution, Condition 2 (same
//! `cook_ahead::TASK_KIND`), Condition 3 (`RuntimeHold` / `active_runtime_versions`), Play join,
//! `give_way`, two launchers, launcher closed mid-pass with interrupted-stage repair, game update
//! & mod switch-off fingerprint invalidation, disk full / unwritable folder soft failure, and
//! live per-mod progress (`n of m`).
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook_ahead::{Ahead, Stop, TASK_KIND, fingerprint};
use kiln_manage::cooktools::Locate;
use kiln_manage::direct::{Host, StartMode, StartSettings};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::prepass::{
    self, HELPER_REL, Outcome, Plan, PrepassCmd, ProgressEvent, RUNTIME_REL, STOP_REL,
};
use kiln_manage::{give_way, state};
use serde_json::json;
use std::ffi::OsString;
use std::hash::Hasher;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(name: &str) -> Scratch {
    let dir = std::env::temp_dir().join(format!(
        "km-prepass-{name}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    Scratch(dir)
}

fn put(path: PathBuf, text: &str) {
    if let Some(p) = path.parent() {
        std::fs::create_dir_all(p).unwrap();
    }
    std::fs::write(path, text).unwrap();
}

fn make_exec(path: &Path, text: &str) {
    put(path.to_path_buf(), text);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o755)).unwrap();
    }
}

fn setup_install(root: &Path, name: &str, kind: GameKind, platform: Platform) -> GameInstall {
    let path = root.join(name);
    let (_, stem) = prepass::side_and_stem(kind);
    let exe = format!("{stem}.exe");
    put(path.join(&exe), "game-exe-v1");
    put(path.join(format!("{stem}.kfc")), "ORIGINAL-KFC");
    put(path.join(format!("{stem}.kfc_resources")), "ORIGINAL-RES");
    put(path.join(HELPER_REL), "fake-prepass-exe");
    put(path.join(RUNTIME_REL), "fake-sf-runtime-dll");
    put(path.join("kiln/plugins/shroudforge/version.json"), r#"{"version":"1.8.5"}"#);
    let helper_sha = kiln_manage::util::sha256(&path.join(HELPER_REL)).unwrap();
    let runtime_sha = kiln_manage::util::sha256(&path.join(RUNTIME_REL)).unwrap();
    let side_str = if kind == GameKind::Server { "server" } else { "client" };
    put(
        path.join("kiln/.install.json"),
        &json!({
            "format": 1,
            "installId": format!("inst-{name}"),
            "installed": "2026-12-23T00:00:00Z",
            "runtime": {
                "version": format!("0.2.0-dev.33.30-{name}"),
                "components": ["core", "shroudforge"]
            },
            "side": side_str,
            "files": [
                { "path": HELPER_REL, "sha256": helper_sha, "component": "shroudforge" },
                { "path": RUNTIME_REL, "sha256": runtime_sha, "component": "shroudforge" }
            ]
        })
        .to_string(),
    );
    put(
        path.join("kiln/kiln.json"),
        &json!({ "plugins": true, "shroudforge": { "backend": "hosted" } }).to_string(),
    );
    put(
        path.join("kiln/profile.json"),
        &json!({
            "format": 1,
            "id": "p",
            "generation": 1,
            "mods": {
                "shroudforge": [{ "id": "alpha", "path": "mods/alpha", "enabled": true }]
            }
        })
        .to_string(),
    );
    put(
        path.join("mods/alpha/mod.json"),
        &json!({
            "id": "alpha",
            "name": "Alpha Stacker",
            "version": "1.0.0",
            "capabilities": ["patch"]
        })
        .to_string(),
    );
    put(
        path.join("mods/alpha/extended.mod.json"),
        &json!({
            "schemaVersion": 1,
            "enabled": true,
            "targets": ["client", "server"]
        })
        .to_string(),
    );
    put(path.join("mods/alpha/src/mod.lua"), "return {}");
    GameInstall {
        id: format!("g-{name}"),
        kind,
        path,
        exe,
        app_id: if kind == GameKind::Server {
            kiln_manage::SERVER_APP_ID
        } else {
            kiln_manage::CLIENT_APP_ID
        },
        library: None,
        platform,
        prefix: None,
        build_id: Some("100".into()),
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    }
}

fn fp_of(install: &GameInstall) -> u64 {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    prepass::fingerprint_into(install, &mut h);
    h.finish()
}

fn python_bin() -> Option<PathBuf> {
    for cand in ["python3", "python"] {
        if let Ok(o) = std::process::Command::new(cand)
            .args(["-c", "import sys; print(sys.executable)"])
            .output()
            && o.status.success()
        {
            let p = String::from_utf8_lossy(&o.stdout).trim().to_owned();
            if !p.is_empty() {
                return Some(PathBuf::from(p));
            }
        }
    }
    None
}

#[test]
fn plan_checks_receipt_kiln_json_play_once_profile_and_both_sides() {
    let s = scratch("plan");
    // Client & Server both eligible when properly installed.
    let client = setup_install(&s.0, "client", GameKind::Client, Platform::Proton);
    let server = setup_install(&s.0, "server", GameKind::Server, Platform::Wine);

    let Plan::Due(due_c) = prepass::plan(&client) else {
        panic!("expected client Due, got {:?}", prepass::plan(&client));
    };
    assert_eq!(due_c.side, "client");
    assert_eq!(due_c.stem, "enshrouded");
    assert_eq!(due_c.kiln_version, "0.2.0-dev.33.30-client");

    let Plan::Due(due_s) = prepass::plan(&server) else {
        panic!("expected server Due, got {:?}", prepass::plan(&server));
    };
    assert_eq!(due_s.side, "server");
    assert_eq!(due_s.stem, "enshrouded_server");
    assert_eq!(due_s.kiln_version, "0.2.0-dev.33.30-server");

    // Play-once pending skips prepass.
    put(client.path.join(kiln_manage::paths::game::PLAY_ONCE), r#"{"mode":"no-mods"}"#);
    assert!(matches!(prepass::plan(&client), Plan::Skip(ref w) if w.contains("play-once")));
    std::fs::remove_file(client.path.join(kiln_manage::paths::game::PLAY_ONCE)).unwrap();

    // kiln.json backend switches: installed / kiln / plugins=false all skip.
    for cfg in [
        r#"{"plugins":false}"#,
        r#"{"shroudforge":{"backend":"installed"}}"#,
        r#"{"shroudforge":{"backend":"kiln"}}"#,
        r#"{"shroudforge":{"useInstalled":true}}"#,
    ] {
        put(client.path.join("kiln/kiln.json"), cfg);
        assert!(matches!(prepass::plan(&client), Plan::Skip(_)), "cfg={cfg}");
    }
    put(client.path.join("kiln/kiln.json"), r#"{"plugins":true,"shroudforge":{"backend":"hosted"}}"#);
    assert!(matches!(prepass::plan(&client), Plan::Due(_)));

    // Tampered kiln-prepass.exe (receipt sha256 mismatch) is refused.
    put(client.path.join(HELPER_REL), "tampered-bytes");
    assert!(matches!(prepass::plan(&client), Plan::Skip(ref w) if w.contains("receipt")));
    put(client.path.join(HELPER_REL), "fake-prepass-exe");
    assert!(matches!(prepass::plan(&client), Plan::Due(_)));

    // Mod switched off with no prior pass -> Skip; with prior applied pass -> Due (to restore clean!).
    put(
        client.path.join("mods/alpha/extended.mod.json"),
        r#"{"schemaVersion":1,"enabled":false,"targets":["client","server"]}"#,
    );
    assert!(matches!(prepass::plan(&client), Plan::Skip(_)));
    put(
        client.path.join("shroudforge/state.json"),
        r#"{"assets":{"status":"applied","completedAt":1700000000}}"#,
    );
    assert!(matches!(prepass::plan(&client), Plan::Due(_)));
}

#[test]
fn fingerprint_changes_on_game_update_mod_toggle_and_ignores_logs() {
    let s = scratch("fp");
    let client = setup_install(&s.0, "client", GameKind::Client, Platform::Proton);
    let fp0 = fp_of(&client);

    // Log files and dotfiles inside mod folder must NOT trigger a new prepass.
    put(client.path.join("mods/alpha/debug.log"), "some runtime log output");
    put(client.path.join("mods/alpha/.kiln-library.json"), "{}");
    assert_eq!(fp_of(&client), fp0);

    // Game update (enshrouded.exe changes size) invalidates fingerprint.
    put(client.path.join("enshrouded.exe"), "game-exe-v2-updated-build");
    let fp1 = fp_of(&client);
    assert_ne!(fp1, fp0);

    // Mod switched off invalidates fingerprint.
    put(
        client.path.join("mods/alpha/extended.mod.json"),
        r#"{"schemaVersion":1,"enabled":false,"targets":["client","server"]}"#,
    );
    let fp2 = fp_of(&client);
    assert_ne!(fp2, fp1);
}

#[test]
fn resolve_command_covers_windows_and_linux_proton_and_refuses_native_linux() {
    let s = scratch("cmd");
    let dirs = DataDirs::at(s.0.join("data"));
    let mut client = setup_install(&s.0, "client", GameKind::Client, Platform::Proton);
    let Plan::Due(due) = prepass::plan(&client) else { panic!("expected Due") };

    // 1. Windows host -> invokes kiln-prepass.exe directly.
    let win_cmd = prepass::resolve_command_on(true, &dirs, &client, &due, &[], &Host::default()).unwrap();
    assert_eq!(win_cmd.platform, "windows");
    assert_eq!(win_cmd.program, due.exe);
    assert!(win_cmd.args.contains(&OsString::from("--side")));
    assert!(win_cmd.args.contains(&OsString::from("client")));
    assert!(win_cmd.args.contains(&OsString::from("0.2.0-dev.33.30-client")));

    if cfg!(windows) {
        eprintln!("skipped on Windows: the Linux host parts (they need a Linux host's paths)");
        return;
    }

    // 2. Linux host without Proton or Wine -> refuses (never runs native Linux binary).
    let empty_host = Host {
        home: Some(s.0.join("empty-home")),
        xdg_data_home: Some(s.0.join("empty-xdg")),
        path: Some(OsString::new()),
        ..Host::default()
    };
    let err = prepass::resolve_command_on(false, &dirs, &client, &due, &[], &empty_host).unwrap_err();
    assert!(err.contains("no Proton or Wine"), "err={err}");

    // 3. Linux host with Proton + prefix -> uses <proton>/files/bin/wine with Z:\ paths & headless env.
    let proton = s.0.join("compat/GE-Proton10-4");
    make_exec(&proton.join("proton"), "#!/bin/sh\nexit 0\n");
    make_exec(&proton.join("files/bin/wine"), "#!/bin/sh\nexit 0\n");
    let pfx = s.0.join("compatdata/1203620/pfx");
    std::fs::create_dir_all(&pfx).unwrap();
    client.prefix = Some(pfx.clone());
    let linux_host = Host {
        home: Some(s.0.join("empty-home")),
        xdg_data_home: Some(s.0.join("empty-xdg")),
        path: Some(OsString::new()),
        shared: vec![s.0.join("compat")],
    };
    let lx_cmd = prepass::resolve_command_on(false, &dirs, &client, &due, &[], &linux_host).unwrap();
    assert_eq!(lx_cmd.platform, "proton");
    assert_eq!(lx_cmd.program, proton.join("files/bin/wine"));
    assert!(lx_cmd.args[0].to_string_lossy().starts_with("Z:\\"), "{:?}", lx_cmd.args);
    assert!(lx_cmd.env_remove.iter().any(|k| k == "DISPLAY"));
    assert!(lx_cmd.env_remove.iter().any(|k| k == "WAYLAND_DISPLAY"));
    assert!(lx_cmd.env.iter().any(|(k, v)| k == "WINEPREFIX" && v == &pfx.to_string_lossy()));
    assert!(lx_cmd.env.iter().any(|(k, v)| k == "WINEDEBUG" && v == "-all"));

    // 4. Linux host with a Windows-marked install -> refused.
    let win_install = setup_install(&s.0, "win-game", GameKind::Client, Platform::Windows);
    let Plan::Due(win_due) = prepass::plan(&win_install) else { panic!("expected Due") };
    assert!(prepass::resolve_command_on(false, &dirs, &win_install, &win_due, &[], &linux_host).is_err());
}

#[test]
fn run_command_streams_progress_holds_runtime_version_and_recovers_on_cancel_or_kill() {
    let Some(py) = python_bin() else {
        eprintln!("skipped: no python3");
        return;
    };
    let s = scratch("run");
    let client = setup_install(&s.0, "run-client", GameKind::Client, Platform::Proton);
    let Plan::Due(due) = prepass::plan(&client) else { panic!("expected Due") };

    // A tiny Python fake helper imitating kiln-prepass.exe stdout protocol & modes.
    let fake = s.0.join("fake_prepass.py");
    put(
        fake.clone(),
        r#"import json, pathlib, sys, time
mode = sys.argv[1]
game = pathlib.Path(sys.argv[2])
if mode == 'applied':
    print(json.dumps({"type":"progress","stage":"mod","modId":"alpha","modName":"Alpha Stacker","current":1,"total":2}), flush=True)
    time.sleep(0.05)
    print(json.dumps({"type":"progress","stage":"mod","modId":"beta","modName":"Beta Tweaker","current":2,"total":2}), flush=True)
    print(json.dumps({"type":"result","status":"done","applied":True,"tookMs":1234,"mods":2}), flush=True)
    sys.exit(0)
if mode == 'busy':
    print(json.dumps({"type":"result","status":"busy","reason":"game running"}), flush=True)
    sys.exit(10)
if mode == 'disk-full':
    print(json.dumps({"type":"result","status":"failed","reason":"no space left on device"}), flush=True)
    sys.exit(1)
if mode == 'coop-stop':
    print(json.dumps({"type":"progress","stage":"mod","modId":"alpha","modName":"Alpha Stacker","current":1,"total":2}), flush=True)
    stop = game / 'kiln' / 'state' / 'prepass.stop'
    for _ in range(200):
        if stop.exists():
            print(json.dumps({"type":"result","status":"stopped","reason":"stopped"}), flush=True)
            sys.exit(11)
        time.sleep(0.02)
    sys.exit(1)
if mode == 'hung-mid-commit':
    stage = game / '.enshrouded.shroudforge-stage'
    stage.mkdir(parents=True, exist_ok=True)
    (stage / 'enshrouded.kfc.rollback').write_bytes(b'ORIGINAL-KFC')
    (stage / 'enshrouded.kfc_resources.rollback').write_bytes(b'ORIGINAL-RES')
    (stage / 'pending.json').write_text('[["enshrouded.kfc_resources",true],["enshrouded.kfc",true]]')
    (game / 'enshrouded.kfc_resources').write_bytes(b'HALF-WRITTEN-CORRUPT')
    print(json.dumps({"type":"progress","stage":"commit","modId":"","modName":"","current":2,"total":2}), flush=True)
    time.sleep(60)
"#,
    );

    let cmd_for = |mode: &str| PrepassCmd {
        program: py.clone(),
        args: vec![
            fake.as_os_str().to_os_string(),
            OsString::from(mode),
            client.path.as_os_str().to_os_string(),
        ],
        env: Vec::new(),
        env_remove: Vec::new(),
        cwd: client.path.clone(),
        platform: "test",
    };

    // 1. Applied + live progress + Condition 3 RuntimeHold active DURING execution and released after!
    let mut events = Vec::<ProgressEvent>::new();
    let mut held_during = false;
    let out = prepass::run_command(
        &client,
        &due,
        &cmd_for("applied"),
        true,
        Duration::from_secs(30),
        &mut |ev| {
            if prepass::active_runtime_versions().iter().any(|v| v == "0.2.0-dev.33.30-run-client") {
                held_during = true;
            }
            events.push(ev.clone());
        },
        &|| false,
    );
    assert_eq!(out, Outcome::Applied { took_ms: 1234, mods: Some(2) });
    assert!(held_during, "Condition 3: installed Kiln version must be held while prepass runs");
    assert!(!prepass::active_runtime_versions().iter().any(|v| v == "0.2.0-dev.33.30-run-client"));
    assert_eq!(events.len(), 2);
    assert_eq!((events[0].mod_name.as_str(), events[0].current, events[0].total), ("Alpha Stacker", 1, 2));
    assert_eq!((events[1].mod_name.as_str(), events[1].current, events[1].total), ("Beta Tweaker", 2, 2));

    // 2. Busy & disk-full failure.
    assert_eq!(
        prepass::run_command(&client, &due, &cmd_for("busy"), true, Duration::from_secs(10), &mut |_| {}, &|| false),
        Outcome::Busy
    );
    assert!(matches!(
        prepass::run_command(&client, &due, &cmd_for("disk-full"), true, Duration::from_secs(10), &mut |_| {}, &|| false),
        Outcome::Failed(ref msg) if msg.contains("no space")
    ));

    // 3. Cooperative stop on should_stop().
    let stop_now = AtomicBool::new(false);
    let out = prepass::run_command(
        &client,
        &due,
        &cmd_for("coop-stop"),
        true,
        Duration::from_secs(10),
        &mut |_| stop_now.store(true, Ordering::SeqCst),
        &|| stop_now.load(Ordering::SeqCst),
    );
    assert_eq!(out, Outcome::Canceled);
    assert!(!client.path.join(STOP_REL).exists());

    // 4. Hung helper killed mid-commit -> process tree killed & recover_stage restores rollback bytes!
    let stop_hung = AtomicBool::new(false);
    let t0 = Instant::now();
    let out = prepass::run_command(
        &client,
        &due,
        &cmd_for("hung-mid-commit"),
        true,
        Duration::from_secs(15),
        &mut |_| stop_hung.store(true, Ordering::SeqCst),
        &|| stop_hung.load(Ordering::SeqCst),
    );
    assert_eq!(out, Outcome::Canceled);
    assert!(
        t0.elapsed() >= prepass::COOP_STOP_WAIT.saturating_sub(Duration::from_millis(200))
            && t0.elapsed() < Duration::from_secs(10)
    );
    assert_eq!(std::fs::read(client.path.join("enshrouded.kfc")).unwrap(), b"ORIGINAL-KFC");
    assert_eq!(std::fs::read(client.path.join("enshrouded.kfc_resources")).unwrap(), b"ORIGINAL-RES");
    assert!(!client.path.join(".enshrouded.shroudforge-stage").exists());
}

#[test]
fn cook_ahead_integrates_prepass_under_same_task_kind_with_give_way_two_launchers_play_join_and_stop() {
    if cfg!(windows) {
        eprintln!("skipped on Windows: the helper is started through a made-up Wine");
        return;
    }
    let Some(py) = python_bin() else {
        eprintln!("skipped: no python3");
        return;
    };
    // Condition 2: still the exact same TASK_KIND ("cook_ahead"), never a new task kind.
    assert_eq!(TASK_KIND, "cook_ahead");

    let s = scratch("ahead");
    let dirs = DataDirs::at(s.0.join("data"));
    let game = setup_install(&s.0, "game", GameKind::Client, Platform::Wine);

    // Fake "wine" runner that invokes our Python prepass simulator so Ahead::pass_with_prepass runs it end-to-end!
    let ctl = s.0.join("ctl");
    std::fs::create_dir_all(&ctl).unwrap();
    let fake_wine_dir = s.0.join("fake-wine");
    let fake_wine = fake_wine_dir.join("bin/wine");
    make_exec(
        &fake_wine,
        &format!(
            r#"#!{}
import json, pathlib, sys, time
ctl = pathlib.Path({:?})
game = pathlib.Path({:?})
(ctl / 'runs').open('a').write('run\n')
print(json.dumps({{"type":"progress","stage":"mod","modId":"alpha","modName":"Alpha Stacker","current":1,"total":1}}), flush=True)
(ctl / 'started').write_text('1')
if (ctl / 'corrupt-stage').exists():
    stage = game / '.enshrouded.shroudforge-stage'
    stage.mkdir(parents=True, exist_ok=True)
    (stage / 'enshrouded.kfc.rollback').write_bytes(b'ORIGINAL-KFC')
    (stage / 'enshrouded.kfc_resources.rollback').write_bytes(b'ORIGINAL-RES')
    (stage / 'pending.json').write_text('[["enshrouded.kfc_resources",true],["enshrouded.kfc",true]]')
    (game / 'enshrouded.kfc_resources').write_bytes(b'HALF-WRITTEN-CORRUPT')
deadline = time.time() + 30
stop = game / 'kiln' / 'state' / 'prepass.stop'
while (ctl / 'hold').exists() and time.time() < deadline:
    if stop.exists() and not (ctl / 'ignore-stop').exists():
        print(json.dumps({{"type":"result","status":"stopped","reason":"stopped"}}), flush=True)
        sys.exit(11)
    time.sleep(0.02)
if (ctl / 'fail').exists():
    print(json.dumps({{"type":"result","status":"failed","reason":"disk full"}}), flush=True)
    sys.exit(1)
print(json.dumps({{"type":"result","status":"done","applied":True,"tookMs":500,"mods":1}}), flush=True)
sys.exit(0)
"#,
            py.display(),
            ctl,
            game.path
        ),
    );
    kiln_manage::game::write_record(&dirs, &game, None).unwrap();
    kiln_manage::game::set_start(
        &dirs,
        &game.id,
        &StartSettings { mode: Some(StartMode::Direct), runner: Some(fake_wine_dir), prefix: None },
        &[],
    )
    .unwrap();

    let ahead = Arc::new(Ahead::default());
    let locate = Locate::default();

    // 1. Two launchers: while launcher 1 holds cook.lock (state::lock_game), launcher 2's cook_ahead stops Asked.
    {
        let _other_launcher = state::lock_game(&game.path, Duration::ZERO, &|| false).unwrap();
        let round = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
        assert_eq!(round.stop, Stop::Asked);
        assert!(!ctl.join("runs").exists(), "second launcher must never start prepass while locked");
    }

    // 2. Normal cook_ahead round runs prepass, streams progress, settles (second wake does not re-run!).
    let seen = Arc::new(Mutex::new(Vec::<ProgressEvent>::new()));
    let seen_cb = seen.clone();
    let round = ahead.pass_with_prepass(
        &dirs,
        &game,
        &locate,
        &mut |_, _, _, _| {},
        &mut |ev| seen_cb.lock().unwrap().push(ev.clone()),
        &|| false,
    );
    assert_eq!(round.stop, Stop::Done);
    assert_eq!(seen.lock().unwrap().len(), 1);
    assert_eq!(std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(), 1);

    // Second round with nothing changed hits settled immediately (does NOT re-run prepass).
    let round2 = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
    assert_eq!(round2.stop, Stop::Done);
    assert_eq!(std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(), 1);

    // 3. Play joins running prepass via Ahead::join_with_prepass, receives live progress, waits for finish.
    ahead.forget();
    put(ctl.join("hold"), "1");
    let _ = std::fs::remove_file(ctl.join("started"));
    let a1 = ahead.clone();
    let d1 = dirs.clone();
    let g1 = game.clone();
    let bg = std::thread::spawn(move || a1.pass(&d1, &g1, &Locate::default(), &mut |_, _, _, _| {}, &|| false));
    let deadline = Instant::now() + Duration::from_secs(10);
    while !ctl.join("started").exists() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(ctl.join("started").exists());
    // Condition 3: active_runtime_versions() holds the installed version while cook_ahead runs prepass!
    assert!(prepass::active_runtime_versions().iter().any(|v| v == "0.2.0-dev.33.30-game"));

    let join_events = Arc::new(Mutex::new(Vec::<ProgressEvent>::new()));
    let je = join_events.clone();
    let ctl_rel = ctl.clone();
    let releaser = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(120));
        let _ = std::fs::remove_file(ctl_rel.join("hold"));
    });
    let joined = ahead.join_with_prepass(&mut |_, _, _, _| {}, &mut |ev| je.lock().unwrap().push(ev.clone()), &|| false);
    releaser.join().unwrap();
    let bg_round = bg.join().unwrap();
    drop(joined);
    assert_eq!(bg_round.stop, Stop::Done);
    assert!(bg_round.joined);
    assert!(!join_events.lock().unwrap().is_empty(), "Play join must receive running prepass progress");

    // 4. give_way::ask stops running prepass cleanly (Stop::Asked) for 1.0 updates/Undo/install.
    ahead.forget();
    put(ctl.join("hold"), "1");
    let _ = std::fs::remove_file(ctl.join("started"));
    let a2 = ahead.clone();
    let d2 = dirs.clone();
    let g2 = game.clone();
    let bg2 = std::thread::spawn(move || a2.pass(&d2, &g2, &Locate::default(), &mut |_, _, _, _| {}, &|| false));
    let deadline = Instant::now() + Duration::from_secs(10);
    while !ctl.join("started").exists() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(ctl.join("started").exists(), "step 4 prepass did not start");
    let asked = give_way::ask(&game.path);
    let bg2_round = bg2.join().unwrap();
    drop(asked);
    let _ = std::fs::remove_file(ctl.join("hold"));
    assert_eq!(bg2_round.stop, Stop::Asked);

    // 5. Launcher closed in the middle (Ahead::stop) with hung helper mid-commit -> kills helper & repairs stage!
    ahead.forget();
    put(ctl.join("hold"), "1");
    put(ctl.join("ignore-stop"), "1");
    put(ctl.join("corrupt-stage"), "1");
    let _ = std::fs::remove_file(ctl.join("started"));
    let a3 = ahead.clone();
    let d3 = dirs.clone();
    let g3 = game.clone();
    let bg3 = std::thread::spawn(move || a3.pass(&d3, &g3, &Locate::default(), &mut |_, _, _, _| {}, &|| false));
    let deadline = Instant::now() + Duration::from_secs(10);
    while !ctl.join("started").exists() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(ctl.join("started").exists(), "step 5 prepass did not start");
    ahead.stop(Duration::from_secs(10));
    let bg3_round = bg3.join().unwrap();
    let _ = std::fs::remove_file(ctl.join("hold"));
    let _ = std::fs::remove_file(ctl.join("ignore-stop"));
    let _ = std::fs::remove_file(ctl.join("corrupt-stage"));
    assert_eq!(bg3_round.stop, Stop::Canceled);
    assert_eq!(std::fs::read(game.path.join("enshrouded.kfc")).unwrap(), b"ORIGINAL-KFC");
    assert_eq!(std::fs::read(game.path.join("enshrouded.kfc_resources")).unwrap(), b"ORIGINAL-RES");
    assert!(!game.path.join(".enshrouded.shroudforge-stage").exists());

    // 6. Failing prepass (e.g. disk full) fails softly and does not spin-loop until an input changes.
    ahead.forget();
    let runs_before_fail = std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count();
    put(ctl.join("fail"), "1");
    let r_fail = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
    assert_eq!(r_fail.stop, Stop::Done);
    assert_eq!(std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(), runs_before_fail + 1);
    ahead.forget();
    let r_skip_repeat = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
    assert_eq!(r_skip_repeat.stop, Stop::Done);
    assert_eq!(
        std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(),
        runs_before_fail + 1,
        "failed prepass must not retry in background until inputs change"
    );

    // Changing a mod file changes cook_ahead::fingerprint and allows retry once inputs change.
    let fp_before = fingerprint(&dirs, &game);
    let _ = std::fs::remove_file(ctl.join("fail"));
    put(game.path.join("mods/alpha/src/mod.lua"), "return { updated = true }");
    assert_ne!(fingerprint(&dirs, &game), fp_before);
    let r_retry = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
    assert_eq!(r_retry.stop, Stop::Done);
    assert_eq!(std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(), runs_before_fail + 2);
}

#[test]
fn recover_stage_restores_rollback_removes_partials_and_refuses_symlinks() {
    let s = scratch("recover");
    let game = s.0.join("game");
    std::fs::create_dir_all(&game).unwrap();
    put(game.join("enshrouded.kfc"), "HALF");
    put(game.join("enshrouded.kfc_resources"), "HALF-RES");
    put(game.join("enshrouded.kfc.bak.partial"), "partial-backup");
    let stage = game.join(".enshrouded.shroudforge-stage");
    put(stage.join("enshrouded.kfc.rollback"), "CLEAN-KFC");
    put(stage.join("enshrouded.kfc_resources.rollback"), "CLEAN-RES");
    put(
        stage.join("pending.json"),
        r#"[["enshrouded.kfc_resources",true],["enshrouded.kfc",true]]"#,
    );

    assert_eq!(prepass::recover_stage(&game, "enshrouded").unwrap(), true);
    assert_eq!(std::fs::read(game.join("enshrouded.kfc")).unwrap(), b"CLEAN-KFC");
    assert_eq!(std::fs::read(game.join("enshrouded.kfc_resources")).unwrap(), b"CLEAN-RES");
    assert!(!stage.exists());
    assert!(!game.join("enshrouded.kfc.bak.partial").exists());

    // Symlink stage directory is refused without following it.
    #[cfg(unix)]
    {
        let outside = s.0.join("outside");
        put(outside.join("precious.txt"), "keep");
        std::os::unix::fs::symlink(&outside, &stage).unwrap();
        assert!(prepass::recover_stage(&game, "enshrouded").is_err());
        assert_eq!(std::fs::read(outside.join("precious.txt")).unwrap(), b"keep");
    }
}

#[test]
fn review_regressions_receipt_cwd_rented_fingerprint_panic_and_unrelated_cook() {
    let s = scratch("review-reg");
    let dirs = DataDirs::at(s.0.join("data"));
    let mut client = setup_install(&s.0, "client", GameKind::Client, Platform::Proton);

    // 1. Receipt MUST explicitly list and verify BOTH helper and runtime DLL (missing entry must NOT bypass SHA-256).
    let no_helper_receipt = json!({
        "format": 1,
        "installId": "inst-client",
        "installed": "2026-12-23T00:00:00Z",
        "runtime": { "version": "0.2.0-dev.33.30-client", "components": ["core", "shroudforge"] },
        "side": "client",
        "files": []
    });
    put(client.path.join("kiln/.install.json"), &no_helper_receipt.to_string());
    assert!(
        matches!(prepass::plan(&client), Plan::Skip(_)),
        "missing helper/runtime entry in receipt.files must be refused, got {:?}",
        prepass::plan(&client)
    );

    // Put helper in receipt, tamper runtime DLL (or omit runtime DLL from receipt) -> must be refused.
    let helper_sha = kiln_manage::util::sha256(&client.path.join(HELPER_REL)).unwrap();
    let only_helper_receipt = json!({
        "format": 1,
        "installId": "inst-client",
        "installed": "2026-12-23T00:00:00Z",
        "runtime": { "version": "0.2.0-dev.33.30-client", "components": ["core", "shroudforge"] },
        "side": "client",
        "files": [{ "path": HELPER_REL, "sha256": helper_sha, "component": "shroudforge" }]
    });
    put(client.path.join("kiln/.install.json"), &only_helper_receipt.to_string());
    assert!(
        matches!(prepass::plan(&client), Plan::Skip(_)),
        "missing runtime DLL entry in receipt.files must be refused, got {:?}",
        prepass::plan(&client)
    );

    // Put BOTH helper and runtime DLL in receipt -> Due! Then tamper runtime DLL -> Skip!
    let runtime_sha = kiln_manage::util::sha256(&client.path.join(RUNTIME_REL)).unwrap();
    let full_receipt = json!({
        "format": 1,
        "installId": "inst-client",
        "installed": "2026-12-23T00:00:00Z",
        "runtime": { "version": "0.2.0-dev.33.30-client", "components": ["core", "shroudforge"] },
        "side": "client",
        "files": [
            { "path": HELPER_REL, "sha256": helper_sha, "component": "shroudforge" },
            { "path": RUNTIME_REL, "sha256": runtime_sha, "component": "shroudforge" }
        ]
    });
    put(client.path.join("kiln/.install.json"), &full_receipt.to_string());
    let Plan::Due(due) = prepass::plan(&client) else {
        panic!("expected Due with both helper and runtime verified");
    };
    put(client.path.join(RUNTIME_REL), "tampered-runtime-dll");
    assert!(matches!(prepass::plan(&client), Plan::Skip(_)), "tampered runtime DLL must be refused");
    put(client.path.join(RUNTIME_REL), "fake-sf-runtime-dll");

    // 2. Rented/remote/control install source and low disk space must be refused by plan().
    let mut rented = client.clone();
    rented.source = "rented".into();
    assert!(matches!(prepass::plan(&rented), Plan::Skip(_)), "rented install must be refused");
    let need = prepass::required_free_bytes(&client.path, "enshrouded");
    assert!(need > 256 * 1024 * 1024);
    assert!(
        matches!(prepass::plan_with_free_space(&client, Some(need - 1)), Plan::Skip(ref w) if w.contains("free disk space")),
        "low disk space must skip prepass"
    );
    assert!(matches!(prepass::plan_with_free_space(&client, Some(need)), Plan::Due(_)));

    // 2b. active_runtime_versions() deduplicates concurrent holds of the same version.
    {
        let _h1 = prepass::RuntimeHold::new("dup-ver-1");
        let _h2 = prepass::RuntimeHold::new("dup-ver-1");
        let count = prepass::active_runtime_versions().iter().filter(|v| *v == "dup-ver-1").count();
        assert_eq!(count, 1, "active_runtime_versions must dedup concurrent holds");
    }
    assert!(!prepass::active_runtime_versions().iter().any(|v| v == "dup-ver-1"));

    // 3. PrepassCmd.cwd must be due.runtime_dir (NOT install.path) to prevent game-folder DLL hijacking.
    let win_cmd = prepass::resolve_command_on(true, &dirs, &client, &due, &[], &Host::default()).unwrap();
    assert_eq!(win_cmd.cwd, due.runtime_dir, "Windows cwd must be runtime_dir, not game folder");

    // 4. fingerprint_into must change when kiln/profile.json, .kfc_resources, or .kfc.bak changes.
    let fp0 = fp_of(&client);
    put(client.path.join("enshrouded.kfc_resources"), "UPDATED-RESOURCES-BYTES");
    let fp_res = fp_of(&client);
    assert_ne!(fp_res, fp0, "fingerprint must include .kfc_resources");
    put(client.path.join("enshrouded.kfc.bak"), "CLEAN-BAK");
    let fp_bak = fp_of(&client);
    assert_ne!(fp_bak, fp_res, "fingerprint must include .kfc.bak");
    put(
        client.path.join("kiln/profile.json"),
        &json!({
            "format": 1, "id": "p", "generation": 2,
            "mods": { "shroudforge": [{ "id": "alpha", "path": "mods/alpha", "enabled": true }] }
        })
        .to_string(),
    );
    let fp_prof = fp_of(&client);
    assert_ne!(fp_prof, fp_bak, "fingerprint must include kiln/profile.json");

    // 5. Panic inside on_progress callback must still kill child, repair interrupted stage, and drop RuntimeHold.
    let Some(py) = python_bin() else { return };
    let pid_file = s.0.join("panic-child.pid");
    let fake = s.0.join("fake_panic.py");
    put(
        fake.clone(),
        &format!(
            r#"import json, os, pathlib, sys, time
game = pathlib.Path({:?})
pathlib.Path({:?}).write_text(str(os.getpid()))
stage = game / '.enshrouded.shroudforge-stage'
stage.mkdir(parents=True, exist_ok=True)
(stage / 'enshrouded.kfc.rollback').write_bytes(b'ORIGINAL-KFC')
(stage / 'enshrouded.kfc_resources.rollback').write_bytes(b'ORIGINAL-RES')
(stage / 'pending.json').write_text('[["enshrouded.kfc_resources",true],["enshrouded.kfc",true]]')
(game / 'enshrouded.kfc_resources').write_bytes(b'HALF-WRITTEN-PANIC')
print(json.dumps({{"type":"progress","stage":"mod","modId":"alpha","modName":"Alpha","current":1,"total":1}}), flush=True)
time.sleep(60)
"#,
            client.path, pid_file
        ),
    );
    let cmd = PrepassCmd {
        program: py.clone(),
        args: vec![fake.as_os_str().to_os_string()],
        env: Vec::new(),
        env_remove: Vec::new(),
        cwd: due.runtime_dir.clone(),
        platform: "test",
    };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        prepass::run_command(
            &client,
            &due,
            &cmd,
            true,
            Duration::from_secs(10),
            &mut |_| panic!("simulated callback panic"),
            &|| false,
        )
    }));
    assert!(res.is_err());
    assert!(
        !prepass::active_runtime_versions().iter().any(|v| v == &due.kiln_version),
        "RuntimeHold must release on panic"
    );
    assert_eq!(
        std::fs::read(client.path.join("enshrouded.kfc_resources")).unwrap(),
        b"ORIGINAL-RES",
        "interrupted stage must be repaired on callback panic"
    );
    assert!(
        !client.path.join(".enshrouded.shroudforge-stage").exists(),
        "stage dir must be cleaned on callback panic"
    );
    #[cfg(unix)]
    if let Ok(pid_str) = std::fs::read_to_string(&pid_file)
        && let Ok(pid) = pid_str.trim().parse::<i32>()
    {
        // Child must have been killed and reaped (kill(pid, 0) fails with ESRCH).
        assert_ne!(unsafe { libc::kill(pid, 0) }, 0, "orphan child pid {pid} still alive after panic");
    }

    if cfg!(windows) {
        eprintln!("skipped on Windows: the unrelated-cook part (its helper is started through a made-up Wine)");
        return;
    }

    // 6. Unrelated Kiln mod cook / state change must NOT respawn prepass when sf_fingerprint is unchanged!
    let ctl = s.0.join("ctl-unrel");
    std::fs::create_dir_all(&ctl).unwrap();
    let fake_wine_dir = s.0.join("fake-wine-unrel");
    make_exec(
        &fake_wine_dir.join("bin/wine"),
        &format!(
            r#"#!{}
import json, pathlib, sys
ctl = pathlib.Path({:?})
(ctl / 'runs').open('a').write('run\n')
print(json.dumps({{"type":"result","status":"done","applied":True,"tookMs":10,"mods":1}}), flush=True)
sys.exit(0)
"#,
            py.display(),
            ctl
        ),
    );
    client.platform = Platform::Wine;
    kiln_manage::game::write_record(&dirs, &client, None).unwrap();
    kiln_manage::game::set_start(
        &dirs,
        &client.id,
        &StartSettings { mode: Some(StartMode::Direct), runner: Some(fake_wine_dir), prefix: None },
        &[],
    )
    .unwrap();
    let ahead = Ahead::default();
    let locate = Locate::default();
    assert_eq!(ahead.pass(&dirs, &client, &locate, &mut |_, _, _, _| {}, &|| false).stop, Stop::Done);
    assert_eq!(std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(), 1);
    // Simulate an unrelated Kiln mod cook changing kiln/state/cooked.json (cook_ahead::fingerprint changes, sf_fingerprint does NOT).
    put(client.path.join("kiln/state/cooked.json"), r#"{"format":1,"mods":{"unrelated":{"identity":"v2"}}}"#);
    assert_eq!(ahead.pass(&dirs, &client, &locate, &mut |_, _, _, _| {}, &|| false).stop, Stop::Done);
    assert_eq!(
        std::fs::read_to_string(ctl.join("runs")).unwrap().lines().count(),
        1,
        "unrelated Kiln mod cook must NOT respawn prepass when SF inputs did not change"
    );
}
