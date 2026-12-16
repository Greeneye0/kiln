//! Guard against importing Kiln runtime bundles, Kiln server packs, embedded `.NET` runtimes,
//! or standalone Kiln/`.NET` runtime DLLs into the Mods Library (`KR-ZY7P`), plus the Kiln
//! Doctor check that flags runtime DLLs accidentally sitting in the Library.

use kiln_manage::doctor::{self, Check, FixKind, ScanInput};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::hash;
use kiln_manage::library::{self, DetectKind, ImportRecord};
use kiln_manage::manifest::{Clients, ModKind, Side};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::report::Level;
use kiln_manage::task::NoProgress;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);

impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    static N: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let n = N.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let p = std::env::temp_dir().join(format!("km-rt-guard-{tag}-{}-{n}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

#[cfg(feature = "zip")]
fn make_zip(path: &Path, files: &[(&str, &[u8])]) {
    use std::io::Write;
    let f = std::fs::File::create(path).unwrap();
    let mut w = zip::ZipWriter::new(f);
    let opts = zip::write::SimpleFileOptions::default();
    for (name, bytes) in files {
        w.start_file(*name, opts).unwrap();
        w.write_all(bytes).unwrap();
    }
    w.finish().unwrap();
}

fn plain_dll() -> Vec<u8> {
    build_test_dll(&[], b"regular native dll")
}

#[cfg(feature = "zip")]
fn kiln_proxy_dll() -> Vec<u8> {
    build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev.33.9\0")
}

fn kiln_core_dll() -> Vec<u8> {
    build_test_dll(&[], b"KilnCore/1 0.2.0-dev.33.9\0")
}

fn kiln_plugin_dll() -> Vec<u8> {
    build_test_dll(&["kiln_plugin_main"], b"kiln plugin")
}

#[cfg(feature = "zip")]
const ADMIN_MANIFEST: &[u8] = br#"{"id":"kiln-admin","name":"Kiln Admin","version":"0.2.0","apiVersion":"0.2","entryAssembly":"Kiln.Admin.dll","side":"server"}"#;

#[cfg(feature = "zip")]
#[test]
fn refuses_kiln_runtime_zip_as_mod() {
    let t = tmp("runtime-zip");
    let dirs = DataDirs::at(t.0.join("data"));
    let zip = t.0.join("kiln-runtime-0.2.0-dev.33.9.zip");
    let proxy = kiln_proxy_dll();
    let core = kiln_core_dll();
    let dll = plain_dll();
    make_zip(
        &zip,
        &[
            ("kiln-runtime.json", br#"{"format":1,"version":"0.2.0-dev.33.9"}"#),
            ("dinput8.dll", &proxy),
            ("kiln/kiln-core.dll", &core),
            ("kiln/host/Kiln.Host.dll", &dll),
            ("kiln/services/kiln-items.dll", &dll),
            ("kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/System.Private.CoreLib.dll", &dll),
            ("kiln/mods/kiln-admin/kiln.mod.json", ADMIN_MANIFEST),
        ],
    );

    let detected = library::detect(&zip).unwrap();
    assert_eq!(detected.kind, DetectKind::Runtime);
    assert!(detected.reason.contains("Runtime page"), "{}", detected.reason);
    assert!(detected.reason.contains("Mods Library"), "{}", detected.reason);

    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.imported.is_empty(), "must not import runtime zip: {report:?}");
    assert!(report.existing.is_empty());
    assert_eq!(report.skipped.len(), 1);
    assert!(report.skipped[0].reason.contains("Runtime page"), "{:?}", report.skipped);
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[cfg(feature = "zip")]
#[test]
fn refuses_kiln_server_pack_zip_whole_including_nested_dotnet_and_admin() {
    let t = tmp("server-pack-zip");
    let dirs = DataDirs::at(t.0.join("data"));
    let proxy = kiln_proxy_dll();
    let core = kiln_core_dll();
    let plugin = kiln_plugin_dll();
    let dll = plain_dll();

    for (zip_name, prefix) in [
        ("kiln-server-0.2.0-dev.33.9.zip", ""),
        ("kiln-server-wrapped.zip", "kiln-server-0.2.0-dev.33.9/"),
    ] {
        let zip = t.0.join(zip_name);
        let entries: Vec<(String, &[u8])> = vec![
            (format!("{prefix}KILN-SERVER-README.txt"), b"Kiln server pack\n"),
            (format!("{prefix}dinput8.dll"), &proxy),
            (format!("{prefix}kiln/kiln-core.dll"), &core),
            (format!("{prefix}kiln/host/Kiln.Host.dll"), &dll),
            (format!("{prefix}kiln/host/Kiln.Api.dll"), &dll),
            (format!("{prefix}kiln/services/kiln-items.dll"), &dll),
            (format!("{prefix}kiln/plugins/kiln-emf.dll"), &plugin),
            (format!("{prefix}kiln/dotnet/host/fxr/9.0.0/hostfxr.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/coreclr.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/clrjit.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/System.Private.CoreLib.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/System.Runtime.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/Microsoft.CSharp.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/mscorlib.dll"), &dll),
            (format!("{prefix}kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/netstandard.dll"), &dll),
            (format!("{prefix}kiln/mods/kiln-admin/kiln.mod.json"), ADMIN_MANIFEST),
        ];
        let borrowed: Vec<(&str, &[u8])> = entries.iter().map(|(k, v)| (k.as_str(), *v)).collect();
        make_zip(&zip, &borrowed);

        let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
        assert!(report.imported.is_empty(), "{zip_name} must not import any mod or DLL: {report:?}");
        assert!(report.existing.is_empty());
        assert_eq!(report.skipped.len(), 1, "{zip_name} should produce one clean skip: {report:?}");
        assert!(
            report.skipped[0].reason.contains("server pack")
                && report.skipped[0].reason.contains("Runtime page")
                && report.skipped[0].reason.contains("Mods Library"),
            "{zip_name}: {:?}",
            report.skipped[0]
        );
    }
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn refuses_unmanifested_kiln_runtime_nexus_wrapper_and_dotnet_folders() {
    let t = tmp("folders");
    let dirs = DataDirs::at(t.0.join("data"));
    let core = kiln_core_dll();
    let dll = plain_dll();

    // 1. Unmanifested game/server root holding kiln/kiln-core.dll + dotnet
    let raw_root = t.0.join("raw-root");
    put(&raw_root, "kiln/kiln-core.dll", &core);
    put(&raw_root, "kiln/host/Kiln.Host.dll", &dll);
    put(&raw_root, "kiln/dotnet/shared/Microsoft.NETCore.App/9.0.0/System.Runtime.dll", &dll);

    // 2. Extracted kiln/ folder itself
    let kiln_only = t.0.join("kiln");
    put(&kiln_only, "kiln-core.dll", &core);
    put(&kiln_only, "host/Kiln.Host.dll", &dll);
    put(&kiln_only, "services/kiln-world.dll", &dll);

    // 3. Nexus Mods runtime download wrapper (INSTALL-RUNTIME.txt + kiln-runtime-<v>/)
    let nexus = t.0.join("nexus-runtime");
    put(&nexus, "INSTALL-RUNTIME.txt", b"Install via kilnctl\n");
    put(&nexus, "kiln-runtime-0.2.0/kiln-runtime.json", br#"{"format":1}"#);
    put(&nexus, "kiln-runtime-0.2.0/kiln/kiln-core.dll", &core);

    // 4. Embedded .NET runtime folder
    let dotnet = t.0.join("dotnet");
    put(&dotnet, "shared/Microsoft.NETCore.App/9.0.0/coreclr.dll", &dll);
    put(&dotnet, "shared/Microsoft.NETCore.App/9.0.0/clrjit.dll", &dll);
    put(&dotnet, "shared/Microsoft.NETCore.App/9.0.0/System.Private.CoreLib.dll", &dll);

    for dir in [raw_root, kiln_only, nexus, dotnet] {
        let d = library::detect(&dir).unwrap();
        assert_eq!(d.kind, DetectKind::Runtime, "{} should be DetectKind::Runtime: {d:?}", dir.display());
        let rep = library::import(&dirs, &[dir.clone()], &mut NoProgress).unwrap();
        assert!(rep.imported.is_empty(), "{} must not import: {rep:?}", dir.display());
        assert_eq!(rep.skipped.len(), 1, "{} skip: {rep:?}", dir.display());
        assert!(rep.skipped[0].reason.contains("Runtime page"), "{:?}", rep.skipped[0]);
    }
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn refuses_standalone_kiln_and_dotnet_runtime_dlls_case_insensitively() {
    let t = tmp("standalone-dlls");
    let dirs = DataDirs::at(t.0.join("data"));
    let dll = plain_dll();
    let plugin = kiln_plugin_dll();
    let core = kiln_core_dll();

    let cases: Vec<(&str, &[u8])> = vec![
        ("kiln-core.dll", &core),
        ("KILN-CORE.DLL", &dll),
        ("Kiln.Host.dll", &dll),
        ("Kiln.Api.dll", &dll),
        ("kiln-items.dll", &dll),
        ("kiln-emf.dll", &plugin),
        ("coreclr.dll", &dll),
        ("hostfxr.dll", &dll),
        ("System.Private.CoreLib.dll", &dll),
        ("SYSTEM.RUNTIME.DLL", &dll),
        ("Microsoft.CSharp.dll", &dll),
        ("mscorlib.dll", &dll),
        ("netstandard.dll", &dll),
        ("renamed_kiln_core.dll", &core),
    ];

    for (name, bytes) in cases {
        let p = t.0.join(name);
        std::fs::write(&p, bytes).unwrap();
        let d = library::detect(&p).unwrap();
        assert_eq!(d.kind, DetectKind::Runtime, "{name} should be refused as DetectKind::Runtime: {d:?}");
        let rep = library::import(&dirs, &[p], &mut NoProgress).unwrap();
        assert!(rep.imported.is_empty(), "{name} must not import: {rep:?}");
        assert_eq!(rep.skipped.len(), 1, "{name} skip: {rep:?}");
        assert!(
            rep.skipped[0].reason.contains("Runtime page") && rep.skipped[0].reason.contains("Mods Library"),
            "{name}: {:?}",
            rep.skipped[0]
        );
    }
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn normal_native_dll_plugin_and_kiln_mod_still_import_cleanly() {
    let t = tmp("normal-mods");
    let dirs = DataDirs::at(t.0.join("data"));

    let native_dll = t.0.join("awesome_camera_tweaks.dll");
    std::fs::write(&native_dll, plain_dll()).unwrap();

    let custom_plugin = t.0.join("custom_plugin.dll");
    std::fs::write(&custom_plugin, kiln_plugin_dll()).unwrap();

    let kiln_mod = t.0.join("awesome-mod");
    put(
        &kiln_mod,
        "kiln.mod.json",
        br#"{"id":"awesome-mod","name":"Awesome Mod","version":"1.0.0","apiVersion":"0.2","entryAssembly":"AwesomeMod.dll","side":"client"}"#,
    );
    put(&kiln_mod, "AwesomeMod.dll", &plain_dll());

    let rep = library::import(&dirs, &[native_dll, custom_plugin, kiln_mod], &mut NoProgress).unwrap();
    assert!(rep.skipped.is_empty(), "normal mods must not be skipped: {rep:?}");
    assert_eq!(rep.imported.len(), 3, "{rep:?}");
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Native && r.id == "awesome_camera_tweaks"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Plugin && r.id == "custom_plugin"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Kiln && r.id == "awesome-mod"));
}

/// Plants a legacy `ModKind::Native` Library entry directly on disk (simulating a DLL that was
/// imported before the runtime import guard existed).
fn plant_native_library_entry(dirs: &DataDirs, id: &str, dll_name: &str) {
    let bytes = plain_dll();
    let manifest = serde_json::json!({
        "format": 1,
        "id": id,
        "name": dll_name,
        "version": "0.0.0",
        "description": format!("Generated by Kiln from {dll_name}"),
        "side": "client",
        "dlls": [dll_name],
        "phase": "early",
    });
    let staging = dirs.library().join(format!(".plant-{id}"));
    let _ = std::fs::remove_dir_all(&staging);
    std::fs::create_dir_all(&staging).unwrap();
    std::fs::write(staging.join(dll_name), &bytes).unwrap();
    let mut body = serde_json::to_string_pretty(&manifest).unwrap();
    body.push('\n');
    std::fs::write(staging.join("native.json"), &body).unwrap();
    let digest = hash::dirhash(&staging).unwrap();
    let stem = format!("0.0.0+{}", &digest[..8]);
    let entry_dir = dirs.library().join("native").join(id).join(&stem);
    std::fs::create_dir_all(entry_dir.parent().unwrap()).unwrap();
    std::fs::rename(&staging, &entry_dir).unwrap();
    let rec = ImportRecord {
        content_hash: None,
        format: 1,
        kind: ModKind::Native,
        id: id.into(),
        version: "0.0.0".into(),
        hash: digest,
        imported: "2026-12-16T00:00:00Z".into(),
        source: None,
        size: (bytes.len() + body.len()) as u64,
        name: Some(dll_name.into()),
        side: Some(Side::Client),
        clients: Some(Clients::Mod),
        file: None,
        manifest_id: None,
        game_folder: None,
        loader_part: None,
        addon_for: None,
    };
    std::fs::write(
        dirs.library().join("native").join(id).join(format!("{stem}.json")),
        serde_json::to_string_pretty(&rec).unwrap(),
    )
    .unwrap();
}

/// Plants a legacy `ModKind::Plugin` Library entry directly on disk.
fn plant_plugin_library_entry(dirs: &DataDirs, id: &str, dll_name: &str) {
    let bytes = kiln_plugin_dll();
    let digest = hash::sha256_hex(&bytes);
    let stem = format!("0.0.0+{}", &digest[..8]);
    let entry_dir = dirs.library().join("plugin").join(id).join(&stem);
    std::fs::create_dir_all(&entry_dir).unwrap();
    std::fs::write(entry_dir.join(dll_name), &bytes).unwrap();
    let rec = ImportRecord {
        content_hash: None,
        format: 1,
        kind: ModKind::Plugin,
        id: id.into(),
        version: "0.0.0".into(),
        hash: digest,
        imported: "2026-12-16T00:00:00Z".into(),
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
    std::fs::write(
        dirs.library().join("plugin").join(id).join(format!("{stem}.json")),
        serde_json::to_string_pretty(&rec).unwrap(),
    )
    .unwrap();
}

#[test]
fn doctor_spots_runtime_and_dotnet_dlls_in_library_and_stays_silent_for_normal_mods() {
    let t = tmp("doctor-rt");
    let dirs = DataDirs::at(t.0.join("data"));
    let game_dir = t.0.join("game");
    std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
    let install = GameInstall {
        id: "g-rt".into(),
        kind: GameKind::Client,
        path: game_dir,
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Windows,
        prefix: None,
        build_id: Some("777".into()),
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Native,
        source: "steam".into(),
    };

    // Normal native mod in Library -> Doctor must stay silent on RuntimeInLibrary.
    let mod_dll = t.0.join("normal_mod.dll");
    std::fs::write(&mod_dll, plain_dll()).unwrap();
    library::import(&dirs, &[mod_dll], &mut NoProgress).unwrap();

    let clean_scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(
        clean_scan.findings.iter().all(|f| f.check != Check::RuntimeInLibrary),
        "normal mods must not trigger runtime-in-library: {:?}",
        clean_scan.findings
    );

    // Plant 7 Kiln + .NET runtime DLLs in the Library (simulating a pre-guard server-pack drop).
    plant_native_library_entry(&dirs, "system.private.corelib", "System.Private.CoreLib.dll");
    plant_native_library_entry(&dirs, "system.runtime", "System.Runtime.dll");
    plant_native_library_entry(&dirs, "coreclr", "coreclr.dll");
    plant_native_library_entry(&dirs, "hostfxr", "hostfxr.dll");
    plant_native_library_entry(&dirs, "kiln-core", "kiln-core.dll");
    plant_native_library_entry(&dirs, "kiln.host", "Kiln.Host.dll");
    plant_plugin_library_entry(&dirs, "kiln-emf", "kiln-emf.dll");

    let dirty_scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    let finding = dirty_scan
        .findings
        .iter()
        .find(|f| f.check == Check::RuntimeInLibrary)
        .unwrap_or_else(|| panic!("expected runtime-in-library finding, got: {:?}", dirty_scan.findings));
    assert_eq!(finding.id, "runtime-in-library");
    assert_eq!(finding.level, Level::Warning);
    assert_eq!(finding.args.get("count").map(String::as_str), Some("7"));
    assert!(finding.args.get("mods").is_some_and(|m| m.contains("(+2 more)")), "{:?}", finding.args);
    assert!(finding.text.contains("Clean up"), "{}", finding.text);
    assert!(finding.text.contains("Mods Library"), "{}", finding.text);
    assert!(finding.text.contains("Runtime page"), "{}", finding.text);
    let fix = finding.fix.as_ref().expect("expected Page fix");
    assert_eq!(fix.kind, FixKind::Page);
    assert_eq!(fix.page.as_deref(), Some("/"));
    assert!(!fix.token.is_empty());

    let report = doctor::report_finding(&dirty_scan).expect("report finding");
    assert!(
        report.text.contains("clean up runtime DLLs in the Library (runtime-in-library)"),
        "{}",
        report.text
    );

    // Cleaning them up clears the finding while keeping normal_mod.dll.
    for (kind, id) in [
        ("native", "system.private.corelib"),
        ("native", "system.runtime"),
        ("native", "coreclr"),
        ("native", "hostfxr"),
        ("native", "kiln-core"),
        ("native", "kiln.host"),
        ("plugin", "kiln-emf"),
    ] {
        std::fs::remove_dir_all(dirs.library().join(kind).join(id)).unwrap();
    }
    let after_cleanup = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &install,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(
        after_cleanup.findings.iter().all(|f| f.check != Check::RuntimeInLibrary),
        "finding must disappear after cleanup: {:?}",
        after_cleanup.findings
    );
}
