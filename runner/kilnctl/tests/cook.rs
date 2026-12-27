// SPDX-License-Identifier: MIT
//! The real command, isolated from the player's games and data. No Python needed.
#![cfg(feature = "cook")]

use kiln_manage::{data_folder::DataLock, library::TempDir};
use std::fs;
use std::io::{BufRead, BufReader, Write};
use std::path::Path;
use std::process::{Command, Stdio};

fn cli(root: &Path) -> Command {
    let mut c = Command::new(env!("CARGO_BIN_EXE_kilnctl"));
    c.current_dir(root).env("KILN_DATA_DIR", root.join("data"));
    for key in ["HOME", "USERPROFILE", "APPDATA", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME"] {
        c.env(key, root);
    }
    c
}

fn run(root: &Path, args: &[&str], code: i32) -> String {
    let o = cli(root).args(args).output().unwrap();
    let text = format!("{}{}", String::from_utf8_lossy(&o.stdout), String::from_utf8_lossy(&o.stderr));
    assert_eq!(o.status.code(), Some(code), "{args:?}: {text}");
    text
}

#[test]
fn check_only_reports_the_activated_mods_and_never_cooks() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-cook").unwrap();
    let root = tmp.path();
    fs::create_dir_all(root.join("my game/kiln")).unwrap();
    fs::write(root.join("my game/enshrouded.exe"), b"MZ").unwrap();
    fs::create_dir_all(root.join("forge/assets")).unwrap();
    fs::write(root.join("forge/kiln.mod.json"), br#"{"id":"forge","name":"The Forge","version":"1.0.0","side":"client","apiVersion":"0.2"}"#).unwrap();
    fs::write(root.join("forge/assets/cook.json"), b"{}").unwrap();
    run(root, &["library", "import", "forge"], 0);
    run(root, &["profile", "create", "smith"], 0);
    run(root, &["profile", "add", "smith", "kiln:forge"], 0);
    let check = ["cook", "--check", "--dir", "my game"];
    let activate = ["client", "activate", "smith", "--dir", "my game"];
    run(root, &check, 0); // saved, not active
    let note = run(root, &activate, 0);
    assert!(note.contains("The Forge") && note.contains("kilnctl cook") && note.contains("--dir"), "{note}");
    let due = run(root, &check, 1);
    assert!(due.contains("The Forge (forge)") && due.contains("not cooked"), "{due}");
    assert!(!root.join("my game/kiln/state/cooked.json").exists());
    assert!(!root.join("data/cooktools").exists());
    run(root, &["profile", "disable", "smith", "kiln:forge"], 0);
    assert!(!run(root, &activate, 0).contains("kilnctl cook"));
    run(root, &check, 0);
    let missing = run(root, &["cook", "--dir", "my game", "--mod", "forge"], 1);
    assert!(missing.contains("forge is not a mod"), "{missing}");
}

#[test]
fn a_server_is_never_a_cook_target() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-server").unwrap();
    let root = tmp.path();
    fs::write(root.join("enshrouded_server.exe"), b"MZ").unwrap();
    assert!(run(root, &["cook", "--dir", "."], 1).contains("dedicated server"));
    assert!(run(root, &["cook", "--check", "--dir", "."], 2).contains("dedicated server"));
}

#[test]
fn check_errors_are_distinct_from_due_even_during_a_data_move() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-check").unwrap();
    let root = tmp.path();
    fs::write(root.join("enshrouded.exe"), b"MZ").unwrap();
    fs::create_dir_all(root.join("kiln")).unwrap();
    fs::write(root.join("kiln/profile.json"), b"{").unwrap();
    let check = ["cook", "--check", "--dir", "."];
    assert!(run(root, &check, 2).contains("profile.json"));
    fs::create_dir_all(root.join("data")).unwrap();
    let _held = DataLock::exclusive(&root.join("data")).unwrap().unwrap();
    assert!(run(root, &check, 2).contains("moving or recovering"));
    assert!(run(root, &["cook", "--dir", "."], 1).contains("moving or recovering"));
}

#[test]
fn steam_folders_need_real_only_for_writes() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-steam").unwrap();
    let root = tmp.path();
    let dir = "SteamApps/Common/My Game";
    fs::create_dir_all(root.join(dir)).unwrap();
    fs::write(root.join(dir).join("enshrouded.exe"), b"MZ").unwrap();
    run(root, &["cook", "--dir", dir, "--check"], 0);
    assert!(run(root, &["cook", "--dir", dir], 1).contains("--real"));
    run(root, &["cook", "--dir", dir, "--real"], 0);
}

#[cfg(target_os = "linux")]
#[test]
fn running_client_is_refused_before_touching_the_game() {
    use std::os::unix::process::CommandExt;
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-running").unwrap();
    let root = tmp.path();
    fs::create_dir(root.join("kiln")).unwrap();
    fs::write(root.join("enshrouded.exe"), b"MZ").unwrap();
    // Like Wine, argv[0] names the game and cwd names the install. Closing stdin ends the stand-in.
    let mut game = Command::new("cat").arg0("enshrouded.exe").current_dir(root).stdin(Stdio::piped()).spawn().unwrap();
    let out = cli(root).args(["cook", "--dir", "."]).output().unwrap();
    game.wait().unwrap();
    assert_eq!(out.status.code(), Some(1));
    assert!(String::from_utf8_lossy(&out.stderr).contains("Close the game"), "{out:?}");
    assert!(!root.join("kiln/state").exists());
}

#[test]
fn a_cook_waits_for_the_launcher_then_checks_for_a_recent_start() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-wait").unwrap();
    let root = tmp.path();
    fs::create_dir_all(root.join("kiln")).unwrap();
    fs::create_dir_all(root.join("data/installs")).unwrap();
    fs::write(root.join("enshrouded.exe"), b"MZ").unwrap();
    let _shared = DataLock::shared(&root.join("data")).unwrap().unwrap();
    let held = kiln_manage::state::lock_game(root, std::time::Duration::ZERO, &|| false).unwrap().unwrap();
    // Bound the wait even if the CLI regresses and waits silently for us to release its lock.
    let (release, wait) = std::sync::mpsc::channel();
    let holder = std::thread::spawn(move || {
        let _ = wait.recv_timeout(std::time::Duration::from_secs(10));
        drop(held);
    });
    let mut child = cli(root).args(["cook", "--dir", "."]).stderr(Stdio::piped()).spawn().unwrap();
    let line = BufReader::new(child.stderr.as_mut().unwrap()).lines().next().unwrap().unwrap();
    let id = kiln_manage::game::inspect(root).unwrap().id;
    fs::write(root.join(format!("data/installs/{id}.launch.json")), b"{}").unwrap();
    release.send(()).unwrap();
    holder.join().unwrap();
    let out = child.wait_with_output().unwrap();
    assert!(line.contains("waiting"), "{line}");
    assert_eq!(out.status.code(), Some(1));
    assert!(String::from_utf8_lossy(&out.stderr).contains("just started"), "{out:?}");
}

#[test]
fn workers_answer_only_the_single_flag_before_the_data_lock() {
    let tmp = TempDir::new(&std::env::temp_dir(), "ctl-workers").unwrap();
    let root = tmp.path();
    fs::create_dir_all(root.join("data")).unwrap();
    let _held = DataLock::exclusive(&root.join("data")).unwrap().unwrap();
    // One root joint, two transforms, no clips. One empty model (fallback). One mono sample.
    let mut clips = b"KCC1\x01\0\0\0".to_vec();
    clips.extend([0; 12]); // empty path and hierarchy hash
    clips.extend(b"\x01\0\0\0\xff\xff");
    clips.extend([0; 80 + 4 + 80 + 2 + 4]);
    let mut models = b"KMM2\x01\0\0\0".to_vec();
    models.extend([0; 12]);
    let mut sounds = b"KSC1\x01\0\0\0\x01\0\0\0\x01\0\0\0".to_vec();
    sounds.extend([0; 10]);
    for (flag, input, magic) in [("--cook-clips", clips, b"KCR1"), ("--cook-models", models, b"KMR2"), ("--cook-sounds", sounds, b"KSR1")] {
        let mut child = cli(root).arg(flag).stdin(Stdio::piped()).stdout(Stdio::piped()).spawn().unwrap();
        child.stdin.take().unwrap().write_all(&input).unwrap();
        let out = child.wait_with_output().unwrap();
        assert!(out.status.success() && out.stdout.starts_with(magic), "{flag}: {out:?}");
        assert!(run(root, &["profile", "create", "--", flag], 1).contains("moving or recovering"));
    }
}
