// SPDX-License-Identifier: MIT
use serde_json::Value;
use std::path::Path;
use std::process::Command;

fn kiln(args: &[&str], expected: i32) -> Value {
    kiln_at(Path::new(env!("CARGO_BIN_EXE_kiln")), args, expected)
}

fn kiln_at(executable: &Path, args: &[&str], expected: i32) -> Value {
    let mut command = Command::new(executable);
    command.current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../..")).args(["library", "--json"]).args(args);
    // a copy made a moment ago is busy (ETXTBSY) while another test's process, forked during the copy, still holds it open
    let result = (0..200).find_map(|_| match command.output() {
        Err(e) if e.kind() == std::io::ErrorKind::ExecutableFileBusy => { std::thread::sleep(std::time::Duration::from_millis(10)); None }
        r => Some(r.unwrap()),
    }).expect("the program stays busy");
    assert_eq!(result.status.code(), Some(expected), "{}\n{}", String::from_utf8_lossy(&result.stdout), String::from_utf8_lossy(&result.stderr));
    serde_json::from_slice(&result.stdout).unwrap()
}

#[test]
fn discover_diff_and_preview_without_installing() {
    let old = "schema/fixtures/libraries/market.json";
    let shop = "schema/fixtures/libraries/shop.json";
    let reference = "mods/samples/Community/contracts/market.contract.json";
    let next = "managed/tests/LibraryFixtures/MarketNext/kiln.mod.json";
    let broken = "managed/tests/LibraryFixtures/ChangedQuote/kiln.mod.json";
    let list = kiln(&["list", old, shop], 0);
    assert_eq!(list["packages"][0]["id"], "market");
    let shown = kiln(&["show", reference, "market:api.quote"], 0);
    assert_eq!(shown["shape"]["units"], "goldMinor");
    assert_eq!(shown["source"], "reference");
    assert_eq!(shown["bindings"], serde_json::json!(["csharp"]));
    assert_eq!(kiln(&["diff", old, next], 0)["added"][0], "market:api.accepts");
    assert_eq!(kiln(&["diff", old, broken], 1)["breaking"][0], "market:api.quote");
    let history = kiln(&["history", "market:api.quote", old, reference, next, broken], 0);
    assert_eq!(history["history"][0]["version"], "1.1.0");
    assert_eq!(history["history"][1]["change"], "unchanged");
    assert_eq!(history["history"][2]["change"], "version changed");
    assert_eq!(history["history"][2]["version"], "1.2.0");
    assert_eq!(history["history"][3]["change"], "breaking");
    assert_eq!(kiln(&["history", "market:api.accepts", old, next, old], 0)["history"][2]["change"], "removed");
    assert_eq!(kiln(&["history", "market:api.quote", old, shop], 1)["ok"], false);
    let compatible = kiln(&["validate", next, shop], 0);
    assert_eq!(compatible["status"], "Unknown");
    assert_eq!(compatible["canSwitch"], false);
    assert_eq!(kiln(&["validate", broken, shop], 1)["status"], "Incompatible");
    let migration = kiln(&["migrate", old, "--frozen", "0", "--gate", "1"], 0);
    assert_eq!(migration["restartRequired"], true);
    let pinned = kiln(&["migrate", old, "--frozen", "0"], 0);
    assert_eq!(pinned["proposed"], 0);
    assert!(pinned["manifest"].as_str().unwrap().contains("\"gate\": 0"));
}

#[test]
fn show_the_host_snapshot_without_describing_it_as_live_or_exporting_paths() {
    let state = "schema/fixtures/libraries/state/ordered.json";
    let snapshot = kiln(&["status", state], 0);
    assert_eq!(snapshot["scope"], "snapshot");
    assert_eq!(snapshot["generation"], 1);
    let market = snapshot["libraries"].as_array().unwrap().iter().find(|p| p["owner"] == "market").unwrap();
    let discount = market["members"].as_array().unwrap().iter().find(|m| m["id"] == "market:api.discount").unwrap();
    assert_eq!(discount["order"][0]["owner"], "loyalty");
    assert_eq!(discount["order"][1]["after"][0], "loyalty");
    assert!(!snapshot.to_string().contains("folder"));
    let out = Command::new(env!("CARGO_BIN_EXE_kiln"))
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "status", state]).output().unwrap();
    let output = String::from_utf8(out.stdout).unwrap();
    assert!(out.status.success() && output.contains("snapshot"));
    assert!(output.contains("loyalty > guild") && output.contains("priority 0") && output.contains("after loyalty"), "{output}");
    let unmatched = "schema/fixtures/libraries/state/unmatched.json";
    let absent = kiln(&["status", unmatched], 0);
    let market = absent["libraries"].as_array().unwrap().iter().find(|p| p["owner"] == "market").unwrap();
    let discount = market["members"].as_array().unwrap().iter().find(|m| m["id"] == "market:api.discount").unwrap();
    assert_eq!(discount["order"][0]["unmatchedAfter"], 1);
    assert!(discount["order"][0].get("unmatchedBefore").is_none());
    let out = Command::new(env!("CARGO_BIN_EXE_kiln"))
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "status", unmatched]).output().unwrap();
    let output = String::from_utf8(out.stdout).unwrap();
    assert!(out.status.success() && output.contains("Unmatched order requests  before 0  after 1"), "{output}");
    assert!(!output.contains("loyalty"));
    let out = Command::new(env!("CARGO_BIN_EXE_kiln"))
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "status", "schema/fixtures/libraries/state/recursion.json"]).output().unwrap();
    let output = String::from_utf8(out.stdout).unwrap();
    assert!(out.status.success() && output.contains("Reentrant from shop"), "{output}");
    assert!(output.contains("market:api.quote > market:api.price > market:api.quote"), "{output}");
    assert!(output.contains("refusals 2  last Success"));
    let failed = kiln(&["status", "schema/fixtures/libraries/state/dependency.json"], 0);
    let shop = failed["libraries"].as_array().unwrap().iter().find(|p| p["owner"] == "shop").unwrap();
    let cause = &shop["members"][0];
    assert_eq!(cause["chain"], serde_json::json!(["shop", "market", "catalog", "price-index"]));
    assert!(cause["remedy"].as_str().unwrap().contains("price-index"));
    assert!(!failed.to_string().contains("private-catalog-folder"));
}

#[test]
fn offer_prints_exact_roles_without_promising_runtime_readiness() {
    use std::io::Write;
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-offer").unwrap();
    let mut args = vec!["offer".to_owned()];
    for (flag, name) in [("--server", "orchard"), ("--client", "signs"), ("--client", "stall")] {
        let path = scratch.path().join(format!("{name}.kiln"));
        let json = std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR"))
            .join(format!("../../schema/fixtures/libraries/peers/{name}.json"))).unwrap();
        let m = kiln_manage::manifest::parse_kiln(&json).unwrap();
        let mut file = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        let options = zip::write::SimpleFileOptions::default();
        file.start_file("kiln.mod.json", options).unwrap();
        file.write_all(json.as_bytes()).unwrap();
        file.start_file(m.entry_assembly, options).unwrap();
        file.write_all(b"metadata only").unwrap();
        file.finish().unwrap();
        args.extend([flag.to_owned(), path.to_str().unwrap().to_owned()]);
    }
    let preview = kiln(&args.iter().map(String::as_str).collect::<Vec<_>>(), 0);
    assert_eq!(preview["offer"]["protocols"]["orchard:stall.prices"], 1);
    assert_eq!(preview["offer"]["client"].as_object().unwrap().len(), 2);
    assert!(preview["offer"]["client"]["orchard"].is_null());
    assert_eq!(preview["offer"]["revision"].as_str().unwrap().len(), 64);
    assert_eq!(preview["runtimeVerified"], false);
    assert_eq!(preview["published"], false);
    assert!(!preview.to_string().contains("cli-offer"));
}

fn select_files(root: &Path, files: &[(&str, &str)], cli: &Path, refusal: Option<&str>) -> (kiln_manage::paths::DataDirs, String) {
    use kiln_manage::{hash, paths::DataDirs, profile};
    let kiln = |args: &[&str], code| kiln_at(cli, args, code);
    let dirs = DataDirs::at(root.join("workspace"));
    let workspace = dirs.root.to_str().unwrap();
    let init = ["init", "--workspace", workspace, "--name", "Offline"];
    let made = kiln(&init, 0);
    assert_eq!(made["mode"], "offline");
    assert_eq!(kiln(&init, 1)["ok"], false);
    let p = profile::get(&dirs, made["profile"].as_str().unwrap()).unwrap();
    assert!(p.mods.kiln.is_empty());
    let lock = root.join("libraries.lock.json");
    let sources: Vec<_> = files.iter().map(|(id, version)| {
        let path = format!("{id}-{version}.kiln");
        serde_json::json!({"label":id, "id":id, "version":version, "origin":"file",
            "sha256":hash::sha256_file(&root.join(&path)).unwrap().0, "path":path})
    }).collect();
    std::fs::write(&lock, serde_json::to_vec_pretty(
        &serde_json::json!({"format":1,"mode":"server","sources":sources})).unwrap()).unwrap();
    let mut args = vec!["install", "--workspace", workspace, "--profile", &p.id,
        "--lock", lock.to_str().unwrap()];
    for (id, _) in files { args.extend(["--source", *id]); }
    let plan = kiln(&args, 0);
    assert_eq!(plan["runtimeVerified"], false);
    assert_eq!(plan["imagesChecked"], false);
    assert_eq!(plan["layer"], "local");
    let api = plan["target"]["api"].as_str().unwrap();
    assert_eq!(plan["target"]["binding"], 1);
    assert_eq!(plan["target"]["format"], 1);
    let fixture = api == kiln_manage::community_libraries::FIXTURE_API;
    if !fixture { assert_eq!(api, kiln_manage::profile::KILN_API); }
    assert_eq!(plan["warnings"].as_array().unwrap().iter()
        .any(|warning| warning.as_str().unwrap().contains("Test binding")), fixture);
    let preview = Command::new(cli).arg("library").args(&args).output().unwrap();
    assert!(preview.status.success(), "{}", String::from_utf8_lossy(&preview.stderr));
    let text = String::from_utf8(preview.stdout).unwrap();
    assert!(text.contains(&format!("Kiln API {api}, format 1, C# binding 1")), "{text}");
    assert_eq!(text.contains("The installed host cannot load these packages"), fixture, "{text}");
    assert_eq!(text.contains("Restart required after applying"), !fixture, "{text}");
    assert_eq!(plan["restartRequired"], true);
    assert_eq!(plan["selection"].as_array().unwrap().len(), files.len());
    assert_eq!(profile::get(&dirs, &p.id).unwrap(), p);
    args.extend(["--confirm", "wrong"]);
    let refused = kiln(&args, 1);
    assert_eq!(refused["ok"], false);
    assert!(refused["error"]["message"].as_str().unwrap().contains("confirmation"));
    assert!(!dirs.library().exists());
    *args.last_mut().unwrap() = plan["confirmation"].as_str().unwrap();
    if let Some(why) = refusal {
        let error = kiln(&args, 1);
        assert!(error["error"]["message"].as_str().unwrap().contains(why), "{error}");
        assert_eq!(profile::get(&dirs, &p.id).unwrap(), p);
        assert!(!dirs.library().exists());
        return (dirs, p.id);
    }
    let receipt = kiln(&args, 0);
    assert_eq!(receipt["generation"], p.generation + 1);
    assert_eq!(receipt["runtimeVerified"], false);
    assert_eq!(receipt["imagesChecked"], true);
    assert_eq!(receipt["order"], plan["order"]);
    assert_eq!(receipt["target"], plan["target"]);
    assert_eq!(receipt["warnings"], plan["warnings"]);
    assert_eq!(kiln(&args, 1)["ok"], false);
    let verified = kiln(&["verify", "--mode", "server", "--workspace", workspace, "--profile", &p.id], 0);
    assert_eq!(verified["generation"], receipt["generation"]);
    assert_eq!(verified["order"], receipt["order"]);
    assert_eq!(verified["target"], plan["target"]);
    assert_eq!(verified["warnings"], plan["warnings"]);
    assert_eq!(verified["runtimeVerified"], false);
    assert_eq!(verified["imagesChecked"], true);
    (dirs, p.id)
}

#[test]
fn no_profile_switch_without_the_managed_image_checker() {
    use std::io::Write;
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-selection").unwrap();
    let mut zip = zip::ZipWriter::new(std::fs::File::create(scratch.path().join("market-2.3.1.kiln")).unwrap());
    let options = zip::write::SimpleFileOptions::default();
    zip.start_file("kiln.mod.json", options).unwrap();
    zip.write_all(include_bytes!("../../../schema/fixtures/libraries/market.json")).unwrap();
    zip.start_file("Market.dll", options).unwrap();
    zip.write_all(b"metadata only").unwrap();
    zip.finish().unwrap();
    let cli = scratch.path().join(format!("kiln{}", std::env::consts::EXE_SUFFIX));
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &cli).unwrap();
    select_files(scratch.path(), &[("market", "2.3.1")], &cli, Some("Kiln.LibraryCheck"));
}

#[test]
#[ignore = "requires the independently built SDK archives from LibraryFixtures/library-install.sh"]
fn install_sdk_selection_into_a_clean_fixture_profile() {
    use kiln_manage::{game::{GameInstall, GameKind, PathMode, Platform}, hash, profile};
    let root = std::path::PathBuf::from(std::env::var_os("KILN_INSTALL_PACKAGES").unwrap());
    let files = [("guild", "1.0.0"), ("ledger", "1.0.0"), ("shop", "1.0.0"),
        ("loyalty", "1.0.0"), ("market", "2.3.1")];
    let tools = std::path::PathBuf::from(std::env::var_os("KILN_INSTALL_TOOLS").unwrap());
    let cli = tools.join(format!("kiln{}", std::env::consts::EXE_SUFFIX));
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &cli).unwrap();
    for (id, version) in [("market", "2.3.1"), ("travel", "1.0.0")] {
        let path = root.join(format!("{id}-{version}.kiln"));
        let pin = root.join(format!("{id}-cli.contract.json"));
        let archive_hash = hash::sha256_file(&path).unwrap().0;
        let added = kiln_at(&cli, &["add", path.to_str().unwrap(), "--out", pin.to_str().unwrap(), "--sha256", &archive_hash], 0);
        assert_eq!(added["owner"], id);
        assert_eq!(std::fs::read(&pin).unwrap(), std::fs::read(root.join(format!("{id}.contract.json"))).unwrap());
    }
    // Rewrite both sides of the *public* contract and pin the new archive hashes.
    // The static graph is coherent. The old assemblies must still refuse before import.
    let tampered = tools.join("altered");
    std::fs::create_dir(&tampered).unwrap();
    for name in ["market-2.3.1.kiln", "shop-1.0.0.kiln"] {
        use std::io::{Read, Write};
        let mut archive = zip::ZipArchive::new(std::fs::File::open(root.join(name)).unwrap()).unwrap();
        let mut out = zip::ZipWriter::new(std::fs::File::create(tampered.join(name)).unwrap());
        for index in 0..archive.len() {
            let mut entry = archive.by_index(index).unwrap();
            if entry.name().unwrap() == "kiln.mod.json" {
                let mut text = String::new();
                entry.read_to_string(&mut text).unwrap();
                assert!(text.contains("goldMinor"));
                out.start_file("kiln.mod.json", zip::write::SimpleFileOptions::default()).unwrap();
                out.write_all(text.replace("goldMinor", "silverMinor").as_bytes()).unwrap();
            } else {
                out.raw_copy_file(entry).unwrap();
            }
        }
        out.finish().unwrap();
    }
    select_files(&tampered, &[("market", "2.3.1"), ("shop", "1.0.0")], &cli, Some("contract pin"));
    println!("Refused the rewritten public selection against stale provider and consumer assemblies");
    let (dirs, id) = select_files(&root, &files, &cli, None);
    let fake = root.join("fixture");
    std::fs::create_dir_all(fake.join("kiln")).unwrap();
    let install = GameInstall { id: "test".into(), kind: GameKind::Server, path: fake.clone(),
        exe: "enshrouded_server.exe".into(), app_id: kiln_manage::SERVER_APP_ID, library: None,
        platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into() };
    std::fs::write(fake.join(&install.exe), b"fixture marker").unwrap();
    profile::activate(&dirs, &id, &install).unwrap();
    let active = profile::read_game_profile(&fake).unwrap().unwrap();
    assert_eq!(active.mods.kiln.len(), files.len());
    let installed = root.join("installed");
    std::fs::create_dir(&installed).unwrap();
    for (id, version) in files {
        let m = active.mods.kiln.iter().find(|m| m.id == id).unwrap();
        let placed = fake.join("kiln").join(&m.path);
        let name = format!("{id}-{version}.kiln");
        let pin = hash::sha256_file(&root.join(&name)).unwrap();
        assert_eq!(hash::sha256_file(&placed).unwrap(), pin);
        std::fs::copy(&placed, installed.join(&name)).unwrap();
        println!("verified placed {name} {}", pin.0);
    }
}

#[test]
fn add_exports_the_same_public_reference_as_the_sdk_and_never_overwrites_a_pin() {
    use std::io::Write;
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-reference").unwrap();
    let archive = scratch.path().join("market.kiln");
    let pin = scratch.path().join("public.contract.json");
    let mut zip = zip::ZipWriter::new(std::fs::File::create(&archive).unwrap());
    let options = zip::write::SimpleFileOptions::default();
    zip.start_file("kiln.mod.json", options).unwrap();
    zip.write_all(include_bytes!("../../../schema/fixtures/libraries/market.json")).unwrap();
    zip.start_file("Market.dll", options).unwrap();
    zip.write_all(b"consumer should never receive this code").unwrap();
    zip.finish().unwrap();
    let hash = kiln_manage::hash::sha256_file(&archive).unwrap().0;
    for language in ["c", "lua", "unknown"] {
        let error = kiln(&["add", archive.to_str().unwrap(), "--out", pin.to_str().unwrap(), "--language", language], 1);
        assert!(error["error"]["message"].as_str().unwrap().contains("adapters are unavailable"));
        assert!(!pin.exists());
    }
    let mut args = ["add", archive.to_str().unwrap(), "--out", pin.to_str().unwrap(), "--sha256", "wrong"];
    assert_eq!(kiln(&args, 1)["ok"], false);
    assert!(!pin.exists());
    args[5] = &hash;
    let added = kiln(&args, 0);
    assert_eq!(added["members"], 3);
    assert_eq!(added["owner"], "market");
    assert_eq!(added["archiveSha256"], hash);
    assert_eq!(added["referenceSha256"], kiln_manage::hash::sha256_file(&pin).unwrap().0);
    assert_eq!(std::fs::read(&pin).unwrap(), include_bytes!("../../../mods/samples/Community/contracts/market.contract.json"));
    std::fs::write(&pin, b"previous pin").unwrap();
    assert_eq!(kiln(&args, 1)["ok"], false);
    assert_eq!(std::fs::read(&pin).unwrap(), b"previous pin");
    assert_eq!(std::fs::read_dir(scratch.path()).unwrap().count(), 2);
}

#[test]
fn cli_list_show_add_diff_validate_migrate_status_and_install_preview_support_game_function() {
    use std::io::Write;
    let orchard = "schema/fixtures/libraries/game-functions/orchard.json";
    let harvester = "schema/fixtures/libraries/game-functions/harvester.json";
    let expected_ref = "schema/fixtures/libraries/game-functions/orchard.contract.json";
    let state_file = "schema/fixtures/libraries/state/game-function.json";

    // list + show on manifest and reference JSON
    let listed = kiln(&["list", orchard, harvester], 0);
    assert_eq!(listed["packages"][0]["id"], "orchard");
    assert_eq!(listed["packages"][0]["provides"]["orchard:api.harvest"]["kind"], "gameFunction");
    assert_eq!(listed["packages"][1]["uses"]["orchard:api.harvest"]["kind"], "gameFunction");

    let shown = kiln(&["show", orchard, "orchard:api.harvest"], 0);
    assert_eq!(shown["sha256"], "b6701af9e19d8254c9b79f7180fc8872e19d363e29525ea4430a754f45237c78");
    assert_eq!(shown["shape"]["kind"], "gameFunction");
    assert_eq!(shown["shape"]["effect"], "mutation");
    assert_eq!(shown["shape"]["modes"], serde_json::json!(["after", "before", "call", "cancel", "edit", "observe", "override"]));
    assert_eq!(kiln(&["show", expected_ref, "orchard:api.harvest"], 0)["sha256"], shown["sha256"]);
    let shown_banner = kiln(&["show", "schema/fixtures/libraries/game-functions/banner.json", "orchard:hud.banner"], 0);
    assert_eq!(shown_banner["sha256"], "de0148ecab4d63832f92c3367e5b4ed9f31d0b2bb7015410a4d2917c57571b68");
    assert_eq!(shown_banner["shape"]["modes"], serde_json::json!(["before", "edit", "observe"]));

    // validate, diff, migrate, status
    let validated = kiln(&["validate", orchard, harvester], 0);
    assert_eq!(validated["status"], "Unknown");
    assert_eq!(validated["order"], serde_json::json!(["orchard", "harvester"]));
    let hosted_valid = kiln(&["validate", "--hosted", orchard, harvester], 0);
    assert_eq!(hosted_valid["status"], "Unknown");
    assert_eq!(hosted_valid["order"], serde_json::json!(["orchard", "harvester"]));
    let migrated = kiln(&["migrate", orchard, "--frozen", "1"], 0);
    assert!(migrated["manifest"].as_str().unwrap().contains("\"apiVersion\": \"0.2.64\""));
    let snapshot = kiln(&["status", state_file], 0);
    assert_eq!(snapshot["libraries"][0]["members"][0]["kind"], "gameFunction");

    // add (export portable reference from .kiln) matches exact SDK bytes and install preview works offline
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-gf-export").unwrap();
    for (name, raw, dll) in [
        ("orchard-1.0.0.kiln", include_str!("../../../schema/fixtures/libraries/game-functions/orchard.json"), "Orchard.dll"),
        ("harvester-1.0.0.kiln", include_str!("../../../schema/fixtures/libraries/game-functions/harvester.json"), "Harvester.dll"),
    ] {
        let mut zip = zip::ZipWriter::new(std::fs::File::create(scratch.path().join(name)).unwrap());
        let opts = zip::write::SimpleFileOptions::default();
        zip.start_file("kiln.mod.json", opts).unwrap();
        zip.write_all(raw.as_bytes()).unwrap();
        zip.start_file(dll, opts).unwrap();
        zip.write_all(b"metadata only").unwrap();
        zip.finish().unwrap();
    }
    let archive = scratch.path().join("orchard-1.0.0.kiln");
    let out_ref = scratch.path().join("orchard.contract.json");
    let archive_sha = kiln_manage::hash::sha256_file(&archive).unwrap().0;
    let added = kiln(&["add", archive.to_str().unwrap(), "--out", out_ref.to_str().unwrap(), "--sha256", &archive_sha], 0);
    assert_eq!(added["owner"], "orchard");
    assert_eq!(added["members"], 1);
    assert_eq!(
        std::fs::read(&out_ref).unwrap(),
        include_bytes!("../../../schema/fixtures/libraries/game-functions/orchard.contract.json"),
    );

    // Offline install preview (fails closed on confirm without Kiln.LibraryCheck beside standalone CLI)
    let cli = scratch.path().join(format!("kiln{}", std::env::consts::EXE_SUFFIX));
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &cli).unwrap();
    select_files(scratch.path(), &[("orchard", "1.0.0"), ("harvester", "1.0.0")], &cli, Some("Kiln.LibraryCheck"));
}

#[cfg(unix)]
#[test]
fn standalone_cli_works_without_companion_and_checker_enforces_manifest_and_version() {
    use std::collections::BTreeMap;
    use std::os::unix::fs::PermissionsExt;
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-checker-integ").unwrap();
    let cli = scratch.path().join("kiln");
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &cli).unwrap();

    // Standalone CLI without library-check/ still runs non-apply commands cleanly.
    let listed = kiln_at(&cli, &["list", "schema/fixtures/libraries/market.json"], 0);
    let ver = Command::new(&cli).arg("--version").output().unwrap();
    assert!(ver.status.success(), "{}", String::from_utf8_lossy(&ver.stderr));
    assert_eq!(String::from_utf8_lossy(&ver.stdout).trim(), format!("kiln {}", kiln_stamp::version!()));  // Kiln's, not the crate's
    assert_eq!(listed["packages"][0]["id"], "market");

    // Missing companion fails closed on `kiln library checker` and names the offline archive.
    let missing = kiln_at(&cli, &["checker"], 1);
    assert_eq!(missing["ok"], false);
    let msg = missing["error"]["message"].as_str().unwrap();
    assert!(msg.contains("Kiln.LibraryCheck"), "{msg}");
    assert!(msg.contains(&format!("kiln-library-check-{}.zip", kiln_manage::version())), "{msg}");

    let required = [
        "Kiln.LibraryCheck.dll",
        "Kiln.LibraryCheck.deps.json",
        "Kiln.LibraryCheck.runtimeconfig.json",
        "Kiln.Host.dll",
        "Kiln.Api.dll",
        "Kiln.Blocks.dll",
        "Kiln.Hooks.dll",
        "Kiln.Libraries.json",
    ];
    let dir = scratch.path().join("library-check");
    let stage = |kiln_ver: &str, blocks: bool, with_manifest: bool| {
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let reply = serde_json::json!({
            "format": 1,
            "kiln": kiln_ver,
            "api": kiln_manage::profile::KILN_API,
            "bindingPin": kiln_manage::community_libraries::LOCAL_PIN,
            "blocksAvailable": blocks,
            "hooksAvailable": true,
        });
        let exe = dir.join("Kiln.LibraryCheck");
        std::fs::write(&exe, format!("#!/bin/sh\nif [ \"$1\" = \"--identity\" ]; then printf '%s\\n' '{reply}'; exit 0; fi\nexit 1\n")).unwrap();
        std::fs::set_permissions(&exe, std::fs::Permissions::from_mode(0o755)).unwrap();
        for name in required {
            std::fs::write(dir.join(name), format!("fixture {name}")).unwrap();
        }
        std::fs::write(dir.join("Kiln.Libraries.json"), include_bytes!("../../../managed/Kiln.Host/Kiln.Libraries.json")).unwrap();
        if with_manifest {
            let mut files = BTreeMap::new();
            for name in required.iter().copied().chain(std::iter::once("Kiln.LibraryCheck")) {
                files.insert(name, kiln_manage::hash::sha256_file(&dir.join(name)).unwrap().0);
            }
            let manifest = serde_json::json!({
                "format": 1,
                "tool": "Kiln.LibraryCheck",
                "kiln": kiln_ver,
                "api": kiln_manage::profile::KILN_API,
                "bindingPin": kiln_manage::community_libraries::LOCAL_PIN,
                "platforms": { "linux-x86_64": "Kiln.LibraryCheck" },
                "files": files,
            });
            std::fs::write(dir.join("manifest.json"), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
        }
    };

    stage(kiln_manage::version(), true, true);
    if !cfg!(all(target_os = "linux", target_arch = "x86_64")) {
        let other = kiln_at(&cli, &["checker", "--verify-bundle"], 1);
        assert!(other["error"]["message"].as_str().unwrap().contains("does not include platform"), "{other}");
        return;
    }
    let ok = kiln_at(&cli, &["checker", "--verify-bundle"], 0);
    assert_eq!(ok["ok"], true);
    assert_eq!(ok["kiln"], kiln_manage::version());
    assert_eq!(ok["api"], kiln_manage::profile::KILN_API);
    assert_eq!(ok["bindingPin"], kiln_manage::community_libraries::LOCAL_PIN);
    assert_eq!(ok["manifestVerified"], true);
    assert_eq!(ok["blocksAvailable"], true);
    assert_eq!(ok["hooksAvailable"], true);

    // Tampered file hash fails closed.
    std::fs::write(dir.join("Kiln.Blocks.dll"), b"tampered").unwrap();
    let tampered = kiln_at(&cli, &["checker", "--verify-bundle"], 1);
    assert!(tampered["error"]["message"].as_str().unwrap().contains("SHA-256"), "{tampered}");

    // Unlisted extra file fails closed.
    stage(kiln_manage::version(), true, true);
    std::fs::write(dir.join("Extra.dll"), b"extra").unwrap();
    let extra = kiln_at(&cli, &["checker", "--verify-bundle"], 1);
    assert!(extra["error"]["message"].as_str().unwrap().contains("unlisted"), "{extra}");

    // Mismatched version fails closed both with manifest and without manifest.
    stage("0.2.0-dev.33.5", true, true);
    let wrong_ver = kiln_at(&cli, &["checker"], 1);
    assert!(wrong_ver["error"]["message"].as_str().unwrap().contains("version mismatch"), "{wrong_ver}");

    stage("0.2.0-dev.33.5", true, false);
    let wrong_ver_live = kiln_at(&cli, &["checker"], 1);
    assert!(wrong_ver_live["error"]["message"].as_str().unwrap().contains("version mismatch"), "{wrong_ver_live}");

    // Missing manifest fails closed under --verify-bundle, passes live dev check without --verify-bundle.
    stage(kiln_manage::version(), true, false);
    let no_manifest = kiln_at(&cli, &["checker", "--verify-bundle"], 1);
    assert!(no_manifest["error"]["message"].as_str().unwrap().contains("manifest.json"), "{no_manifest}");
    let dev_ok = kiln_at(&cli, &["checker"], 0);
    assert_eq!(dev_ok["manifestVerified"], false);

    // Symlinked library-check folder fails closed.
    let real_dir = scratch.path().join("real-lc");
    std::fs::rename(&dir, &real_dir).unwrap();
    std::os::unix::fs::symlink(&real_dir, &dir).unwrap();
    let sym = kiln_at(&cli, &["checker"], 1);
    assert!(sym["error"]["message"].as_str().unwrap().contains("symlink"), "{sym}");
}

#[cfg(unix)]
#[test]
#[ignore = "requires staged companion (KILN_STAGED_CHECKER_SDK, KILN_MISMATCHED_CHECKER_SDK) and local bare-0.2.63 archives (KILN_LOCAL_PACKAGES, KILN_LOCAL_BLOCKS_PACKAGES)"]
fn staged_companion_archive_runs_real_install_verify_blocks_and_refuses_missing_or_mismatched() {
    use kiln_manage::hash;
    use std::os::unix::fs::PermissionsExt;

    let staged_sdk = std::path::PathBuf::from(std::env::var_os("KILN_STAGED_CHECKER_SDK").unwrap());
    let mismatched_sdk = std::path::PathBuf::from(std::env::var_os("KILN_MISMATCHED_CHECKER_SDK").unwrap());
    let local_pkgs = std::path::PathBuf::from(std::env::var_os("KILN_LOCAL_PACKAGES").unwrap());
    let blocks_pkgs = std::path::PathBuf::from(std::env::var_os("KILN_LOCAL_BLOCKS_PACKAGES").unwrap());
    let companion_zip = staged_sdk.join(format!("kiln-library-check-{}.zip", kiln_manage::version()));
    assert!(companion_zip.is_file(), "missing {}", companion_zip.display());

    let local_files = [("guild", "1.0.0"), ("ledger", "1.0.0"), ("shop", "1.0.0"),
        ("loyalty", "1.0.0"), ("market", "2.3.1")];
    let blocks_files = [("wick", "1.0.0"), ("camp-lights", "1.0.0")];
    let hash_set = |root: &Path, entries: &[(&str, &str)]| -> Vec<(String, String)> {
        entries.iter().map(|(id, ver)| {
            let name = format!("{id}-{ver}.kiln");
            (name.clone(), hash::sha256_file(&root.join(&name)).unwrap().0)
        }).collect()
    };
    let local_before = hash_set(&local_pkgs, &local_files);
    let blocks_before = hash_set(&blocks_pkgs, &blocks_files);

    let unpack_zip = |zip_path: &Path, dest: &Path| {
        let mut archive = zip::ZipArchive::new(std::fs::File::open(zip_path).unwrap()).unwrap();
        for i in 0..archive.len() {
            let mut entry = archive.by_index(i).unwrap();
            let rel = entry.enclosed_name().unwrap().to_path_buf();
            let target = dest.join(rel);
            std::fs::create_dir_all(target.parent().unwrap()).unwrap();
            let mut out = std::fs::File::create(&target).unwrap();
            std::io::copy(&mut entry, &mut out).unwrap();
            if let Some(mode) = entry.unix_mode() {
                std::fs::set_permissions(&target, std::fs::Permissions::from_mode(mode & 0o777)).unwrap();
            }
        }
    };

    // 1. Standalone layout unpacked from kiln-library-check-<version>.zip beside kiln.
    let scratch = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cli-staged-e2e").unwrap();
    let standalone = scratch.path().join("standalone");
    std::fs::create_dir_all(&standalone).unwrap();
    let cli = standalone.join("kiln");
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &cli).unwrap();

    // Without companion: standalone preview works, confirm and checker fail closed.
    let _ = kiln_at(&cli, &["checker", "--verify-bundle"], 1);
    let missing_root = scratch.path().join("missing-run");
    std::fs::create_dir_all(&missing_root).unwrap();
    for (id, ver) in local_files {
        let name = format!("{id}-{ver}.kiln");
        std::fs::copy(local_pkgs.join(&name), missing_root.join(&name)).unwrap();
    }
    select_files(&missing_root, &local_files, &cli, Some("Kiln.LibraryCheck"));

    // Unpack companion zip beside standalone kiln: checker --verify-bundle passes!
    unpack_zip(&companion_zip, &standalone);
    let verified = kiln_at(&cli, &["checker", "--verify-bundle"], 0);
    assert_eq!(verified["manifestVerified"], true);
    assert_eq!(verified["blocksAvailable"], true);
    assert_eq!(verified["hooksAvailable"], true);
    assert_eq!(verified["api"], kiln_manage::profile::KILN_API);
    assert_eq!(verified["bindingPin"], "csharp/1/1/0.2.63");

    // 2. Real local 5-archive selection (bare apiVersion 0.2.63) installs & verifies cleanly.
    let local_run = scratch.path().join("local-run");
    std::fs::create_dir_all(&local_run).unwrap();
    for (id, ver) in local_files {
        let name = format!("{id}-{ver}.kiln");
        std::fs::copy(local_pkgs.join(&name), local_run.join(&name)).unwrap();
    }
    select_files(&local_run, &local_files, &cli, None);

    // 3. Real G2 blocks query pair (Wick + CampLights, bare apiVersion 0.2.63) installs & verifies via LibraryBlocksService.ResolveInstalled().
    let blocks_run = scratch.path().join("blocks-run");
    std::fs::create_dir_all(&blocks_run).unwrap();
    for (id, ver) in blocks_files {
        let name = format!("{id}-{ver}.kiln");
        std::fs::copy(blocks_pkgs.join(&name), blocks_run.join(&name)).unwrap();
    }
    select_files(&blocks_run, &blocks_files, &cli, None);

    // 4. Dev layout without manifest and without Kiln.Blocks.dll: LibraryTarget.BlockRefusal still blocks CampLights!
    let noblocks_dir = scratch.path().join("noblocks-cli");
    std::fs::create_dir_all(&noblocks_dir).unwrap();
    let noblocks_cli = noblocks_dir.join("kiln");
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &noblocks_cli).unwrap();
    unpack_zip(&companion_zip, &noblocks_dir);
    std::fs::remove_file(noblocks_dir.join("library-check/manifest.json")).unwrap();
    std::fs::remove_file(noblocks_dir.join("library-check/Kiln.Blocks.dll")).unwrap();
    let noblocks_run = scratch.path().join("noblocks-run");
    std::fs::create_dir_all(&noblocks_run).unwrap();
    for (id, ver) in blocks_files {
        let name = format!("{id}-{ver}.kiln");
        std::fs::copy(blocks_pkgs.join(&name), noblocks_run.join(&name)).unwrap();
    }
    select_files(&noblocks_run, &blocks_files, &noblocks_cli, Some("product queries require the matching host service"));

    // 5. Tampered DLL in unpacked companion fails closed on install confirm & verify.
    let tampered_dir = scratch.path().join("tampered-cli");
    std::fs::create_dir_all(&tampered_dir).unwrap();
    let tampered_cli = tampered_dir.join("kiln");
    std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &tampered_cli).unwrap();
    unpack_zip(&companion_zip, &tampered_dir);
    let mut host_bytes = std::fs::read(tampered_dir.join("library-check/Kiln.Host.dll")).unwrap();
    host_bytes[0] ^= 0xff;
    std::fs::write(tampered_dir.join("library-check/Kiln.Host.dll"), &host_bytes).unwrap();
    let tampered_run = scratch.path().join("tampered-run");
    std::fs::create_dir_all(&tampered_run).unwrap();
    for (id, ver) in local_files {
        let name = format!("{id}-{ver}.kiln");
        std::fs::copy(local_pkgs.join(&name), tampered_run.join(&name)).unwrap();
    }
    select_files(&tampered_run, &local_files, &tampered_cli, Some("SHA-256"));

    // 6. Reject a different build both with its manifest and by live identity alone.
    let manifest = std::fs::read(mismatched_sdk.join("library-check/manifest.json")).unwrap();
    let other: Value = serde_json::from_slice(&manifest).unwrap();
    let version = other["kiln"].as_str().unwrap();
    assert_ne!(version, kiln_manage::version());
    let mismatched_zip = mismatched_sdk.join(format!("kiln-library-check-{version}.zip"));
    assert!(mismatched_zip.is_file(), "missing {}", mismatched_zip.display());
    for (label, keep_manifest) in [("mismatch-manifest", true), ("mismatch-live-identity", false)] {
        let mdir = scratch.path().join(label);
        std::fs::create_dir_all(&mdir).unwrap();
        let mcli = mdir.join("kiln");
        std::fs::copy(env!("CARGO_BIN_EXE_kiln"), &mcli).unwrap();
        unpack_zip(&mismatched_zip, &mdir);
        if !keep_manifest {
            std::fs::remove_file(mdir.join("library-check/manifest.json")).unwrap();
        }
        let mrun = scratch.path().join(format!("{label}-run"));
        std::fs::create_dir_all(&mrun).unwrap();
        for (id, ver) in local_files {
            let name = format!("{id}-{ver}.kiln");
            std::fs::copy(local_pkgs.join(&name), mrun.join(&name)).unwrap();
        }
        select_files(&mrun, &local_files, &mcli, Some("version mismatch"));
    }

    // 7. Source archives are completely unchanged byte-for-byte.
    assert_eq!(hash_set(&local_pkgs, &local_files), local_before);
    assert_eq!(hash_set(&blocks_pkgs, &blocks_files), blocks_before);
}
