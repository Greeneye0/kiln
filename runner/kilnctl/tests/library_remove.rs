//! The actual CLI with isolated data and synthetic native mods: `library remove`, and the profile commands that
//! change a profile without touching the Library (`profile remove|enable|disable|list|delete`). No game, no
//! interactive input.
use kiln_manage::paths::DataDirs;
use kiln_manage::profile;
use std::path::{Path, PathBuf};
use std::process::Command;

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); }
}

fn scratch(name: &str) -> Scratch {
    let t = Scratch(std::env::temp_dir().join(format!("kilnctl-{name}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&t.0);
    std::fs::create_dir_all(&t.0).unwrap();
    t
}

/// A native mod folder the Library takes: native.json and its DLL.
fn native_mod(root: &Path, dir: &str, id: &str, version: &str) -> PathBuf {
    let src = root.join(dir);
    std::fs::create_dir_all(&src).unwrap();
    std::fs::write(src.join("native.json"), serde_json::to_string(&serde_json::json!({
        "format": 1, "id": id, "version": version, "phase": "early", "dlls": ["mod.dll"]
    })).unwrap()).unwrap();
    std::fs::write(src.join("mod.dll"), kiln_manage::pe::build_test_dll(&["kiln_native_init"], version.as_bytes())).unwrap();
    src
}

/// `kilnctl` with its own data folder, and nothing of this machine's: (exit code, what it printed).
fn runner<'a>(root: &'a Path, dirs: &'a DataDirs) -> impl Fn(&[&str]) -> (i32, String) + use<'a> {
    move |args: &[&str]| {
        let out = Command::new(env!("CARGO_BIN_EXE_kilnctl")).current_dir(root)
            .env("KILN_DATA_DIR", &dirs.root).env("HOME", root).env("USERPROFILE", root).env("APPDATA", root)
            .env("XDG_DATA_HOME", root).env("XDG_STATE_HOME", root).env("XDG_CONFIG_HOME", root)
            .args(args).output().unwrap();
        (out.status.code().unwrap_or(-1), format!("{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr)))
    }
}

/// A version a profile lists stays until `--force`, which leaves the profile's entry behind; `profile remove` drops
/// that entry without the Library (there is nothing left of it there to take).
#[test]
fn library_remove_refuses_a_version_a_profile_lists_then_force_leaves_the_profile_entry() {
    let t = scratch("remove-refused");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    assert_eq!(run(&["profile", "add", "trail", "native:pathlight"]).0, 0);

    let (code, said) = run(&["library", "remove", "native:pathlight"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("refused  native pathlight 1.0.0"), "{said}");
    assert!(said.contains("trail"), "the profile that holds it is named: {said}");
    assert_eq!(run(&["library", "list", "native"]).1.lines().filter(|l| l.contains("pathlight")).count(), 1,
        "the version is still in the Library");

    let (code, said) = run(&["library", "remove", "native:pathlight", "--force"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("removed  native pathlight 1.0.0"), "{said}");
    assert_eq!(run(&["library", "list", "native"]).1.trim(), "", "the Library is empty");
    assert_eq!(profile::get(&dirs, "trail").unwrap().mods.native.len(), 1, "the profile keeps its entry");

    let (code, said) = run(&["profile", "remove", "trail", "native:pathlight"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("dropped native pathlight"), "{said}");
    assert!(said.contains("kilnctl client activate trail"), "it says what the game waits for: {said}");
    assert!(profile::get(&dirs, "trail").unwrap().mods.native.is_empty());
}

/// `--all-versions` takes the whole entry; a named version takes that one and leaves the rest.
#[test]
fn library_remove_takes_one_version_or_every_version_of_an_entry() {
    let t = scratch("remove-versions");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "one", "pathlight", "1.0.0");
    native_mod(root, "two", "pathlight", "2.0.0");
    native_mod(root, "other", "emberwick", "1.0.0");
    assert_eq!(run(&["library", "import", "one", "two", "other"]).0, 0);

    // no @version: the newest of the entry
    let (code, said) = run(&["library", "remove", "native:pathlight"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("removed  native pathlight 2.0.0"), "{said}");
    assert!(run(&["library", "list", "native"]).1.contains("1.0.0"));

    native_mod(root, "two-again", "pathlight", "2.0.0");
    assert_eq!(run(&["library", "import", "two-again"]).0, 0);
    let (code, said) = run(&["library", "remove", "native:pathlight", "--all-versions"]);
    assert_eq!(code, 0, "{said}");
    assert_eq!(said.matches("removed  native pathlight").count(), 2, "{said}");
    let left = run(&["library", "list", "native"]).1;
    assert!(!left.contains("pathlight") && left.contains("emberwick"), "only the other entry is left: {left}");

    let (code, said) = run(&["library", "remove", "native:pathlight@1.0.0", "--all-versions"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("--all-versions takes the whole entry"), "{said}");
}

/// The profile commands that do not touch the Library: on, off, what the profiles are, and a delete that keeps the
/// folder in the backups.
#[test]
fn profile_enable_disable_list_and_delete() {
    let t = scratch("profile-commands");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    assert_eq!(run(&["profile", "add", "trail", "native:pathlight"]).0, 0);
    assert!(profile::get(&dirs, "trail").unwrap().mods.native[0].enabled);

    let (code, said) = run(&["profile", "disable", "trail", "native:pathlight"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("off native pathlight"), "{said}");
    assert!(!profile::get(&dirs, "trail").unwrap().mods.native[0].enabled);
    assert!(run(&["profile", "show", "trail"]).1.contains("(disabled)"));

    let (code, said) = run(&["profile", "enable", "trail", "native:pathlight"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("on native pathlight"), "{said}");
    assert!(profile::get(&dirs, "trail").unwrap().mods.native[0].enabled);

    // a mod the profile does not list is named, and nothing is saved
    let generation = profile::get(&dirs, "trail").unwrap().generation;
    let (code, said) = run(&["profile", "disable", "trail", "native:nowhere"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("not in the profile"), "{said}");
    assert_eq!(profile::get(&dirs, "trail").unwrap().generation, generation);

    let (code, listed) = run(&["profile", "list"]);
    assert_eq!(code, 0, "{listed}");
    assert!(listed.contains("trail") && listed.contains("Trail") && listed.contains("native 1"), "{listed}");

    let (code, said) = run(&["profile", "delete", "trail"]);
    assert_eq!(code, 0, "{said}");
    assert!(profile::get(&dirs, "trail").is_err(), "the profile is gone");
    let kept: Vec<_> = std::fs::read_dir(dirs.backups().join("profiles")).unwrap().flatten().collect();
    assert_eq!(kept.len(), 1, "its folder is in the backups");
    assert!(kept[0].file_name().to_string_lossy().starts_with("trail-"));
    assert_eq!(run(&["profile", "list"]).1.trim(), "");
}

/// A client game this data folder knows, with `profile` active in it.
fn game_with(root: &Path, dirs: &DataDirs, profile: &str) -> PathBuf {
    let dir = root.join("client");
    std::fs::create_dir_all(dir.join("kiln")).unwrap();
    std::fs::write(dir.join("enshrouded.exe"), b"MZ fixture").unwrap();
    let install: kiln_manage::game::GameInstall = serde_json::from_value(serde_json::json!({
        "id": "g-client", "kind": "client", "path": dir, "exe": "enshrouded.exe", "appId": kiln_manage::CLIENT_APP_ID,
        "library": null, "platform": if cfg!(windows) { "windows" } else { "wine" }, "prefix": null, "buildId": null,
        "exeSha256": null, "steamFlavor": null, "pathMode": "copy", "source": "manual"
    })).unwrap();
    kiln_manage::game::write_record(dirs, &install, None).unwrap();
    std::fs::write(dir.join("kiln/profile.json"), serde_json::json!({ "format": 1, "id": profile, "generation": 1, "mods": {} }).to_string()).unwrap();
    dir
}

/// Two builds of one version are two entries: which one goes has to be said, as `library list` names their folders.
#[test]
fn library_remove_asks_which_of_two_builds_of_one_version() {
    let t = scratch("remove-builds");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "one", "pathlight", "1.0.0");
    let other = native_mod(root, "two", "pathlight", "1.0.0");
    std::fs::write(other.join("mod.dll"), kiln_manage::pe::build_test_dll(&["kiln_native_init"], b"another build")).unwrap();
    assert_eq!(run(&["library", "import", "one", "two"]).0, 0);
    let builds = || -> Vec<String> {
        kiln_manage::library::list(&dirs, None).unwrap().iter().flat_map(|e| e.versions.iter())
            .map(|v| v.folder.file_name().unwrap().to_string_lossy().into_owned()).collect()
    };
    let two = builds();
    assert_eq!(two.len(), 2, "{two:?}");

    for spec in ["native:pathlight", "native:pathlight@1.0.0"] {
        let (code, said) = run(&["library", "remove", spec]);
        assert_eq!(code, 1, "{spec}: {said}");
        assert!(two.iter().all(|b| said.contains(&format!("native:pathlight@{b}"))), "{spec}: {said}");
        assert_eq!(builds(), two, "{spec}: nothing went");
    }
    let (code, said) = run(&["library", "remove", &format!("native:pathlight@{}", two[1])]);
    assert_eq!(code, 0, "{said}");
    assert_eq!(builds(), two[..1], "the build named went, the other stayed");
}

/// `--force` says who still lists the version before it goes.
#[test]
fn library_remove_force_names_what_it_goes_past() {
    let t = scratch("remove-force");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    for name in ["Trail", "Marsh"] {
        assert_eq!(run(&["profile", "create", name]).0, 0);
        assert_eq!(run(&["profile", "add", &name.to_lowercase(), "native:pathlight"]).0, 0);
    }
    let (code, said) = run(&["library", "remove", "native:pathlight", "--force"]);
    assert_eq!(code, 0, "{said}");
    let warned = said.find("marsh, trail").unwrap_or_else(|| panic!("both profiles are named: {said}"));
    assert!(warned < said.find("removed  native pathlight").unwrap(), "{said}");
}

#[test]
fn library_remove_refuses_a_version_that_is_also_another_builds_folder() {
    let t = scratch("remove-ambiguous");
    let dirs = DataDirs::at(t.0.join("data"));
    let run = runner(&t.0, &dirs);
    native_mod(&t.0, "first", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "first"]).0, 0);
    let entry = kiln_manage::library::list(&dirs, None).unwrap().remove(0);
    let folder = entry.versions[0].folder.file_name().unwrap().to_str().unwrap();
    native_mod(&t.0, "second", "pathlight", folder);
    assert_eq!(run(&["library", "import", "second"]).0, 0);
    let (code, said) = run(&["library", "remove", &format!("native:pathlight@{folder}"), "--force"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("ambiguous"), "{said}");
    assert_eq!(kiln_manage::library::list(&dirs, None).unwrap()[0].versions.len(), 2);
}

#[test]
fn profile_delete_checks_a_pending_start_and_leaves_a_stale_once_file_alone() {
    use kiln_manage::playonce::{self, PlayOnce, PlayOnceMode};
    let t = scratch("delete-once");
    let dirs = DataDirs::at(t.0.join("data"));
    let run = runner(&t.0, &dirs);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    let game = game_with(&t.0, &dirs, "trail");
    std::fs::rename(game.join("kiln/profile.json"), game.join("kiln/profile.once.json")).unwrap();
    playonce::write(&game, &PlayOnce { mode: PlayOnceMode::Profile, created: kiln_manage::util::now_unix(),
        nonce: "test".into(), profile: None }).unwrap();
    let (code, said) = run(&["profile", "delete", "trail"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("g-client") && said.contains("play-once"), "{said}");
    playonce::clear(&game).unwrap();
    assert_eq!(run(&["profile", "delete", "trail"]).0, 0);
}

#[test]
fn profile_delete_checks_a_standalone_server() {
    let t = scratch("delete-server");
    let dirs = DataDirs::at(t.0.join("data"));
    let run = runner(&t.0, &dirs);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    let game = t.0.join("dedicated");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    std::fs::write(game.join("kiln/profile.json"), r#"{"format":1,"id":"trail","generation":1,"mods":{}}"#).unwrap();
    let server = kiln_manage::server::instance::steam_instance("dedi", &game, None);
    std::fs::create_dir_all(dirs.root.join("servers")).unwrap();
    std::fs::write(dirs.root.join("servers/dedi.json"), serde_json::to_vec(&server).unwrap()).unwrap();
    let (code, said) = run(&["profile", "delete", "trail"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("dedi"), "{said}");
    assert!(dirs.profile("trail").is_dir());
}

#[test]
fn profile_delete_does_not_guess_when_a_record_is_unreadable() {
    let t = scratch("delete-broken");
    let dirs = DataDirs::at(t.0.join("data"));
    let run = runner(&t.0, &dirs);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    let game = game_with(&t.0, &dirs, "trail");
    std::fs::create_dir_all(dirs.profile("trail").join("pack")).unwrap();
    for path in [game.join("kiln/profile.json"), dirs.profile("trail").join("pack/instance.json")] {
        std::fs::write(&path, "{").unwrap();
        let (code, said) = run(&["profile", "delete", "trail"]);
        assert_eq!(code, 1, "{said}");
        assert!(dirs.profile("trail").is_dir());
        std::fs::remove_file(path).unwrap();
    }
}

/// `--settings`: the settings stay while another version does (and it says so), go with the last one after a copy into
/// the backups, and another mod's are never touched. Without it they stay.
#[test]
fn library_remove_settings_go_with_the_last_version_only() {
    let t = scratch("remove-settings");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "one", "pathlight", "1.0.0");
    native_mod(root, "two", "pathlight", "2.0.0");
    native_mod(root, "other", "emberwick", "1.0.0");
    assert_eq!(run(&["library", "import", "one", "two", "other"]).0, 0);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    let config = dirs.profile("trail").join("config");
    let (mine, others) = (config.join("pathlight.json"), config.join("emberwick.json"));
    std::fs::write(&mine, r#"{"glow":3}"#).unwrap();
    std::fs::write(&others, r#"{"wick":1}"#).unwrap();

    let (code, said) = run(&["library", "remove", "native:pathlight", "--settings"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("removed  native pathlight 2.0.0"), "{said}");
    assert!(said.contains("its settings stay") && said.contains("1.0.0 is still in the library"), "{said}");
    assert!(mine.is_file());

    let (code, said) = run(&["library", "remove", "native:pathlight", "--settings"]);
    assert_eq!(code, 0, "{said}");
    assert!(!mine.exists(), "{said}");
    let backups: Vec<_> = std::fs::read_dir(dirs.backups().join("mod-settings")).unwrap().flatten().collect();
    assert_eq!(backups.len(), 1);
    assert_eq!(std::fs::read_to_string(backups[0].path().join("profiles/trail/config/pathlight.json")).unwrap(), r#"{"glow":3}"#);
    assert!(said.contains(&backups[0].path().display().to_string()), "it says where the copy is: {said}");

    assert_eq!(run(&["library", "remove", "native:emberwick"]).0, 0);
    assert!(others.is_file(), "without --settings they stay");
}

/// A running game refuses the removal whole, whatever `--force` says, with `--settings` and without.
#[cfg(target_os = "linux")]
#[test]
fn library_remove_refuses_while_the_game_runs() {
    let Some(sleep) = ["/usr/bin/sleep", "/bin/sleep"].into_iter().map(PathBuf::from).find(|p| p.is_file()) else { return };
    let t = scratch("remove-running");
    let root = &t.0.canonicalize().unwrap();
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    let game = game_with(root, &dirs, "none");
    std::fs::copy(sleep, game.join("enshrouded.exe")).unwrap();
    let mut child = Command::new(game.join("enshrouded.exe")).arg("60").current_dir(&game).spawn().unwrap();
    for _ in 0..100 {
        if kiln_manage::proc::find_exe(&game, "enshrouded.exe").unwrap().is_some() { break; }
        std::thread::sleep(std::time::Duration::from_millis(40));
    }
    let tries = [&["library", "remove", "native:pathlight", "--force"][..], &["library", "remove", "native:pathlight", "--force", "--settings"]]
        .map(&run);
    child.kill().unwrap();
    child.wait().unwrap();
    for (code, said) in tries {
        assert_eq!(code, 1, "{said}");
        assert!(said.contains("Close Enshrouded first") && !said.contains("removed  "), "{said}");
    }
    assert_eq!(run(&["library", "remove", "native:pathlight"]).0, 0, "the game is closed");
}

/// Dropping a mod forgets its companion opt-out, as the launcher's Remove does; another mod's stays.
#[test]
fn profile_remove_forgets_the_companion_opt_out() {
    let t = scratch("profile-opt-out");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    assert_eq!(run(&["profile", "add", "trail", "native:pathlight", "--disabled"]).0, 0);
    let mut p = profile::get(&dirs, "trail").unwrap();
    p.companion_opt_outs = vec!["native/pathlight".into(), "native/emberwick".into()];
    profile::save(&dirs, &p).unwrap();
    let (code, said) = run(&["profile", "remove", "trail", "native:pathlight"]);
    assert_eq!(code, 0, "{said}");
    let p = profile::get(&dirs, "trail").unwrap();
    assert!(p.mods.native.is_empty());
    assert_eq!(p.companion_opt_outs, ["native/emberwick"], "only the dropped mod's");
}

/// An `@version` that is not the one the profile lists changes nothing; the right one is taken.
#[test]
fn profile_changes_check_a_named_version() {
    let t = scratch("profile-version");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    native_mod(root, "pathlight", "pathlight", "1.0.0");
    assert_eq!(run(&["library", "import", "pathlight"]).0, 0);
    assert_eq!(run(&["profile", "create", "Trail"]).0, 0);
    assert_eq!(run(&["profile", "add", "trail", "native:pathlight"]).0, 0);
    let before = profile::get(&dirs, "trail").unwrap();
    for verb in ["remove", "enable", "disable"] {
        let (code, said) = run(&["profile", verb, "trail", "native:pathlight@2.0.0"]);
        assert_eq!(code, 1, "{verb}: {said}");
        assert!(said.contains("1.0.0") && said.contains("2.0.0"), "{verb}: {said}");
    }
    assert_eq!(profile::get(&dirs, "trail").unwrap(), before, "nothing was saved");
    assert_eq!(run(&["profile", "remove", "trail", "native:pathlight@1.0.0"]).0, 0);
    assert!(profile::get(&dirs, "trail").unwrap().mods.native.is_empty());
}

/// The profile a game has active stays: the game reads its mods' settings from the profile's folder. A pack's profile
/// goes as `pack uninstall` takes it.
#[test]
fn profile_delete_refuses_an_active_profile_and_uninstalls_a_pack() {
    let t = scratch("profile-delete");
    let root = &t.0;
    let dirs = DataDirs::at(root.join("data"));
    let run = runner(root, &dirs);
    for name in ["Trail", "Ember run"] {
        assert_eq!(run(&["profile", "create", name]).0, 0);
    }
    let game = game_with(root, &dirs, "trail");
    std::fs::write(dirs.profile("trail").join("config/pathlight.json"), "{}").unwrap();
    assert!(run(&["profile", "list"]).1.contains("(active on g-client)"));
    let (code, said) = run(&["profile", "delete", "trail"]);
    assert_eq!(code, 1, "{said}");
    assert!(said.contains("g-client") && said.contains("client activate"), "it names the game and the way out: {said}");
    assert!(dirs.profile("trail").join("config/pathlight.json").is_file());
    std::fs::remove_file(game.join("kiln/profile.json")).unwrap();
    std::fs::create_dir_all(dirs.profile("trail").join("saves/g-client")).unwrap();
    let (code, said) = run(&["profile", "delete", "trail"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("its own worlds and characters are in there too"), "{said}");

    let pack = dirs.profile("ember-run").join("pack");
    std::fs::create_dir_all(&pack).unwrap();
    std::fs::write(pack.join("instance.json"), serde_json::json!({
        "format": 1, "pack": "ember-run", "name": "Ember run", "version": "1.0.0", "sha256": "0".repeat(64), "installed": "2026-01-01T00:00:00Z"
    }).to_string()).unwrap();
    let (code, said) = run(&["profile", "delete", "ember-run"]);
    assert_eq!(code, 0, "{said}");
    assert!(said.contains("(Ember run, a pack)"), "{said}");
    assert!(!dirs.profile("ember-run").exists());
}
