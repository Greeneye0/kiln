//! Row 31 (launcher-mixed-editors): synthetic tests covering mixed replacement archives (0.1.1 layout),
//! clean chained-companion layouts (0.1.2 layout without dinput8.dll replacement), missing companions,
//! unrelated binaries under proxy names, case variants, replaced files, interrupted imports, and
//! Doctor/install/repair/rollback/uninstall preservation on both fresh installs and existing Kiln profiles.
#![cfg(feature = "zip")]

use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::doctor::{self, Check, ScanInput};
use kiln_manage::engines::Engine;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::install::{self, InstallOptions};
use kiln_manage::library::{self, DetectKind};
use kiln_manage::manifest::ModKind;
use kiln_manage::mixed_inventory::{
    self, ComponentRole, DistributionLayout, FileOwner, InventoryIssueKind,
};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::{build_test_dll, build_test_dll_with_imports, ProxyKind};
use kiln_manage::profile;
use kiln_manage::quick;
use kiln_manage::report::Level;
use kiln_manage::task::{NoProgress, Progress};
use kiln_manage::ErrorCode;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    static N: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let n = N.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let p = std::env::temp_dir().join(format!("km-mixed-editors-{tag}-{}-{n}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn zip_of(dir: &Path, out: &Path) {
    let mut w = zip::ZipWriter::new(std::fs::File::create(out).unwrap());
    let mut stack = vec![dir.to_path_buf()];
    let mut files = Vec::new();
    while let Some(d) = stack.pop() {
        for e in std::fs::read_dir(&d).unwrap() {
            let p = e.unwrap().path();
            if p.is_dir() { stack.push(p) } else { files.push(p) }
        }
    }
    files.sort();
    for f in files {
        let name = f.strip_prefix(dir).unwrap().to_string_lossy().replace('\\', "/");
        w.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        w.write_all(&std::fs::read(&f).unwrap()).unwrap();
    }
    w.finish().unwrap();
}

fn stock_eml_dbghelp() -> Vec<u8> {
    build_test_dll(&["MiniDumpWriteDump"], b"EML_LOG_FILE_PATH\0crates\\mod-loader-runtime\\src\\lib.rs")
}

fn editor_input_dinput8() -> Vec<u8> {
    build_test_dll(
        &["DirectInput8Create", "GetdfDIJoystick"],
        b"synth-editor-input\0xinput1_4.dll\0ToggleEditorMenu",
    )
}

fn editor_native_xinput() -> Vec<u8> {
    build_test_dll(
        &["XInputGetState", "XInputSetState"],
        b"synth-editor-core\0dinput8.dll\0EditorGallery",
    )
}

fn clean_companion_dll() -> Vec<u8> {
    build_test_dll(&["SynthCompanionInit"], b"synth-editor-companion\0editor_helper.dll")
}

fn helper_dll() -> Vec<u8> {
    build_test_dll(&["SynthHelperCall"], b"synth-editor-helper")
}

fn kiln_proxy_dll(version: &str) -> Vec<u8> {
    build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], format!("KilnProxy/2 {version}\0").as_bytes())
}

fn kiln_core_dll(version: &str) -> Vec<u8> {
    build_test_dll(&["kiln_boot"], format!("KilnCore/1 {version}\0").as_bytes())
}

fn reshade_dxgi() -> Vec<u8> {
    build_test_dll(&["CreateDXGIFactory"], b"ReShade 6.3 synthetic")
}

fn eml_mod(root: &Path, dir: &str, id: &str, name: &str) {
    put(
        root,
        &format!("{dir}/mod.json"),
        format!(r#"{{"id":"{id}","name":"{name}","version":"1.0.0","capabilities":["patch"]}}"#).as_bytes(),
    );
    put(root, &format!("{dir}/src/mod.lua"), b"return {}");
}

fn make_runtime_bundle(root: &Path, version: &str) -> PathBuf {
    let stage = root.join(format!("bundle-{version}"));
    let proxy = kiln_proxy_dll(version);
    let core = kiln_core_dll(version);
    let cfg = br#"{"format":1}"#;
    put(&stage, "core/dinput8.dll", &proxy);
    put(&stage, "core/kiln/kiln-core.dll", &core);
    put(&stage, "core/kiln/kiln.json", cfg);
    put(
        &stage,
        "kiln-runtime.json",
        format!(
            r#"{{
  "format": 1, "kiln": "{version}", "abi": 2, "api": "0.2.0", "dotnet": "10.0.14",
  "components": {{ "core": {{ "sides": ["client"], "default": true }} }},
  "builds": {{}},
  "config": ["kiln/kiln.json"]
}}"#
        )
        .as_bytes(),
    );
    let out_dir = root.join(format!("bundles-{version}"));
    bundle::create(&stage, &out_dir, &CreateOptions { source_date_epoch: 1_765_800_000, git: "deadbeef".into() }).unwrap()
}

fn client_game(root: &Path) -> GameInstall {
    let game = root.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    GameInstall {
        id: "g-mixed".into(),
        kind: GameKind::Client,
        path: game,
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
    }
}

#[test]
fn red_mixed_replacement_archive_warns_before_writes_and_blocks_partial_editor() {
    let t = tmp("mixed-replacement");
    let pkg = t.0.join("SynthEditor-0.1.1");
    put(&pkg, "dbghelp.dll", &stock_eml_dbghelp());
    put(&pkg, "dinput8.dll", &editor_input_dinput8());
    put(&pkg, "xinput1_4.dll", &editor_native_xinput());
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    put(&pkg, "blueprints/keep.bp", b"BLUEPRINT_BYTES_01");
    put(&pkg, "README.txt", b"Synthetic editor fixture");
    let zip = t.0.join("SynthEditor-0.1.1.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    assert!(
        det.items.iter().all(|i| !i.kind.importable()),
        "mixed replacement archive must not present a partial editor as importable/ready: {det:#?}"
    );
    assert!(
        det.reason.contains("dinput8.dll") && det.reason.contains("xinput1_4.dll") && det.reason.contains("incomplete"),
        "preview reason must explain dinput8.dll conflict and incomplete xinput1_4.dll: {}",
        det.reason
    );

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.imported.is_empty(), "must not import partial editor components: {report:#?}");
    assert!(
        report.notes.iter().any(|n| n.text.contains("EML's own loader")),
        "stock EML dbghelp.dll should still be recognized as unneeded loader: {report:#?}"
    );
    assert!(
        report.skipped.iter().any(|s| s.path.contains("dinput8.dll") && s.reason.contains("incomplete")),
        "skipped list must explain why dinput8.dll conflicts and leaves the editor incomplete: {report:#?}"
    );
}

#[test]
fn red_clean_chained_companion_groups_dependencies_without_dinput8_replacement() {
    let t = tmp("clean-chained");
    // Deliberately name the archive like a 0.1.1 replacement to prove detection uses file roles, never archive names.
    let pkg = t.0.join("WorldEdit-0.1.1-ReplacementName");
    put(&pkg, "dinput8-chain.ini", b"[Chain]\neditor_input.dll\n");
    put(&pkg, "editor_input.dll", &clean_companion_dll());
    put(&pkg, "editor_helper.dll", &helper_dll());
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    let zip = t.0.join("WorldEdit-0.1.1-ReplacementName.zip");
    zip_of(&pkg, &zip);

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "clean chained companion should import cleanly: {report:#?}");
    let natives: Vec<_> = report.imported.iter().filter(|r| r.kind == ModKind::Native).collect();
    assert_eq!(natives.len(), 1, "companion DLL and helper must be grouped as one native mod, not split: {report:#?}");
    let folder = library::path_of(&dirs, natives[0]).unwrap();
    assert!(folder.join("editor_input.dll").is_file() && folder.join("editor_helper.dll").is_file());
    let emls: Vec<_> = report.imported.iter().filter(|r| r.kind == ModKind::Eml).collect();
    assert_eq!(emls.len(), 1, "independent EML mod must remain importable: {report:#?}");
}

#[test]
fn red_missing_companion_in_chain_ini_flags_incomplete() {
    let t = tmp("missing-companion");
    let pkg = t.0.join("MissingCompanion");
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nmissing_input.dll\n");
    put(&pkg, "xinput1_4.dll", &editor_native_xinput());
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    let zip = t.0.join("MissingCompanion.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    assert!(
        det.reason.contains("missing_input.dll") && det.reason.contains("incomplete"),
        "preview must name the missing companion and flag the package incomplete: {}",
        det.reason
    );
    assert!(
        det.items.iter().filter(|i| i.kind == DetectKind::BareDll).count() == 0,
        "incomplete native DLL must not be marked importable: {det:#?}"
    );
}

#[test]
fn red_doctor_and_repair_distinguish_kiln_loader_health_from_editor_chaining() {
    let t = tmp("doctor-repair");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    kiln_manage::bundle::import(&dirs, &bundle).unwrap();
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Pre-existing player blueprints and another installer's independent file.
    let bp_bytes = b"PLAYER_KEEP_BLUEPRINT_DATA_V1";
    let reshade_bytes = reshade_dxgi();
    put(&game.path, "blueprints/my_keep.bp", bp_bytes);
    put(&game.path, "dxgi.dll", &reshade_bytes);

    // Manual overwrite of Kiln's dinput8.dll with the mixed 0.1.1-style editor.
    put(&game.path, "dinput8.dll", &editor_input_dinput8());
    put(&game.path, "xinput1_4.dll", &editor_native_xinput());
    put(&game.path, "dbghelp.dll", &stock_eml_dbghelp());

    let before = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    let kf = before.findings.iter().find(|f| f.id == "kiln-files").expect("kiln-files finding");
    assert!(
        !kf.text.contains("Kiln loads it after itself"),
        "must not claim chaining works when paired xinput1_4.dll is present: {}",
        kf.text
    );
    assert!(
        before.findings.iter().any(|f| f.id == "mixed-components"),
        "Doctor must report mixed-components inventory finding before repair: {:?}",
        before.findings
    );

    // Repair Kiln.
    let (_rec, report) = install::install_report(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert!(
        report.warnings.iter().any(|w| w.contains("xinput1_4.dll") && w.contains("chaining")),
        "repair report must warn that restoring Kiln does not establish editor chaining compatibility: {:?}",
        report.warnings
    );

    // After repair: Kiln's loader is healthy (no kiln-files problem), but Doctor still distinguishes
    // Kiln loader health from unverified editor compatibility through chaining.
    let after = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(after.findings.iter().all(|f| f.id != "kiln-files"), "Kiln loader itself is healthy after repair: {:?}", after.findings);
    let post = after.findings.iter().find(|f| f.id == "mixed-components").expect("post-repair mixed-components distinction");
    assert!(
        post.text.contains("Kiln") && post.text.contains("xinput1_4.dll") && post.text.contains("chaining"),
        "post-repair finding must distinguish Kiln loader health from unverified editor chaining: {}",
        post.text
    );
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    assert_eq!(std::fs::read(game.path.join("dxgi.dll")).unwrap(), reshade_bytes);
}

#[test]
fn red_case_variant_dinput8_overwrite_is_detected_and_not_duplicated() {
    let t = tmp("case-variant");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    kiln_manage::bundle::import(&dirs, &bundle).unwrap();
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Replace lowercase dinput8.dll with uppercase DINPUT8.DLL + XInput1_4.DLL.
    let bp_bytes = b"CASE_VARIANT_BLUEPRINT_KEEP";
    let xinput_bytes = editor_native_xinput();
    put(&game.path, "blueprints/my_keep.bp", bp_bytes);
    std::fs::remove_file(game.path.join("dinput8.dll")).unwrap();
    put(&game.path, "DINPUT8.DLL", &editor_input_dinput8());
    put(&game.path, "XInput1_4.DLL", &xinput_bytes);

    let st = install::status(&dirs, &game).unwrap();
    assert_eq!(
        st.proxy.as_ref().map(|p| p.kind),
        Some(ProxyKind::Unknown),
        "install::status must classify case-variant DINPUT8.DLL rather than reporting ProxyKind::None: {:?}",
        st.proxy
    );
    assert!(
        !st.missing_files.iter().any(|f| f.eq_ignore_ascii_case("dinput8.dll")),
        "case-variant DINPUT8.DLL is replaced, not missing: {:?}",
        st.missing_files
    );

    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();
    let dinput_entries: Vec<String> = std::fs::read_dir(&game.path)
        .unwrap()
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| n.eq_ignore_ascii_case("dinput8.dll"))
        .collect();
    assert_eq!(dinput_entries, vec!["dinput8.dll"], "repair must not leave uppercase DINPUT8.DLL alongside dinput8.dll");
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    assert_eq!(std::fs::read(game.path.join("XInput1_4.DLL")).unwrap(), xinput_bytes);
}

#[test]
fn red_quick_add_on_existing_profile_preserves_profile_when_mixed_archive_is_dropped() {
    let t = tmp("existing-profile");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Seed an existing Kiln mod in the active profile.
    let existing_mod = t.0.join("existing-mod");
    put(
        &existing_mod,
        "kiln.mod.json",
        br#"{"id":"existing-ok","name":"Existing OK","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll","side":"client"}"#,
    );
    put(&existing_mod, "M.dll", b"existing-ok");
    let first = quick::add_with(&dirs, &game, &[existing_mod], false, &mut NoProgress).unwrap();
    let pid = first.profile_id.clone().unwrap();
    let profile_before = std::fs::read(game.path.join("kiln/profile.json")).unwrap();

    // Now drop a mixed replacement archive onto the existing profile.
    let pkg = t.0.join("MixedEditor");
    put(&pkg, "dbghelp.dll", &stock_eml_dbghelp());
    put(&pkg, "dinput8.dll", &editor_input_dinput8());
    put(&pkg, "xinput1_4.dll", &editor_native_xinput());
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    let zip = t.0.join("MixedEditor.zip");
    zip_of(&pkg, &zip);

    let res = quick::add_with(&dirs, &game, &[zip], false, &mut NoProgress).unwrap();
    assert!(res.added.is_empty(), "mixed replacement archive must not add partial editor to existing profile: {res:#?}");
    let p_after = profile::get(&dirs, &pid).unwrap();
    assert_eq!(p_after.mods.kiln.len(), 1);
    assert!(p_after.mods.native.is_empty() && p_after.mods.eml.is_empty(), "existing profile must stay untouched: {p_after:#?}");
    assert_eq!(std::fs::read(game.path.join("kiln/profile.json")).unwrap(), profile_before);
}

fn kiln_mod(root: &Path, dir: &str, id: &str, name: &str) {
    put(
        root,
        &format!("{dir}/kiln.mod.json"),
        format!(r#"{{"id":"{id}","name":"{name}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll","side":"client"}}"#).as_bytes(),
    );
    put(root, &format!("{dir}/M.dll"), format!("kiln-mod-{id}").as_bytes());
}

#[test]
fn synthetic_eml_only_package_imports_cleanly_with_standard_inventory() {
    let t = tmp("eml-only");
    let pkg = t.0.join("EmlOnlyMod-1.0");
    put(&pkg, "dbghelp.dll", &stock_eml_dbghelp());
    eml_mod(&pkg, "mods/eml_only", "eml_only", "EML Only Mod");
    let zip = t.0.join("EmlOnlyMod-1.0.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("inventory attached");
    assert_eq!(inv.layout, DistributionLayout::Standard);
    assert!(!inv.blocks_ready);
    assert!(inv.issues.is_empty(), "{inv:#?}");
    assert!(inv.components.iter().any(|c| c.filename == "dbghelp.dll" && c.role == ComponentRole::StockLoader && c.engine == Some(Engine::Eml)));
    assert!(inv.components.iter().any(|c| c.path == "mods/eml_only" && c.role == ComponentRole::ModPackage && c.independent));

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "{report:#?}");
    assert_eq!(report.imported.len(), 1);
    assert_eq!(report.imported[0].kind, ModKind::Eml);
    assert!(report.notes.iter().any(|n| n.text.contains("EML's own loader")));
}

#[test]
fn single_proxy_with_dependencies_preserves_existing_single_proxy_flow() {
    let t = tmp("single-proxy");
    let pkg = t.0.join("SingleProxyTool-2.0");
    let proxy_bytes = build_test_dll_with_imports(
        &["DirectInput8Create"],
        &[("helper.dll", &["SynthHelperCall"])],
        b"single-proxy-tool",
    );
    put(&pkg, "dinput8.dll", &proxy_bytes);
    put(&pkg, "helper.dll", &helper_dll());
    put(&pkg, "extra/dep.dll", &build_test_dll(&["DepInit"], b"dep"));
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nextra/dep.dll\n");
    put(&pkg, "settings.ini", b"enabled=1\n");
    let zip = t.0.join("SingleProxyTool-2.0.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("inventory attached");
    assert_eq!(inv.layout, DistributionLayout::SingleProxy);
    assert!(!inv.blocks_ready);
    assert_eq!(inv.groups.len(), 1);
    assert!(inv.groups[0].clean && !inv.groups[0].incomplete);

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "{report:#?}");
    assert_eq!(report.imported.len(), 1);
    assert_eq!(report.imported[0].kind, ModKind::Native);
    let folder = library::path_of(&dirs, &report.imported[0]).unwrap();
    let manifest = kiln_manage::manifest::read_native(&folder).unwrap();
    assert_eq!(manifest.dlls, vec!["dinput8.dll", "extra/dep.dll"]);
    assert!(folder.join("helper.dll").is_file() && folder.join("settings.ini").is_file());
}

#[test]
fn clean_chained_companion_with_pe_import_and_case_ini_and_in_game_check() {
    let t = tmp("clean-chained-pe");
    // Deliberately misleading 0.1.1 name + uppercase DINPUT8-CHAIN.INI + PE IAT dependency on helper.
    let pkg = t.0.join("SynthEditor-0.1.1-LegacyName");
    let companion = build_test_dll_with_imports(
        &["SynthCompanionInit"],
        &[("editor_helper.dll", &["SynthHelperCall"])],
        b"synth-012-companion",
    );
    put(&pkg, "DINPUT8-CHAIN.INI", b"[Chain]\neditor_input.dll\n");
    put(&pkg, "editor_input.dll", &companion);
    put(&pkg, "editor_helper.dll", &helper_dll());
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    let zip = t.0.join("SynthEditor-0.1.1-LegacyName.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("inventory attached");
    assert_eq!(inv.layout, DistributionLayout::ChainedCompanion);
    assert!(!inv.blocks_ready);
    assert!(inv.compatibility_unverified, "must never claim live in-game coexistence");
    assert_eq!(inv.groups.len(), 1);
    assert!(inv.groups[0].clean);

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "{report:#?}");
    assert_eq!(report.imported.iter().filter(|r| r.kind == ModKind::Native).count(), 1);
    assert_eq!(report.imported.iter().filter(|r| r.kind == ModKind::Eml).count(), 1);

    // Same clean 0.1.2-style chained companion in an installed Kiln game folder: Kiln loader stays healthy.
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();
    put(&game.path, "DINPUT8-CHAIN.INI", b"[Chain]\neditor_input.dll\n");
    put(&game.path, "editor_input.dll", &companion);
    put(&game.path, "editor_helper.dll", &helper_dll());
    let receipt = install::read_receipt(&game.path).unwrap();
    let game_inv = mixed_inventory::inspect_game(&game.path, receipt.as_ref(), None);
    assert_eq!(game_inv.layout, DistributionLayout::ChainedCompanion);
    assert_eq!(game_inv.kiln_loader_healthy, Some(true));
    assert!(!game_inv.blocks_ready);
    assert!(game_inv.compatibility_unverified);
    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(scan.findings.iter().all(|f| f.id != "kiln-files" && f.id != "mixed-components"), "{:?}", scan.findings);
}

#[test]
fn mixed_replacement_detect_for_game_wrapped_misleading_name_and_independent_choice() {
    let t = tmp("mixed-wrapped-independent");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Deliberately name the wrapped archive like a clean 0.1.2 download to verify role-based detection.
    let outer = t.0.join("pkg");
    let inner = outer.join("WorldEdit-0.1.2-CleanKilnName");
    put(&inner, "dbghelp.dll", &stock_eml_dbghelp());
    put(&inner, "dinput8.dll", &editor_input_dinput8());
    put(&inner, "xinput1_4.dll", &editor_native_xinput());
    eml_mod(&inner, "mods/synth_editor", "synth_editor", "Synth Editor");
    kiln_mod(&inner, "mods/independent_tool", "independent-tool", "Independent Kiln Tool");
    put(&inner, "blueprints/castle.bp", b"CASTLE_BP_BYTES");
    let zip = t.0.join("WorldEdit-0.1.2-CleanKilnName.zip");
    zip_of(&outer, &zip);

    let det = library::detect_for_game(&zip, &game.path).unwrap();
    let inv = det.inventory.as_ref().expect("inventory attached");
    assert_eq!(inv.layout, DistributionLayout::MixedReplacement);
    assert!(inv.blocks_ready);
    assert!(inv.issues.iter().any(|i| i.kind == InventoryIssueKind::LoaderSlotCollision));
    assert!(inv.issues.iter().any(|i| i.kind == InventoryIssueKind::MultiProxyConflict));

    // Installed owner of dinput8.dll is resolved from the game folder's Kiln receipt.
    let d8 = inv.components.iter().find(|c| c.filename == "dinput8.dll").expect("dinput8 component");
    assert_eq!(d8.owner, FileOwner::KilnReceipt);
    assert!(d8.owner_label.contains("Kiln (kiln/.install.json)"), "{}", d8.owner_label);
    assert!(d8.incomplete && !d8.independent);
    assert!(inv.components.iter().any(|c| c.filename == "blueprints" && c.role == ComponentRole::UserData));

    // Independent Kiln mod remains visible and importable while the mixed editor pair stays blocked.
    let importable: Vec<_> = det.items.iter().filter(|i| i.kind.importable()).collect();
    assert_eq!(importable.len(), 1, "{det:#?}");
    assert_eq!(importable[0].kind, DetectKind::Kiln);
    assert_eq!(importable[0].id.as_deref(), Some("independent-tool"));
    assert!(det.reason.contains("dinput8.dll") && det.reason.contains("xinput1_4.dll") && det.reason.contains("incomplete"));

    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert_eq!(report.imported.len(), 1, "only independent Kiln mod imports: {report:#?}");
    assert_eq!(report.imported[0].id, "independent-tool");
    assert!(report.notes.iter().any(|n| n.text.contains("blueprints") && n.text.contains("user data")));
    assert!(report.notes.iter().any(|n| n.text.contains("EML's own loader")));
    assert!(report.skipped.iter().any(|s| s.path.contains("dinput8.dll")));
    assert!(report.skipped.iter().any(|s| s.path.contains("xinput1_4.dll")));
}

#[test]
fn unrelated_binary_under_proxy_name_is_distinguished_from_stock_loader_and_untouched() {
    let t = tmp("unrelated-proxy");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // 1. Unrelated 64-bit DLL named dbghelp.dll (no EML/SF/EML-R/OptiScaler markers).
    let fake_dbghelp = build_test_dll(&["MiniDumpWriteDump"], b"completely unrelated tool");
    let standalone_dll = t.0.join("dbghelp.dll");
    std::fs::write(&standalone_dll, &fake_dbghelp).unwrap();
    let det_dll = library::detect_for_game(&standalone_dll, &game.path).unwrap();
    assert_eq!(det_dll.kind, DetectKind::Unknown);
    assert_ne!(det_dll.engine, Some(Engine::Eml));
    let inv_dll = det_dll.inventory.as_ref().expect("inventory on unresolved dbghelp.dll");
    assert!(inv_dll.blocks_ready);
    assert!(inv_dll.components.iter().any(|c| c.role == ComponentRole::UnresolvedBinary));
    assert!(inv_dll.issues.iter().any(|i| i.kind == InventoryIssueKind::UnresolvedProxyName));

    // 2. Non-DLL file named dbghelp.dll in a package.
    let non_dll = b"not a PE file at all";
    let pkg = t.0.join("FakeLoaderPkg");
    put(&pkg, "dbghelp.dll", non_dll);
    let det_pkg = library::detect(&pkg).unwrap();
    assert!(det_pkg.inventory.as_ref().is_some_and(|i| i.blocks_ready && i.issues.iter().any(|x| x.kind == InventoryIssueKind::UnresolvedProxyName)));

    // 3. In-game unrelated dbghelp.dll: Doctor flags unresolvedBinary warning and leaves bytes untouched.
    put(&game.path, "dbghelp.dll", &fake_dbghelp);
    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    let mc = scan.findings.iter().find(|f| f.id == "mixed-components").expect("mixed-components finding");
    assert_eq!(mc.check, Check::MixedComponents);
    assert_eq!(mc.level, Level::Warning);
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("unresolvedBinary"));
    assert_eq!(std::fs::read(game.path.join("dbghelp.dll")).unwrap(), fake_dbghelp);
    assert!(scan.findings.iter().all(|f| f.id != "outside-loader-eml"), "must never mistake unrelated dbghelp.dll for EML");
}

#[test]
fn missing_pe_companion_and_orphaned_game_proxy_flag_incomplete() {
    let t = tmp("missing-pe-companion");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Standalone DLL importing a missing custom DLL + custom symbol from dinput8.dll.
    let orphan_xinput = build_test_dll_with_imports(
        &["XInputGetState"],
        &[("dinput8.dll", &["SynthEditorOpenMenu"]), ("missing_core.dll", &["CoreInit"])],
        b"orphaned-editor-proxy",
    );
    let lone_path = t.0.join("xinput1_4.dll");
    std::fs::write(&lone_path, &orphan_xinput).unwrap();
    let det = library::detect(&lone_path).unwrap();
    assert_eq!(det.kind, DetectKind::Unknown);
    let inv = det.inventory.as_ref().expect("inventory");
    assert!(inv.blocks_ready);
    assert_eq!(inv.layout, DistributionLayout::Incomplete);
    assert!(det.reason.contains("missing_core.dll") && det.reason.contains("dinput8.dll") && det.reason.contains("incomplete"));

    // Orphaned xinput1_4.dll placed in a healthy Kiln game folder -> Kiln loader healthy, component incomplete.
    put(&game.path, "xinput1_4.dll", &orphan_xinput);
    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(scan.findings.iter().all(|f| f.id != "kiln-files"));
    let inv_game = scan.inventory.as_ref().expect("scan inventory");
    assert_eq!(inv_game.kiln_loader_healthy, Some(true));
    assert_eq!(inv_game.layout, DistributionLayout::Incomplete);
    let mc = scan.findings.iter().find(|f| f.id == "mixed-components").expect("mixed-components incomplete");
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("incomplete"));
    assert!(mc.text.contains("Kiln") && mc.text.contains("xinput1_4.dll") && mc.text.contains("missing_core.dll"));
}

#[test]
fn fresh_install_repair_rollback_and_uninstall_preserve_user_data_and_other_installers() {
    let t = tmp("lifecycle-preserve");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle_old = make_runtime_bundle(&t.0, "0.2.0-dev.33.5");
    let bundle_new = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    let old_bundle = bundle::import(&dirs, &bundle_old).unwrap();
    bundle::import(&dirs, &bundle_new).unwrap();

    // Fresh game folder with pre-existing player blueprints, ReShade dxgi.dll, and mixed 0.1.1 editor files.
    let bp_bytes = b"FRESH_PLAYER_BLUEPRINT_BYTES_V1";
    let reshade_bytes = reshade_dxgi();
    let d8_editor = editor_input_dinput8();
    let xinput_editor = editor_native_xinput();
    let eml_bytes = stock_eml_dbghelp();
    put(&game.path, "blueprints/my_keep.bp", bp_bytes);
    put(&game.path, "dxgi.dll", &reshade_bytes);
    put(&game.path, "dinput8.dll", &d8_editor);
    put(&game.path, "xinput1_4.dll", &xinput_editor);
    put(&game.path, "dbghelp.dll", &eml_bytes);

    // 1. Fresh install over the mixed replacement editor warns about chaining and preserves all user/external files.
    let (_rec, report) = install::install_report(&dirs, &game, &bundle_new, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert!(report.warnings.iter().any(|w| w.contains("xinput1_4.dll") && w.contains("chaining")), "{:?}", report.warnings);
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    assert_eq!(std::fs::read(game.path.join("dxgi.dll")).unwrap(), reshade_bytes);
    assert_eq!(std::fs::read(game.path.join("xinput1_4.dll")).unwrap(), xinput_editor);
    assert_eq!(std::fs::read(game.path.join("dbghelp.dll")).unwrap(), eml_bytes);

    // Post-fresh-install Doctor distinguishes Kiln loader health from unverified chaining.
    let after_fresh = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    assert!(after_fresh.findings.iter().all(|f| f.id != "kiln-files"));
    let post = after_fresh.findings.iter().find(|f| f.id == "mixed-components").expect("unverifiedChaining");
    assert_eq!(post.args.get("reason").map(String::as_str), Some("unverifiedChaining"));
    assert_eq!(after_fresh.inventory.as_ref().and_then(|i| i.kiln_loader_healthy), Some(true));

    // 2. Rollback to older bundle version preserves blueprints and all third-party files byte-identically.
    install::rollback(&dirs, &game, &old_bundle.version, &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    assert_eq!(std::fs::read(game.path.join("dxgi.dll")).unwrap(), reshade_bytes);
    assert_eq!(std::fs::read(game.path.join("xinput1_4.dll")).unwrap(), xinput_editor);
    assert_eq!(std::fs::read(game.path.join("dbghelp.dll")).unwrap(), eml_bytes);

    // 3. Uninstall restores the original displaced dinput8.dll byte-identically and preserves blueprints + other files.
    let un = install::uninstall_report(&dirs, &game, &mut NoProgress).unwrap();
    assert!(un.restored.iter().any(|r| r == "dinput8.dll"), "{un:#?}");
    assert_eq!(std::fs::read(game.path.join("dinput8.dll")).unwrap(), d8_editor);
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    assert_eq!(std::fs::read(game.path.join("dxgi.dll")).unwrap(), reshade_bytes);
    assert_eq!(std::fs::read(game.path.join("xinput1_4.dll")).unwrap(), xinput_editor);
    assert_eq!(std::fs::read(game.path.join("dbghelp.dll")).unwrap(), eml_bytes);
}

#[test]
fn quick_doctor_surfaces_mixed_replacement_and_preserves_files() {
    let t = tmp("quick-doctor-mixed");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    put(&game.path, "dinput8.dll", &editor_input_dinput8());
    put(&game.path, "xinput1_4.dll", &editor_native_xinput());
    let bp_bytes = b"QUICK_CHECK_BLUEPRINT";
    put(&game.path, "blueprints/my_keep.bp", bp_bytes);

    let q = doctor::quick::check(
        &ScanInput {
            dirs: &dirs,
            install: &game,
            roots: None,
            install_state: None,
            steam_prefers_system32: None,
        },
        std::time::Duration::from_secs(5),
    );
    let kf = q.findings.iter().find(|f| f.id == "kiln-files").expect("quick kiln-files");
    assert_eq!(kf.args.get("mixedPaired").map(String::as_str), Some("xinput1_4.dll"));
    assert!(!kf.text.contains("Kiln loads it after itself"));
    let mc = q.findings.iter().find(|f| f.id == "mixed-components").expect("quick mixed-components");
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("mixedReplacement"));
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
}

#[cfg(unix)]
#[test]
fn dual_case_dinput8_collision_is_refused_by_install_and_flagged_by_doctor() {
    let t = tmp("dual-case-collision");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    let kiln_d8_before = std::fs::read(game.path.join("dinput8.dll")).unwrap();
    let foreign_upper = editor_input_dinput8();
    put(&game.path, "DINPUT8.DLL", &foreign_upper);

    let st = install::status(&dirs, &game).unwrap();
    assert!(
        st.repair_blocked.as_deref().is_some_and(|s| s.contains("dinput8.dll") && s.contains("DINPUT8.DLL")),
        "status must block repair on dual-case collision: {:?}",
        st.repair_blocked
    );

    let err = install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused, "{err:?}");
    assert_eq!(std::fs::read(game.path.join("dinput8.dll")).unwrap(), kiln_d8_before);
    assert_eq!(std::fs::read(game.path.join("DINPUT8.DLL")).unwrap(), foreign_upper);

    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    let mc = scan.findings.iter().find(|f| f.id == "mixed-components").expect("caseCollision finding");
    assert_eq!(mc.level, Level::Problem);
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("caseCollision"));

    let q = doctor::quick::check(
        &ScanInput {
            dirs: &dirs,
            install: &game,
            roots: None,
            install_state: None,
            steam_prefers_system32: None,
        },
        std::time::Duration::from_secs(5),
    );
    assert!(q.findings.iter().any(|f| f.id == "mixed-components" && f.args.get("reason").map(String::as_str) == Some("caseCollision")));
}

struct CancelAfterImports {
    limit: usize,
    seen: AtomicUsize,
    canceled: AtomicBool,
}

impl Progress for CancelAfterImports {
    fn report(&mut self, _fraction: Option<f32>, message: &str) {
        if message.starts_with("importing ") {
            let n = self.seen.fetch_add(1, Ordering::SeqCst) + 1;
            if n >= self.limit {
                self.canceled.store(true, Ordering::SeqCst);
            }
        }
    }
    fn canceled(&self) -> bool {
        self.canceled.load(Ordering::SeqCst)
    }
}

#[test]
fn interrupted_import_preserves_existing_profile_blueprints_and_recovers_cleanly() {
    let t = tmp("interrupted-import");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    let bp_bytes = b"INTERRUPTED_IMPORT_BLUEPRINT_KEEP";
    put(&game.path, "blueprints/my_keep.bp", bp_bytes);

    // Seed an existing Kiln mod in the active profile.
    let existing = t.0.join("existing");
    kiln_mod(&existing, "m1", "existing-one", "Existing One");
    let first = quick::add_with(&dirs, &game, &[existing.join("m1")], false, &mut NoProgress).unwrap();
    let pid = first.profile_id.clone().unwrap();
    let profile_before = std::fs::read(game.path.join("kiln/profile.json")).unwrap();

    // Multi-mod archive canceled midway through import.
    let pkg = t.0.join("two-mods");
    kiln_mod(&pkg, "mod_a", "mod-a", "Mod A");
    kiln_mod(&pkg, "mod_b", "mod-b", "Mod B");
    let zip = t.0.join("TwoMods.zip");
    zip_of(&pkg, &zip);

    let mut cancel = CancelAfterImports {
        limit: 1,
        seen: AtomicUsize::new(0),
        canceled: AtomicBool::new(false),
    };
    let err = quick::add_with(&dirs, &game, std::slice::from_ref(&zip), false, &mut cancel).unwrap_err();
    assert_eq!(err.code, ErrorCode::Canceled, "{err:?}");

    // Existing profile, game profile.json, and player blueprints stay byte-identical; no staging leftovers remain.
    assert_eq!(std::fs::read(game.path.join("kiln/profile.json")).unwrap(), profile_before);
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
    let p_after = profile::get(&dirs, &pid).unwrap();
    assert_eq!(p_after.mods.kiln.len(), 1);
    assert_eq!(p_after.mods.kiln[0].id, "existing-one");
    let staging_leftovers: Vec<_> = std::fs::read_dir(dirs.library())
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().starts_with('.'))
        .collect();
    assert!(staging_leftovers.is_empty(), "no staging leftovers after cancel: {staging_leftovers:?}");

    // Simulate a crashed half-written folder in library without a .json record; list ignores it and retry imports cleanly.
    put(&dirs.library(), "kiln/mod-b/1.0.0+deadbeef/partial.bin", b"partial");
    assert!(library::list(&dirs, Some(ModKind::Kiln)).unwrap().iter().all(|e| e.id != "mod-b"));

    let retry = quick::add_with(&dirs, &game, &[zip], false, &mut NoProgress).unwrap();
    assert!(retry.applied);
    let p_final = profile::get(&dirs, &pid).unwrap();
    assert_eq!(p_final.mods.kiln.len(), 3, "existing + mod-a + mod-b after clean retry: {p_final:#?}");
    assert_eq!(std::fs::read(game.path.join("blueprints/my_keep.bp")).unwrap(), bp_bytes);
}
