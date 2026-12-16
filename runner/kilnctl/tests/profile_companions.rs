//! The actual CLI with isolated data and synthetic packages. No game or interactive input.
use kiln_manage::{paths::DataDirs, profile};
use std::process::Command;

#[test]
fn profile_add_pairs_only_declared_installed_entries_and_keeps_an_opt_out() {
    struct Scratch(std::path::PathBuf);
    impl Drop for Scratch {
        fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); }
    }
    let t = Scratch(std::env::temp_dir().join(format!("kilnctl-companions-pairs-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&t.0);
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

    // Reverse add order: adding gameplay first pairs the installed settings companion.
    run(&["profile", "create", "reverse"]);
    let rev = run(&["profile", "add", "reverse", "greeneye:radiance"]);
    assert!(rev.contains("paired kiln:radiance-controls 1.2.3"), "{rev}");
    let rev_p = profile::get(&dirs, "reverse").unwrap();
    assert!(rev_p.mods.greeneye[0].enabled && rev_p.mods.kiln[0].enabled);

    // Single-mod explicit update switches a disabled entry on; paired update keeps a disabled entry off.
    for dir in ["light2", "controls2"] { std::fs::create_dir_all(root.join(dir)).unwrap(); }
    std::fs::write(root.join("controls2/kiln.mod.json"), br#"{"id":"radiance-controls","name":"Radiance","version":"2.0.0",
        "side":"client","apiVersion":"0.2","settingsFor":{"engine":"greeneye","id":"radiance"}}"#).unwrap();
    std::fs::write(root.join("light2/mod.json"), br#"{"id":"radiance","name":"Radiance","version":"2.0.0","api":2,"side":"client","dll":"light.dll"}"#).unwrap();
    std::fs::write(root.join("light2/light.dll"), kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], b"fixture-2")).unwrap();
    run(&["library", "import", "controls2", "light2"]);
    run(&["profile", "add", "paired", "kiln:radiance-controls@1.2.3", "--disabled"]);
    run(&["profile", "add", "paired", "greeneye:radiance@2.0.0", "kiln:radiance-controls@2.0.0"]);
    let paired_p = profile::get(&dirs, "paired").unwrap();
    assert_eq!(paired_p.mods.kiln[0].version, "2.0.0");
    assert!(!paired_p.mods.kiln[0].enabled, "paired update keeps disabled companion off");
    run(&["profile", "add", "paired", "greeneye:radiance@1.2.3", "--disabled"]);
    run(&["profile", "add", "paired", "greeneye:radiance@2.0.0"]);
    assert!(profile::get(&dirs, "paired").unwrap().mods.greeneye[0].enabled, "single explicit update switches disabled entry on");

    // Persisted companion_opt_outs block first auto-add, survive paired batch updates, and clear on explicit single add.
    run(&["profile", "create", "opted"]);
    let mut opted = profile::get(&dirs, "opted").unwrap();
    opted.companion_opt_outs.push(" Kiln/Radiance-Controls ".into());
    profile::save(&dirs, &opted).unwrap();
    run(&["profile", "add", "opted", "greeneye:radiance@1.2.3"]);
    let opted = profile::get(&dirs, "opted").unwrap();
    assert!(opted.mods.kiln.is_empty(), "opted-out companion must not be auto-added by kilnctl");
    assert_eq!(opted.companion_opt_outs, ["kiln/radiance-controls"]);
    run(&["profile", "add", "opted", "greeneye:radiance@2.0.0", "kiln:radiance-controls@2.0.0"]);
    let opted = profile::get(&dirs, "opted").unwrap();
    assert_eq!(opted.mods.kiln[0].version, "2.0.0");
    assert!(!opted.mods.kiln[0].enabled, "paired kilnctl update keeps opted-out companion disabled");
    assert_eq!(opted.companion_opt_outs, ["kiln/radiance-controls"]);
    run(&["profile", "add", "opted", "kiln:radiance-controls@2.0.0"]);
    let opted = profile::get(&dirs, "opted").unwrap();
    assert!(opted.mods.kiln[0].enabled, "explicit single add re-enables companion");
    assert!(opted.companion_opt_outs.is_empty(), "explicit single add clears companion opt-out");

    // The CLI reports the real game-folder prerequisite on activation and status without asking or changing the receipt.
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
        let st_out = Command::new(env!("CARGO_BIN_EXE_kilnctl")).current_dir(root)
            .env("KILN_DATA_DIR", &dirs.root).env("HOME", root).env("USERPROFILE", root).env("APPDATA", root)
            .env("XDG_DATA_HOME", root).env("XDG_STATE_HOME", root).env("XDG_CONFIG_HOME", root)
            .args(["client", "status", "--dir", game.to_str().unwrap()]).output().unwrap();
        assert_eq!(st_out.status.code(), Some(3));
        let st_text = format!("{}{}", String::from_utf8_lossy(&st_out.stdout), String::from_utf8_lossy(&st_out.stderr));
        assert!(st_text.contains("greeneye") && st_text.contains("radiance") && st_text.contains(note), "{st_text}");
        assert_eq!(std::fs::read(&receipt).unwrap(), bytes);
    }
}
