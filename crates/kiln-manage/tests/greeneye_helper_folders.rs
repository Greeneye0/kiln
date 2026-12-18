//! Regression tests for helper/documentation-only folders in engine mod roots (#285):
//! e.g. The Worst Map Mod's `greeneye/linux/` containing `LINUX.txt` and `dinput8-chain.ini.example`.
//!
//! Covers:
//! - ZIP import and extracted game-folder discovery before and after import (helper folder stays on disk)
//! - Content-based detection (a real mod named `linux` and nested valid mods remain visible)
//! - Actionable broken manifests, DLL-only folders, Lua-only folders, real data add-ons, and fail-closed links/unreadable dirs
//! - Focused Kiln Doctor regression (no false `unlisted-mods` or `outside-loader` findings for helper-only folders)
#![cfg(feature = "zip")]

use kiln_manage::doctor::{self, Check, ScanInput};
use kiln_manage::found::{self, FoundFix, FoundMod, FoundReport, FoundState};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, DetectKind, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::profile::{self, Profile, ProfileMod, ProfileMods};
use kiln_manage::task::NoProgress;
use kiln_manage::ErrorCode;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::Duration;

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    static N: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let n = N.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let p = std::env::temp_dir().join(format!("km-ge-helper-{tag}-{}-{n}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn zip_of(entries: &[(String, Vec<u8>)], out: &Path) {
    let mut w = zip::ZipWriter::new(std::fs::File::create(out).unwrap());
    for (name, data) in entries {
        if name.ends_with('/') {
            w.add_directory(name, zip::write::SimpleFileOptions::default()).unwrap();
        } else {
            w.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(data).unwrap();
        }
    }
    w.finish().unwrap();
}

fn extract_zip(zip_path: &Path, dst: &Path) {
    let f = std::fs::File::open(zip_path).unwrap();
    let mut archive = zip::ZipArchive::new(f).unwrap();
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i).unwrap();
        let name = entry.name().unwrap().into_owned();
        let out = dst.join(&name);
        if name.ends_with('/') {
            std::fs::create_dir_all(&out).unwrap();
        } else {
            if let Some(parent) = out.parent() {
                std::fs::create_dir_all(parent).unwrap();
            }
            let mut buf = Vec::new();
            std::io::Read::read_to_end(&mut entry, &mut buf).unwrap();
            std::fs::write(&out, &buf).unwrap();
        }
    }
}

const WMM_MOD_JSON: &[u8] = br#"{
    "id": "unlock-map-markers",
    "name": "The Worst Map Mod",
    "version": "1.3.71",
    "dll": "unlock-map-markers.dll",
    "side": "client",
    "api": 2
}"#;

const LINUX_TXT: &[u8] = b"Linux / Steam Deck instructions: copy dinput8-chain.ini.example to dinput8-chain.ini.\n";
const CHAIN_EXAMPLE: &[u8] = b"[chain]\ndbgcore.dll\n";

fn wmm_with_linux_helper_entries(example_in_linux_dir: bool) -> Vec<(String, Vec<u8>)> {
    let mut entries = vec![
        ("dbgcore.dll".into(), build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader 1.2.2")),
        ("README.txt".into(), b"The Worst Map Mod".to_vec()),
        ("greeneye/unlock-map-markers/mod.json".into(), WMM_MOD_JSON.to_vec()),
        (
            "greeneye/unlock-map-markers/unlock-map-markers.dll".into(),
            build_test_dll(&["GreeneyeModHot", "GreeneyeModStart"], b""),
        ),
        ("greeneye/unlock-map-markers/veins.bin".into(), b"veins".to_vec()),
        ("greeneye/linux/LINUX.txt".into(), LINUX_TXT.to_vec()),
    ];
    let example_path = if example_in_linux_dir {
        "greeneye/linux/dinput8-chain.ini.example"
    } else {
        "dinput8-chain.ini.example"
    };
    entries.push((example_path.into(), CHAIN_EXAMPLE.to_vec()));
    entries
}

fn game(t: &Path, platform: Platform) -> GameInstall {
    let g = t.join("game");
    put(&g, "enshrouded.exe", b"MZ");
    put(&g, "dinput8.dll", &build_test_dll(&["KilnProxyInfo", "DirectInput8Create"], b""));
    std::fs::create_dir_all(g.join("kiln")).unwrap();
    GameInstall {
        id: "g-ge-helper".into(),
        kind: GameKind::Client,
        path: g,
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform,
        prefix: None,
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    }
}

fn blank_profile(dropins: &[ModKind]) -> Profile {
    Profile {
        format: 1,
        id: "p".into(),
        name: "P".into(),
        created: String::new(),
        updated: String::new(),
        generation: 1,
        notes: String::new(),
        mods: ProfileMods::default(),
        dropins: dropins.to_vec(),
        dropins_engines: true,
        data_dir: Default::default(),
        server: None,
        late: vec![],
        mod_sets: vec![],
        isolated_saves: false,
        companion_opt_outs: vec![],
    }
}

fn pm(r: &LibraryRef, enabled: bool) -> ProfileMod {
    ProfileMod {
        id: r.id.clone(),
        version: r.version.clone(),
        hash: r.hash.clone(),
        enabled,
    }
}

fn find_mod<'a>(rep: &'a FoundReport, path: &str) -> Option<&'a FoundMod> {
    rep.mods.iter().find(|m| m.path == path)
}

fn require_mod<'a>(rep: &'a FoundReport, path: &str) -> &'a FoundMod {
    find_mod(rep, path).unwrap_or_else(|| panic!("{path} not found in {rep:#?}"))
}

#[test]
fn greeneye_linux_helper_folder_disappears_after_import_and_fresh_scan_while_staying_on_disk() {
    for example_in_linux_dir in [true, false] {
        let t = tmp(if example_in_linux_dir { "linux-both" } else { "linux-root-example" });
        let dirs = DataDirs::at(t.0.join("data"));
        let g = game(&t.0, Platform::Proton);

        let zip_path = t.0.join("worst-map-1.3.71.zip");
        zip_of(&wmm_with_linux_helper_entries(example_in_linux_dir), &zip_path);

        // 1. Direct ZIP detection and import must import only unlock-map-markers and not flag greeneye/linux.
        let det = library::detect(&zip_path).unwrap();
        assert!(
            !det.items.iter().any(|i| i.path.replace('\\', "/").ends_with("/greeneye/linux")),
            "helper folder must not appear in ZIP detection items: {det:#?}"
        );
        let imp = library::import(&dirs, &[zip_path.clone()], &mut NoProgress).unwrap();
        assert_eq!(
            imp.imported.iter().map(|r| (r.kind, r.id.as_str())).collect::<Vec<_>>(),
            [(ModKind::Greeneye, "unlock-map-markers")],
            "{imp:#?}"
        );
        assert!(imp.skipped.is_empty(), "helper folder must not produce a skipped import error: {imp:#?}");

        // 2. Extracting the ZIP into the game folder leaves greeneye/linux on disk; fresh scan omits it.
        extract_zip(&zip_path, &g.path);
        // Remove the bundled Greeneye loader so the scan exercises Kiln-managed drop-in state too.
        std::fs::remove_file(g.path.join("dbgcore.dll")).unwrap();

        let before = found::scan(&dirs, &g, &blank_profile(&[]));
        assert!(
            find_mod(&before, "greeneye/linux").is_none(),
            "helper-only greeneye/linux must be omitted before import: {before:#?}"
        );
        let wmm = require_mod(&before, "greeneye/unlock-map-markers");
        assert_eq!((wmm.kind, wmm.state), (Some(ModKind::Greeneye), FoundState::Off));
        assert_eq!(std::fs::read(g.path.join("greeneye/linux/LINUX.txt")).unwrap(), LINUX_TXT);
        if example_in_linux_dir {
            assert_eq!(
                std::fs::read(g.path.join("greeneye/linux/dinput8-chain.ini.example")).unwrap(),
                CHAIN_EXAMPLE
            );
        }

        // 3. After importing into a profile (via found::add and via activating the imported mod), fresh scan still
        // omits greeneye/linux and never deletes or modifies the player's helper files.
        let pid = profile::create(&dirs, "Main", None).unwrap().id;
        let added = found::add(&dirs, &g, &pid, "greeneye/unlock-map-markers", &mut NoProgress).unwrap();
        assert_eq!(added.added.len(), 1, "{added:#?}");
        let saved = profile::get(&dirs, &pid).unwrap();
        profile::activate(&dirs, &pid, &g).unwrap();

        let after = found::scan(&dirs, &g, &saved);
        assert!(
            find_mod(&after, "greeneye/linux").is_none(),
            "helper-only greeneye/linux must remain omitted after import: {after:#?}"
        );
        assert_eq!(require_mod(&after, "greeneye/unlock-map-markers").state, FoundState::InProfile);
        assert_eq!(std::fs::read(g.path.join("greeneye/linux/LINUX.txt")).unwrap(), LINUX_TXT);
        if example_in_linux_dir {
            assert_eq!(
                std::fs::read(g.path.join("greeneye/linux/dinput8-chain.ini.example")).unwrap(),
                CHAIN_EXAMPLE
            );
        }
        assert_eq!(
            found::add(&dirs, &g, &pid, "greeneye/linux", &mut NoProgress).unwrap_err().code,
            ErrorCode::NotFound
        );
    }
}

#[test]
fn helper_folder_is_not_misclassified_as_addon_even_when_a_real_mod_named_linux_is_in_library() {
    let t = tmp("addon-collision");
    let dirs = DataDirs::at(t.0.join("data"));

    // First import a genuine Greeneye mod whose id is `linux`.
    let real_src = t.0.join("real-linux");
    put(
        &real_src,
        "mod.json",
        br#"{"id":"linux","name":"Linux Real Mod","version":"1.0.0","dll":"linux.dll","side":"client","api":2}"#,
    );
    put(&real_src, "linux.dll", &build_test_dll(&["GreeneyeModStart"], b"real-linux"));
    let first = library::import(&dirs, &[real_src], &mut NoProgress).unwrap();
    assert_eq!(first.imported.len(), 1);
    assert_eq!(first.imported[0].id, "linux");

    // Importing a ZIP that carries `greeneye/linux/{LINUX.txt, dinput8-chain.ini.example, .DS_Store}` beside another
    // mod must NOT import `greeneye/linux` as an add-on for the `linux` mod.
    let zip_path = t.0.join("worst-map-with-helper.zip");
    let mut entries = wmm_with_linux_helper_entries(true);
    entries.push(("greeneye/linux/.DS_Store".into(), b"macos-meta".to_vec()));
    zip_of(&entries, &zip_path);
    let imp = library::import(&dirs, &[zip_path], &mut NoProgress).unwrap();
    assert_eq!(
        imp.imported.iter().map(|r| (r.kind, r.id.as_str())).collect::<Vec<_>>(),
        [(ModKind::Greeneye, "unlock-map-markers")],
        "{imp:#?}"
    );
    assert!(imp.skipped.is_empty(), "{imp:#?}");
    let listed = library::list(&dirs, Some(ModKind::Greeneye)).unwrap();
    assert!(
        !listed.iter().any(|e| e.id.starts_with("linux-addon-")),
        "helper folder must never be imported as an add-on: {listed:#?}"
    );

    // Wrapped ZIP with `greeneye/linux/` must also import cleanly with zero skipped entries.
    let wrapped_zip = t.0.join("wrapped-worst-map.zip");
    let wrapped_entries: Vec<(String, Vec<u8>)> = entries
        .into_iter()
        .map(|(k, v)| (format!("WorstMapMod-1.3.71/{k}"), v))
        .collect();
    zip_of(&wrapped_entries, &wrapped_zip);
    let wrapped_dirs = DataDirs::at(t.0.join("data-wrapped"));
    let wrapped_imp = library::import(&wrapped_dirs, &[wrapped_zip], &mut NoProgress).unwrap();
    assert_eq!(
        wrapped_imp.imported.iter().map(|r| (r.kind, r.id.as_str())).collect::<Vec<_>>(),
        [(ModKind::Greeneye, "unlock-map-markers")],
        "{wrapped_imp:#?}"
    );
    assert!(wrapped_imp.skipped.is_empty(), "{wrapped_imp:#?}");
}

#[test]
fn real_mod_named_linux_and_nested_valid_mods_remain_visible() {
    let t = tmp("real-and-nested");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0, Platform::Proton);

    // A genuine Greeneye mod literally named `linux`, even with LINUX.txt and dinput8-chain.ini.example beside it.
    put(
        &g.path,
        "greeneye/linux/mod.json",
        br#"{"id":"linux","name":"Linux Tweaks","version":"2.1.0","dll":"linux.dll","side":"client","api":2}"#,
    );
    put(&g.path, "greeneye/linux/linux.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    put(&g.path, "greeneye/linux/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/linux/dinput8-chain.ini.example", CHAIN_EXAMPLE);

    // A wrapper folder with helper docs PLUS a valid nested mod inside it.
    put(&g.path, "greeneye/wrapper/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/wrapper/dinput8-chain.ini.example", CHAIN_EXAMPLE);
    put(
        &g.path,
        "greeneye/wrapper/nested-mod/mod.json",
        br#"{"id":"nested-mod","name":"Nested Mod","version":"1.0.0","dll":"nested.dll","side":"client","api":2}"#,
    );
    put(&g.path, "greeneye/wrapper/nested-mod/nested.dll", &build_test_dll(&["GreeneyeModStart"], b""));

    // A nested helper-only folder with docs and sample files across subdirectories must be omitted.
    put(&g.path, "greeneye/guides/docs/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/guides/examples/dinput8-chain.ini.sample", CHAIN_EXAMPLE);

    let rep = found::scan(&dirs, &g, &blank_profile(&[]));

    let real = require_mod(&rep, "greeneye/linux");
    assert_eq!((real.kind, real.state, real.name.as_str()), (Some(ModKind::Greeneye), FoundState::Off, "Linux Tweaks"));

    let nested = require_mod(&rep, "greeneye/wrapper");
    assert_eq!((nested.kind, nested.state, nested.fix), (None, FoundState::Off, Some(FoundFix::Add)));
    assert!(nested.reason.contains("holding 1 mod"), "{}", nested.reason);

    assert!(find_mod(&rep, "greeneye/guides").is_none(), "nested docs-only folder must be omitted: {rep:#?}");

    // Also verify a ZIP with a valid nested mod inside `greeneye/linux/` still imports the nested mod cleanly.
    let nested_zip = t.0.join("nested-in-linux.zip");
    zip_of(
        &[
            ("greeneye/linux/LINUX.txt".into(), LINUX_TXT.to_vec()),
            ("greeneye/linux/dinput8-chain.ini.example".into(), CHAIN_EXAMPLE.to_vec()),
            (
                "greeneye/linux/nested-mod/mod.json".into(),
                br#"{"id":"nested-mod","name":"Nested Mod","version":"1.0.0","dll":"nested.dll","side":"client","api":2}"#.to_vec(),
            ),
            ("greeneye/linux/nested-mod/nested.dll".into(), build_test_dll(&["GreeneyeModStart"], b"")),
        ],
        &nested_zip,
    );
    let imp = library::import(&dirs, &[nested_zip], &mut NoProgress).unwrap();
    assert_eq!(
        imp.imported.iter().map(|r| (r.kind, r.id.as_str())).collect::<Vec<_>>(),
        [(ModKind::Greeneye, "nested-mod")],
        "{imp:#?}"
    );
    assert!(imp.skipped.is_empty(), "{imp:#?}");

    // Removing mod.json from `greeneye/linux/` leaves a DLL-only Greeneye mod beside helper docs; it stays visible.
    std::fs::remove_file(g.path.join("greeneye/linux/mod.json")).unwrap();
    let dll_only_rep = found::scan(&dirs, &g, &blank_profile(&[]));
    let dll_linux = require_mod(&dll_only_rep, "greeneye/linux");
    assert_eq!((dll_linux.kind, dll_linux.state), (Some(ModKind::Greeneye), FoundState::Off));
}

#[test]
fn broken_manifests_dll_only_folders_addons_and_lua_keep_diagnostics() {
    let t = tmp("broken-and-dll");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0, Platform::Proton);

    // Broken manifests (even when helper files sit alongside them).
    put(&g.path, "greeneye/broken-json/mod.json", b"{not valid json");
    put(&g.path, "greeneye/broken-json/LINUX.txt", LINUX_TXT);
    put(
        &g.path,
        "greeneye/missing-dll/mod.json",
        br#"{"id":"missing-dll","name":"Missing DLL","version":"1.0.0","dll":"missing.dll","side":"client","api":2}"#,
    );
    put(&g.path, "greeneye/broken-kiln/kiln.mod.json", b"{broken");
    put(&g.path, "greeneye/broken-native/native.json", b"{broken");
    put(&g.path, "greeneye/nested-broken/sub/mod.json", b"{broken");

    // DLL-only folders: Greeneye DLL, plain 64-bit DLL, corrupt/non-PE DLL, doc-prefixed DLL name, nested bad DLL, loader proxy.
    put(&g.path, "greeneye/dll-greeneye/only.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    put(&g.path, "greeneye/dll-plain/plain.dll", &build_test_dll(&["init"], b""));
    put(&g.path, "greeneye/dll-corrupt/bad.dll", b"not a valid pe");
    put(&g.path, "greeneye/dll-corrupt/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/dll-readme-name/readme.dll", b"not a valid pe");
    put(&g.path, "greeneye/dll-nested/bin/bad.dll", b"not a valid pe");
    put(&g.path, "greeneye/dll-proxy/dbgcore.dll", &build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader 1.2.2"));

    // Lua-only folder and real data-only add-on folder.
    put(&g.path, "greeneye/lua-only/script.lua", b"return {}");
    put(&g.path, "greeneye/unlock-map-markers/hdworld.pak", b"hd tiles");
    put(&g.path, "greeneye/unlock-map-markers/hdzones.bin", b"hd zones");

    // Empty / damaged / metadata-only / doc-prefixed-non-doc / real-config folders must NOT be silently hidden.
    std::fs::create_dir_all(g.path.join("greeneye/empty-mod")).unwrap();
    put(&g.path, "greeneye/damaged-empty-subdir/README.txt", LINUX_TXT);
    std::fs::create_dir_all(g.path.join("greeneye/damaged-empty-subdir/src")).unwrap();
    put(&g.path, "greeneye/os-meta-only/.DS_Store", b"meta");
    put(&g.path, "greeneye/doc-prefix-disabled/readme.dll.disabled", b"disabled dll");
    put(&g.path, "greeneye/doc-prefix-jsonc/readme.jsonc", b"{}");
    put(&g.path, "greeneye/doc-prefix-xml/readme.xml", b"<x/>");
    put(&g.path, "greeneye/doc-prefix-kfc/notice.kfc_resources", b"res");
    put(&g.path, "greeneye/doc-prefix-word/noticeboard", b"data");
    put(&g.path, "greeneye/real-ini/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/real-ini/dinput8-chain.ini", CHAIN_EXAMPLE);
    put(&g.path, "greeneye/hidden-doc/.notes.txt", LINUX_TXT);
    put(&g.path, "greeneye/hidden-dir/README.txt", LINUX_TXT);
    put(&g.path, "greeneye/hidden-dir/.git/notes.txt", LINUX_TXT);

    // Helper-only folders (including with OS metadata alongside docs) for contrast.
    put(&g.path, "greeneye/linux/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/linux/dinput8-chain.ini.example", CHAIN_EXAMPLE);
    put(&g.path, "greeneye/linux-ds/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/linux-ds/dinput8-chain.ini.example", CHAIN_EXAMPLE);
    put(&g.path, "greeneye/linux-ds/.DS_Store", b"meta");

    let rep = found::scan(&dirs, &g, &blank_profile(&[]));

    for path in [
        "greeneye/broken-json",
        "greeneye/missing-dll",
        "greeneye/broken-kiln",
        "greeneye/broken-native",
        "greeneye/nested-broken",
        "greeneye/dll-corrupt",
        "greeneye/dll-readme-name",
        "greeneye/dll-nested",
        "greeneye/dll-proxy",
        "greeneye/lua-only",
        "greeneye/unlock-map-markers",
        "greeneye/empty-mod",
        "greeneye/damaged-empty-subdir",
        "greeneye/os-meta-only",
        "greeneye/doc-prefix-disabled",
        "greeneye/doc-prefix-jsonc",
        "greeneye/doc-prefix-xml",
        "greeneye/doc-prefix-kfc",
        "greeneye/doc-prefix-word",
        "greeneye/real-ini",
        "greeneye/hidden-doc",
        "greeneye/hidden-dir",
    ] {
        let m = require_mod(&rep, path);
        assert_eq!(m.state, FoundState::CannotRun, "{path}: {m:#?}");
        assert!(!m.reason.trim().is_empty(), "{path}: empty reason");
    }

    assert_eq!(require_mod(&rep, "greeneye/dll-greeneye").kind, Some(ModKind::Greeneye));
    let plain = require_mod(&rep, "greeneye/dll-plain");
    assert_eq!((plain.state, plain.fix), (FoundState::Off, Some(FoundFix::Add)));

    assert!(find_mod(&rep, "greeneye/linux").is_none(), "{rep:#?}");
    assert!(find_mod(&rep, "greeneye/linux-ds").is_none(), "{rep:#?}");
    assert_eq!(library::detect(&g.path.join("greeneye/unlock-map-markers")).unwrap().kind, DetectKind::Addon);
    assert_eq!(library::detect(&g.path.join("greeneye/os-meta-only")).unwrap().kind, DetectKind::Unknown);

    // Dropping a helper-only ZIP by itself must still report skipped (not silent empty success).
    let helper_only_zip = t.0.join("helper-only.zip");
    zip_of(
        &[
            ("greeneye/linux/LINUX.txt".into(), LINUX_TXT.to_vec()),
            ("greeneye/linux/dinput8-chain.ini.example".into(), CHAIN_EXAMPLE.to_vec()),
        ],
        &helper_only_zip,
    );
    let imp = library::import(&dirs, &[helper_only_zip], &mut NoProgress).unwrap();
    assert!(imp.imported.is_empty() && imp.existing.is_empty());
    assert_eq!(imp.skipped.len(), 1, "{imp:#?}");

    // A ZIP carrying a valid mod, a helper-only folder, a broken manifest folder AND an empty broken folder must
    // import the valid mod, omit the helper folder, and report both the broken manifest and empty folder in `skipped`.
    let mixed_zip = t.0.join("mixed-valid-helper-broken.zip");
    let mut mixed_entries = wmm_with_linux_helper_entries(true);
    mixed_entries.push(("greeneye/broken/mod.json".into(), b"{not valid json".to_vec()));
    mixed_entries.push(("greeneye/empty-broken/".into(), Vec::new()));
    zip_of(&mixed_entries, &mixed_zip);
    let mixed_dirs = DataDirs::at(t.0.join("data-mixed"));
    let mixed_imp = library::import(&mixed_dirs, &[mixed_zip], &mut NoProgress).unwrap();
    assert_eq!(
        mixed_imp.imported.iter().map(|r| (r.kind, r.id.as_str())).collect::<Vec<_>>(),
        [(ModKind::Greeneye, "unlock-map-markers")],
        "{mixed_imp:#?}"
    );
    assert_eq!(mixed_imp.skipped.len(), 2, "broken manifest and empty folder should be skipped: {mixed_imp:#?}");
    assert!(
        mixed_imp.skipped.iter().any(|s| s.path.replace('\\', "/").ends_with("/greeneye/broken") && s.reason.contains("mod.json")),
        "{mixed_imp:#?}"
    );
    assert!(
        mixed_imp.skipped.iter().any(|s| s.path.replace('\\', "/").ends_with("/greeneye/empty-broken")),
        "{mixed_imp:#?}"
    );
}

#[cfg(unix)]
#[test]
fn symlinks_and_unreadable_entries_inside_helper_folder_fail_closed() {
    use std::os::unix::fs::PermissionsExt;

    let t = tmp("fail-closed");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0, Platform::Proton);

    // A symlink inside a helper-looking folder must fail closed and stay visible.
    put(&g.path, "greeneye/linked-inside/LINUX.txt", LINUX_TXT);
    let outside = t.0.join("outside.txt");
    std::fs::write(&outside, b"outside").unwrap();
    std::os::unix::fs::symlink(&outside, g.path.join("greeneye/linked-inside/link.txt")).unwrap();

    // An unreadable subdirectory inside a helper-looking folder must also fail closed (when not running as root).
    put(&g.path, "greeneye/locked-inside/LINUX.txt", LINUX_TXT);
    let locked = g.path.join("greeneye/locked-inside/sub");
    std::fs::create_dir_all(&locked).unwrap();
    std::fs::set_permissions(&locked, std::fs::Permissions::from_mode(0o000)).unwrap();
    let root_reads = std::fs::read_dir(&locked).is_ok();

    let rep = found::scan(&dirs, &g, &blank_profile(&[]));

    std::fs::set_permissions(&locked, std::fs::Permissions::from_mode(0o755)).unwrap();

    assert_eq!(require_mod(&rep, "greeneye/linked-inside").state, FoundState::CannotRun);
    if !root_reads {
        assert_eq!(require_mod(&rep, "greeneye/locked-inside").state, FoundState::CannotRun);
    }
}

#[test]
fn doctor_reports_no_false_issue_for_helper_only_folders_but_still_flags_real_unlisted_mods() {
    let t = tmp("doctor");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0, Platform::Windows);

    // Import and activate The Worst Map Mod so the active profile has an enabled Greeneye mod with dropins off.
    let zip_path = t.0.join("worst-map-1.3.71.zip");
    zip_of(&wmm_with_linux_helper_entries(true), &zip_path);
    let imported = library::import(&dirs, &[zip_path], &mut NoProgress).unwrap();
    let wmm_ref = imported.imported[0].clone();
    let pid = profile::create(&dirs, "Main", None).unwrap().id;
    let mut prof = profile::get(&dirs, &pid).unwrap();
    prof.dropins = Vec::new();
    prof.dropins_engines = true;
    prof.mods.greeneye = vec![pm(&wmm_ref, true)];
    profile::save(&dirs, &prof).unwrap();
    profile::activate(&dirs, &pid, &g).unwrap();

    let input = ScanInput {
        dirs: &dirs,
        install: &g,
        roots: None,
        install_state: None,
        steam_prefers_system32: None,
    };

    // Baseline healthy install (no helper folder): both full Doctor scan and quick check are clean.
    assert!(doctor::scan(&input).findings.is_empty());
    assert!(doctor::quick::check(&input, Duration::from_secs(5)).findings.is_empty());

    // Place the helper-only folder on disk alongside Kiln's placed mod (including macOS .DS_Store).
    put(&g.path, "greeneye/linux/LINUX.txt", LINUX_TXT);
    put(&g.path, "greeneye/linux/dinput8-chain.ini.example", CHAIN_EXAMPLE);
    put(&g.path, "greeneye/linux/.DS_Store", b"meta");

    // Game-folder scan must also omit the helper folder when macOS metadata sits beside docs.
    assert!(
        find_mod(&found::scan(&dirs, &g, &profile::get(&dirs, &pid).unwrap()), "greeneye/linux").is_none(),
        "greeneye/linux with .DS_Store must stay omitted from found::scan"
    );

    // Full Doctor scan: no unlisted-mods and no false findings; helper files remain on disk.
    let scan = doctor::scan(&input);
    assert!(
        scan.findings.iter().all(|f| f.check != Check::UnlistedMods),
        "helper-only folder must not trigger unlisted-mods: {scan:#?}"
    );
    assert!(scan.findings.is_empty(), "expected clean Doctor scan with only helper folder: {scan:#?}");
    assert!(g.path.join("greeneye/linux/LINUX.txt").is_file());
    assert!(g.path.join("greeneye/linux/dinput8-chain.ini.example").is_file());

    // Quick check before Play: also clean.
    let quick = doctor::quick::check(&input, Duration::from_secs(5));
    assert!(quick.findings.is_empty(), "expected clean quick check: {quick:#?}");

    // With Greeneye's own dbgcore.dll present, outside-loader-greeneye fires, and `onlyThere` must NOT name `linux`.
    put(&g.path, "dbgcore.dll", &build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader 1.2.2"));
    let with_loader = doctor::scan(&input);
    let loader_finding = with_loader
        .findings
        .iter()
        .find(|f| f.id == "outside-loader-greeneye")
        .unwrap_or_else(|| panic!("expected outside-loader-greeneye: {with_loader:#?}"));
    assert_eq!(loader_finding.args.get("onlyThere").map(String::as_str), Some(""));
    assert!(with_loader.findings.iter().all(|f| f.check != Check::UnlistedMods));

    // Replacing greeneye/linux with a genuine unlisted mod named `linux` MUST populate `onlyThere` while dbgcore.dll
    // is present, and MUST trigger Doctor's `unlisted-mods` once dbgcore.dll is removed.
    put(
        &g.path,
        "greeneye/linux/mod.json",
        br#"{"id":"linux","name":"Linux Real Mod","version":"1.0.0","dll":"linux.dll","side":"client","api":2}"#,
    );
    put(&g.path, "greeneye/linux/linux.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    let with_loader_and_real = doctor::scan(&input);
    let loader_with_real = with_loader_and_real
        .findings
        .iter()
        .find(|f| f.id == "outside-loader-greeneye")
        .unwrap_or_else(|| panic!("expected outside-loader-greeneye: {with_loader_and_real:#?}"));
    assert_eq!(loader_with_real.args.get("onlyThere").map(String::as_str), Some("Linux Real Mod"));
    std::fs::remove_file(g.path.join("dbgcore.dll")).unwrap();

    let with_real = doctor::scan(&input);
    let unlisted = with_real
        .findings
        .iter()
        .find(|f| f.check == Check::UnlistedMods)
        .unwrap_or_else(|| panic!("expected unlisted-mods for real linux mod: {with_real:#?}"));
    assert!(unlisted.text.contains("Linux Real Mod"), "{}", unlisted.text);

    // A broken manifest in `greeneye/broken-manifest/` stays diagnosed in `found::scan` as CannotRun with its
    // `mod.json` error (Doctor's `unlisted-mods` intentionally checks only `FoundState::Off` entries).
    put(&g.path, "greeneye/broken-manifest/mod.json", b"{not valid json");
    let broken_found = found::scan(&dirs, &g, &profile::get(&dirs, &pid).unwrap());
    let broken = require_mod(&broken_found, "greeneye/broken-manifest");
    assert_eq!(broken.state, FoundState::CannotRun, "{broken:#?}");
    assert!(broken.reason.contains("mod.json"), "{}", broken.reason);
    std::fs::remove_dir_all(g.path.join("greeneye/broken-manifest")).unwrap();

    // Replacing it with a wrapper folder holding a valid nested mod MUST also trigger `unlisted-mods`.
    std::fs::remove_dir_all(g.path.join("greeneye/linux")).unwrap();
    put(&g.path, "greeneye/linux/LINUX.txt", LINUX_TXT);
    put(
        &g.path,
        "greeneye/linux/nested/mod.json",
        br#"{"id":"nested","name":"Nested Real Mod","version":"1.0.0","dll":"nested.dll","side":"client","api":2}"#,
    );
    put(&g.path, "greeneye/linux/nested/nested.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    let with_nested = doctor::scan(&input);
    let unlisted_nested = with_nested
        .findings
        .iter()
        .find(|f| f.check == Check::UnlistedMods)
        .unwrap_or_else(|| panic!("expected unlisted-mods for nested mod wrapper: {with_nested:#?}"));
    assert!(unlisted_nested.text.contains("linux"), "{}", unlisted_nested.text);
}

#[test]
fn launcher_art_follows_the_scanned_folder_without_importing_it() {
    let t = tmp("launcher-icons");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0, Platform::Proton);
    let profile = blank_profile(&[]);
    let shared = include_bytes!("../../../launcher/src/assets/mod-icons/default-other.png");
    let custom = include_bytes!("../../../launcher/src/assets/mod-icons/default-kiln.png");
    put(&g.path, "greeneye/map/mod.json", br#"{"id":"map","name":"Map","version":"1.0.0","dll":"map.dll","side":"client","api":2}"#);
    put(&g.path, "greeneye/map/map.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    put(&g.path, "greeneye/map/mod-icon.png", shared);
    let icons = || found::launcher_icons(&dirs, &g, &profile);
    assert_eq!(icons()["greeneye/map"], shared);
    put(&g.path, "greeneye/map/launcher-icon.png", custom);
    assert_eq!(icons()["greeneye/map"], custom);
    put(&g.path, "greeneye/map/launcher-icon.png", b"bad");
    assert_eq!(icons()["greeneye/map"], shared);
    put(&g.path, "greeneye/map/mod-icon.png", b"bad");
    assert!(icons().is_empty());
}
