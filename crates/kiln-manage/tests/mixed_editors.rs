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

#[test]
fn review_red_standalone_dll_import_never_escapes_to_ancestor_chain_dir() {
    let t = tmp("no-ancestor-escape");
    let host_dir = t.0.join("downloads");
    put(&host_dir, "dinput8-chain.ini", b"[Chain]\nsub/lone_mod.dll\n");
    put(&host_dir, "secret_host_note.txt", b"DO_NOT_COPY_OUTSIDE_DROP");
    put(&host_dir, "sub/lone_mod.dll", &build_test_dll(&["LoneModInit"], b"lone-mod"));

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[host_dir.join("sub/lone_mod.dll")], &mut NoProgress).unwrap();
    assert_eq!(report.imported.len(), 1, "{report:#?}");
    let folder = library::path_of(&dirs, &report.imported[0]).unwrap();
    assert!(
        !folder.join("secret_host_note.txt").exists() && !folder.join("dinput8-chain.ini").exists(),
        "importing a standalone DLL must never walk above the dropped path and copy host files: {:?}",
        std::fs::read_dir(&folder).unwrap().flatten().map(|e| e.file_name()).collect::<Vec<_>>()
    );

    // Same for dropping only the subfolder `sub/` — must not escape to `downloads/`.
    let dirs2 = DataDirs::at(t.0.join("data2"));
    let report2 = library::import(&dirs2, &[host_dir.join("sub")], &mut NoProgress).unwrap();
    assert_eq!(report2.imported.len(), 1, "{report2:#?}");
    let folder2 = library::path_of(&dirs2, &report2.imported[0]).unwrap();
    assert!(
        !folder2.join("secret_host_note.txt").exists(),
        "importing a subfolder must never escape above that folder"
    );
}

#[test]
fn review_red_game_files_json_object_receipt_and_large_eml_owner_are_recognized() {
    let t = tmp("game-files-receipt");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Place a Kiln-managed proxy DLL recorded in game_files' real JSON object schema (`files: { path: sha256 }`).
    let managed_xinput = build_test_dll(&["XInputGetState"], b"kiln-managed-xinput");
    put(&game.path, "xinput1_4.dll", &managed_xinput);
    let (sha, _) = kiln_manage::hash::sha256_file(&game.path.join("xinput1_4.dll")).unwrap();
    let gf_receipt = serde_json::json!({
        "format": 1,
        "mods": [{
            "id": "managed-xinput",
            "version": "1.0.0",
            "hash": "abc",
            "shape": "loader",
            "loader": "xinput1_4.dll",
            "files": { "xinput1_4.dll": sha }
        }]
    });
    put(&game.path, kiln_manage::game_files::RECEIPTS, serde_json::to_string(&gf_receipt).unwrap().as_bytes());

    let receipt = install::read_receipt(&game.path).unwrap();
    let inv = mixed_inventory::inspect_game(&game.path, receipt.as_ref(), None);
    let xi = inv.components.iter().find(|c| c.filename == "xinput1_4.dll").expect("xinput component");
    assert_eq!(
        xi.owner,
        FileOwner::KilnGameFile,
        "kiln/state/game-files.json object map must be recognized as KilnGameFile: {xi:#?}"
    );

    // Also verify detect_for_game recognizes both KilnGameFile and a >8 MiB stock EML dbghelp.dll in the game folder.
    let mut big_eml = stock_eml_dbghelp();
    big_eml.resize((8 << 20) + 4096, 0);
    put(&game.path, "dbghelp.dll", &big_eml);

    let pkg = t.0.join("check-pkg");
    put(&pkg, "dbghelp.dll", &stock_eml_dbghelp());
    put(&pkg, "xinput1_4.dll", &managed_xinput);
    let det = library::detect_for_game(&pkg, &game.path).unwrap();
    let pinv = det.inventory.as_ref().expect("package inventory");
    let p_xi = pinv.components.iter().find(|c| c.filename == "xinput1_4.dll").expect("pkg xinput");
    assert_eq!(p_xi.owner, FileOwner::KilnGameFile, "detect_for_game must see KilnGameFile: {p_xi:#?}");
    let p_eml = pinv.components.iter().find(|c| c.filename == "dbghelp.dll").expect("pkg dbghelp");
    assert_eq!(
        p_eml.owner,
        FileOwner::ExternalLoader,
        "detect_for_game must recognize >8 MiB stock EML dbghelp.dll in game folder as ExternalLoader: {p_eml:#?}"
    );

    // If xinput1_4.dll bytes are replaced outside Kiln, it must no longer claim KilnGameFile ownership.
    put(&game.path, "xinput1_4.dll", &editor_native_xinput());
    let inv_replaced = mixed_inventory::inspect_game(&game.path, receipt.as_ref(), None);
    let xi_rep = inv_replaced.components.iter().find(|c| c.filename == "xinput1_4.dll").expect("replaced xinput");
    assert_ne!(
        xi_rep.owner,
        FileOwner::KilnGameFile,
        "overwritten game-files proxy must not claim KilnGameFile ownership: {xi_rep:#?}"
    );
}

#[test]
fn review_red_non_proxy_non_x64_dll_is_not_misreported_as_proxy_filename() {
    let t = tmp("non-proxy-not-x64");
    // Archive with a valid EML mod + a non-x64/managed/32-bit helper .dll under a non-proxy name.
    let pkg = t.0.join("EmlWithManagedHelper");
    eml_mod(&pkg, "mods/eml_ok", "eml_ok", "EML OK");
    put(&pkg, "ManagedHelper.dll", b"not a 64-bit native PE dll");

    let det = library::detect(&pkg).unwrap();
    let inv = det.inventory.as_ref().expect("inventory");
    assert!(
        !inv.blocks_ready,
        "non-proxy non-x64 .dll beside mods/ must not block archive as a proxy filename conflict: {inv:#?}"
    );
    assert!(
        inv.issues.iter().all(|i| i.kind != InventoryIssueKind::UnresolvedProxyName),
        "must not emit UnresolvedProxyName for non-proxy filename ManagedHelper.dll: {inv:#?}"
    );

    // Meanwhile, a broken non-DLL explicitly listed in dinput8-chain.ini MUST block as IncompleteComponent,
    // not falsely claim it uses a known proxy/loader filename.
    let bad_chain = t.0.join("BadChainNonDll");
    put(&bad_chain, "dinput8-chain.ini", b"[Chain]\ncorrupt_helper.dll\n");
    put(&bad_chain, "corrupt_helper.dll", b"corrupted non-pe bytes");
    let det2 = library::detect(&bad_chain).unwrap();
    let inv2 = det2.inventory.as_ref().expect("bad chain inventory");
    assert!(inv2.blocks_ready, "broken chained DLL must still block ready: {inv2:#?}");
    assert!(
        inv2.issues.iter().any(|i| i.kind == InventoryIssueKind::IncompleteComponent),
        "broken non-proxy chained DLL should be IncompleteComponent: {inv2:#?}"
    );
    assert!(
        inv2.issues.iter().all(|i| i.kind != InventoryIssueKind::UnresolvedProxyName),
        "must not claim corrupt_helper.dll uses a known loader/proxy filename: {inv2:#?}"
    );
}

#[test]
fn review_red_common_windows_system_imports_and_non_input_proxy_win32_calls_do_not_false_block() {
    let t = tmp("windows-system-imports");
    // 1. Standalone native DLL importing common Windows system DLLs (shcore.dll, d3d9.dll, wintrust.dll, mswsock.dll).
    let sys_dll = build_test_dll_with_imports(
        &["ModInit"],
        &[
            ("shcore.dll", &["GetDpiForMonitor"]),
            ("d3d9.dll", &["Direct3DCreate9"]),
            ("wintrust.dll", &["WinVerifyTrust"]),
            ("mswsock.dll", &["AcceptEx"]),
        ],
        b"healthy-native-mod",
    );
    let dll_path = t.0.join("healthy_overlay.dll");
    std::fs::write(&dll_path, &sys_dll).unwrap();
    let det = library::detect(&dll_path).unwrap();
    assert_eq!(
        det.kind,
        DetectKind::BareDll,
        "common Windows system DLL imports must not block a healthy native DLL: {det:#?}"
    );

    // 2. A foreign dinput8.dll calling standard Win32 winmm.dll!timeGetTime next to an unrelated winmm.dll
    // in a game folder must NOT falsely trigger MixedReplacement coupling.
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    let d8_using_winmm = build_test_dll_with_imports(
        &["DirectInput8Create"],
        &[("winmm.dll", &["timeGetTime"])],
        b"ordinary-dinput8-proxy",
    );
    let plain_winmm = build_test_dll(&["timeGetTime"], b"ordinary-winmm-fps-mod");
    put(&game.path, "dinput8.dll", &d8_using_winmm);
    put(&game.path, "winmm.dll", &plain_winmm);
    let receipt = install::read_receipt(&game.path).unwrap();
    let inv = mixed_inventory::inspect_game(&game.path, receipt.as_ref(), None);
    assert_ne!(
        inv.layout,
        DistributionLayout::MixedReplacement,
        "standard Win32 winmm.dll!timeGetTime import must not couple unrelated dinput8.dll and winmm.dll: {inv:#?}"
    );
}

#[test]
fn review_red_clean_chained_companion_with_paired_xinput_imports_as_one_native_mod() {
    let t = tmp("clean-chained-with-xinput");
    let pkg = t.0.join("WorldEdit-0.1.2-Kiln");
    let companion = build_test_dll_with_imports(
        &["SynthCompanionInit"],
        &[("xinput1_4.dll", &["XInputGetState"])],
        b"synth-012-companion",
    );
    put(&pkg, "dinput8-chain.ini", b"[Chain]\neditor_input.dll\nxinput1_4.dll\n");
    put(&pkg, "editor_input.dll", &companion);
    put(&pkg, "xinput1_4.dll", &build_test_dll(&["XInputGetState", "XInputSetState"], b"synth-012-xinput"));
    eml_mod(&pkg, "mods/synth_editor", "synth_editor", "Synth Editor");
    let zip = t.0.join("WorldEdit-0.1.2-Kiln.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("inventory");
    assert_eq!(inv.layout, DistributionLayout::ChainedCompanion);
    assert!(!inv.blocks_ready);

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "{report:#?}");
    let natives: Vec<_> = report.imported.iter().filter(|r| r.kind == ModKind::Native).collect();
    assert_eq!(
        natives.len(),
        1,
        "clean 0.1.2 chained companion + paired xinput1_4.dll must import as ONE native mod, not split into two: {report:#?}"
    );
    let folder = library::path_of(&dirs, natives[0]).unwrap();
    assert!(folder.join("editor_input.dll").is_file() && folder.join("xinput1_4.dll").is_file());
    let manifest = kiln_manage::manifest::read_native(&folder).unwrap();
    assert_eq!(manifest.dlls, vec!["editor_input.dll", "xinput1_4.dll"]);
    assert!(
        report.notes.iter().all(|n| !n.text.contains("is not in the native package")),
        "must not lose xinput1_4.dll from package_chain: {report:#?}"
    );
}

#[test]
fn review_red_incomplete_doctor_finding_deduplicates_affected_and_separates_missing_from_files() {
    let t = tmp("incomplete-doctor-args");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    let orphan_xinput = build_test_dll_with_imports(
        &["XInputGetState"],
        &[("dinput8.dll", &["SynthEditorOpenMenu"]), ("missing_core.dll", &["CoreInit"])],
        b"orphaned-editor-proxy",
    );
    put(&game.path, "xinput1_4.dll", &orphan_xinput);
    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    let mc = scan.findings.iter().find(|f| f.id == "mixed-components").expect("mixed-components");
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("incomplete"));
    assert_eq!(
        mc.args.get("files").map(String::as_str),
        Some("xinput1_4.dll"),
        "args.files must name only deduplicated affected component(s), never repeat or include missing DLLs: {:?}",
        mc.args
    );
    assert_eq!(
        mc.args.get("missing").map(String::as_str),
        Some("missing_core.dll, dinput8.dll"),
        "args.missing must name the missing companion DLLs: {:?}",
        mc.args
    );
    assert_eq!(
        mc.args.get("kilnHealthy").map(String::as_str),
        Some("true"),
        "args.kilnHealthy must let localized UI distinguish Kiln loader health: {:?}",
        mc.args
    );
    assert!(
        !mc.text.contains("xinput1_4.dll, xinput1_4.dll"),
        "backend text must not duplicate affected filename: {}",
        mc.text
    );
    let inv = scan.inventory.as_ref().expect("scan inventory");
    assert!(!inv.groups.is_empty(), "incomplete game inventory should populate ComponentGroup: {inv:#?}");
    assert!(
        inv.components.iter().any(|c| c.filename == "xinput1_4.dll" && c.incomplete),
        "affected component must be marked incomplete: {inv:#?}"
    );

    // Also verify preview reason has no trailing period (avoids double period in Nexus/import UI).
    let pkg = t.0.join("MixedPeriodCheck");
    put(&pkg, "dinput8.dll", &editor_input_dinput8());
    put(&pkg, "xinput1_4.dll", &editor_native_xinput());
    let det = library::detect(&pkg).unwrap();
    assert!(!det.reason.ends_with('.'), "preview reason must not end with a trailing period: {}", det.reason);
}

#[test]
fn review_red_multi_folder_archive_preserves_blocking_inventory_and_conflict_reason() {
    let t = tmp("multi-folder-mixed");
    let pkg = t.0.join("BundleWithMixedSubdir");
    kiln_mod(&pkg, "independent-mod", "independent-mod", "Independent Mod");
    let ed = pkg.join("Editor");
    put(&ed, "dbghelp.dll", &stock_eml_dbghelp());
    put(&ed, "dinput8.dll", &editor_input_dinput8());
    put(&ed, "xinput1_4.dll", &editor_native_xinput());
    eml_mod(&ed, "mods/synth_editor", "synth_editor", "Synth Editor");
    put(&ed, "blueprints/keep.bp", b"BP_SUBDIR_BYTES");
    let zip = t.0.join("BundleWithMixedSubdir.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("merged inventory");
    assert!(inv.blocks_ready, "blocking child inventory must propagate to archive preview: {inv:#?}");
    assert!(
        det.reason.contains("dinput8.dll") && det.reason.contains("xinput1_4.dll") && det.reason.contains("incomplete"),
        "archive preview reason must still explain mixed conflict inside subfolder: {}",
        det.reason
    );
    let importable: Vec<_> = det.items.iter().filter(|i| i.kind.importable()).collect();
    assert_eq!(importable.len(), 1);
    assert_eq!(importable[0].id.as_deref(), Some("independent-mod"));

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert_eq!(report.imported.len(), 1);
    assert_eq!(report.imported[0].id, "independent-mod");
    assert!(
        report.notes.iter().any(|n| n.text.contains("Editor/blueprints") && n.text.contains("user data")),
        "subdir blueprints user data must be noted on import: {report:#?}"
    );
}

#[test]
fn review_red_userdata_alphabetical_order_and_native_companion_data_consistency() {
    let t = tmp("userdata-consistency");
    // 1. No-DLL archive where `blueprints/` sorts alphabetically before `mods/`.
    let eml_bp = t.0.join("EmlWithBlueprints");
    put(&eml_bp, "blueprints/house.bp", b"BP_ALPHA_ORDER");
    eml_mod(&eml_bp, "mods/eml_only", "eml_only", "EML Only");
    let det1 = library::detect(&eml_bp).unwrap();
    assert!(
        det1.inventory.as_ref().is_some_and(|i| i.components.iter().any(|c| c.filename == "blueprints" && c.role == ComponentRole::UserData)),
        "blueprints/ before mods/ must still be classified as UserData: {det1:#?}"
    );

    // 2. Single-proxy native mod with its own companion config/ data folder: must copy config/ and NOT emit
    // a contradictory "never imported as a mod" UserData note.
    let single = t.0.join("SingleWithConfig");
    put(&single, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"single-proxy"));
    put(&single, "config/options.ini", b"enabled=1\n");
    let dirs = DataDirs::at(t.0.join("data"));
    let report2 = library::import(&dirs, &[single], &mut NoProgress).unwrap();
    assert_eq!(report2.imported.len(), 1);
    let folder2 = library::path_of(&dirs, &report2.imported[0]).unwrap();
    assert!(folder2.join("config/options.ini").is_file(), "native mod companion config must be imported");
    assert!(
        report2.notes.iter().all(|n| !n.text.contains("never imported as a mod")),
        "must not emit contradictory UserData note for imported companion folder: {report2:#?}"
    );

    // 3. Clean 0.1.2 archive with blueprints/: blueprints must be noted as UserData and NOT copied into the native mod.
    let clean = t.0.join("CleanWithBlueprints");
    put(&clean, "dinput8-chain.ini", b"[Chain]\neditor_input.dll\n");
    put(&clean, "editor_input.dll", &clean_companion_dll());
    put(&clean, "editor_helper.dll", &helper_dll());
    put(&clean, "blueprints/keep.bp", b"CLEAN_BP_BYTES");
    eml_mod(&clean, "mods/synth_editor", "synth_editor", "Synth Editor");
    let report3 = library::import(&dirs, &[clean], &mut NoProgress).unwrap();
    let native_ref = report3.imported.iter().find(|r| r.kind == ModKind::Native).expect("native mod");
    let folder3 = library::path_of(&dirs, native_ref).unwrap();
    assert!(
        !folder3.join("blueprints").exists(),
        "player blueprints/ folder must not be copied into the native mod's library folder"
    );
    assert!(
        report3.notes.iter().any(|n| n.text.contains("blueprints") && n.text.contains("user data")),
        "blueprints/ must be noted as preserved user data: {report3:#?}"
    );
}

#[test]
fn review_red_late_chained_displaced_proxy_still_reports_unverified_chaining() {
    let t = tmp("late-chained-displaced");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    put(&game.path, "dinput8.dll", &editor_input_dinput8());
    put(&game.path, "xinput1_4.dll", &editor_native_xinput());
    let (_rec, report) = install::install_report(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert!(report.warnings.iter().any(|w| w.contains("restored its own dinput8.dll")));

    // Move the displaced proxy entry from [chain] to [late] in kiln/chain.ini.
    let chain_path = game.path.join("kiln/chain.ini");
    let chain_text = std::fs::read_to_string(&chain_path).unwrap();
    let late_text = chain_text.replace("[chain]", "[late]");
    assert!(late_text.contains("[late]") && late_text.contains("unknown-dinput8.dll"), "{late_text}");
    std::fs::write(&chain_path, late_text).unwrap();

    let scan = doctor::scan(&ScanInput {
        dirs: &dirs,
        install: &game,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    });
    let mc = scan.findings.iter().find(|f| f.id == "mixed-components").expect("[late] displaced proxy must still report unverifiedChaining");
    assert_eq!(mc.args.get("reason").map(String::as_str), Some("unverifiedChaining"));
}

#[test]
fn review_red_quick_scan_stays_fast_with_many_game_dlls_and_large_proxies() {
    let t = tmp("quick-scan-speed");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");
    install::install(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();

    // Populate 30 typical game root DLLs plus multi-MiB replaced proxy DLLs and a 10 MiB EML dbghelp.dll.
    for i in 0..30 {
        put(&game.path, &format!("engine_lib_{i:02}.dll"), b"MZ");
    }
    let mut big_d8 = editor_input_dinput8();
    big_d8.resize(4 << 20, 0);
    let mut big_xi = editor_native_xinput();
    big_xi.resize(4 << 20, 0);
    let mut big_eml = stock_eml_dbghelp();
    big_eml.resize(10 << 20, 0);
    put(&game.path, "dinput8.dll", &big_d8);
    put(&game.path, "xinput1_4.dll", &big_xi);
    put(&game.path, "dbghelp.dll", &big_eml);

    let q = doctor::quick::check(
        &ScanInput {
            dirs: &dirs,
            install: &game,
            roots: None,
            install_state: None,
            steam_prefers_system32: None,
        },
        // what the check finds, under a budget a loaded runner cannot run out of: a 500 ms budget took 986 ms on a
        // loaded win1 and dropped the findings (doctor-verify-3325 review; quick::TEST_BUDGET is the unit tests' 30 s)
        std::time::Duration::from_secs(30),
    );
    assert!(!q.timed_out, "quick check must not time out with 30 root DLLs and 4 MiB proxies ({} ms)", q.ms);
    // and it stays bounded: ten times the old 500 ms, as the unit tests' TEST_CHEAP_MS is ten times BUDGET
    assert!(q.ms < 5000, "quick check with 30 root DLLs and 4 MiB proxies took {} ms", q.ms);
    assert!(q.findings.iter().any(|f| f.id == "kiln-files" && f.args.get("mixedPaired").map(String::as_str) == Some("xinput1_4.dll")));
    assert!(q.findings.iter().any(|f| f.id == "mixed-components" && f.args.get("reason").map(String::as_str) == Some("mixedReplacement")));
}

#[cfg(unix)]
#[test]
fn review_red_uninstall_with_case_variant_proxy_preserves_file_without_collision() {
    let t = tmp("uninstall-case-variant");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = client_game(&t.0);
    let bundle = make_runtime_bundle(&t.0, "0.2.0-dev.33.6");

    // Fresh install over mixed editor: warning should say "installed its own dinput8.dll", not "restored".
    let d8_orig = editor_input_dinput8();
    let xinput_bytes = editor_native_xinput();
    put(&game.path, "dinput8.dll", &d8_orig);
    put(&game.path, "xinput1_4.dll", &xinput_bytes);
    let (_rec, report) = install::install_report(&dirs, &game, &bundle, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert!(
        report.warnings.iter().any(|w| w.contains("installed its own dinput8.dll") && !w.contains("restored its own dinput8.dll")),
        "fresh install warning should say installed, not restored: {:?}",
        report.warnings
    );

    // Replace lowercase dinput8.dll with a newer uppercase DINPUT8.DLL outside Kiln, then uninstall.
    let newer_upper = build_test_dll(&["DirectInput8Create"], b"newer-player-dinput8");
    std::fs::remove_file(game.path.join("dinput8.dll")).unwrap();
    put(&game.path, "DINPUT8.DLL", &newer_upper);
    let un = install::uninstall_report(&dirs, &game, &mut NoProgress).unwrap();
    assert!(!un.warnings.is_empty(), "uninstall should warn that newer DINPUT8.DLL was kept: {un:#?}");
    let dinput_entries: Vec<String> = std::fs::read_dir(&game.path)
        .unwrap()
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| n.eq_ignore_ascii_case("dinput8.dll"))
        .collect();
    assert_eq!(dinput_entries, vec!["DINPUT8.DLL"], "uninstall must not create a dual-case collision beside DINPUT8.DLL");
    assert_eq!(std::fs::read(game.path.join("DINPUT8.DLL")).unwrap(), newer_upper);
    assert_eq!(std::fs::read(game.path.join("xinput1_4.dll")).unwrap(), xinput_bytes);
}

#[test]
fn kr_2sxv_bcryptprimitives_chained_companion_zip_imports_cleanly_while_real_missing_dll_blocks() {
    let t = tmp("kr-2sxv-bcryptprimitives");
    let pkg = t.0.join("WorldEdit-0.1.2-Kiln-EMF");
    let rusty_boot = build_test_dll_with_imports(
        &["RustyBootInit"],
        &[
            ("bcryptprimitives.dll", &["ProcessPrng"]),
            ("cryptbase.dll", &["SystemFunction036"]),
            ("xinput1_4.dll", &["XInputGetState"]),
        ],
        b"synth-rusty-boot",
    );
    let rusty_xinput = build_test_dll_with_imports(
        &["XInputGetState", "XInputSetState"],
        &[
            ("bcryptprimitives.dll", &["ProcessPrng"]),
            ("dxcore.dll", &["DXCoreCreateAdapterFactory"]),
            ("shfolder.dll", &["SHGetFolderPathW"]),
        ],
        b"synth-rusty-xinput",
    );
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nrusty_boot.dll\nxinput1_4.dll\n");
    put(&pkg, "rusty_boot.dll", &rusty_boot);
    put(&pkg, "xinput1_4.dll", &rusty_xinput);
    eml_mod(&pkg, "mods/rusty_core", "rusty_core", "Rusty Core");
    eml_mod(&pkg, "mods/rusty_city", "rusty_city", "Rusty City");
    let zip = t.0.join("WorldEdit-0.1.2-Kiln-EMF.zip");
    zip_of(&pkg, &zip);

    let det = library::detect(&zip).unwrap();
    let inv = det.inventory.as_ref().expect("inventory");
    assert_eq!(inv.layout, DistributionLayout::ChainedCompanion, "{inv:#?}");
    assert!(!inv.blocks_ready, "bcryptprimitives.dll must not block import: {inv:#?}");
    assert!(inv.issues.is_empty(), "{inv:#?}");
    assert!(!det.reason.contains("bcryptprimitives.dll"), "{}", det.reason);

    let dirs = DataDirs::at(t.0.join("data"));
    let report = library::import(&dirs, &[zip], &mut NoProgress).unwrap();
    assert!(report.skipped.is_empty(), "{report:#?}");
    let natives: Vec<_> = report.imported.iter().filter(|r| r.kind == ModKind::Native).collect();
    assert_eq!(natives.len(), 1, "rusty_boot.dll + xinput1_4.dll should import as one native mod: {report:#?}");
    let folder = library::path_of(&dirs, natives[0]).unwrap();
    assert!(folder.join("rusty_boot.dll").is_file() && folder.join("xinput1_4.dll").is_file());
    let emls: Vec<&str> = report
        .imported
        .iter()
        .filter(|r| r.kind == ModKind::Eml)
        .map(|r| r.id.as_str())
        .collect();
    assert!(emls.contains(&"rusty_core") && emls.contains(&"rusty_city"), "EML mods must import cleanly: {report:#?}");

    // A genuinely missing custom companion DLL alongside bcryptprimitives.dll must still block the package.
    let bad_pkg = t.0.join("WorldEdit-MissingCustom");
    let bad_boot = build_test_dll_with_imports(
        &["RustyBootInit"],
        &[
            ("bcryptprimitives.dll", &["ProcessPrng"]),
            ("missing_rusty_runtime.dll", &["RustyRuntimeInit"]),
        ],
        b"synth-rusty-boot-missing",
    );
    put(&bad_pkg, "dinput8-chain.ini", b"[Chain]\nrusty_boot.dll\n");
    put(&bad_pkg, "rusty_boot.dll", &bad_boot);
    put(&bad_pkg, "xinput1_4.dll", &rusty_xinput);
    eml_mod(&bad_pkg, "mods/rusty_core", "rusty_core", "Rusty Core");
    let bad_zip = t.0.join("WorldEdit-MissingCustom.zip");
    zip_of(&bad_pkg, &bad_zip);

    let bad_det = library::detect(&bad_zip).unwrap();
    let bad_inv = bad_det.inventory.as_ref().expect("bad inventory");
    assert_eq!(bad_inv.layout, DistributionLayout::Incomplete, "{bad_inv:#?}");
    assert!(bad_inv.blocks_ready);
    assert!(
        bad_det.reason.contains("missing_rusty_runtime.dll") && !bad_det.reason.contains("bcryptprimitives.dll"),
        "must reject only the real missing custom DLL: {}",
        bad_det.reason
    );
}
