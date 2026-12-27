// SPDX-License-Identifier: MIT
//! The real command, isolated from the player's games and data. No Python needed.
#![cfg(feature = "cook")]

use kiln_manage::library::TempDir;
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
