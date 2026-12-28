//! The launcher's cook of a `.kiln` package with the real cook tools (kiln_manage::cook::cook_due), as Flamebound Ledger
//! 0.9.0 needs it: the package's model is cooked from the game into the folder Kiln.Host unpacks the package into, the
//! package itself is not touched, and the next start finds it current. The made-up game and the mod come from
//! tools/modelcook/tests/fakegame.py (nothing from the real game). Skipped when python3 cannot build them or cannot run
//! the tools.
//!
//! One test in this file, on purpose: it sets KILN_OUT for the tools it starts (the made-up exe's reflection is there).
#![cfg(all(unix, feature = "cooktools", feature = "zip"))]

use kiln_manage::cook::{self, CookOptions, CookReason};
use kiln_manage::cooktools::{self, Locate};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::profile::{self, ProfileMod};
use kiln_manage::task::NoProgress;
use kiln_manage::{library, mod_package};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::Command;

fn repo() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").canonicalize().unwrap()
}

/// The mod as `kiln pack` makes its package: every file but assets/cooked.
fn pack(dir: &Path, package: &Path) {
    let mut z = zip::ZipWriter::new(std::fs::File::create(package).unwrap());
    let mut pending = vec![dir.to_path_buf()];
    while let Some(d) = pending.pop() {
        for e in std::fs::read_dir(&d).unwrap().flatten() {
            let rel = e.path().strip_prefix(dir).unwrap().to_string_lossy().replace('\\', "/");
            if rel == "assets/cooked" {
                continue;
            }
            if e.file_type().unwrap().is_dir() {
                pending.push(e.path());
            } else {
                z.start_file(rel, zip::write::SimpleFileOptions::default()).unwrap();
                z.write_all(&std::fs::read(e.path()).unwrap()).unwrap();
            }
        }
    }
    z.finish().unwrap();
}

#[test]
fn the_launchers_cook_makes_a_packages_files_where_its_host_reads_them() {
    let root = std::env::temp_dir().join(format!("km-cook-package-real-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let (game, sword) = (root.join("client"), root.join("src/fake-sword"));
    let made = Command::new("python3").arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(&game)
        .args(["--side", "client", "--mod"]).arg(&sword).arg("--kiln-out").arg(root.join("out")).output();
    if !made.as_ref().is_ok_and(|o| o.status.success()) {
        eprintln!("skipped: the made-up game could not be built: {made:?}");
        std::fs::remove_dir_all(&root).unwrap();
        return;
    }
    // SAFETY: the only test of this binary, and nothing else reads the environment while it is set.
    unsafe {
        std::env::set_var("KILN_OUT", root.join("out"));
        std::env::set_var("XDG_STATE_HOME", root.join("state"));
        std::env::remove_var("KILN_DISABLE");
    }
    let locate = Locate::from_process(None, Some(root.join("data/cooktools")), None);
    let tools = match cooktools::locate(&locate) {
        Ok(t) => t,
        Err(e) => {
            eprintln!("skipped: the cook tools cannot run here: {}", e.message);
            std::fs::remove_dir_all(&root).unwrap();
            return;
        }
    };

    // The author's side: built (the cook writes assets/assets.json with shared mesh blobs, which ships), then packed without assets/cooked.
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"),
        r#"{ "id": "fake-sword", "name": "Fake Sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "dependencies": { "kiln": ">=0.2.0-dev.33.28" } }"#).unwrap();
    std::fs::write(sword.join("M.dll"), b"code").unwrap();
    let built = cook::cook_folder(&tools, &sword, &CookOptions { game: Some(game.clone()), ..CookOptions::default() }, &mut |_| {}).unwrap();
    assert!(built.ok, "the author's cook: {}", built.text);
    let shipped_manifest = std::fs::read(sword.join("assets/assets.json")).unwrap();
    assert!(String::from_utf8_lossy(&shipped_manifest).contains("cooked/a.blob")
        && !String::from_utf8_lossy(&shipped_manifest).contains("cooked/b.blob"), "author's manifest shares a.blob");
    let shipped = root.join("fake-sword-1.0.0.kiln");
    pack(&sword, &shipped);

    // Dedicated server side: cooking the same shared-mesh .kiln writes no .blob files, keeps assets.json byte-identical,
    // and keeps the same mod_identity as the package and joining players.
    let server_dir = root.join("server");
    let made_srv = Command::new("python3").arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(&server_dir)
        .args(["--side", "server", "--kiln-out"]).arg(root.join("out")).output().unwrap();
    assert!(made_srv.status.success(), "{}", String::from_utf8_lossy(&made_srv.stderr));
    std::fs::create_dir_all(server_dir.join("kiln/mods")).unwrap();
    let srv_pkg = server_dir.join("kiln/mods/fake-sword.kiln");
    std::fs::copy(&shipped, &srv_pkg).unwrap();
    let srv_inst = GameInstall {
        id: "g-srv".into(), kind: GameKind::Server, path: server_dir.clone(), exe: "enshrouded_server.exe".into(),
        app_id: kiln_manage::SERVER_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: Some("100".into()),
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let (srv_content, srv_folder) = cook::package_content(&srv_inst, &srv_pkg).unwrap();
    srv_content.unpack(&srv_pkg, &srv_folder).unwrap();
    let srv_cook = cook::cook_folder(&tools, &srv_folder, &CookOptions { game: Some(server_dir.clone()), ..CookOptions::default() }, &mut |_| {}).unwrap();
    assert!(srv_cook.ok, "dedicated server cook: {}", srv_cook.text);
    assert!(srv_folder.join("assets/cooked/cook-report.json").is_file());
    assert!(!srv_folder.join("assets/cooked/a.blob").exists() && !srv_folder.join("assets/cooked/b.blob").exists(), "server writes no model blobs");
    assert_eq!(std::fs::read(srv_folder.join("assets/assets.json")).unwrap(), shipped_manifest, "server keeps shared assets.json unchanged");
    assert!(srv_content.complete(&srv_folder), "server host keeps cooked package folder");
    assert!(cook::check_receipts(&server_dir, &srv_folder).1);
    assert_eq!(kiln_manage::hash::mod_identity(&srv_folder).unwrap(), srv_content.identity, "server identity matches package");

    // The player's side: the .kiln in the Library and in the active profile (Kiln's copy in the game: Copy mode).
    let dirs = DataDirs::at(root.join("data"));
    let r = library::import(&dirs, std::slice::from_ref(&shipped), &mut NoProgress).unwrap();
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let inst = GameInstall {
        id: "g-test".into(), kind: GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: Some("100".into()),
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let mut p = profile::create(&dirs, "p", None).unwrap();
    let x = &r.imported[0];
    p.mods.kiln = vec![ProfileMod { id: x.id.clone(), version: x.version.clone(), hash: x.hash.clone(), enabled: true }];
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &inst).unwrap();
    let package = game.join("kiln").join(&profile::read_game_profile(&game).unwrap().unwrap().mods.kiln[0].path);
    assert!(package.is_file() && mod_package::is_package(&package), "{}", package.display());
    let bytes = std::fs::read(&package).unwrap();

    // Play: the package is due, and cooked from this game where its host reads it
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs.iter().map(|j| (j.id.as_str(), j.reason)).collect::<Vec<_>>(), [("fake-sword", Some(CookReason::NotCooked))]);
    let folder = jobs[0].folder.clone();
    assert_eq!(folder, game.join("kiln/data/fake-sword/.kiln-content").join(mod_package::content(&package).unwrap().sha256));
    let mut lines = Vec::new();
    let run = cook::cook_due(&dirs, &inst, None, &locate, &mut |_, _, job, line| lines.push(format!("{}: {}", job.id, line.unwrap_or("start"))), &|| false).unwrap();
    assert_eq!(run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("fake-sword", true)], "{lines:#?}");
    assert!(lines.iter().any(|l| l.starts_with("fake-sword: kiln: cooking ")), "the tools ran: {lines:#?}");
    assert!(folder.join("assets/cooked/cook-report.json").is_file() && folder.join("assets/cooked/a.bin").is_file(), "{lines:#?}");
    assert!(folder.join("assets/cooked/a.blob").is_file() && !folder.join("assets/cooked/b.blob").exists(), "shared mesh keeps one blob on the player's machine");
    let (listed, intact) = cook::check_receipts(&game, &folder);
    assert!(listed >= 3 && intact, "{listed} {intact}");
    assert!(mod_package::content(&package).unwrap().complete(&folder), "Kiln.Host keeps the folder with what the cook made");
    assert_eq!(std::fs::read(&package).unwrap(), bytes, "the package is only read");
    assert_eq!(kiln_manage::hash::mod_identity(&folder).unwrap(), jobs[0].identity, "the same mod as the package");

    // the next Play: current, no tool starts
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);
    let run = cook::cook_due(&dirs, &inst, None, &locate, &mut |_, _, _, _| panic!("nothing is cooked"), &|| false).unwrap();
    assert!(run.mods.is_empty());

    #[cfg(feature = "server")]
    server_cook(&root, &dirs, &shipped);
    std::fs::remove_dir_all(&root).unwrap();
}

#[cfg(feature = "server")]
fn server_cook(root: &Path, dirs: &DataDirs, shipped: &Path) {
    use kiln_manage::server::{instance, run};
    // The earlier manual package test already cooked in server/. Start with a fresh install here.
    let dir = root.join("automatic-server");
    assert!(Command::new("python3").arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(&dir)
        .args(["--side", "server", "--kiln-out"]).arg(root.join("out")).status().unwrap().success());
    std::fs::create_dir_all(dir.join("kiln/mods")).unwrap();
    std::fs::write(dir.join(kiln_manage::install::PROXY), b"proxy").unwrap();
    std::fs::write(dir.join("kiln/kiln-core.dll"), b"core").unwrap();
    let package = dir.join("kiln/mods/sword.kiln");
    std::fs::copy(shipped, &package).unwrap();
    let instance = instance::windows_instance("fake", "Test server", &dir);
    let content = mod_package::content(&package).unwrap();
    let folder = dir.join("kiln/data/fake-sword/.kiln-content").join(&content.sha256);

    #[derive(Default)]
    struct Report(Vec<String>);
    impl kiln_manage::task::Progress for Report {
        fn report(&mut self, _: Option<f32>, line: &str) { self.0.push(line.into()); }
    }
    let start = || {
        let mut report = Report::default();
        let result = run::start_via(Some(dirs), &instance, &mut report, &mut |i, _, _, _| run::status(i)).unwrap();
        assert!(result.cook.is_none(), "{:?}", report.0);
        report.0.iter().any(|line| line.contains("cooking mod 1 of 1: Fake Sword"))
    };
    assert!(start());
    let report: serde_json::Value = serde_json::from_slice(&std::fs::read(folder.join("assets/cooked/cook-report.json")).unwrap()).unwrap();
    assert_eq!(report["game"]["side"], "server");
    assert!(!folder.join("assets/cooked/a.bin").exists(), "the client model is skipped");
    assert!(content.complete(&folder));
    let (listed, intact) = cook::check_receipts(&dir, &folder);
    assert!(listed > 0 && intact);
    assert!(!start(), "the next start is current");
    // A hand cook from before the launcher kept a server record left just these reports and receipts.
    std::fs::remove_file(dir.join("kiln/state/cooked.json")).unwrap();
    assert!(!start(), "a previous hand cook is current");
    assert!(cook::read_state(&dir).mods["fake-sword"].ok);
    // A built-in server cook running under Wine records the same folder using its Windows spelling.
    for (path, _) in cook::receipts_of(&dir, &folder) {
        let mut doc: serde_json::Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        doc["mod"] = kiln_manage::winpath::unix_to_z(&folder).unwrap().into();
        std::fs::write(path, doc.to_string()).unwrap();
    }
    assert_eq!(cook::check_receipts(&dir, &folder), (listed, true));
    assert!(!start(), "a Wine server's receipts are current");
    // A changed recipe cannot adopt those receipts, even if its old outputs are intact.
    std::fs::remove_file(dir.join("kiln/state/cooked.json")).unwrap();
    std::fs::remove_file(folder.join("assets/cook.json")).unwrap();
    std::fs::write(folder.join("assets/cook.json"), b"{}").unwrap();
    assert!(start());
    assert!(content.complete(&folder));
    assert_eq!(std::fs::read(&package).unwrap(), std::fs::read(shipped).unwrap());
}
