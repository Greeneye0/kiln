//! The actual CLI with isolated data and synthetic packages. No game or interactive input.
use kiln_manage::{paths::DataDirs, profile};
use std::process::Command;

#[test]
fn profile_add_pairs_only_declared_installed_entries_and_keeps_an_opt_out() {
    struct Scratch(std::path::PathBuf);
    impl Drop for Scratch {
        fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); }
    }
    let t = Scratch(std::env::temp_dir().join(format!("kilnctl-companions-{}", std::process::id())));
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = |args: &[&str]| {
        let out = Command::new(env!("CARGO_BIN_EXE_kilnctl")).current_dir(root)
            .env("KILN_DATA_DIR", &dirs.root).env("HOME", root).env("USERPROFILE", root).env("APPDATA", root)
            .env("XDG_DATA_HOME", root).env("XDG_STATE_HOME", root).env("XDG_CONFIG_HOME", root)
            .args(args).output().unwrap();
        let text = format!("{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
        assert!(out.status.success(), "{args:?} {text}");
        text
    };
    for dir in ["light", "controls"] { std::fs::create_dir_all(root.join(dir)).unwrap(); }
    std::fs::write(root.join("controls/kiln.mod.json"), br#"{"id":"radiance-controls","name":"Radiance","version":"1.2.3",
        "side":"client","apiVersion":"0.2","settingsFor":{"engine":"greeneye","id":"radiance"}}"#).unwrap();
    std::fs::write(root.join("light/mod.json"), br#"{"id":"radiance","name":"Radiance","version":"1.2.3","api":2,"side":"client","dll":"light.dll"}"#).unwrap();
    std::fs::write(root.join("light/light.dll"), kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], b"fixture")).unwrap();
    run(&["profile", "create", "missing"]);
    run(&["library", "import", "controls"]);
    let missing = run(&["profile", "add", "missing", "kiln:radiance-controls"]);
    assert!(missing.contains("greeneye:radiance"), "{missing}");
    run(&["library", "import", "light"]);
    run(&["profile", "create", "paired"]);
    let paired = run(&["profile", "add", "paired", "kiln:radiance-controls"]);
    assert!(paired.contains("paired greeneye:radiance 1.2.3"), "{paired}");
    let p = profile::get(&dirs, "paired").unwrap();
    assert!(p.mods.kiln[0].enabled && p.mods.greeneye[0].enabled);
    run(&["profile", "add", "paired", "kiln:radiance-controls", "--disabled"]);
    run(&["profile", "add", "paired", "greeneye:radiance"]);
    assert!(!profile::get(&dirs, "paired").unwrap().mods.kiln[0].enabled);
    assert!(profile::get(&dirs, "missing").unwrap().mods.greeneye.is_empty());
    run(&["profile", "add", "paired", "kiln:radiance-controls"]);
    assert!(profile::get(&dirs, "paired").unwrap().mods.kiln[0].enabled);

    // The CLI reports the real game-folder prerequisite on activation without asking or changing the receipt.
    let game = root.join("client");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    std::fs::write(game.join("enshrouded.exe"), b"MZ fixture").unwrap();
    let receipt = game.join("kiln/.install.json");
    let activate = || run(&["client", "activate", "paired", "--dir", game.to_str().unwrap()]);
    for (selected, note) in [(false, "turned off"), (true, "is missing")] {
        let mut r = serde_json::json!({"format":1,"installId":"fixture","installed":"2026-01-01T00:00:00Z",
            "runtime":{"version":"0.2.0-dev","components":["core"]},"side":"client","files":[]});
        if selected {
            r["runtime"]["components"] = serde_json::json!(["core","greeneye"]);
            r["files"] = serde_json::json!([{"path":kiln_manage::install::GREENEYE_DLL,"sha256":"0".repeat(64),"component":"greeneye"}]);
        }
        let bytes = serde_json::to_vec(&r).unwrap();
        std::fs::write(&receipt, &bytes).unwrap();
        let text = activate();
        assert!(text.contains("radiance") && text.contains(note), "{text}");
        assert_eq!(std::fs::read(&receipt).unwrap(), bytes);
    }
}
