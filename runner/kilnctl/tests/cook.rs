// SPDX-License-Identifier: MIT
//! The real command, isolated from the player's games and data. No Python needed.
#![cfg(feature = "cook")]

use kiln_manage::{data_folder::DataLock, library::TempDir};
use std::fs;
use std::path::Path;
use std::process::Command;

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
