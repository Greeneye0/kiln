// SPDX-License-Identifier: MIT
use serde_json::Value;
use std::path::Path;
use std::process::Command;

fn kiln(args: &[&str], expected: i32) -> Value {
    kiln_at(Path::new(env!("CARGO_BIN_EXE_kiln")), args, expected)
}

fn kiln_at(executable: &Path, args: &[&str], expected: i32) -> Value {
    let result = Command::new(executable)
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "--json"]).args(args).output().unwrap();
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
    assert_eq!(kiln(&args, 1)["ok"], false);
    let verified = kiln(&["verify", "--mode", "server", "--workspace", workspace, "--profile", &p.id], 0);
    assert_eq!(verified["generation"], receipt["generation"]);
    assert_eq!(verified["order"], receipt["order"]);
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
