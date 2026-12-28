//! The launcher's cook of `.kiln` packages (kiln_manage::cook): a package's cooked files are made where the game reads
//! them, the folder Kiln.Host unpacks the package into (`<data>/<id>/.kiln-content/<sha256>`), never in the package.
//! The cook itself is a stand-in here (it writes what the tools would: a cooked file and its receipt); cook_real.rs runs
//! the real tools on a folder mod.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook::{self, CookReason};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::mod_package;
use kiln_manage::paths::DataDirs;
use sha2::Digest;
use std::io::Write;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn zip(path: &Path, entries: &[(&str, &[u8])]) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    for (name, data) in entries {
        z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
}

fn manifest(id: &str, version: &str, boot: bool) -> String {
    format!(r#"{{"id":"{id}","name":"{id} name","version":"{version}","apiVersion":"0.2","entryAssembly":"Mod.dll","boot":{boot}}}"#)
}

/// A mod with a model recipe, as Flamebound Ledger 0.9.0 ships: no assets/cooked.
fn ledger(path: &Path, version: &str) {
    zip(path, &[("kiln.mod.json", manifest("ledger", version, true).as_bytes()), ("Mod.dll", version.as_bytes()),
        ("assets/", b""), ("assets/cook.json", br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#),
        ("assets/assets.json", br#"{ "format": 1, "entries": [ { "kind": "blob", "file": "cooked/ledger.blob" } ] }"#),
        ("assets/models/ledger.glb", b"glTF"), ("blocks/ledger.materials.json", b"{}")]);
}

fn install(game: &Path, kind: GameKind, exe: &str) -> GameInstall {
    std::fs::create_dir_all(game.join("kiln/state")).unwrap();
    GameInstall { id: format!("g-{exe}"), kind, path: game.to_path_buf(), exe: exe.into(), app_id: kiln_manage::CLIENT_APP_ID, library: None,
        platform: Platform::Proton, prefix: None, build_id: Some("100".into()), exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into() }
}

/// What the cook tools write: a file into the folder's assets/cooked, and its receipt in the game.
fn cook_stand_in(game: &Path, folder: &Path, bytes: &[u8]) {
    std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
    std::fs::write(folder.join("assets/cooked/ledger.blob"), bytes).unwrap();
    let receipts = cook::receipts_dir(game);
    std::fs::create_dir_all(&receipts).unwrap();
    let doc = serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json",
        "files": { "cooked/ledger.blob": kiln_manage::hash::hex(&sha2::Sha256::digest(bytes)) } });
    std::fs::write(receipts.join("ledger.json"), doc.to_string()).unwrap();
}

#[test]
fn a_package_is_cooked_in_the_folder_its_host_unpacks_it_into() {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-packages-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let g = s.0.join("game");
    let inst = install(&g, GameKind::Client, "enshrouded.exe");
    let kiln = |id: &str| g.join(format!("kiln/profiles/p/kiln/{id}.kiln"));
    ledger(&kiln("ledger"), "0.9.0");
    // nothing to cook in it; a package with a recipe that is switched off
    zip(&kiln("plain"), &[("kiln.mod.json", manifest("plain", "1.0.0", false).as_bytes()), ("Mod.dll", b"x")]);
    ledger(&kiln("off"), "1.0.0");
    let entry = |id: &str, on: bool| serde_json::json!({ "id": id, "path": format!("profiles/p/kiln/{id}.kiln"), "enabled": on });
    std::fs::write(g.join("kiln/profile.json"), serde_json::json!({ "format": 1, "id": "p", "generation": 1,
        "mods": { "kiln": [entry("ledger", true), entry("plain", true), entry("off", false)] } }).to_string()).unwrap();
    let package = kiln("ledger");
    let shipped = std::fs::read(&package).unwrap();

    // Play's plan: the package is due, in the folder Kiln.Host unpacks it into; planning writes nothing
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs.iter().map(|j| (j.id.as_str(), j.reason)).collect::<Vec<_>>(), [("ledger", Some(CookReason::NotCooked))]);
    let c = mod_package::content(&package).unwrap();
    let folder = g.join("kiln/data/ledger/.kiln-content").join(&c.sha256);
    assert_eq!((&jobs[0].folder, jobs[0].package.as_deref()), (&folder, Some(package.as_path())));
    assert_eq!(c.sha256, kiln_manage::hash::sha256_file(&package).unwrap().0);
    assert_eq!(jobs[0].identity, mod_package::logical_hash(&package).unwrap());
    assert_eq!(jobs[0].name, "ledger name");
    assert!(!folder.exists());
    // an OnBoot package is one that asks for the boot game data
    assert_eq!(kiln_manage::boot_snapshot::boot_mods(&inst), ["ledger"]);

    // Play's cook: unpacked first (as the host does), cooked there; the package itself is not touched
    let mut cook_ran = |job: &cook::CookJob, _: &mut dyn FnMut(&str)| {
        assert!(job.folder.join("kiln.mod.json").is_file() && job.folder.join("assets/cook.json").is_file(), "unpacked before the tools run");
        cook_stand_in(&g, &job.folder, b"cooked on this PC");
        (true, String::new())
    };
    let run = cook::cook_mods(&inst, &jobs, Ok(()), &mut cook_ran, &mut |_, _, _, _| {}, &|| false).unwrap();
    assert_eq!(run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("ledger", true)], "{:?}", run.mods);
    assert_eq!(std::fs::read(&package).unwrap(), shipped);
    assert!(std::fs::metadata(folder.join("Mod.dll")).unwrap().permissions().readonly(), "read-only, as the host unpacks it");
    assert_eq!(std::fs::read(folder.join("assets/cooked/ledger.blob")).unwrap(), b"cooked on this PC");
    assert!(c.complete(&folder), "the host keeps this folder, with what the cook made in it");
    let state = cook::read_state(&g);
    assert!(state.mods["ledger"].ok && state.mods["ledger"].files && state.mods["ledger"].identity == c.identity);

    // the next Play: current, no tool runs
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);
    // its cooked file changed: due again
    std::fs::write(folder.join("assets/cooked/ledger.blob"), b"from elsewhere").unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
    cook_stand_in(&g, &folder, b"cooked on this PC");
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);
    // a file of the package changed in its folder: the host unpacks it again at the start (the cooked files go), so due
    kiln_manage::util::make_writable(&folder.join("Mod.dll")).unwrap();
    std::fs::write(folder.join("Mod.dll"), b"swapped").unwrap();
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs[0].reason, Some(CookReason::FilesGone));
    cook::cook_mods(&inst, &jobs, Ok(()), &mut cook_ran, &mut |_, _, _, _| {}, &|| false).unwrap();
    assert_eq!(std::fs::read(folder.join("Mod.dll")).unwrap(), b"0.9.0", "unpacked again before the cook");
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);

    // updated (another package in the profile's place): due, in the folder of its own bytes
    ledger(&package, "0.9.1");
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs[0].reason, Some(CookReason::ModChanged));
    let next = g.join("kiln/data/ledger/.kiln-content").join(mod_package::content(&package).unwrap().sha256);
    assert_eq!(jobs[0].folder, next);
    assert_ne!(next, folder);

    // a cook that writes into the package's own files (a manifest its author did not ship as a cook writes it) fails:
    // the host would unpack the package again at the start; the folder is unpacked again now
    let run = cook::cook_mods(&inst, &jobs, Ok(()), &mut |job, _| {
        let manifest = job.folder.join("assets/assets.json");
        // the host unpacks files read-only: Unix lets a rename replace one (its folder's permissions decide), Windows
        // denies it ("Access is denied"), so a tool that rewrites a package file there clears the attribute first
        kiln_manage::util::make_writable(&manifest).unwrap();
        std::fs::write(job.folder.join("assets/.tmp"), b"{ \"rewritten\": true }").unwrap();
        std::fs::rename(job.folder.join("assets/.tmp"), &manifest).unwrap();
        cook_stand_in(&g, &job.folder, b"cooked on this PC");
        (true, String::new())
    }, &mut |_, _, _, _| {}, &|| false).unwrap();
    assert!(!run.mods[0].ok && run.mods[0].error.as_deref().is_some_and(|e| e.contains("unpacked again")), "{:?}", run.mods);
    assert!(mod_package::content(&package).unwrap().complete(&next));
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::LastFailed));
}

/// A dedicated server's `kiln/mods/<id>.kiln` (a standalone server's sync): `kiln cook <package> --game <server>` cooks it in
/// the folder the server's Kiln.Host unpacks it into, `<server>/kiln/data/<id>/.kiln-content/<sha256>`.
#[test]
fn a_servers_package_is_unpacked_for_its_cook_in_the_servers_data_folder() {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-packages-server-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let server = s.0.join("server");
    let inst = install(&server, GameKind::Server, "enshrouded_server.exe");
    let package = server.join("kiln/mods/ledger.kiln");
    ledger(&package, "0.9.0");
    let folder = cook::package_folder(&inst, &package).unwrap();
    assert_eq!(folder, server.join("kiln/data/ledger/.kiln-content").join(mod_package::content(&package).unwrap().sha256));
    assert!(folder.join("assets/cook.json").is_file() && folder.join("blocks/ledger.materials.json").is_file());
    // what a cook made there stays when it is asked again (a second kiln cook)
    cook_stand_in(&server, &folder, b"cooked on the server");
    assert_eq!(cook::package_folder(&inst, &package).unwrap(), folder);
    assert_eq!(std::fs::read(folder.join("assets/cooked/ledger.blob")).unwrap(), b"cooked on the server");
    assert_eq!(cook::package_changed(&package, &folder), None);
    // the package's folder holds something else (left by hand outside assets/cooked): unpacked again, the rest goes
    std::fs::write(folder.join("extra.txt"), b"x").unwrap();
    assert!(!mod_package::content(&package).unwrap().complete(&folder));
    cook::package_folder(&inst, &package).unwrap();
    assert!(!folder.join("extra.txt").exists() && !folder.join("assets/cooked").exists());
    // a recipe of another folder (an Impact program) in a package without an assets folder: the cook makes both
    let impact = server.join("kiln/mods/impact.kiln");
    zip(&impact, &[("kiln.mod.json", manifest("impact", "1.0.0", false).as_bytes()), ("impact/cook.json", b"{}")]);
    let made = cook::package_folder(&inst, &impact).unwrap();
    std::fs::create_dir_all(made.join("assets/cooked")).unwrap();
    std::fs::write(made.join("assets/cooked/program.bin"), b"x").unwrap();
    assert!(mod_package::content(&impact).unwrap().complete(&made));
}

/// Play asks of every enabled package whether it has something to cook; a package with nothing to cook is told from the names
/// in its central directory, never read, hashed or checked (a 32.25 review leftover). The rule is `Content::cookable`'s.
#[test]
fn a_package_with_nothing_to_cook_is_told_from_its_names_alone() {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-packages-names-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let m = manifest("p", "1.0.0", false);
    let make = |name: &str, entries: &[(&str, &[u8])]| {
        let mut all: Vec<(&str, &[u8])> = vec![("kiln.mod.json", m.as_bytes()), ("Mod.dll", b"x")];
        all.extend_from_slice(entries);
        let path = s.0.join(name);
        zip(&path, &all);
        path
    };
    // names that are no cook input: not under a folder, deeper than one folder, blocks that are no .json, a folder entry
    let plain = make("plain.kiln", &[("cook.json", b"{}"), ("assets/sub/cook.json", b"{}"), ("blocks/deep/x.json", b"{}"),
        ("blocks/readme.txt", b"x"), ("assets/models/a.glb", b"glTF"), ("assets/cook.json.bak", b"x")]);
    let recipe = make("recipe.kiln", &[("assets/cook.json", b"{}")]);
    let blocks = make("blocks.kiln", &[("blocks/a.json", b"{}")]);
    for (package, cook) in [(&plain, false), (&recipe, true), (&blocks, true)] {
        assert_eq!(mod_package::may_cook(package), cook, "{}", package.display());
        assert_eq!(mod_package::content(package).unwrap().cookable(), cook, "the same rule as content: {}", package.display());
    }

    // not read, hashed or checked: a package whose data is damaged still says "nothing to cook" from its names (the full
    // read of it fails, which is what Play no longer pays for), and one that cannot be read at all is left to that read
    let damaged = s.0.join("damaged.kiln");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&damaged).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest("damaged", "1.0.0", false).as_bytes()).unwrap();
        z.start_file("Mod.dll", stored).unwrap();
        z.write_all(b"MARKER-MARKER-MARKER").unwrap();
        z.finish().unwrap();
    }
    let mut bytes = std::fs::read(&damaged).unwrap();
    let at = bytes.windows(20).position(|w| w == b"MARKER-MARKER-MARKER").unwrap();
    bytes[at + 19] = b'X';
    std::fs::write(&damaged, &bytes).unwrap();
    assert!(mod_package::content(&damaged).is_err(), "the full read sees the damage");
    assert!(!mod_package::may_cook(&damaged));
    let junk = s.0.join("junk.kiln");
    std::fs::write(&junk, b"not a zip").unwrap();
    assert!(mod_package::may_cook(&junk), "unreadable: the full read decides");
    assert!(mod_package::may_cook(&s.0.join("missing.kiln")));
}

/// Another game that loads the same package folder (a profile's own data folder, shared) and runs: Play's cook leaves the mod
/// alone and does not even unpack the package into that folder, which is not complete, under the running game
/// (a 32.25 review leftover; the check came after the unpack).
#[cfg(target_os = "linux")]
#[test]
fn a_package_is_not_unpacked_while_another_game_sharing_its_data_folder_runs() {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-packages-shared-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    std::fs::create_dir_all(&s.0).unwrap();
    let root = s.0.canonicalize().unwrap();
    let dirs = DataDirs::at(root.join("data"));
    let locate = kiln_manage::cooktools::Locate::from_process(None, Some(root.join("data/cooktools")), None);
    if let Err(e) = kiln_manage::cooktools::locate(&locate) {
        eprintln!("skipped: the cook tools cannot run here: {}", e.message);
        return;
    }
    // two games whose profiles name the same package and keep their data in one folder (relative to each game's kiln folder)
    let game = |name: &str| GameInstall { id: format!("g-{name}"), ..install(&root.join(name), GameKind::Client, "enshrouded.exe") };
    let (one, two) = (game("one"), game("two"));
    for game in [&one, &two] {
        kiln_manage::game::write_record(&dirs, game, None).unwrap();
        ledger(&game.path.join("kiln/profiles/p/kiln/ledger.kiln"), "0.9.0");
        std::fs::write(game.path.join("kiln/profile.json"), serde_json::json!({ "format": 1, "id": "p", "generation": 1, "dataDir": "../../shared",
            "mods": { "kiln": [{ "id": "ledger", "path": "profiles/p/kiln/ledger.kiln", "enabled": true }] } }).to_string()).unwrap();
    }
    let cache = root.join("shared/ledger/.kiln-content"); // there already: the other game unpacked its mods here
    std::fs::create_dir_all(&cache).unwrap();
    let jobs = cook::plan(&one).unwrap();
    assert_eq!(jobs.iter().map(|j| (j.id.as_str(), j.reason)).collect::<Vec<_>>(), [("ledger", Some(CookReason::NotCooked))]);
    assert!(jobs[0].folder.ends_with(format!("shared/ledger/.kiln-content/{}", mod_package::content(&jobs[0].package.clone().unwrap()).unwrap().sha256)), "{}", jobs[0].folder.display());

    // the second game runs (a stand-in: a copy of sleep named like the game, its working folder the game's)
    let exe = root.join("bin/enshrouded.exe");
    std::fs::create_dir_all(exe.parent().unwrap()).unwrap();
    std::fs::copy("/bin/sleep", &exe).unwrap();
    let mut running = std::process::Command::new(&exe).arg("60").current_dir(&two.path).spawn().unwrap();
    let t0 = std::time::Instant::now();
    while kiln_manage::proc::find_game(&two).unwrap().is_none() {
        assert!(t0.elapsed().as_secs() < 5, "the stand-in never showed");
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    let mut lines = Vec::new();
    let run = cook::cook_due(&dirs, &one, None, &locate, &mut |_, _, job, line| lines.push(format!("{}: {}", job.id, line.unwrap_or("start"))), &|| false);
    running.kill().unwrap();
    running.wait().unwrap();
    let run = run.unwrap();
    assert_eq!(run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("ledger", false)], "{:?} {lines:#?}", run.mods);
    assert!(run.mods[0].error.as_deref().is_some_and(|e| e.contains("loads this mod's folder too and is running")), "{:?}", run.mods);
    assert!(lines.iter().any(|l| l.contains("is running")), "{lines:#?}");
    assert_eq!(std::fs::read_dir(&cache).unwrap().count(), 0, "nothing was unpacked under the running game");
}

#[test]
fn package_cook_failures_are_visible_only_for_the_current_enabled_copy() {
    use kiln_manage::{doctor, report};
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-failed-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let dirs = DataDirs::at(s.0.join("data"));
    let g = s.0.join("game");
    let inst = install(&g, GameKind::Client, "enshrouded.exe");
    let package = g.join("kiln/profiles/p/kiln/ledger.kiln");
    ledger(&package, "0.9.2");
    let enable = |on: bool| std::fs::write(g.join("kiln/profile.json"), serde_json::json!({
        "format": 1, "id": "p", "generation": 1,
        "mods": { "kiln": [{ "id": "ledger", "path": "profiles/p/kiln/ledger.kiln", "enabled": on }] }
    }).to_string()).unwrap();
    let scan = |game: &GameInstall| doctor::scan(&doctor::ScanInput {
        dirs: &dirs, install: game, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    }).findings.into_iter().find(|f| f.id == "mod-cook");
    let report = || report::build(&report::ReportInput {
        install: Some(inst.clone()), dirs: Some(dirs.clone()), roots: Some(Vec::new()), ..Default::default()
    });
    enable(true);
    assert!(scan(&inst).is_none(), "first cook is pending");
    let run = cook::cook_mods(&inst, &cook::plan(&inst).unwrap(), Ok(()), &mut |_, _| {
        (false, r"FileNotFoundError: C:\Users\PrivateCookExample\asset.png".into())
    }, &mut |_, _, _, _| {}, &|| false).unwrap();
    assert_eq!(run.failed().count(), 1);
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::LastFailed));
    // A server copy can still have the client's profile and cook record. There is no Play or Cook again there.
    let server = install(&g, GameKind::Server, "enshrouded_server.exe");
    assert!(scan(&server).is_none(), "server was asked to retry the client cook");
    let warning = scan(&inst).expect("failed cook must not be silent in Doctor");
    assert_eq!(warning.level, report::Level::Warning);
    assert_eq!(warning.args["mods"], "ledger");
    assert!(warning.text.contains("Cook again"));
    assert!(!warning.text.contains("PrivateCookExample"));
    let r = report();
    let finding = r.findings.iter().find(|f| f.id == "mod-cook").expect("support report warning");
    assert_eq!(finding.level, report::Level::Warning);
    assert!(finding.text.contains("ledger"));
    assert!(!r.summary.contains("PrivateCookExample"));
    assert_eq!(r.files.iter().filter(|(name, _)| name == "game/kiln/state/cooked.json").count(), 1);
    enable(false);
    assert!(scan(&inst).is_none());
    assert!(!report().findings.iter().any(|f| f.id == "mod-cook"));
    enable(true);
    assert!(scan(&GameInstall { build_id: Some("101".into()), ..inst.clone() }).is_none());
    ledger(&package, "0.9.3");
    assert!(scan(&inst).is_none(), "the failed version was replaced");
    ledger(&package, "0.9.2");
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs[0].reason, Some(CookReason::LastFailed));
    cook::cook_mods(&inst, &jobs, Ok(()), &mut |job, _| {
        cook_stand_in(&g, &job.folder, b"now cooked");
        (true, String::new())
    }, &mut |_, _, _, _| {}, &|| false).unwrap();
    assert!(scan(&inst).is_none());
    assert!(!report().findings.iter().any(|f| f.id == "mod-cook"));
}

#[test]
fn package_unpack_preserves_assets_beyond_legacy_windows_path_limit() {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-long-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let game = s.0.join("Steam/steamapps/common/Enshrouded");
    let id = "kiln-storage-terminal";
    let package = game.join(format!("kiln/profiles/p/kiln/{id}.kiln"));
    let asset = format!("assets/{}materials/flamebound-ledger/Ember-stained_slate_albedo.png", "layers/".repeat(10));
    zip(&package, &[("kiln.mod.json", manifest(id, "0.9.2", true).as_bytes()), ("Mod.dll", b"entry"),
        ("assets/cook.json", b"{}"), (&asset, b"source")]);
    let content = mod_package::content(&package).unwrap();
    let dest = game.join(format!("kiln/data/{id}/.kiln-content")).join(&content.sha256);
    assert!(dest.join(&asset).to_string_lossy().encode_utf16().count() > 260);
    content.unpack(&package, &dest).unwrap();
    assert!(content.complete(&dest));
    assert_eq!(std::fs::read(dest.join(&asset)).unwrap(), b"source");
}

// Isolate signal handlers, fake Python, the server registry, cook places and log capture from every other test.
#[cfg(all(feature = "server", target_os = "linux"))]
#[test]
fn both_server_starts_cook_only_due_mods_and_cancel_before_spawn() {
    use kiln_manage::server::{autocook, instance, run};
    use std::os::unix::fs::PermissionsExt;
    use std::process::Command;
    use std::time::{Duration, Instant};

    let Ok(mode) = std::env::var("KILN_TEST_AUTOCOOK_MODE") else {
        for mode in ["launcher", "foreground", "exit", "missing", "package"] {
            let tmp = Scratch(std::env::temp_dir().join(format!("km-autocook-{mode}-{}", std::process::id())));
            let root = &tmp.0;
            std::fs::create_dir_all(root).unwrap();
            let output = Command::new(std::env::current_exe().unwrap())
                .args(["--exact", "both_server_starts_cook_only_due_mods_and_cancel_before_spawn", "--nocapture"])
                .env("KILN_TEST_AUTOCOOK_MODE", mode).env("KILN_PYTHON", root.join(if mode == "missing" { "missing" } else { "python" }))
                .env("PATH", if mode == "missing" { root.as_os_str().to_owned() } else { std::env::var_os("PATH").unwrap() })
                .env("KILN_COOK_PLACES", root.join("places")).env("KILN_DATA_DIR", root.join("data"))
                .env("XDG_CONFIG_HOME", root).env("XDG_STATE_HOME", root).env("HOME", root)
                .output().unwrap();
            let err = String::from_utf8_lossy(&output.stderr);
            assert!(output.status.success(), "{mode}: {err}");
            if mode == "foreground" {
                assert!(err.contains("cooking mod 1 of 2") && err.contains("warning: could not cook lamp name"), "{err}");
            }
        }
        return;
    };
    let foreground = mode == "foreground";
    let root = PathBuf::from(std::env::var_os("HOME").unwrap());
    let dirs = DataDirs::at(root.join("data"));
    let game = root.join("server");
    let mods = game.join("kiln/mods");
    let file = instance::instance_file("srv");
    std::fs::create_dir_all(file.parent().unwrap()).unwrap();
    std::fs::create_dir_all(root.join("wine/bin")).unwrap();
    std::fs::create_dir_all(&mods).unwrap();
    let executable = |path: PathBuf, script: &str| {
        std::fs::write(&path, script).unwrap();
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o755)).unwrap();
    };
    for name in ["wine", "wineserver"] { executable(root.join("wine/bin").join(name), "#!/bin/sh\nexit 0\n"); }
    executable(root.join("python"), r#"#!/usr/bin/env python3
import hashlib, json, os, sys, time
from pathlib import Path
root = Path(__file__).parent
with (root / "calls").open("a") as log:
    print(sys.argv[1:], file=log)
if "-c" in sys.argv:
    print("kiln-python 3 14 stdlib")
    sys.exit(0)
game = Path(sys.argv[sys.argv.index("--game")+1])
assert game == root / "server"
assert os.environ.get("KILN_COOK_LEAVE_OUT") == "1"
recipe = Path(sys.argv[sys.argv.index("recipe")+1])
mod = recipe.parent.parent
name = json.loads((mod / "kiln.mod.json").read_text())["id"]
action = json.loads(recipe.read_text())["action"]
out = recipe.parent / "cooked"
out.mkdir(exist_ok=True)
(out / "result").write_text(action)
receipts = game / "kiln/state/cook-receipts"
receipts.mkdir(parents=True, exist_ok=True)
(receipts / (name + ".json")).write_text(json.dumps(dict(format=1, tool="modelcook", mod=str(mod),
    recipe="assets/cook.json", files={"cooked/result": hashlib.sha256(action.encode()).hexdigest()})))
if name == "table" and (root / "rewrite").exists():
    # Simulate the tools' journal when a recipe would need to rewrite a shipped manifest.
    target = recipe.parent / "assets.json"
    saved = Path(os.environ["KILN_COOK_REPLACED"])
    was, wrote = hashlib.sha256(target.read_bytes()).hexdigest(), hashlib.sha256(b"new").hexdigest()
    (saved / was).write_bytes(target.read_bytes())
    (saved / "writes").write_text(f"{was} {wrote} assets.json\n")
    target.unlink()
    target.write_bytes(b"new")
if action == "fail":
    sys.exit("test recipe failed")
if action == "hold":
    (root / "partial").touch()
    time.sleep(60)
"#);
    let calls = || std::fs::read_to_string(root.join("calls")).unwrap_or_default();
    let folder = mods.join("lamp");
    let recipe = |action: &str| serde_json::json!({"format":1,"tool":"modelcook","steps":[],"action":action}).to_string();
    for (id, side) in [("lamp", "both"), ("disabled", "both"), ("screen", "client")] {
        let dir = mods.join(id);
        std::fs::create_dir_all(dir.join("assets")).unwrap();
        let mut doc: serde_json::Value = serde_json::from_str(&manifest(id, "1.0.0", false)).unwrap();
        doc["side"] = side.into();
        std::fs::write(dir.join("kiln.mod.json"), doc.to_string()).unwrap();
        std::fs::write(dir.join("Mod.dll"), b"code").unwrap();
        std::fs::write(dir.join("assets/cook.json"), recipe("good")).unwrap();
    }
    let pkg = mods.join("table.kiln");
    zip(&pkg, &[("kiln.mod.json", manifest("table", "1.0.0", false).as_bytes()), ("Mod.dll", b"code"),
        ("assets/assets.json", b"{}"), ("assets/cook.json", recipe("table").as_bytes())]);
    std::fs::write(game.join("enshrouded_server.exe"), b"exe").unwrap();
    let profile = game.join("kiln/profile.json");
    let original = serde_json::json!({"format":1,"id":"server","generation":1,"dataDir":"local-data","dropins":true,
        "mods":{"kiln":[{"id":"disabled","path":"mods/disabled","enabled":false}]}}).to_string();
    std::fs::write(&profile, &original).unwrap();
    struct Task(PathBuf, Vec<String>);
    impl kiln_manage::task::Progress for Task {
        fn report(&mut self, _: Option<f32>, line: &str) { self.1.push(line.into()); }
        fn stage(&mut self, stage: &str) { self.1.push(stage.into()); }
        fn canceled(&self) -> bool { self.0.is_file() }
    }
    let start = |disabled: bool, cancel: bool| {
        let mut spec = format!("dir = {:?}\nwine = {:?}\n", game, root.join("wine/bin/wine"));
        if disabled { spec.push_str("[env]\nKILN_DISABLE = \"1\"\n"); }
        std::fs::write(&file, &spec).unwrap();
        let inst = instance::load("srv").unwrap();
        let server = instance::from_kilnctl(&inst);
        let mut spawned = false;
        let mut task = Task(root.join("cancel"), Vec::new());
        let r = if foreground {
            run::run_foreground_with(Some(&dirs), &inst, &mut |_, _| {
                spawned = true;
                Ok(Command::new("/bin/true").spawn().unwrap())
            }, false).map(|_| ())
        } else {
            run::start_via(Some(&dirs), &server, &mut task, &mut |i, _, _, _| {
                spawned = true;
                run::status(i)
            }).map(|_| ())
        };
        assert_eq!(spawned, !cancel, "{r:?} {:?}", task.1);
        if cancel { assert_eq!(r.unwrap_err().code, kiln_manage::ErrorCode::Canceled); } else { r.unwrap(); }
        task.1
    };
    start(false, false); // no Kiln
    std::fs::write(game.join(kiln_manage::install::PROXY), []).unwrap();
    std::fs::write(game.join("kiln/kiln-core.dll"), []).unwrap();
    start(true, false);
    assert!(calls().is_empty(), "disabled: {}", calls());
    // A 1.0 host owns recovery and custom settings, but an ordinary start still cooks here.
    let settings = game.join("kiln/config/cook.json");
    let pending = game.join("kiln/state/server-cook/fixture/pending.json");
    let version = game.join("kiln/cooktools/VERSION");
    for path in [&settings, &pending, &version] { std::fs::create_dir_all(path.parent().unwrap()).unwrap(); }
    std::fs::write(version, "1.0.0").unwrap();
    std::fs::write(&settings, r#"{"enabled":false}"#).unwrap();
    start(false, false);
    std::fs::remove_file(settings).unwrap();
    std::fs::write(&pending, "{}").unwrap();
    start(false, false);
    std::fs::remove_file(pending).unwrap();
    assert!(calls().is_empty() && cook::read_state(&game).mods.is_empty());
    let first = start(false, false);
    if mode == "missing" {
        let warning = autocook::status(&game).unwrap();
        assert_eq!(warning.warnings.len(), 1);
        assert!(warning.warnings[0].reason.to_ascii_lowercase().contains("python"));
        assert!(calls().is_empty() && cook::read_state(&game).mods.is_empty());
        return;
    }
    assert!(autocook::status(&game).is_none(), "{first:?} {:?} {}", autocook::status(&game), calls());
    assert_eq!(calls().lines().filter(|l| l.contains("'recipe'")).count(), 2, "{first:?} {}", calls());
    if !foreground { assert!(first.iter().any(|l| l == "cooking")); }
    let unpacked = game.join("kiln/local-data/table/.kiln-content").join(mod_package::content(&pkg).unwrap().sha256);
    assert_eq!(std::fs::read_to_string(unpacked.join("assets/cooked/result")).unwrap(), "table");
    assert!(!mods.join("disabled/assets/cooked").exists() && !mods.join("screen/assets/cooked").exists());
    let intact = || {
        assert_eq!(std::fs::read_to_string(folder.join("assets/cooked/result")).unwrap(), "good");
        assert_eq!(cook::check_receipts(&game, &folder), (1, true));
    };
    intact();
    let before = calls();
    // The SDK's manual cook records the same identity. A server with a profile-only list uses its paths.
    let install = kiln_manage::game::inspect_with(&game, &[], &dirs.root).unwrap();
    cook::record_server_cook(&install, &folder, Some(kiln_manage::version().into())).unwrap();
    let listed = serde_json::json!({"format":1,"id":"server","generation":2,"dropins":false,
        "mods":{"kiln":[{"id":"lamp","path":"mods/lamp"}]}}).to_string();
    std::fs::write(&profile, listed).unwrap();
    assert!(!start(false, false).iter().any(|l| l == "cooking"));
    std::fs::write(&profile, &original).unwrap();
    assert!(!start(false, false).iter().any(|l| l == "cooking"));
    assert_eq!(calls(), before, "no Python probe on a warm start");
    if mode == "package" {
        std::fs::write(root.join("rewrite"), []).unwrap();
        std::fs::write(game.join("enshrouded_server.kfc"), b"new game").unwrap();
        start(false, false);
        let warning = autocook::status(&game).unwrap().warnings.remove(0);
        assert_eq!(warning.name, "table name");
        assert!(warning.reason.contains("package's own files"), "{warning:?}");
        assert!(mod_package::content(&pkg).unwrap().complete(&unpacked));
        assert_eq!(cook::check_receipts(&game, &unpacked), (1, true));
        assert_eq!(std::fs::read_to_string(unpacked.join("assets/cooked/result")).unwrap(), "table");
        return;
    }
    std::fs::write(folder.join("assets/cook.json"), recipe("fail")).unwrap();
    start(false, false);
    intact();
    let warning = autocook::status(&game).unwrap().warnings.remove(0);
    assert_eq!(warning.name, "lamp name");
    assert!(warning.reason.contains("test recipe failed"), "{warning:?}");
    let before = calls();
    start(false, false);
    assert_eq!(calls(), before, "a restart loop does not retry an unchanged failure");
    assert_eq!(autocook::status(&game).unwrap().warnings, [warning]);
    if !foreground {
        let log = std::fs::read_to_string(instance::load("srv").unwrap().run_log()).unwrap();
        assert!(log.contains("cooking mod 1 of 2") && log.contains("warning: could not cook lamp name") && log.contains("--force"), "{log}");
    }

    std::fs::write(folder.join("assets/cook.json"), recipe("hold")).unwrap();
    let state = std::fs::read(game.join("kiln/state/cooked.json")).unwrap();
    std::thread::scope(|scope| {
        scope.spawn(|| {
            let since = Instant::now();
            while !root.join("partial").exists() {
                assert!(since.elapsed() < Duration::from_secs(15), "{}", calls());
                std::thread::sleep(Duration::from_millis(20));
            }
            let snapshot = autocook::status(&game).unwrap();
            assert_eq!(snapshot.active[0].name, "lamp name");
            assert_eq!((snapshot.active[0].number, snapshot.total), (1, 1));
            if foreground {
                // SAFETY: this isolated test process installed the runner's signal handler before starting the tools.
                unsafe { libc::raise(libc::SIGINT); }
            } else if mode == "exit" {
                autocook::closing(true);
                intact(); // closing waits for rollback
            } else {
                std::fs::write(root.join("cancel"), []).unwrap();
            }
        });
        start(false, true);
    });
    intact();
    assert!(autocook::status(&game).is_none());
    assert_eq!(std::fs::read(game.join("kiln/state/cooked.json")).unwrap(), state);
    assert_eq!(std::fs::read_to_string(profile).unwrap(), original);
}
