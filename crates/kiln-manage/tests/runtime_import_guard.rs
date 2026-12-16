// SPDX-License-Identifier: MIT
//! KR-ZY7P: Kiln server packs, unpacked `kiln/` runtime trees, and Kiln/.NET runtime DLLs must never be imported
//! into the mod Library as Native/Plugin mods, while legitimate mods alongside a `kiln/` tree and legitimate
//! third-party DLLs/plugins still import cleanly. Already-polluted libraries are flagged by Doctor/report and
//! cleaned by Library Clean up without misidentifying real mods.
#![cfg(feature = "zip")]

use kiln_manage::doctor::{self, Check, FixKind, ScanInput};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, DetectKind, ImportRecord, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::report::{self, ReportInput};
use kiln_manage::task::NoProgress;
use std::io::Write;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let seq = NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let p = std::env::temp_dir().join(format!("km-kr-zy7p-{tag}-{}-{seq}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn make_zip(zip_path: &Path, src_dir: &Path) {
    let f = std::fs::File::create(zip_path).unwrap();
    let mut w = zip::ZipWriter::new(f);
    let opts = zip::write::SimpleFileOptions::default();
    fn add(w: &mut zip::ZipWriter<std::fs::File>, opts: zip::write::SimpleFileOptions, root: &Path, dir: &Path) {
        let mut entries: Vec<PathBuf> = std::fs::read_dir(dir).unwrap().flatten().map(|e| e.path()).collect();
        entries.sort();
        for p in entries {
            if p.is_dir() {
                add(w, opts, root, &p);
            } else {
                let rel = p.strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/");
                w.start_file(rel, opts).unwrap();
                w.write_all(&std::fs::read(&p).unwrap()).unwrap();
            }
        }
    }
    add(&mut w, opts, src_dir, src_dir);
    w.finish().unwrap();
}

fn kiln_proxy_dll() -> Vec<u8> {
    build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev.33.8\0")
}

fn kiln_core_dll() -> Vec<u8> {
    build_test_dll(&[], b"KilnCore/1 0.2.0-dev.33.8\0")
}

fn plugin_dll() -> Vec<u8> {
    build_test_dll(&["kiln_plugin_main"], b"")
}

fn plain_dll() -> Vec<u8> {
    build_test_dll(&["Init"], b"")
}

fn write_server_pack_tree(root: &Path) {
    put(root, "KILN-SERVER-README.txt", b"Kiln server pack readme\n");
    put(root, "dinput8.dll", &kiln_proxy_dll());
    put(root, "kiln/kiln-core.dll", &kiln_core_dll());
    put(root, "kiln/kiln.json", br#"{"format":1}"#);
    put(root, "kiln/dotnet/host/fxr/10.0.1/hostfxr.dll", &plain_dll());
    put(root, "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.1/coreclr.dll", &plain_dll());
    put(root, "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.1/clrjit.dll", &plain_dll());
    put(root, "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.1/clretwrc.dll", &plain_dll());
    put(root, "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.1/hostpolicy.dll", &plain_dll());
    put(root, "kiln/host/Kiln.Host.dll", &plain_dll());
    put(root, "kiln/host/Kiln.Host.runtimeconfig.json", br#"{"runtimeOptions":{}}"#);
    put(root, "kiln/services/kiln-abilities.dll", &plugin_dll());
    put(root, "kiln/services/kiln-assets.dll", &plugin_dll());
    put(root, "kiln/services/kiln-audio.dll", &plugin_dll());
    put(root, "kiln/plugins/kiln-eml.dll", &plugin_dll());
    put(root, "kiln/plugins/kiln-greeneye.dll", &plugin_dll());
    put(
        root,
        "kiln/mods/kiln-admin/kiln.mod.json",
        br#"{"id":"kiln-admin","name":"Kiln Admin","version":"0.2.0","apiVersion":"0.2","entryAssembly":"Kiln.Admin.dll","side":"server"}"#,
    );
    put(root, "kiln/mods/kiln-admin/Kiln.Admin.dll", b"managed");
}

#[test]
fn server_pack_zip_and_unpacked_kiln_tree_detect_as_runtime_and_import_nothing() {
    let t = tmp("server-pack");
    let dirs = DataDirs::at(t.0.join("data"));
    let stage = t.0.join("kiln-server-0.2.0-dev.33.8");
    write_server_pack_tree(&stage);

    // 1. Unpacked server pack folder
    let d_dir = library::detect(&stage).unwrap();
    assert_eq!(d_dir.kind, DetectKind::Runtime, "{d_dir:#?}");
    assert!(d_dir.reason.contains("server pack"), "{d_dir:#?}");

    let rep_dir = library::import(&dirs, std::slice::from_ref(&stage), &mut NoProgress).unwrap();
    assert!(rep_dir.imported.is_empty(), "must import zero runtime DLLs: {rep_dir:#?}");
    assert!(rep_dir.existing.is_empty(), "{rep_dir:#?}");
    assert_eq!(rep_dir.skipped.len(), 1, "{rep_dir:#?}");
    assert!(rep_dir.skipped[0].reason.contains("server pack"), "{rep_dir:#?}");

    // 2. Zipped server pack (exact KR-ZY7P shape: flat zip without kiln-runtime.json)
    let zip = t.0.join("kiln-server-0.2.0-dev.33.8.zip");
    make_zip(&zip, &stage);
    let d_zip = library::detect(&zip).unwrap();
    assert_eq!(d_zip.kind, DetectKind::Runtime, "{d_zip:#?}");

    let rep_zip = library::import(&dirs, std::slice::from_ref(&zip), &mut NoProgress).unwrap();
    assert!(rep_zip.imported.is_empty(), "zip must import nothing: {rep_zip:#?}");
    assert_eq!(rep_zip.skipped.len(), 1, "{rep_zip:#?}");

    // 3. Unpacked `kiln/` folder directly (no kiln-runtime.json, no README, no dinput8.dll)
    let kiln_dir = stage.join("kiln");
    let d_kiln = library::detect(&kiln_dir).unwrap();
    assert_eq!(d_kiln.kind, DetectKind::Runtime, "{d_kiln:#?}");
    let rep_kiln = library::import(&dirs, std::slice::from_ref(&kiln_dir), &mut NoProgress).unwrap();
    assert!(rep_kiln.imported.is_empty(), "{rep_kiln:#?}");

    // 4. Individual runtime subtrees (`kiln/dotnet/`, `kiln/services/`, `kiln/host/`)
    for sub in ["dotnet", "services", "host"] {
        let p = kiln_dir.join(sub);
        let d = library::detect(&p).unwrap();
        assert_eq!(d.kind, DetectKind::Runtime, "{sub}: {d:#?}");
        let rep = library::import(&dirs, &[p], &mut NoProgress).unwrap();
        assert!(rep.imported.is_empty(), "{sub}: {rep:#?}");
    }

    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn real_mods_alongside_or_inside_kiln_tree_still_import_without_runtime_dlls() {
    let t = tmp("mixed-pack");
    let dirs = DataDirs::at(t.0.join("data"));

    // Case A: mod pack containing a `kiln/` runtime tree AND real mods beside it (`mods/` + standalone Kiln mod).
    let pack = t.0.join("mod-bundle");
    write_server_pack_tree(&pack);
    put(
        &pack,
        "mods/cool_eml/mod.json",
        br#"{"id":"cool_eml","name":"Cool EML","version":"1.0.0","capabilities":["runtime"]}"#,
    );
    put(&pack, "mods/cool_eml/src/mod.lua", b"return {}");
    put(
        &pack,
        "extra-kiln-mod/kiln.mod.json",
        br#"{"id":"extra-kiln-mod","name":"Extra Kiln Mod","version":"1.2.3","apiVersion":"0.2","entryAssembly":"Extra.dll","side":"both"}"#,
    );
    put(&pack, "extra-kiln-mod/Extra.dll", b"managed");

    let rep = library::import(&dirs, &[pack], &mut NoProgress).unwrap();
    let ids: Vec<(ModKind, String)> = rep.imported.iter().map(|r| (r.kind, r.id.clone())).collect();
    assert!(ids.contains(&(ModKind::Eml, "cool_eml".into())), "real EML mod must import: {ids:?}");
    assert!(ids.contains(&(ModKind::Kiln, "extra-kiln-mod".into())), "real Kiln mod must import: {ids:?}");
    assert_eq!(ids.len(), 2, "must not import any runtime DLL or bundled kiln-admin: {ids:?}");

    // Case B: a `kiln/` runtime folder that also contains a user mod inside `kiln/mods/user-mod/`.
    let kiln_with_user = t.0.join("kiln-with-user/kiln");
    write_server_pack_tree(t.0.join("kiln-with-user").as_path());
    put(
        &kiln_with_user,
        "mods/user-mod/kiln.mod.json",
        br#"{"id":"user-mod","name":"User Mod","version":"2.0.0","apiVersion":"0.2","entryAssembly":"User.dll","side":"both"}"#,
    );
    put(&kiln_with_user, "mods/user-mod/User.dll", b"managed");

    let rep2 = library::import(&dirs, &[kiln_with_user], &mut NoProgress).unwrap();
    assert_eq!(rep2.imported.len(), 1, "must import only user-mod, not bundled kiln-admin or runtime DLLs: {rep2:#?}");
    assert!(
        rep2.imported.iter().any(|r| r.kind == ModKind::Kiln && r.id == "user-mod"),
        "user mod inside kiln/mods must still import: {rep2:#?}"
    );
}

#[test]
fn community_plugins_in_services_or_host_or_mixed_plugins_dir_are_never_falsely_rejected() {
    let t = tmp("community-plugins");
    let dirs = DataDirs::at(t.0.join("data"));

    // 1. Mod pack with `services/kiln-*.dll` community plugins (exporting kiln_plugin_main, no kiln_build_stamp)
    //    and a `host/` helper folder: must NOT be misidentified as Kiln's runtime.
    let pack = t.0.join("community-pack");
    put(&pack, "services/kiln-custom-alpha.dll", &plugin_dll());
    put(&pack, "services/kiln-custom-beta.dll", &plugin_dll());
    put(&pack, "host/custom-helper.dll", &plain_dll());

    let d_pack = library::detect(&pack).unwrap();
    assert_ne!(d_pack.kind, DetectKind::Runtime, "community services/ + host/ must not detect as Runtime: {d_pack:#?}");
    let rep = library::import(&dirs, &[pack], &mut NoProgress).unwrap();
    let ids: Vec<(ModKind, String)> = rep.imported.iter().map(|r| (r.kind, r.id.clone())).collect();
    assert!(ids.contains(&(ModKind::Plugin, "kiln-custom-alpha".into())), "{ids:?}");
    assert!(ids.contains(&(ModKind::Plugin, "kiln-custom-beta".into())), "{ids:?}");
    assert!(ids.contains(&(ModKind::Native, "custom-helper".into())), "{ids:?}");
    assert_eq!(ids.len(), 3, "{ids:?}");
    assert!(library::runtime_dll_entries(&dirs).is_empty(), "community kiln-* plugins must never be flagged");

    // 2. Dropping a standalone `plugins/` folder holding built-in Kiln plugins + bundled shroudforge runtime +
    //    one third-party plugin must skip the built-in/bundled files and still import the third-party plugin.
    let mixed_plugins = t.0.join("standalone/plugins");
    put(&mixed_plugins, "kiln-emf.dll", &plugin_dll());
    put(&mixed_plugins, "kiln-eml.dll", &plugin_dll());
    put(&mixed_plugins, "kiln-greeneye.dll", &plugin_dll());
    put(&mixed_plugins, "shroudforge/shroudforge-runtime.dll", &plain_dll());
    put(&mixed_plugins, "third-party-plugin.dll", &plugin_dll());

    let d_plug = library::detect(&mixed_plugins).unwrap();
    assert_ne!(d_plug.kind, DetectKind::Runtime, "mixed plugins dir with user plugin must not be swallowed: {d_plug:#?}");
    let rep_plug = library::import(&dirs, &[mixed_plugins], &mut NoProgress).unwrap();
    assert_eq!(rep_plug.imported.len(), 1, "only third-party-plugin must import: {rep_plug:#?}");
    assert_eq!(rep_plug.imported[0].kind, ModKind::Plugin);
    assert_eq!(rep_plug.imported[0].id, "third-party-plugin");

    // 3. A future built-in Kiln service exporting BOTH `kiln_plugin_main` and `kiln_build_stamp` IS rejected.
    let future_svc = t.0.join("future/services/kiln-future-svc.dll");
    let stamped_plugin = build_test_dll(&["kiln_plugin_main", "kiln_build_stamp"], b"");
    put(&t.0, "future/services/kiln-future-svc.dll", &stamped_plugin);
    assert_eq!(library::detect(&future_svc).unwrap().kind, DetectKind::Unknown);
    assert_eq!(library::detect(future_svc.parent().unwrap()).unwrap().kind, DetectKind::Runtime);
}

#[test]
fn loose_runtime_dlls_are_rejected_while_third_party_native_and_plugin_dlls_still_import() {
    let t = tmp("loose-dlls");
    let dirs = DataDirs::at(t.0.join("data"));

    let blocked = [
        ("coreclr.dll", plain_dll()),
        ("clrjit.dll", plain_dll()),
        ("hostfxr.dll", plain_dll()),
        ("mscordaccore_amd64_amd64_10.0.1426.52326.dll", plain_dll()),
        ("mscorrc.dll", plain_dll()),
        ("msquic.dll", plain_dll()),
        ("shroudforge-runtime.dll", plain_dll()),
        ("kfc-runtime.dll", plain_dll()),
        ("enshwick.dll", plain_dll()),
        ("kiln-core.dll", kiln_core_dll()),
        ("kiln-abilities.dll", plugin_dll()),
        ("kiln-eml.dll", plugin_dll()),
    ];
    for (name, bytes) in blocked {
        let p = t.0.join(name);
        std::fs::write(&p, &bytes).unwrap();
        let d = library::detect(&p).unwrap();
        assert_eq!(d.kind, DetectKind::Unknown, "{name} must not be importable: {d:#?}");
        let rep = library::import(&dirs, &[p], &mut NoProgress).unwrap();
        assert!(rep.imported.is_empty(), "{name}: {rep:#?}");
        assert_eq!(rep.skipped.len(), 1, "{name}: {rep:#?}");
    }

    // Legitimate third-party bare DLL and third-party kiln_plugin_main DLL still work.
    let legit_native = t.0.join("my-custom-fix.dll");
    std::fs::write(&legit_native, plain_dll()).unwrap();
    let legit_plugin = t.0.join("my-custom-plugin.dll");
    std::fs::write(&legit_plugin, plugin_dll()).unwrap();

    assert_eq!(library::detect(&legit_native).unwrap().kind, DetectKind::BareDll);
    assert_eq!(library::detect(&legit_plugin).unwrap().kind, DetectKind::Plugin);
    let rep = library::import(&dirs, &[legit_native, legit_plugin], &mut NoProgress).unwrap();
    assert_eq!(rep.imported.len(), 2, "{rep:#?}");
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Native && r.id == "my-custom-fix"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Plugin && r.id == "my-custom-plugin"));
}

/// Seeds an already-polluted Library entry directly on disk (as older Kiln versions created before this fix).
fn seed_polluted_native(dirs: &DataDirs, dll_name: &str, bytes: &[u8]) -> LibraryRef {
    let id = library::id_from_name(dll_name.trim_end_matches(".dll"));
    let version = "10.0.1426".to_string();
    let stage = dirs.library().join(format!(".seed-{id}"));
    let _ = std::fs::remove_dir_all(&stage);
    std::fs::create_dir_all(&stage).unwrap();
    std::fs::write(stage.join(dll_name), bytes).unwrap();
    let manifest = serde_json::json!({
        "format": 1, "id": id, "name": dll_name, "version": version,
        "description": format!("Generated by Kiln from {dll_name}"),
        "side": "client", "dlls": [dll_name], "phase": "early",
    });
    std::fs::write(stage.join("native.json"), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
    let hash = kiln_manage::hash::dirhash(&stage).unwrap();
    let folder = dirs.library_entry(ModKind::Native, &id, &version, &hash).unwrap();
    std::fs::create_dir_all(folder.parent().unwrap()).unwrap();
    std::fs::rename(&stage, &folder).unwrap();
    let rec = ImportRecord {
        content_hash: None,
        format: 1,
        kind: ModKind::Native,
        id: id.clone(),
        version: version.clone(),
        hash: hash.clone(),
        imported: "2026-12-13T18:32:49Z".into(),
        source: None,
        size: bytes.len() as u64,
        name: Some(dll_name.into()),
        side: None,
        clients: None,
        file: None,
        manifest_id: None,
        game_folder: None,
        loader_part: None,
        addon_for: None,
    };
    let rec_path = PathBuf::from(format!("{}.json", folder.display()));
    std::fs::write(rec_path, serde_json::to_vec_pretty(&rec).unwrap()).unwrap();
    LibraryRef { kind: ModKind::Native, id, version, hash }
}

fn seed_polluted_plugin(dirs: &DataDirs, dll_name: &str, bytes: &[u8]) -> LibraryRef {
    let id = library::id_from_name(dll_name.trim_end_matches(".dll"));
    let version = "0.0.0".to_string();
    let hash = kiln_manage::hash::sha256_hex(bytes);
    let folder = dirs.library_entry(ModKind::Plugin, &id, &version, &hash).unwrap();
    std::fs::create_dir_all(&folder).unwrap();
    std::fs::write(folder.join(dll_name), bytes).unwrap();
    let rec = ImportRecord {
        content_hash: None,
        format: 1,
        kind: ModKind::Plugin,
        id: id.clone(),
        version: version.clone(),
        hash: hash.clone(),
        imported: "2026-12-13T18:32:49Z".into(),
        source: None,
        size: bytes.len() as u64,
        name: Some(dll_name.into()),
        side: None,
        clients: None,
        file: Some(dll_name.into()),
        manifest_id: None,
        game_folder: None,
        loader_part: None,
        addon_for: None,
    };
    let rec_path = PathBuf::from(format!("{}.json", folder.display()));
    std::fs::write(rec_path, serde_json::to_vec_pretty(&rec).unwrap()).unwrap();
    LibraryRef { kind: ModKind::Plugin, id, version, hash }
}

#[test]
fn polluted_library_is_flagged_by_doctor_and_report_and_cleaned_safely() {
    let t = tmp("polluted-cleanup");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = t.0.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    put(&game, "dinput8.dll", &kiln_proxy_dll());
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let install = GameInstall {
        id: "g-polluted".into(),
        kind: GameKind::Client,
        path: game.clone(),
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Windows,
        prefix: None,
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    };
    kiln_manage::game::write_record(&dirs, &install, None).unwrap();

    // Import legitimate mods (authored native mod, bare native DLL, third-party plugin) and add to active profile.
    let authored_src = t.0.join("src/authored-native");
    put(
        &authored_src,
        "native.json",
        br#"{"format":1,"id":"coreclr-helper","name":"Authored Helper","version":"1.0.0","description":"Legit author mod","side":"client","dlls":["helper.dll"],"phase":"early"}"#,
    );
    put(&authored_src, "helper.dll", &plain_dll());
    let legit_bare = t.0.join("src/legit-fix.dll");
    put(&t.0, "src/legit-fix.dll", &plain_dll());
    let legit_plug = t.0.join("src/legit-plugin.dll");
    put(&t.0, "src/legit-plugin.dll", &plugin_dll());
    let imp = library::import(&dirs, &[authored_src, legit_bare, legit_plug], &mut NoProgress).unwrap();
    assert_eq!(imp.imported.len(), 3);

    let mut p = kiln_manage::profile::create(&dirs, "Main", None).unwrap();
    for r in &imp.imported {
        p.mods.list_mut(r.kind).push(kiln_manage::profile::ProfileMod {
            id: r.id.clone(),
            version: r.version.clone(),
            hash: r.hash.clone(),
            enabled: true,
        });
    }
    let p = kiln_manage::profile::save(&dirs, &p).unwrap();
    kiln_manage::profile::activate(&dirs, &p.id, &install).unwrap();

    // Seed polluted KR-ZY7P entries directly into the Library (unused by any profile, as rented_drop_plan left them).
    let bad_coreclr = seed_polluted_native(&dirs, "coreclr.dll", &plain_dll());
    let bad_clrjit = seed_polluted_native(&dirs, "clrjit.dll", &plain_dll());
    let bad_dac = seed_polluted_native(&dirs, "mscordaccore_amd64_amd64_10.0.1426.52326.dll", &plain_dll());
    let bad_sf = seed_polluted_native(&dirs, "shroudforge-runtime.dll", &plain_dll());
    let bad_svc = seed_polluted_plugin(&dirs, "kiln-abilities.dll", &plugin_dll());

    // 1. Detector flags ONLY the 5 polluted entries, never the 3 legitimate mods.
    let detected = library::runtime_dll_entries(&dirs);
    let detected_refs: Vec<LibraryRef> = detected.iter().map(|(r, _)| r.clone()).collect();
    assert_eq!(detected_refs.len(), 5, "{detected:#?}");
    assert!(detected_refs.contains(&bad_coreclr));
    assert!(detected_refs.contains(&bad_clrjit));
    assert!(detected_refs.contains(&bad_dac));
    assert!(detected_refs.contains(&bad_sf));
    assert!(detected_refs.contains(&bad_svc));

    // 2. Doctor flags `runtime-in-library` with Advice steps pointing to Clean up.
    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    let f = scan.findings.iter().find(|f| f.id == "runtime-in-library").expect("runtime-in-library finding");
    assert_eq!(f.check, Check::RuntimeInLibrary);
    assert_eq!(f.args["count"], "5");
    assert!(f.args["files"].contains("coreclr.dll") && f.args["files"].contains("kiln-abilities.dll"), "{:?}", f.args);
    assert_eq!(f.fix.as_ref().unwrap().kind, FixKind::Advice);

    // 3. Support report also flags `runtime-in-library`.
    let rep = report::build(&ReportInput {
        game_dir: Some(game.clone()),
        install: Some(install.clone()),
        dirs: Some(dirs.clone()),
        ..Default::default()
    });
    let rf = rep.findings.iter().find(|f| f.id == "runtime-in-library").expect("report runtime-in-library");
    assert!(rf.text.contains("Clean up") && rf.text.contains("coreclr.dll"), "{}", rf.text);

    // 4. Library Clean up (`unused` + `remove_many`) removes the 5 polluted entries and keeps all 3 legitimate mods.
    let unused = library::unused(&dirs).unwrap();
    assert_eq!(unused.len(), 5, "{unused:?}");
    let rm = library::remove_many_with(&dirs, &unused, false, &mut |_, _| Ok(None)).unwrap();
    assert_eq!(rm.removed.len(), 5);
    assert!(rm.failed.is_empty(), "{:?}", rm.failed);

    assert!(library::runtime_dll_entries(&dirs).is_empty());
    let scan_after = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(scan_after.findings.iter().all(|f| f.id != "runtime-in-library"), "{scan_after:#?}");
    assert_eq!(library::list(&dirs, None).unwrap().len(), 3, "legitimate mods remain untouched");

    // 5. Singular (count == 1) Doctor and report wording must read "It is not a mod", never "It is not mods".
    seed_polluted_native(&dirs, "coreclr.dll", &plain_dll());
    let scan_one = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    let f_one = scan_one.findings.iter().find(|f| f.id == "runtime-in-library").expect("singular doctor finding");
    assert!(f_one.text.contains("It is not a mod"), "{}", f_one.text);
    assert!(!f_one.text.contains("It is not mods"), "{}", f_one.text);

    let rep_one = report::build(&ReportInput {
        game_dir: Some(game),
        install: Some(install),
        dirs: Some(dirs),
        ..Default::default()
    });
    let rf_one = rep_one.findings.iter().find(|f| f.id == "runtime-in-library").expect("singular report finding");
    assert!(rf_one.text.contains("It is not a mod"), "{}", rf_one.text);
    assert!(!rf_one.text.contains("It is not mods"), "{}", rf_one.text);
}

#[test]
fn real_plugins_dir_with_emf_lua_and_bare_dll_next_to_kiln_runtime_never_swallow_runtime_tree() {
    let t = tmp("round2-regressions");
    let dirs = DataDirs::at(t.0.join("data"));

    // 1. Real `kiln/plugins/` containing `emf-lua/mod.json` (plus bundled shroudforge/enshwick and minimal 1-2 plugins)
    //    must detect as DetectKind::Runtime and import nothing.
    let real_plugins = t.0.join("real-kiln/plugins");
    put(&real_plugins, "kiln-emf.dll", &plugin_dll());
    put(&real_plugins, "kiln-eml.dll", &plugin_dll());
    put(&real_plugins, "emf-lua/mod.json", br#"{"id":"lua","version":"1.0.0","emf":1,"dll":"lua.dll"}"#);
    put(&real_plugins, "emf-lua/lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    put(&real_plugins, "shroudforge/shroudforge-runtime.dll", &plain_dll());
    put(&real_plugins, "enshwick/enshwick.dll", &plain_dll());
    put(&real_plugins, "kiln-eml.LICENSE.txt", b"MIT");

    let d_plugins = library::detect(&real_plugins).unwrap();
    assert_eq!(d_plugins.kind, DetectKind::Runtime, "real kiln/plugins/ with emf-lua/mod.json must be Runtime: {d_plugins:#?}");
    let rep_plugins = library::import(&dirs, &[real_plugins], &mut NoProgress).unwrap();
    assert!(rep_plugins.imported.is_empty(), "{rep_plugins:#?}");

    // 2. A bare DLL sitting beside a `kiln/` runtime tree (including one holding `kiln/mods/user-mod/`) must NOT
    //    trigger `package_dll` to swallow `kiln/` (and its user mods) into the bare DLL's Library folder.
    let pack = t.0.join("bare-beside-kiln");
    write_server_pack_tree(&pack);
    std::fs::remove_file(pack.join("dinput8.dll")).unwrap();
    put(&pack, "my-tweaks.dll", &plain_dll());
    put(
        &pack,
        "kiln/mods/user-mod/kiln.mod.json",
        br#"{"id":"user-mod","name":"User Mod","version":"1.0.0","apiVersion":"0.2","entryAssembly":"User.dll","side":"both"}"#,
    );
    put(&pack, "kiln/mods/user-mod/User.dll", b"managed");

    let rep_pack = library::import(&dirs, &[pack], &mut NoProgress).unwrap();
    let ids: Vec<(ModKind, String)> = rep_pack.imported.iter().map(|r| (r.kind, r.id.clone())).collect();
    assert!(ids.contains(&(ModKind::Native, "my-tweaks".into())), "bare DLL must import: {ids:?}");
    assert!(ids.contains(&(ModKind::Kiln, "user-mod".into())), "user-mod inside kiln/mods must import: {ids:?}");
    assert_eq!(ids.len(), 2, "must not import runtime DLLs or bundled kiln-admin: {ids:?}");
    let native_rec = rep_pack.imported.iter().find(|r| r.id == "my-tweaks").unwrap();
    let native_folder = dirs.library_entry(native_rec.kind, &native_rec.id, &native_rec.version, &native_rec.hash).unwrap();
    assert!(!native_folder.join("kiln").exists(), "kiln/ runtime tree must never be copied into bare DLL entry");

    // 3. Partial `kiln/` (no kiln-core.dll, no mods/, only host/ + dotnet/ + loose user DLL) must import only the user DLL
    //    without copying host/ or dotnet/.
    let partial_kiln = t.0.join("partial-kiln");
    put(&partial_kiln, "host/Kiln.Host.dll", &plain_dll());
    put(&partial_kiln, "dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll", &plain_dll());
    put(&partial_kiln, "solo-user.dll", &plain_dll());

    let rep_partial = library::import(&dirs, &[partial_kiln], &mut NoProgress).unwrap();
    assert_eq!(rep_partial.imported.len(), 1, "{rep_partial:#?}");
    assert_eq!(rep_partial.imported[0].id, "solo-user");
    let solo = &rep_partial.imported[0];
    let solo_folder = dirs.library_entry(solo.kind, &solo.id, &solo.version, &solo.hash).unwrap();
    assert!(!solo_folder.join("host").exists() && !solo_folder.join("dotnet").exists(), "runtime subtrees must not be swallowed");

    // 4. Third-party dinput8.dll proxy beside a `kiln/` runtime tree without kiln-core.dll + config.ini:
    //    config.ini stays with the proxy while `kiln/` is NOT copied as a native_companion.
    let proxy_pack = t.0.join("proxy-beside-kiln");
    put(&proxy_pack, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"CustomProxyMod"));
    put(&proxy_pack, "my-settings.ini", b"[cfg]\nok=1\n");
    put(&proxy_pack, "kiln/host/Kiln.Host.dll", &plain_dll());
    put(&proxy_pack, "kiln/dotnet/shared/Microsoft.NETCore.App/10.0.14/coreclr.dll", &plain_dll());

    let rep_proxy = library::import(&dirs, &[proxy_pack], &mut NoProgress).unwrap();
    assert_eq!(rep_proxy.imported.len(), 1, "{rep_proxy:#?}");
    let pr = &rep_proxy.imported[0];
    let pr_folder = dirs.library_entry(pr.kind, &pr.id, &pr.version, &pr.hash).unwrap();
    assert!(pr_folder.join("my-settings.ini").is_file(), "legitimate companion config must stay");
    assert!(!pr_folder.join("kiln").exists(), "kiln/ runtime tree must not be copied as native_companion");
}

#[test]
fn wrapped_runtime_bundles_asi_engine_dlls_and_mixed_kiln_subdirs_never_swallow_or_falsely_skip() {
    let t = tmp("round3-regressions");
    let dirs = DataDirs::at(t.0.join("data"));

    // 1. Bare DLL beside an unpacked server pack folder (kiln-server-*/kiln/...) must NOT swallow it via package_dll.
    let beside_server_pack = t.0.join("beside-server-pack");
    write_server_pack_tree(&beside_server_pack.join("kiln-server-0.2.0-dev.33.8"));
    put(&beside_server_pack, "tweaks-a.dll", &plain_dll());

    let rep1 = library::import(&dirs, &[beside_server_pack], &mut NoProgress).unwrap();
    assert_eq!(rep1.imported.len(), 1, "{rep1:#?}");
    assert_eq!(rep1.imported[0].id, "tweaks-a");
    let f1 = dirs.library_entry(rep1.imported[0].kind, &rep1.imported[0].id, &rep1.imported[0].version, &rep1.imported[0].hash).unwrap();
    assert!(!f1.join("kiln-server-0.2.0-dev.33.8").exists(), "server pack folder must not be copied into bare DLL entry");

    // 2. Bare DLL and third-party proxy beside an unpacked staged runtime bundle (kiln-runtime.json) must NOT swallow it.
    let beside_staged = t.0.join("beside-staged-bundle");
    put(&beside_staged, "kiln-runtime-0.2.0-dev.33.8/kiln-runtime.json", br#"{"format":1,"kiln":"0.2.0-dev.33.8"}"#);
    put(&beside_staged, "kiln-runtime-0.2.0-dev.33.8/core/kiln/kiln-core.dll", &kiln_core_dll());
    put(&beside_staged, "tweaks-b.dll", &plain_dll());

    let rep2 = library::import(&dirs, &[beside_staged], &mut NoProgress).unwrap();
    assert_eq!(rep2.imported.len(), 1, "{rep2:#?}");
    assert_eq!(rep2.imported[0].id, "tweaks-b");
    let f2 = dirs.library_entry(rep2.imported[0].kind, &rep2.imported[0].id, &rep2.imported[0].version, &rep2.imported[0].hash).unwrap();
    assert!(!f2.join("kiln-runtime-0.2.0-dev.33.8").exists(), "staged runtime bundle must not be copied into bare DLL entry");

    let proxy_beside_staged = t.0.join("proxy-beside-staged");
    put(&proxy_beside_staged, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"ProxyStaged"));
    put(&proxy_beside_staged, "proxy-cfg.ini", b"[cfg]\nx=1\n");
    put(&proxy_beside_staged, "kiln-runtime-0.2.0-dev.33.8/kiln-runtime.json", br#"{"format":1,"kiln":"0.2.0-dev.33.8"}"#);
    put(&proxy_beside_staged, "kiln-runtime-0.2.0-dev.33.8/core/kiln/kiln-core.dll", &kiln_core_dll());
    put(&proxy_beside_staged, "wrapped-server/kiln/host/Kiln.Host.dll", &plain_dll());

    let rep3 = library::import(&dirs, &[proxy_beside_staged], &mut NoProgress).unwrap();
    assert_eq!(rep3.imported.len(), 1, "{rep3:#?}");
    let f3 = dirs.library_entry(rep3.imported[0].kind, &rep3.imported[0].id, &rep3.imported[0].version, &rep3.imported[0].hash).unwrap();
    assert!(f3.join("proxy-cfg.ini").is_file(), "legitimate proxy config must stay");
    assert!(!f3.join("kiln-runtime-0.2.0-dev.33.8").exists(), "staged bundle must not be copied as native_companion");
    assert!(!f3.join("wrapped-server").exists(), "wrapped server folder must not be copied as native_companion");

    // 3. Bare DLL beside a mixed plugins/ folder holding built-in Kiln plugins + a third-party plugin must NOT swallow plugins/.
    let beside_mixed_plugins = t.0.join("beside-mixed-plugins");
    put(&beside_mixed_plugins, "tweaks-c.dll", &plain_dll());
    put(&beside_mixed_plugins, "plugins/kiln-emf.dll", &plugin_dll());
    put(&beside_mixed_plugins, "plugins/user-plugin-c.dll", &plugin_dll());

    let rep4 = library::import(&dirs, &[beside_mixed_plugins], &mut NoProgress).unwrap();
    let ids4: Vec<(ModKind, String)> = rep4.imported.iter().map(|r| (r.kind, r.id.clone())).collect();
    assert!(ids4.contains(&(ModKind::Native, "tweaks-c".into())), "{ids4:?}");
    assert!(ids4.contains(&(ModKind::Plugin, "user-plugin-c".into())), "{ids4:?}");
    assert_eq!(ids4.len(), 2, "{ids4:?}");
    let nat4 = rep4.imported.iter().find(|r| r.id == "tweaks-c").unwrap();
    let f4 = dirs.library_entry(nat4.kind, &nat4.id, &nat4.version, &nat4.hash).unwrap();
    assert!(!f4.join("plugins").exists(), "mixed plugins/ dir must not be swallowed into bare DLL entry");

    // 4. ASI package (Scripts/*.asi) and manifest-less GreenEye DLL beside kiln/ must NOT swallow kiln/.
    let asi_beside_kiln = t.0.join("asi-beside-kiln");
    write_server_pack_tree(&asi_beside_kiln);
    std::fs::remove_file(asi_beside_kiln.join("dinput8.dll")).unwrap();
    put(&asi_beside_kiln, "Scripts/SmartMod.asi", &plain_dll());

    let rep5 = library::import(&dirs, &[asi_beside_kiln], &mut NoProgress).unwrap();
    assert_eq!(rep5.imported.len(), 1, "{rep5:#?}");
    let f5 = dirs.library_entry(rep5.imported[0].kind, &rep5.imported[0].id, &rep5.imported[0].version, &rep5.imported[0].hash).unwrap();
    assert!(!f5.join("kiln").exists(), "kiln/ runtime tree must never be copied into ASI entry");

    let ge_beside_kiln = t.0.join("ge-beside-kiln");
    write_server_pack_tree(&ge_beside_kiln);
    std::fs::remove_file(ge_beside_kiln.join("dinput8.dll")).unwrap();
    put(&ge_beside_kiln, "custom-ge.dll", &build_test_dll(&["GreeneyeModStart"], b""));

    let rep6 = library::import(&dirs, &[ge_beside_kiln], &mut NoProgress).unwrap();
    assert_eq!(rep6.imported.len(), 1, "{rep6:#?}");
    assert_eq!(rep6.imported[0].kind, ModKind::Greeneye);
    let f6 = dirs.library_entry(rep6.imported[0].kind, &rep6.imported[0].id, &rep6.imported[0].version, &rep6.imported[0].hash).unwrap();
    assert!(!f6.join("kiln").exists(), "kiln/ runtime tree must never be copied into GreenEye mod entry");

    // 5. Mixed kiln/ with user plugin in kiln/plugins/ and ONLY bundled kiln-admin in kiln/mods/ (plus empty kiln/native/
    //    and docs-only kiln/plugins/notes/README.txt): imports only the user plugin with zero bogus skipped entries.
    let mixed_kiln_root = t.0.join("mixed-kiln-clean-skip");
    write_server_pack_tree(&mixed_kiln_root);
    let mixed_kiln = mixed_kiln_root.join("kiln");
    std::fs::create_dir_all(mixed_kiln.join("native")).unwrap();
    put(&mixed_kiln, "plugins/notes/README.txt", b"plugin notes");
    put(&mixed_kiln, "plugins/user-only-plug.dll", &plugin_dll());

    let rep7 = library::import(&dirs, &[mixed_kiln], &mut NoProgress).unwrap();
    assert_eq!(rep7.imported.len(), 1, "{rep7:#?}");
    assert_eq!(rep7.imported[0].kind, ModKind::Plugin);
    assert_eq!(rep7.imported[0].id, "user-only-plug");
    assert!(rep7.skipped.is_empty(), "bundled-only kiln/mods and empty kiln/native must not emit bogus skips: {rep7:#?}");

    // Pure kiln/ with docs-only helper folder inside kiln/plugins/ still detects cleanly as Runtime.
    let pure_kiln_root = t.0.join("pure-kiln-plugin-docs");
    write_server_pack_tree(&pure_kiln_root);
    put(&pure_kiln_root, "kiln/plugins/notes/README.txt", b"plugin notes");
    assert_eq!(library::detect(&pure_kiln_root.join("kiln")).unwrap().kind, DetectKind::Runtime);

    // 6. Loose .asi directly inside kiln/ is not swallowed as Runtime and imports without runtime files.
    let kiln_with_asi_root = t.0.join("kiln-with-asi");
    write_server_pack_tree(&kiln_with_asi_root);
    put(&kiln_with_asi_root, "kiln/solo-tweaks.asi", &plain_dll());
    let rep8 = library::import(&dirs, &[kiln_with_asi_root.join("kiln")], &mut NoProgress).unwrap();
    assert_eq!(rep8.imported.len(), 1, "{rep8:#?}");
    let f8 = dirs.library_entry(rep8.imported[0].kind, &rep8.imported[0].id, &rep8.imported[0].version, &rep8.imported[0].hash).unwrap();
    assert!(!f8.join("kiln-core.dll").exists() && !f8.join("dotnet").exists(), "loose .asi inside kiln/ must not copy runtime files");

    // 7. A mod directory inside kiln/plugins/ whose name happens to match a doc-word (e.g. `credits/`)
    //    must not be skipped by plugins_dir_has_third_party_dll as if it were a docs file.
    let kiln_with_docname_dir = t.0.join("kiln-with-docname-dir");
    write_server_pack_tree(&kiln_with_docname_dir);
    put(&kiln_with_docname_dir, "kiln/plugins/credits/kiln.mod.json", br#"{"id":"credits-mod","name":"Credits Mod","version":"1.0.0","apiVersion":"0.2"}"#);
    put(&kiln_with_docname_dir, "kiln/plugins/credits/Credits.dll", b"managed");
    let rep9 = library::import(&dirs, &[kiln_with_docname_dir.join("kiln")], &mut NoProgress).unwrap();
    assert_eq!(rep9.imported.len(), 1, "{rep9:#?}");
    assert_eq!(rep9.imported[0].kind, ModKind::Kiln);
    assert_eq!(rep9.imported[0].id, "credits-mod");

    // 8. Symlinks inside mixed kiln/ or seeded Native managed runtime entries must fail closed without traversal.
    #[cfg(unix)]
    {
        let external_mods = t.0.join("external-mods");
        put(&external_mods, "escaped-mod/kiln.mod.json", br#"{"id":"escaped-mod","name":"Escaped","version":"1.0.0","apiVersion":"0.2"}"#);
        put(&external_mods, "escaped-mod/Escaped.dll", b"managed");

        let linked_kiln_root = t.0.join("linked-kiln");
        write_server_pack_tree(&linked_kiln_root);
        let linked_kiln = linked_kiln_root.join("kiln");
        put(&linked_kiln, "plugins/user-legit-plug.dll", &plugin_dll());
        std::fs::remove_dir_all(linked_kiln.join("mods")).unwrap();
        std::os::unix::fs::symlink(&external_mods, linked_kiln.join("mods")).unwrap();

        let err = library::import(&dirs, &[linked_kiln], &mut NoProgress).unwrap_err();
        assert_eq!(err.code, kiln_manage::ErrorCode::Refused, "{err:?}");
        assert!(
            library::list(&dirs, None).unwrap().into_iter().all(|r| r.id != "escaped-mod"),
            "symlinked kiln/mods must never be imported"
        );

        let sym_dirs = DataDirs::at(t.0.join("sym-data"));
        let outside_managed = t.0.join("outside-managed.dll");
        std::fs::write(&outside_managed, kiln_manage::pe::build_test_import_dll(&[], true)).unwrap();
        let seeded = seed_polluted_native(&sym_dirs, "Kiln.Host.dll", &plain_dll());
        let seeded_dir = sym_dirs.library_entry(seeded.kind, &seeded.id, &seeded.version, &seeded.hash).unwrap();
        std::fs::remove_file(seeded_dir.join("Kiln.Host.dll")).unwrap();
        std::os::unix::fs::symlink(&outside_managed, seeded_dir.join("Kiln.Host.dll")).unwrap();
        assert!(
            library::runtime_dll_entries(&sym_dirs).is_empty(),
            "runtime_dll_entries must fail closed on symlinked managed DLLs"
        );
    }
}
