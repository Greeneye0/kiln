//! EML mods as Nexus ships them (the path lists of the 2026-11-10 survey, built by hand with stand-in files), dropped on
//! the launcher (quick::add): what lands in the Library, in the profile, in the game's profile.json and in the game
//! folder. Includes the packages that carry a native DLL next to their EML mod (Auto Loot Plus, the XHL family).
#![cfg(all(unix, feature = "zip"))]

use std::io::Write;

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    static N: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let n = N.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let p = std::env::temp_dir().join(format!("km-eml-packages-{tag}-{}-{n}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}
/// The files of `dir` as a zip (entry names as in the Nexus path list).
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

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, ImportReport};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::profile;
use kiln_manage::task::NoProgress;
use std::path::{Path, PathBuf};

fn game_with_z(t: &Path) -> GameInstall {
    let game = t.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let pfx = t.join("pfx");
    std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
    std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
    GameInstall {
        id: "g-eml".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: Some(pfx), build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Z, source: "manual".into(),
    }
}

// Stand-ins with the markers Kiln classifies by (engines.rs): EML's loader holds EML_LOG_FILE_PATH; Auto Loot Plus's
// and XHL-Core's dinput8.dll are DirectInput8 proxies that read dinput8-chain.ini.
fn eml_dbghelp() -> Vec<u8> { build_test_dll(&["MiniDumpWriteDump"], b"EML_LOG_FILE_PATH") }
fn eml_dinput8() -> Vec<u8> { build_test_dll(&["DirectInput8Create"], b"EML_LOG_FILE_PATH") }
/// A modified EML loader as "Put Away Your Weapon" (Nexus 371) ships it: EML's dbghelp.dll rebuilt with a native layer
/// in mod-loader-runtime (a holster hotkey thread, a PvP patch of isEnemy/isFriend, settings in m182_native.json).
/// Synthetic: the texts the real build carries, in a minimal DLL that is never loaded.
fn modified_eml_dbghelp() -> Vec<u8> {
    build_test_dll(&["MiniDumpWriteDump", "SymInitialize"], b"EML_LOG_FILE_PATH\0FieldSet corrupted (this is a bug)crates\\mod-loader-runtime\\src\\lib.rs\0\
        event crates\\mod-loader-runtime\\src\\native\\holster.rs:376\0m182-holster\0isEnemy(values)isEnemy(pointers)\0Errorm182_native.json")
}
fn alp_dinput8() -> Vec<u8> { build_test_dll(&["DirectInput8Create"], b"auto-loot-plus.log\0dinput8-chain.ini\0[Chain]\0mods\\auto-loot-plus\\config.txt") }
fn xhl_core() -> Vec<u8> { build_test_dll(&["DirectInput8Create"], b"XHL-Native-Plugin-Host.log\0dinput8-chain.ini\0native-plugin.ini") }
/// XHL-Core 2.0.6 (2026-11-02): its log file's name is only in the DLL as UTF-16 text (Windows' wide strings).
fn xhl_core_2x() -> Vec<u8> {
    let mut text = b"dinput8-chain.ini\0native-plugin.ini\0".to_vec();
    for c in "XHL-Native-Plugin-Host.log".encode_utf16() { text.extend_from_slice(&c.to_le_bytes()); }
    build_test_dll(&["DirectInput8Create"], &text)
}
fn xhl_plugin() -> Vec<u8> { build_test_dll(&["XhlPluginEntry"], b"XHL plugin") }

fn eml_mod(root: &Path, dir: &str, id: &str) {
    put(root, &format!("{dir}/mod.json"), format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","capabilities":["patch"]}}"#).as_bytes());
    put(root, &format!("{dir}/src/mod.lua"), b"return {}");
}

/// The archive layouts, one per class.
fn layout(root: &Path, which: &str) {
    match which {
        // Auto Loot Plus 1.1.8 (the main file): its own dinput8.dll + the EML part in mods/auto-loot-plus
        "alp-full" => {
            put(root, "dinput8.dll", &alp_dinput8());
            put(root, "AutoLootPlus-README.txt", b"readme");
            put(root, "licenses/AutoLootPlus-LICENSE.txt", b"MIT");
            put(root, "licenses/DearImGui-LICENSE.txt", b"MIT");
            eml_mod(root, "mods/auto-loot-plus", "auto-loot-plus");
            put(root, "mods/auto-loot-plus/config.txt", b"radius=15");
            put(root, "mods/auto-loot-plus/quest_items.txt", b"x");
            put(root, "mods/auto-loot-plus/src/autosmash_program.lua", b"return {}");
        }
        // Auto Loot Plus Lite: the DLL and its settings file, no EML
        "alp-lite" => {
            put(root, "dinput8.dll", &alp_dinput8());
            put(root, "AutoLootPlus-README.txt", b"readme");
            put(root, "licenses/AutoLootPlus-LICENSE.txt", b"MIT");
            put(root, "mods/auto-loot-plus/config.txt", b"radius=15");
        }
        // XHL-Auto-Loot (and the other XHL mods of 2026-10): EML's dbghelp.dll + a folder that is an EML mod and an
        // XHL-Core plugin at once
        "xhl-hybrid" => {
            put(root, "dbghelp.dll", &eml_dbghelp());
            eml_mod(root, "mods/XHL-Auto-Loot", "XHL-Auto-Loot");
            put(root, "mods/XHL-Auto-Loot/XHL-Auto-Loot.dll", &xhl_plugin());
            put(root, "mods/XHL-Auto-Loot/native-plugin.ini", b"[Plugin]\nDll=XHL-Auto-Loot.dll\n");
            put(root, "mods/XHL-Auto-Loot/config.txt", b"x");
        }
        // older XHL packages: XHL-Core's dinput8.dll in the same archive
        "xhl-hybrid-core" => {
            layout(root, "xhl-hybrid");
            put(root, "dinput8.dll", &xhl_core());
        }
        // XHL-Core alone
        "xhl-core" => put(root, "dinput8.dll", &xhl_core()),
        // XHL-Core 2.0.6: its dinput8.dll alone at the archive's root
        "xhl-core-2x" => put(root, "dinput8.dll", &xhl_core_2x()),
        // an XHL plugin without an EML part (XHL-Vein-Mining 2.x drops dbghelp.dll)
        "xhl-plugin" => {
            put(root, "mods/XHL-Vein-Mining/XHL-Vein-Mining.dll", &xhl_plugin());
            put(root, "mods/XHL-Vein-Mining/native-plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining.dll\n");
            put(root, "mods/XHL-Vein-Mining/config.txt", b"x");
        }
        // XHL-Free-Climbing 2.0.1 and the other XHL mods of 2026-11 ("1.0 Ready"): the plugin, XHL-Core's ini with the
        // mod's settings, and a mod.json that only names the mod (no EML part: no src/mod.lua)
        "xhl-2x" => {
            put(root, "mods/XHL-Free-Climb/XHL-Free-Climb.dll", &xhl_plugin());
            put(root, "mods/XHL-Free-Climb/mod.json", br#"{
  "id": "xhl-free-climb",
  "name": "XHL Free Climbing",
  "version": "2.0.1",
  "capabilities": [],
  "authors": [
    "XHL"
  ],
  "license": "MIT",
  "description": "Climb walls and uneven rock using the configured keyboard or gamepad button."
}
"#);
            put(root, "mods/XHL-Free-Climb/native-plugin.ini", b"[Plugin]\r\nEnabled=1\r\nDll=XHL-Free-Climb.dll\r\n\r\n[Climbing]\r\nHoldKeyVk=71\r\nHoldGamepadButton=R3\r\n");
        }
        // XHL-Max-Stack-65535 and the other pure XHL data mods: dbghelp.dll + mods/<Name>/ with config.txt
        "loader-dbghelp" => {
            put(root, "dbghelp.dll", &eml_dbghelp());
            eml_mod(root, "mods/XHL-Max-Stack-65535", "XHL-Max-Stack-65535");
            put(root, "mods/XHL-Max-Stack-65535/config.txt", b"65535");
        }
        // Hoarder's Helper "EML included", Vietnamese, Map Zoom: both EML proxies (+ eml.json, a licence)
        "loader-both" => {
            put(root, "dbghelp.dll", &eml_dbghelp());
            put(root, "dinput8.dll", &eml_dinput8());
            put(root, "eml.json", br#"{"enable_console":false}"#);
            put(root, "EML_LICENSE_GPL3.txt", b"GPL");
            eml_mod(root, "mods/map_zoom", "map_zoom");
        }
        // dev.21's Hoarder's Helper: the loader renamed dbghelp_<mod>.dll
        "loader-renamed" => {
            put(root, "dbghelp_HoardersHelper.dll", &eml_dbghelp());
            eml_mod(root, "mods/HoardersHelper", "HoardersHelper");
        }
        // mods/<id>/ without a loader (Hoarder's Helper "Mod Only", Zero Cost Build Camera); Minor KR Fixes: "Mods/"
        "mods-folder" => eml_mod(root, "Mods/Minor KR Fixes", "Minor KR Fixes"),
        // the mod folder at the root (Ember, Auto Loot, Max Stack, Chest Slots ...), with its settings file
        "mod-at-root" => {
            eml_mod(root, "quick-stack-range", "quick-stack-range");
            put(root, "quick-stack-range/config.ini", b"[range]\nsmall=32\n");
            put(root, "quick-stack-range/README.md", b"readme");
        }
        // a wrapper folder around mods/<id>/ (Enshrouded VietNamese NEW) or around <id>/ (M182 Fire Aura)
        "nested" => {
            eml_mod(root, "Enshrouded_Tieng_Viet_Update/mods/enshrouded_vi_update8", "enshrouded_vi_update8");
            eml_mod(root, "m182_fire_aura/m182_fire_aura", "m182_fire_aura");
        }
        // "Put Away Your Weapon" (Nexus 371, "Weapon Hostler V1"): a wrapper folder with the modified EML loader, its
        // settings file and the EML mod holster-toggle (Lua part: weapon poses + the pose map the DLL's hotkey reads)
        "holster" => {
            put(root, "Weapon Hostler v1/dbghelp.dll", &modified_eml_dbghelp());
            put(root, "Weapon Hostler v1/m182_native.json", br#"{"enabled":true,"pvp":false,"pvp_friend_checks":false,"holster":true,"holster_key":20}"#);
            put(root, "Weapon Hostler v1/holster-toggle/mod.json",
                br#"{"id":"holster-toggle","name":"Holster Toggle (weapon poses)","version":"1.6.1","capabilities":["patch","export"]}"#);
            put(root, "Weapon Hostler v1/holster-toggle/src/mod.lua", b"io.export('holster/map.json', '{}')");
        }
        _ => panic!("{which}"),
    }
}

fn zip(t: &Tmp, which: &str, name: &str) -> PathBuf {
    let d = t.0.join("pkg").join(name);
    layout(&d, which);
    let z = t.0.join(format!("{name}.zip"));
    zip_of(&d, &z);
    z
}

fn summary(r: &ImportReport) -> String {
    let mut out = Vec::new();
    for x in r.imported.iter().chain(&r.existing) { out.push(format!("+ {}/{}", x.kind.as_str(), x.id)); }
    for s in &r.skipped { out.push(format!("- {}: {}", Path::new(&s.path).file_name().unwrap().to_string_lossy(), s.reason)); }
    for n in &r.notes { out.push(format!("i {}", n.text)); }
    out.join("\n")
}

/// Files of the game folder outside kiln/ and the exe, '/' separated, sorted.
fn tree(dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        for e in std::fs::read_dir(&d).into_iter().flatten().flatten() {
            let p = e.path();
            let rel = p.strip_prefix(dir).unwrap().to_string_lossy().into_owned();
            if rel == "kiln" || rel == "enshrouded.exe" { continue; }
            if p.is_dir() { stack.push(p) } else { out.push(rel) }
        }
    }
    out.sort();
    out
}

/// The lines of one section of kiln/chain.ini or kiln/chain/once.ini (`section` without brackets), comments left out.
fn ini_lines(file: &Path, section: &str) -> Vec<String> {
    let text = std::fs::read_to_string(file).unwrap_or_default();
    let mut on = false;
    text.lines().filter_map(|l| {
        let l = l.trim();
        if l.starts_with('[') { on = l.eq_ignore_ascii_case(&format!("[{section}]")); return None; }
        (on && !l.is_empty() && !l.starts_with(';')).then(|| l.to_string())
    }).collect()
}

struct Dropped {
    _t: Tmp,
    dirs: DataDirs,
    g: GameInstall,
    report: ImportReport,
}

/// A fresh player (no profile yet) drops the package on the launcher window.
fn drop_on_launcher(which: &str, name: &str) -> Dropped {
    let t = tmp(&format!("drop-{which}"));
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let z = zip(&t, which, name);
    let r = kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    println!("=== {which}\n{}", summary(&r.import));
    Dropped { _t: t, dirs, g, report: r.import }
}

impl Dropped {
    fn found(&self) -> Vec<String> {
        let mut v: Vec<String> = self.report.imported.iter().chain(&self.report.existing).map(|x| format!("{}/{}", x.kind.as_str(), x.id)).collect();
        v.sort();
        v
    }
    /// The game's profile.json: `(id, path relative to the game when it is in the game folder, else "library")`.
    fn eml_paths(&self) -> Vec<(String, String)> {
        let f = profile::read_game_profile(&self.g.path).unwrap().expect("profile.json");
        let game = format!("Z:{}", self.g.path.display()).replace('/', "\\");
        f.mods.eml.iter().map(|m| (m.id.clone(), match m.path.strip_prefix(&game) {
            Some(rest) => rest.trim_start_matches('\\').replace('\\', "/"),
            None => { assert!(m.path.contains("\\data\\library\\eml\\"), "{}", m.path); "library".into() }
        })).collect()
    }
    fn natives(&self) -> Vec<String> {
        let f = profile::read_game_profile(&self.g.path).unwrap().expect("profile.json");
        f.mods.native.iter().filter(|m| m.enabled).map(|m| m.id.clone()).collect()
    }
    /// The `[profile]` lines of kiln/chain.ini (the dllmain natives Kiln's proxy chain-loads).
    fn chained(&self) -> Vec<String> {
        ini_lines(&self.g.path.join("kiln/chain.ini"), "profile")
    }
    fn reasons(&self) -> String {
        self.report.skipped.iter().map(|s| s.reason.as_str()).chain(self.report.notes.iter().map(|n| n.text.as_str())).collect::<Vec<_>>().join("\n")
    }
}

const NOT_NEEDED: &str = "EML's own loader is in this package: not needed, Kiln runs EML mods";

/// Auto Loot Plus (Nexus 170, the most downloaded mod that needs EML): its dinput8.dll is the mod. Before dev.24 the
/// Library called it "a dinput8-chain.ini chain loader: not needed" and left it out, and the EML part ran from the
/// Library, where the DLL never finds mods/auto-loot-plus.
#[test]
fn auto_loot_plus_gets_its_dll_and_its_eml_part_in_the_game_folder() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    assert_eq!(d.found(), ["eml/auto-loot-plus", "native/auto-loot-plus"]);
    assert!(!d.reasons().contains("not needed"), "{}", d.reasons());
    assert!(d.report.skipped.is_empty(), "{:?}", d.report.skipped);
    assert!(d.reasons().contains("its package's dinput8.dll reads it from the game's mods folder, so Kiln copies it into the game's mods\\auto-loot-plus folder"), "{}", d.reasons());
    // the DLL: a native mod with the id of the mod folder it reads and the package's name without its version (the
    // same for every version and download of the package), chain-loaded in DllMain like the game loaded it before
    assert_eq!(d.natives(), ["auto-loot-plus"]);
    let lib = library::list(&d.dirs, Some(ModKind::Native)).unwrap();
    assert_eq!(lib[0].name, "AutoLootPlus (dinput8.dll)");
    let native = lib[0].versions[0].folder.clone();
    let man: serde_json::Value = serde_json::from_slice(&std::fs::read(native.join("native.json")).unwrap()).unwrap();
    assert_eq!((man["phase"].as_str(), man["dlls"][0].as_str()), (Some("dllmain"), Some("dinput8.dll")));
    assert_eq!(d.chained().len(), 1, "chain.ini [profile]: {:?}", d.chained());
    assert!(d.chained()[0].to_ascii_lowercase().ends_with("dinput8.dll"), "{:?}", d.chained());
    // the EML part: in <game>/mods/auto-loot-plus, where the DLL reads and writes config.txt, and kiln-eml runs that copy
    assert_eq!(d.eml_paths(), [("auto-loot-plus".to_string(), "mods/auto-loot-plus".to_string())]);
    assert_eq!(tree(&d.g.path), ["mods/auto-loot-plus/.kiln-library.json", "mods/auto-loot-plus/config.txt", "mods/auto-loot-plus/mod.json",
        "mods/auto-loot-plus/quest_items.txt", "mods/auto-loot-plus/src/autosmash_program.lua", "mods/auto-loot-plus/src/mod.lua"]);
}

#[test]
fn auto_loot_plus_lite_gets_its_dll_and_its_settings_in_the_game_folder() {
    let d = drop_on_launcher("alp-lite", "AutoLootPlus Lite 1.1.8");
    assert_eq!(d.found(), ["native/auto-loot-plus"]);
    assert_eq!(d.natives(), ["auto-loot-plus"]);
    assert!(d.report.skipped.is_empty(), "{:?}", d.report.skipped);
    assert_eq!(std::fs::read(d.g.path.join("mods/auto-loot-plus/config.txt")).unwrap(), b"radius=15");
    assert!(d.eml_paths().is_empty(), "settings-only folders are not invented EML mods");
    assert!(!d.reasons().contains("not needed"), "{}", d.reasons());
}

#[test]
fn native_only_settings_are_owned_preserved_and_never_replace_a_manual_folder() {
    let d = drop_on_launcher("alp-lite", "AutoLootPlus Lite");
    let copy = d.g.path.join("mods/auto-loot-plus");
    std::fs::write(copy.join("config.txt"), b"radius=42").unwrap();
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42");
    let mut p = my_mods(&d);
    p.mods.native[0].enabled = false;
    let mut p = profile::save(&d.dirs, &p).unwrap();
    assert!(profile::write_once(&d.dirs, &p.id, &d.g).is_err(), "play-once cannot leave stale native settings in the game");
    profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(!copy.exists());
    p.mods.native[0].enabled = true;
    let mut p = activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42");
    p.mods.native.clear();
    let mut p = activate(&d, &p);
    assert!(!copy.exists());
    put(&copy, "config.txt", b"manual");
    // Restore the imported native selection without granting ownership of the manual replacement.
    let r = &d.report.imported[0];
    p.mods.native.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
    activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"manual");
    assert!(!copy.join(".kiln-library.json").exists());
}

#[test]
fn mixed_native_settings_folders_keep_separate_player_values_across_updates() {
    let t = tmp("mixed-native-settings");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let pkg = t.0.join("Native settings bundle");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    eml_mod(&pkg, "mods/regular", "regular");
    put(&pkg, "mods/First/config.txt", b"first default");
    put(&pkg, "mods/Second/config.txt", b"second default");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[pkg.clone()], false, &mut NoProgress).unwrap();
    assert!(r.import.skipped.is_empty(), "{r:?}");
    assert_eq!(r.import.imported.len(), 2);
    put(&g.path, "mods/First/config.txt", b"first player");
    put(&g.path, "mods/Second/config.txt", b"second player");
    put(&pkg, "mods/First/config.txt", b"new default");
    kiln_manage::quick::add_with(&dirs, &g, &[pkg], false, &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(g.path.join("mods/First/config.txt")).unwrap(), b"first player");
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.native[0].enabled = false;
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!g.path.join("mods/First").exists() && !g.path.join("mods/Second").exists());
    p.mods.native[0].enabled = true;
    profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(std::fs::read(g.path.join("mods/First/config.txt")).unwrap(), b"first player");
    assert_eq!(std::fs::read(g.path.join("mods/Second/config.txt")).unwrap(), b"second player");
}

/// XHL-Auto-Loot and the other XHL mods of 2026-10: one folder is an EML mod and an XHL-Core plugin at once; XHL-Core
/// loads the plugin from <game>/mods/<name>.
#[test]
fn xhl_mods_are_placed_where_xhl_core_finds_their_plugin() {
    for (which, natives) in [("xhl-hybrid", vec![]), ("xhl-hybrid-core", vec!["xhl-core".to_string()])] {
        let d = drop_on_launcher(which, "XHL-Auto-Loot 1.5.0");
        assert_eq!(d.eml_paths(), [("xhl-auto-loot".to_string(), "mods/XHL-Auto-Loot".to_string())], "{which}");
        assert!(tree(&d.g.path).contains(&"mods/XHL-Auto-Loot/XHL-Auto-Loot.dll".to_string()), "{which}: {:?}", tree(&d.g.path));
        assert!(tree(&d.g.path).contains(&"mods/XHL-Auto-Loot/native-plugin.ini".to_string()));
        assert!(d.reasons().contains(NOT_NEEDED), "{which}: EML's dbghelp.dll is still left out: {}", d.reasons());
        assert!(d.reasons().contains("XHL-Core plugin (native-plugin.ini)"), "{}", d.reasons());
        assert_eq!(d.natives(), natives, "{which}: XHL-Core in the package is a native mod");
    }
}

/// XHL's mods since 2026-11 carry a mod.json that names the mod but has no EML part. A player reported "Nothing to add"
/// for them: the folder was taken for a broken EML package. It is an XHL-Core plugin, placed where XHL-Core loads it,
/// with every file it came with (its settings are in native-plugin.ini).
#[test]
fn xhl_2x_mods_with_a_naming_mod_json_are_xhl_core_plugins() {
    let d = drop_on_launcher("xhl-2x", "XHL-Free-Climbing (1.0 Ready) 175 2.0.1 2026-11-02T15-32Z KgLa3UeWT");
    assert_eq!(d.found(), ["xhl/xhl-free-climb"], "{}", d.reasons());
    assert!(d.report.skipped.is_empty(), "{:?}", d.report.skipped);
    assert!(d.natives().is_empty() && d.eml_paths().is_empty() && d.chained().is_empty());
    for f in ["XHL-Free-Climb.dll", "mod.json", "native-plugin.ini"] {
        assert!(d.g.path.join("mods/XHL-Free-Climb").join(f).is_file(), "{f}: {:?}", tree(&d.g.path));
    }
    assert_eq!(std::fs::read(d.g.path.join("mods/XHL-Free-Climb/XHL-Free-Climb.dll")).unwrap(), xhl_plugin());
    assert!(d.reasons().contains("requires XHL-Core") && d.reasons().contains("never loads this plugin DLL itself"), "{}", d.reasons());
}

/// XHL-Core 2.x is XHL-Core: one native mod ("xhl-core") whose next build replaces it, and the host the XHL plugins
/// need. Kiln looked for its markers as 8-bit text only and told players with XHL-Core installed that it was missing.
#[test]
fn xhl_core_2x_is_recognised_with_its_wide_text_markers() {
    let d = drop_on_launcher("xhl-core-2x", "XHL-Core 236 2.0.6 2026-11-02T20-51Z MdXNSV1Ib");
    assert_eq!(d.found(), ["native/xhl-core"], "{}", d.reasons());
    assert_eq!(d.natives(), ["xhl-core"]);
    assert!(kiln_manage::engine_mods::xhl_host(&d.g.path).available, "{}", kiln_manage::engine_mods::xhl_host(&d.g.path).text);
}

/// A chain.ini or profile.json path of a test game on this machine: `Z:\...`, or relative to its kiln folder.
fn host_of(g: &GameInstall, p: &str) -> PathBuf {
    match p.strip_prefix("Z:") {
        Some(rest) => PathBuf::from(rest.replace('\\', "/")),
        None => g.path.join("kiln").join(p.replace('\\', "/")),
    }
}

/// XHL-Core 2.x picks its role in DllMain with `GetModuleHandleW(L"dinput8.dll")`. Chain-loaded under that base name (a
/// Library entry keeps the name the DLL was downloaded with), Wine's loader answered with XHL-Core's own module, so it
/// took the role "primary" and waited for the game to call its own DirectInput8Create, which behind Kiln's proxy never
/// happens: no XHL plugin started (a player's XHL-Native-Plugin-Host.log: "role=primary." and nothing after it). Kiln
/// chain-loads it from a copy under its own name, kiln/chain/<id>/xhl-core.dll: an entry from before Kiln knew XHL-Core
/// 2.x (its old id, and the log XHL-Core wrote next to itself in the Library) as well as a fresh import. Off again, the
/// copy goes and what XHL-Core wrote next to it stays.
#[test]
fn xhl_core_is_chain_loaded_under_its_own_name() {
    let (t, dirs, g) = fresh("xhl-core-name");
    let id = "xhl-core-236-2.0.6-2026-11-02t20-51z-mdxnsv1ib";
    let old = t.0.join("dev23").join(id);
    put(&old, "dinput8.dll", &xhl_core_2x());
    put(&old, "native.json", format!(r#"{{"format":1,"id":"{id}","name":"XHL-Core 236 2.0.6","version":"0.0.0","side":"client",
        "dlls":["dinput8.dll"],"phase":"dllmain"}}"#).as_bytes());
    let r = add(&dirs, &g, &old);
    let entry = r.import.imported[0].clone();
    assert_eq!((entry.kind, entry.id.as_str()), (ModKind::Native, id));
    let lib = library::path_of(&dirs, &entry).unwrap();
    put(&lib, "XHL-Native-Plugin-Host.log", b"[XHL-Native-Host] core: XHL Native Core (role-aware) 2.0.6: role=primary.\r\n");
    profile::activate(&dirs, "my-mods", &g).unwrap();
    let copy = g.path.join("kiln/chain").join(id);
    let log = copy.join("XHL-Native-Plugin-Host.log");
    let chain = || ini_lines(&g.path.join("kiln/chain.ini"), "profile");
    let runs_from_copy = |what: &str| {
        let lines = chain();
        assert_eq!(lines.len(), 1, "{what}: {lines:?}");
        let base = lines[0].rsplit('\\').next().unwrap();
        assert!(!base.eq_ignore_ascii_case("dinput8.dll"), "{what}: chain-loaded as {}", lines[0]);
        assert_eq!(host_of(&g, &lines[0]), copy.join("xhl-core.dll"), "{what}");
        assert_eq!(std::fs::read(copy.join("xhl-core.dll")).unwrap(), xhl_core_2x(), "{what}");
        // kiln-core matches the DLL the proxy loaded with the folder profile.json names and that folder's native.json
        let f = profile::read_game_profile(&g.path).unwrap().unwrap();
        let m = f.mods.native.iter().find(|m| m.id == id).unwrap();
        assert_eq!(host_of(&g, &m.path), copy, "{what}");
        let man: serde_json::Value = serde_json::from_slice(&std::fs::read(copy.join("native.json")).unwrap()).unwrap();
        assert_eq!((man["id"].as_str(), &man["dlls"]), (Some(id), &serde_json::json!(["xhl-core.dll"])), "{what}");
        assert!(kiln_manage::engine_mods::xhl_host(&g.path).available, "{what}");
        assert_eq!(std::fs::read(lib.join("dinput8.dll")).unwrap(), xhl_core_2x(), "{what}: the Library entry is as it was");
    };
    runs_from_copy("an entry from dev.23");
    assert!(!log.exists(), "the log in the Library is not part of the copy");
    // loading late and play-once name the same copy
    let mut p = my_mods_of(&dirs);
    p.late = vec![id.to_string()];
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(ini_lines(&g.path.join("kiln/chain.ini"), "late"), chain());
    p.late.clear();
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    profile::write_once(&dirs, &p.id, &g).unwrap();
    assert_eq!(ini_lines(&g.path.join("kiln/chain/once.ini"), "profile"), chain());
    // XHL-Core writes its log next to the copy; switched off, Kiln's files go and the log stays
    put(&copy, "XHL-Native-Plugin-Host.log", b"role=chained; plugins start at the game's first DirectInput8Create call.\r\n");
    p.mods.native[0].enabled = false;
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(chain().is_empty(), "{:?}", chain());
    assert_eq!(tree(&copy), ["XHL-Native-Plugin-Host.log"]);
    p.mods.native[0].enabled = true;
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    runs_from_copy("switched on again");
    assert!(log.is_file());
    profile::deactivate(&dirs, &g).unwrap();
    assert!(chain().is_empty(), "{:?}", chain());
    assert_eq!(tree(&copy), ["XHL-Native-Plugin-Host.log"]);

    // a fresh import of XHL-Core 2.0.6 (the id xhl-core); its Library file is still dinput8.dll
    let d = drop_on_launcher("xhl-core-2x", "XHL-Core 236 2.0.6 2026-11-02T20-51Z MdXNSV1Ib");
    let dll = d.g.path.join("kiln/chain/xhl-core/xhl-core.dll");
    assert_eq!(d.chained().iter().map(|l| host_of(&d.g, l)).collect::<Vec<_>>(), vec![dll.clone()]);
    assert_eq!(std::fs::read(&dll).unwrap(), xhl_core_2x());
    let lib = library::list(&d.dirs, Some(ModKind::Native)).unwrap();
    assert!(lib[0].versions[0].folder.join("dinput8.dll").is_file());
}

/// Copy mode (no Z: drive): the copy's paths are relative to kiln/ in chain.ini and profile.json alike.
#[test]
fn xhl_core_runs_from_its_copy_in_copy_mode() {
    let (t, dirs, g) = fresh("xhl-core-copy-mode");
    std::fs::remove_file(t.0.join("pfx/dosdevices/z:")).unwrap();
    put(&t.0, "XHL-Core/dinput8.dll", &xhl_core_2x());
    add(&dirs, &g, &t.0.join("XHL-Core/dinput8.dll"));
    assert_eq!(ini_lines(&g.path.join("kiln/chain.ini"), "profile"), ["chain\\xhl-core\\xhl-core.dll"]);
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.native.iter().map(|m| m.path.as_str()).collect::<Vec<_>>(), ["chain/xhl-core"]);
    assert_eq!(std::fs::read(g.path.join("kiln/chain/xhl-core/xhl-core.dll")).unwrap(), xhl_core_2x());
}

/// Play-once runs XHL-Core from its copy too, but never replaces the copy the active profile runs for one start: the
/// next start from Steam would load that build instead of the active profile's.
#[test]
fn play_once_never_replaces_the_active_profiles_xhl_core_copy() {
    let (t, dirs, g) = fresh("xhl-core-once");
    let (a, b) = (xhl_core_build("a", Some((2, 0, 6))), xhl_core_build("b", Some((2, 0, 7))));
    put(&t.0, "a/dinput8.dll", &a);
    put(&t.0, "b/dinput8.dll", &b);
    add(&dirs, &g, &t.0.join("a/dinput8.dll"));
    let copy = g.path.join("kiln/chain/xhl-core/xhl-core.dll");
    assert_eq!(std::fs::read(&copy).unwrap(), a);
    let r = library::import(&dirs, &[t.0.join("b/dinput8.dll")], &mut NoProgress).unwrap();
    let built = &r.imported[0];
    let mut other = profile::create(&dirs, "Other", None).unwrap();
    other.mods.native.push(profile::ProfileMod { id: built.id.clone(), version: built.version.clone(), hash: built.hash.clone(), enabled: true });
    let other = profile::save(&dirs, &other).unwrap();
    let e = profile::write_once(&dirs, &other.id, &g).unwrap_err();
    assert!(e.message.contains("activate this profile"), "{}", e.message);
    assert_eq!(std::fs::read(&copy).unwrap(), a, "the active profile's copy stays");
    // the active profile without XHL-Core: the start runs the other build from the copy, the next activation removes it
    let mut p = my_mods_of(&dirs);
    p.mods.native[0].enabled = false;
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!copy.exists());
    profile::write_once(&dirs, &other.id, &g).unwrap();
    assert_eq!(std::fs::read(&copy).unwrap(), b);
    assert_eq!(ini_lines(&g.path.join("kiln/chain/once.ini"), "profile").iter().map(|l| host_of(&g, l)).collect::<Vec<_>>(), vec![copy.clone()]);
    assert!(ini_lines(&g.path.join("kiln/chain.ini"), "profile").is_empty());
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!copy.exists());
}

fn my_mods_of(dirs: &DataDirs) -> profile::Profile {
    profile::get(dirs, "my-mods").unwrap()
}

#[test]
fn xhl_core_alone_is_native_but_plain_plugins_are_placed_without_being_executed_by_kiln() {
    let d = drop_on_launcher("xhl-core", "XHL-Core");
    assert_eq!(d.found(), ["native/xhl-core"]);
    assert_eq!(d.natives(), ["xhl-core"]);
    assert!(d.reasons().is_empty(), "{}", d.reasons());
    let d = drop_on_launcher("xhl-plugin", "XHL-Vein-Mining");
    assert_eq!(d.found(), ["xhl/xhl-vein-mining"]);
    assert!(d.report.skipped.is_empty(), "{:?}", d.report.skipped);
    assert!(d.natives().is_empty() && d.eml_paths().is_empty() && d.chained().is_empty());
    assert_eq!(std::fs::read(d.g.path.join("mods/XHL-Vein-Mining/XHL-Vein-Mining.dll")).unwrap(), xhl_plugin());
    assert!(d.reasons().contains("requires XHL-Core") && d.reasons().contains("never loads this plugin DLL itself"), "{}", d.reasons());
}

/// The plain EML packages keep running from the Library: no copy in the game folder, the bundled loader left out.
#[test]
fn plain_eml_packages_run_from_the_library() {
    for (which, ids, loader) in [
        ("loader-dbghelp", vec!["xhl-max-stack-65535"], true),
        ("loader-both", vec!["map_zoom"], true),
        ("loader-renamed", vec!["hoardershelper"], true),
        ("mods-folder", vec!["minor-kr-fixes"], false),
        ("mod-at-root", vec!["quick-stack-range"], false),
        ("nested", vec!["enshrouded_vi_update8", "m182_fire_aura"], false),
    ] {
        let d = drop_on_launcher(which, which);
        let want: Vec<(String, String)> = ids.iter().map(|i| (i.to_string(), "library".to_string())).collect();
        assert_eq!(d.eml_paths(), want, "{which}");
        assert!(d.natives().is_empty() && tree(&d.g.path).is_empty(), "{which}: {:?}", tree(&d.g.path));
        assert!(d.report.skipped.is_empty(), "{which}: {:?}", d.report.skipped);
        assert_eq!(d.reasons().contains(NOT_NEEDED), loader, "{which}: {}", d.reasons());
    }
}

/// Player report 2026-11-17 (Spirimtin, Steam Deck): "Put Away Your Weapon" did nothing under Kiln. The Library called
/// its dbghelp.dll "EML's own loader: not needed", but that file is EML rebuilt with the mod's hotkey, which only runs
/// while it is the game's EML loader. Now the import leaves it out with what it is and what does not run, and the EML
/// mod beside it carries that in its Library record, the launcher's row and the game's profile (kiln-eml's log).
#[test]
fn a_modified_eml_loader_is_never_not_needed_and_its_mod_says_which_part_runs() {
    let d = drop_on_launcher("holster", "Weapon Hostler V1 371 1 2026-11-17T11-52Z 5HptWL6CH");
    assert_eq!(d.found(), ["eml/holster-toggle"]);
    assert!(!d.reasons().contains("not needed"), "{}", d.reasons());
    assert_eq!(d.report.skipped.len(), 1, "{:?}", d.report.skipped);
    let s = &d.report.skipped[0];
    assert!(s.path.ends_with("dbghelp.dll"), "{s:?}");
    assert!(s.reason.starts_with("dbghelp.dll is a modified EML loader with code of its own (a weapon holster hotkey and a \
        PvP patch of the game's faction checks; settings in m182_native.json). Kiln runs the EML mods of this package, but not \
        that code: it runs only when this file is the game's EML loader in place of Kiln's EML support"), "{}", s.reason);
    // the mod: in the Library with what of it does not run, and so in the game's profile for kiln-eml
    let lib = library::list(&d.dirs, Some(ModKind::Eml)).unwrap();
    let part = lib[0].versions[0].loader_part.clone().expect("the record says which part does not run");
    assert!(part.starts_with("part of this mod is in dbghelp.dll, a modified EML loader with code of its own (a weapon holster \
        hotkey"), "{part}");
    let f = profile::read_game_profile(&d.g.path).unwrap().expect("profile.json");
    assert_eq!(f.eml_partial.get("holster-toggle"), Some(&part));
    // its Lua part runs from the Library like any EML mod's; nothing of the package lands in the game folder
    assert_eq!(d.eml_paths(), [("holster-toggle".to_string(), "library".to_string())]);
    assert!(d.natives().is_empty() && d.chained().is_empty() && tree(&d.g.path).is_empty(), "{:?}", tree(&d.g.path));
    // switched off, the profile says nothing about it
    let mut p = my_mods(&d);
    p.mods.eml[0].enabled = false;
    activate(&d, &p);
    assert!(profile::read_game_profile(&d.g.path).unwrap().unwrap().eml_partial.is_empty());
}

/// Imported before the Library knew modified EML loaders (29.14): the same archive dropped again teaches the record.
#[test]
fn an_older_holster_import_learns_which_part_runs_from_the_same_archive() {
    let d = drop_on_launcher("holster", "Weapon Hostler V1");
    let lib = library::list(&d.dirs, Some(ModKind::Eml)).unwrap();
    let rec_path = PathBuf::from(format!("{}.json", lib[0].versions[0].folder.display()));
    let mut rec: serde_json::Value = serde_json::from_slice(&std::fs::read(&rec_path).unwrap()).unwrap();
    assert!(rec["loaderPart"].is_string(), "{rec}");
    rec.as_object_mut().unwrap().remove("loaderPart");
    std::fs::write(&rec_path, serde_json::to_vec(&rec).unwrap()).unwrap();
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert!(profile::read_game_profile(&d.g.path).unwrap().unwrap().eml_partial.is_empty());
    let pkg = d._t.0.join("again");
    layout(&pkg, "holster");
    std::fs::create_dir_all(d._t.0.join("again-zip")).unwrap();
    let z = d._t.0.join("again-zip/Weapon Hostler V1.zip");
    zip_of(&pkg, &z);
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[z], false, &mut NoProgress).unwrap();
    assert_eq!(r.import.existing.len(), 1, "{:?}", r.import);
    let rec: serde_json::Value = serde_json::from_slice(&std::fs::read(&rec_path).unwrap()).unwrap();
    assert!(rec["loaderPart"].as_str().is_some_and(|p| p.contains("dbghelp.dll")), "{rec}");
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert!(profile::read_game_profile(&d.g.path).unwrap().unwrap().eml_partial.contains_key("holster-toggle"));
}

fn my_mods(d: &Dropped) -> profile::Profile {
    profile::get(&d.dirs, "my-mods").unwrap()
}

fn activate(d: &Dropped, p: &profile::Profile) -> profile::Profile {
    let saved = profile::save(&d.dirs, p).unwrap();
    profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    saved
}

/// The DLL writes its settings into the copy (Auto Loot Plus's F8 menu saves mods/auto-loot-plus/config.txt): an update
/// of the mod keeps them, switching the mod off keeps them aside and removes the copy, switching it on brings them back.
#[test]
fn the_dlls_settings_survive_updates_and_switching_off() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    std::fs::write(copy.join("config.txt"), b"radius=42").unwrap();
    std::fs::write(copy.join("ignored_items.txt"), b"twig").unwrap();
    // activating again keeps the copy as it is
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42");
    // 1.1.9: new Lua and a new default config
    let t = tmp("alp-119");
    let pkg = t.0.join("pkg");
    layout(&pkg, "alp-full");
    put(&pkg, "mods/auto-loot-plus/mod.json", br#"{"id":"auto-loot-plus","name":"Auto Loot Plus","version":"1.1.9","capabilities":["patch"]}"#);
    put(&pkg, "mods/auto-loot-plus/src/mod.lua", b"-- 1.1.9\nreturn {}");
    put(&pkg, "mods/auto-loot-plus/config.txt", b"radius=15\nnewKey=1");
    let z = t.0.join("AutoLootPlus 1.1.9.zip");
    zip_of(&pkg, &z);
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[z], false, &mut NoProgress).unwrap();
    assert!(r.applied, "{r:?}");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 1.1.9\nreturn {}", "the new version is placed");
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42", "the player's settings stay");
    assert_eq!(std::fs::read(copy.join("ignored_items.txt")).unwrap(), b"twig");
    // switched off: the copy goes (the DLL no longer finds a mod the profile does not run), its settings wait
    let mut p = my_mods(&d);
    p.mods.eml.iter_mut().for_each(|m| m.enabled = false);
    let mut p = activate(&d, &p);
    assert!(!copy.exists());
    // switched on again: the settings come back
    p.mods.eml.iter_mut().for_each(|m| m.enabled = true);
    let mut p = activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 1.1.9\nreturn {}");
    assert!(!d.g.path.join("kiln/state/placed-settings/eml/auto-loot-plus").exists());
    // gone from the profile: the copy goes
    p.mods.eml.clear();
    activate(&d, &p);
    assert!(!copy.exists() && tree(&d.g.path).is_empty(), "{:?}", tree(&d.g.path));
}

/// A player who installed the mod by hand (mods/auto-loot-plus without Kiln's marker) keeps that folder: Kiln never
/// writes into it, and the profile's entry names it, so kiln-eml runs it once.
#[test]
fn a_hand_installed_folder_is_the_players() {
    let t = tmp("by-hand");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    eml_mod(&g.path, "mods/auto-loot-plus", "auto-loot-plus");
    put(&g.path, "mods/auto-loot-plus/config.txt", b"by hand");
    let z = zip(&t, "alp-full", "AutoLootPlus 1.1.8");
    kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    assert!(kiln_manage::engine_mods::marker(&g.path.join("mods/auto-loot-plus")).is_none());
    assert_eq!(std::fs::read(g.path.join("mods/auto-loot-plus/config.txt")).unwrap(), b"by hand");
    let p = profile::get(&dirs, "my-mods").unwrap();
    let rep = kiln_manage::engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!(rep.own, ["eml:auto-loot-plus"]);
}

/// A profile entry the player's own folder serves is said once per activation, in plain words, as a note and not as a
/// kept copy: the game uses that folder, Kiln places nothing beside it.
#[test]
fn an_entry_the_players_own_folder_serves_is_a_plain_note() {
    let t = tmp("own-note");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    eml_mod(&g.path, "mods/auto-loot-plus", "auto-loot-plus");
    let z = zip(&t, "alp-full", "AutoLootPlus 1.1.8");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    let a = r.activation.expect("activated");
    let own = g.path.join("mods/auto-loot-plus");
    assert!(a.warnings.iter().any(|w| w.contains(&format!("the game uses your own folder {}", own.display()))), "{a:?}");
    assert!(a.retained.is_empty(), "{a:?}");
}

/// EML's own dbghelp.dll in the game folder (Windows loads it): every EML mod of the profile is in mods/ for it, the
/// game-folder ones under their folder name, and the launcher says all of them run under it.
#[test]
fn with_emls_own_loader_installed_every_mod_is_in_its_folder() {
    let t = tmp("own-loader");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    put(&g.path, "dbghelp.dll", &eml_dbghelp());
    let zips = [zip(&t, "xhl-hybrid", "XHL-Auto-Loot"), zip(&t, "loader-dbghelp", "XHL-Max-Stack"), zip(&t, "alp-full", "AutoLootPlus 1.1.8")];
    let r = kiln_manage::quick::add_with(&dirs, &g, &zips, false, &mut NoProgress).unwrap();
    assert!(r.applied, "{r:?}");
    let files = tree(&g.path);
    for f in ["mods/XHL-Auto-Loot/.kiln-library.json", "mods/xhl-max-stack-65535/.kiln-library.json", "mods/auto-loot-plus/.kiln-library.json"] {
        assert!(files.contains(&f.to_string()), "{f}: {files:?}");
    }
    let a = r.activation.expect("activated");
    let note = a.own_loaders.iter().find(|n| n.loader.kind == ModKind::Eml).expect("EML's own loader note");
    assert_eq!(note.copied.len(), 3, "{note:?}");
    assert!(note.not_copied.is_empty(), "{note:?}");
    // the loader goes: the plain mod's copy goes too (kiln-eml runs it from the Library), the game-folder ones stay
    std::fs::remove_file(g.path.join("dbghelp.dll")).unwrap();
    profile::activate(&dirs, "my-mods", &g).unwrap();
    let files = tree(&g.path);
    assert!(!files.iter().any(|f| f.starts_with("mods/xhl-max-stack-65535/")), "{files:?}");
    assert!(files.contains(&"mods/XHL-Auto-Loot/native-plugin.ini".to_string()) && files.contains(&"mods/auto-loot-plus/mod.json".to_string()));
}

/// A Library entry imported by an older Kiln (no gameFolder in its record) is placed in the game folder at the next
/// activation, from the native entry Kiln made of its package's DLL (named after the package's `mods` folders: since
/// 0.2.0-dev.33.18, so a player adds nothing again), and its record learns the folder when the same archive is dropped
/// again.
#[test]
fn an_older_import_learns_its_game_folder_from_the_same_archive() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let lib = library::list(&d.dirs, Some(ModKind::Eml)).unwrap();
    let rec_path = PathBuf::from(format!("{}.json", lib[0].versions[0].folder.display()));
    let mut rec: serde_json::Value = serde_json::from_slice(&std::fs::read(&rec_path).unwrap()).unwrap();
    assert_eq!(rec["gameFolder"], "auto-loot-plus");
    rec.as_object_mut().unwrap().remove("gameFolder");
    std::fs::write(&rec_path, serde_json::to_vec(&rec).unwrap()).unwrap();
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert_eq!(d.eml_paths()[0].1, "mods/auto-loot-plus", "the package's dinput8.dll entry names the folder");
    let read = || serde_json::from_slice::<serde_json::Value>(&std::fs::read(&rec_path).unwrap()).unwrap();
    assert!(read().get("gameFolder").is_none(), "the record is not rewritten at activation");
    let pkg = d._t.0.join("again");
    layout(&pkg, "alp-full");
    std::fs::create_dir_all(d._t.0.join("again-zip")).unwrap();
    let z = d._t.0.join("again-zip/AutoLootPlus 1.1.8.zip");
    zip_of(&pkg, &z);
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[z], false, &mut NoProgress).unwrap();
    assert_eq!(r.import.existing.len(), 2, "{:?}", r.import);
    assert_eq!(read()["gameFolder"], "auto-loot-plus");
    profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert_eq!(d.eml_paths()[0].1, "mods/auto-loot-plus");
}

#[test]
fn native_bundle_companions_and_chain_targets_stay_with_the_proxy() {
    let t = tmp("native-companions");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let pkg = t.0.join("pkg/Wrapper");
    layout(&pkg, "alp-full");
    put(&pkg, "dbghelp_mod.dll", &eml_dbghelp());
    put(&pkg, "helper.dll", &build_test_dll(&["Helper"], b"dependency"));
    put(&pkg, "extra/other.dll", &build_test_dll(&["Other"], b"chain target"));
    put(&pkg, "native-config.ini", b"on=1");
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nextra/other.dll\ndbghelp_mod.dll\n");
    let z = t.0.join("Native companions.zip");
    zip_of(&t.0.join("pkg"), &z);
    let r = kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    let natives = library::list(&dirs, Some(ModKind::Native)).unwrap();
    assert_eq!(natives.len(), 1, "helpers must not become independent mods: {r:?}");
    let folder = &natives[0].versions[0].folder;
    for f in ["dinput8.dll", "helper.dll", "native-config.ini", "dinput8-chain.ini", "extra/other.dll"] {
        assert!(folder.join(f).is_file(), "missing companion {f}: {r:?}");
    }
    assert!(!folder.join("dbghelp_mod.dll").exists(), "the redundant EML loader stays skipped");
    assert!(!folder.join("mods").exists(), "the EML part is a separate Library mod");
    let man = kiln_manage::manifest::read_native(folder).unwrap();
    assert_eq!(man.dlls, ["dinput8.dll", "extra/other.dll"], "the package chain is translated, not discarded");
    assert_eq!(r.import.imported.len(), 2, "{r:?}");
    let chain = std::fs::read_to_string(g.path.join("kiln/chain.ini")).unwrap();
    assert!(chain.contains("extra\\other.dll"), "{chain}");
}

#[test]
fn a_native_only_package_translates_its_chain_without_touching_the_players_chain() {
    let t = tmp("native-only-chain");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    put(&g.path, "dinput8-chain.ini", b"; player's chain\n");
    let pkg = t.0.join("Native bundle");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    put(&pkg, "extra/other.dll", &build_test_dll(&["Other"], b"chain target"));
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nextra/other.dll\n../outside.dll\n");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[pkg], false, &mut NoProgress).unwrap();
    let lib = library::list(&dirs, Some(ModKind::Native)).unwrap();
    assert_eq!(lib.len(), 1, "{r:?}");
    let man = kiln_manage::manifest::read_native(&lib[0].versions[0].folder).unwrap();
    assert_eq!(man.dlls, ["dinput8.dll", "extra/other.dll"]);
    assert_eq!(std::fs::read(g.path.join("dinput8-chain.ini")).unwrap(), b"; player's chain\n");
    assert!(r.import.skipped.iter().any(|s| s.reason.contains("unsafe DLL path")), "{r:?}");
}

#[test]
fn changed_code_is_kept_aside_never_taken_for_native_settings() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    std::fs::write(copy.join("src/mod.lua"), b"-- player's code").unwrap();
    let mut p = my_mods(&d);
    p.mods.eml.clear();
    activate(&d, &p);
    // the copy goes with its mod; the player's file is kept aside as code, not as a setting that goes back
    assert!(!copy.exists());
    let kept = d.g.path.join("kiln/kept-mod-files/eml/auto-loot-plus/src/mod.lua.kept-1");
    assert_eq!(std::fs::read(kept).unwrap(), b"-- player's code");
}

/// The `retained` list of an activation as the launcher reads it (`path`, `reason`, `mayRun`): the copies that may
/// still run.
fn retained_of(a: &profile::Activation) -> Vec<(PathBuf, String)> {
    let v = serde_json::to_value(a).unwrap();
    v["retained"].as_array().into_iter().flatten().filter(|r| r["mayRun"] == true)
        .map(|r| (PathBuf::from(r["path"].as_str().unwrap()), r["reason"].as_str().unwrap_or_default().to_string())).collect()
}

fn retains(a: &profile::Activation, copy: &Path) -> bool {
    retained_of(a).iter().any(|(path, why)| path == copy && !why.is_empty())
}

/// A placed copy that activation may neither remove nor update (code the player added) stays where the mod's own loader (XHL-Core, the
/// package's DLL, EML's loader) still runs it. Every activation path reports it with its reason and that it may still
/// run, as deactivate and uninstall do; before, only `PlaceReport::changed` named it, and nothing read that. A file of
/// Kiln's that the player changed holds nothing back (KR-8NA2): it is kept aside and the copy is updated or removed.
#[test]
fn copies_activation_has_to_keep_are_reported_as_retained_by_every_activation_path() {
    // switched off in the profile: the player added code (a DLL beside the plugin; an edit of its native-plugin.ini is
    // the mod's settings, not code)
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "Helper.dll", &xhl_plugin());
    let mut p = my_mods(&d);
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert_eq!(std::fs::read(copy.join("XHL-Vein-Mining.dll")).unwrap(), xhl_plugin(), "the copy stays");
    assert!(retains(&a, &copy), "switched off: {}", serde_json::to_string(&a).unwrap());
    // the automatic re-apply after a profile edit (profile::refresh_active: the launcher's profile_save, Play)
    let mut p = my_mods(&d);
    p.name = "edited".into();
    profile::save(&d.dirs, &p).unwrap();
    let a = profile::refresh_active(&d.dirs, &d.g).unwrap().expect("re-applied");
    assert!(retains(&a, &copy), "re-apply: {}", serde_json::to_string(&a).unwrap());

    // updated: the player's build of the DLL is kept aside and the new version goes in
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "XHL-Vein-Mining.dll", b"the player's own build");
    let update = d._t.0.join("update");
    layout(&update, "xhl-plugin");
    put(&update, "mods/XHL-Vein-Mining/new-data.bin", b"new data");
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[update], false, &mut NoProgress).unwrap();
    assert!(copy.join("new-data.bin").exists(), "the new version is placed");
    assert_eq!(std::fs::read(d.g.path.join("kiln/kept-mod-files/xhl/xhl-vein-mining/XHL-Vein-Mining.dll.kept-1")).unwrap(),
        b"the player's own build");
    let a = r.activation.expect("applied");
    assert!(retained_of(&a).is_empty() && a.kept_files.iter().any(|s| s.contains("XHL-Vein-Mining.dll")), "update: {a:?}");

    // an EML mod placed for EML's own loader whose code the player edited, then removed from the profile
    let t = tmp("own-loader-retained");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    put(&g.path, "dbghelp.dll", &eml_dbghelp());
    kiln_manage::quick::add_with(&dirs, &g, &[zip(&t, "loader-dbghelp", "XHL-Max-Stack")], false, &mut NoProgress).unwrap();
    let copy = g.path.join("mods/xhl-max-stack-65535");
    put(&copy, "src/mod.lua", b"-- the player's code");
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.eml.clear();
    let p = profile::save(&dirs, &p).unwrap();
    let a = profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!copy.exists() && retained_of(&a).is_empty(), "own loader: {a:?}");
    assert_eq!(std::fs::read(g.path.join("kiln/kept-mod-files/eml/xhl-max-stack-65535/src/mod.lua.kept-1")).unwrap(),
        b"-- the player's code");
}

/// The reason of the copy at `copy` in an activation's `retained`.
fn reason_for(a: &profile::Activation, copy: &Path) -> String {
    retained_of(a).into_iter().find(|(p, _)| p == copy).map(|(_, r)| r).unwrap_or_else(|| panic!("{} not retained: {a:?}", copy.display()))
}

/// Each kept copy says what may still run, without promising it does (the copy's own files decide that): an enabled
/// mod's changed copy stays and its loader may use it, an update names the copy that stayed instead of the requested
/// one, a switched-off mod may still be loaded from there.
#[test]
fn retained_copies_say_what_still_runs() {
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "Helper.dll", &xhl_plugin());
    let a = profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
    assert!(reason_for(&a, &copy).contains("It is on in the profile; this changed copy stays as it is, and its loader may still use it"), "{a:?}");
    assert!(!reason_for(&a, &copy).contains("is what runs"), "no promise that it runs: {a:?}");
    let update = d._t.0.join("update");
    layout(&update, "xhl-plugin");
    put(&update, "mods/XHL-Vein-Mining/new-data.bin", b"new data");
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[update], false, &mut NoProgress).unwrap();
    let a = r.activation.expect("applied");
    let reason = reason_for(&a, &copy);
    assert!(reason.contains("not the requested version") || reason.contains("not the profile's build of version"), "{a:?}");
    assert!(reason.contains("its loader may still use it") && !reason.contains("keeps running"), "{a:?}");
    let mut p = my_mods(&d);
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(reason_for(&a, &copy).contains("It is off in the profile, but its own loader may still load it"), "{a:?}");
}

/// A placed copy the player changed after the last activation is reported when Play reconciles the fixed folders, also
/// with the profile unchanged; and what a re-apply before the start kept is not lost when the start then fails.
#[test]
fn play_reports_what_the_game_folder_holds_even_when_the_start_fails() {
    use kiln_manage::launch::{LaunchMode, LaunchRequest};
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    let req = LaunchRequest { mode: LaunchMode::Profile, profile_id: None, skip_backup: true, unverified_build: None };
    put(&copy, "Helper.dll", &xhl_plugin());
    let r = kiln_manage::launch::play_with(&d.dirs, &d.g, &req, Some(&[]), &|_| Ok(())).unwrap();
    let a = r.activation.expect("Play reports the kept copy of an unchanged profile");
    assert!(retains(&a, &copy), "{a:?}");
    let mut p = my_mods(&d);
    p.mods.xhl[0].enabled = false;
    profile::save(&d.dirs, &p).unwrap();
    let e = kiln_manage::launch::play_with(&d.dirs, &d.g, &req, Some(&[]), &|_| Err(kiln_manage::Error::invalid("no desktop"))).unwrap_err();
    let a: profile::Activation = serde_json::from_value(e.detail.clone().unwrap_or_default()["activation"].clone())
        .unwrap_or_else(|x| panic!("the error carries the activation: {e:?}: {x}"));
    assert!(retains(&a, &copy), "{a:?}");
}

/// Auto Loot Plus Lite, then the full package (the same native id by design): in one activation Lite's settings copy
/// leaves mods/auto-loot-plus and the full package's EML part takes the folder, so the profile never names a missing one.
#[test]
fn lite_then_full_leaves_the_eml_part_in_place_after_one_activation() {
    let d = drop_on_launcher("alp-lite", "AutoLootPlus Lite 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    assert!(copy.join("config.txt").is_file());
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[zip(&d._t, "alp-full", "AutoLootPlus 1.1.8")], false, &mut NoProgress).unwrap();
    assert!(r.applied, "{r:?}");
    assert!(copy.join("mod.json").is_file(), "the EML part is placed: {:?}", tree(&d.g.path));
    assert_eq!(kiln_manage::engine_mods::marker(&copy).map(|m| m.kind), Some(ModKind::Eml));
}

/// A settings stash Kiln cannot read (a link where kiln/state/placed-settings/<kind>/<id> was) leaves the mod with its
/// own settings and a note; tidying the stash afterwards does not undo the activation.
#[test]
fn an_unreadable_settings_stash_never_fails_the_activation() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    put(&copy, "config.txt", b"radius=42");
    let mut p = my_mods(&d);
    p.mods.eml[0].enabled = false;
    let mut p = activate(&d, &p);
    let stash = d.g.path.join("kiln/state/placed-settings/eml/auto-loot-plus");
    let elsewhere = d._t.0.join("elsewhere");
    std::fs::rename(&stash, &elsewhere).unwrap();
    std::os::unix::fs::symlink(&elsewhere, &stash).unwrap();
    p.mods.eml[0].enabled = true;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g);
    assert!(a.is_ok(), "{:?}", a.err());
    assert!(a.unwrap().warnings.iter().any(|w| w.contains("cannot be read")));
    assert_eq!(std::fs::read(elsewhere.join("config.txt")).unwrap(), b"radius=42", "the stash is left as it is");
}

/// A log or data file the plugin wrote beside itself is the player's, like its settings: it does not freeze the copy as
/// "changed code". Switched off, the copy goes and the file is kept under kiln/; switched on or updated, it comes back.
/// A new DLL in the folder is code: that copy is retained and reported.
#[test]
fn files_a_plugin_writes_beside_itself_are_kept_without_freezing_the_copy() {
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "XHL-Vein-Mining.log", b"written by the plugin");
    put(&copy, "cache/state.dat", b"\x01\x02");
    // an update carries them into the new version
    let update = d._t.0.join("update");
    layout(&update, "xhl-plugin");
    put(&update, "mods/XHL-Vein-Mining/new-data.bin", b"new data");
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[update], false, &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(copy.join("new-data.bin")).unwrap(), b"new data", "the new version is placed: {r:?}");
    assert_eq!(std::fs::read(copy.join("XHL-Vein-Mining.log")).unwrap(), b"written by the plugin");
    assert_eq!(std::fs::read(copy.join("cache/state.dat")).unwrap(), b"\x01\x02");
    // switched off: the copy goes, the files wait under kiln/
    let mut p = my_mods(&d);
    p.mods.xhl[0].enabled = false;
    let mut p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(!copy.exists(), "{a:?}");
    assert!(retained_of(&a).is_empty(), "{a:?}");
    assert!(a.kept_files.iter().any(|s| s.contains("XHL-Vein-Mining.log")), "{a:?}");
    // on again: they come back
    p.mods.xhl[0].enabled = true;
    let p = activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("XHL-Vein-Mining.log")).unwrap(), b"written by the plugin");
    assert_eq!(std::fs::read(copy.join("cache/state.dat")).unwrap(), b"\x01\x02");
    // a DLL the player added is code: the copy stays and is reported
    put(&copy, "Extra.dll", &xhl_plugin());
    let mut p = p;
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(copy.join("Extra.dll").is_file());
    assert!(retains(&a, &copy), "{a:?}");
}

/// A settings file Kiln cannot carry (over 16 MiB, or a name Windows would change) keeps its copy as it is, like changed
/// code: activation and Play go on and say so, instead of failing for every mod of the profile.
#[test]
fn a_settings_file_kiln_cannot_carry_keeps_the_copy_without_failing_activation_or_play() {
    use kiln_manage::launch::{LaunchMode, LaunchRequest};
    for (name, update) in [("huge.txt", false), ("odd:name.txt", false), ("huge.txt", true)] {
        let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
        let copy = d.g.path.join("mods/auto-loot-plus");
        let bytes = if name == "huge.txt" { vec![b'x'; 16 * 1024 * 1024 + 1] } else { b"x".to_vec() };
        put(&copy, name, &bytes);
        let a = if update {
            let pkg = d._t.0.join("update");
            layout(&pkg, "alp-full");
            put(&pkg, "mods/auto-loot-plus/src/mod.lua", b"-- 1.1.9\nreturn {}");
            let z = d._t.0.join("AutoLootPlus 1.1.9.zip");
            zip_of(&pkg, &z);
            let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[z], false, &mut NoProgress);
            assert!(r.is_ok(), "{name}, update: {:?}", r.err());
            r.unwrap().activation.expect("applied")
        } else {
            let mut p = my_mods(&d);
            p.mods.eml[0].enabled = false;
            profile::save(&d.dirs, &p).unwrap();
            // Play applies the edited profile first
            let req = LaunchRequest { mode: LaunchMode::Profile, profile_id: None, skip_backup: true, unverified_build: None };
            let r = kiln_manage::launch::play_with(&d.dirs, &d.g, &req, Some(&[]), &|_| Ok(()));
            assert!(r.is_ok(), "{name}: Play: {:?}", r.err());
            assert!(!profile::read_game_profile(&d.g.path).unwrap().unwrap().mods.eml[0].enabled, "profile.json is the saved profile");
            profile::activate(&d.dirs, "my-mods", &d.g).unwrap()
        };
        assert_eq!(std::fs::read(copy.join(name)).unwrap(), bytes, "{name}");
        assert!(retains(&a, &copy), "{name}, update {update}: {a:?}");
    }
}

/// A copy whose receipt has no game-folder flag (placed by dev.23 for EML's own loader, or before the Library record
/// learned the folder) is cleaned like any own-loader copy: the files the mod wrote go to kiln/kept-mod-files, and the
/// activation says they go back when the mod is placed again. Placed again as a game-folder copy, they do.
#[test]
fn files_kept_from_an_unflagged_copy_come_back_to_its_game_folder_copy() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    let file = d.g.path.join("kiln/state/library-placements.json");
    let mut receipts: serde_json::Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
    for r in receipts.as_array_mut().unwrap() { r.as_object_mut().unwrap().remove("game_folder"); }
    std::fs::write(&file, serde_json::to_vec(&receipts).unwrap()).unwrap();
    put(&copy, "config.txt", b"radius=42");
    let mut p = my_mods(&d);
    p.mods.eml[0].enabled = false;
    let mut p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(!copy.exists(), "{a:?}");
    assert!(a.kept_files.iter().any(|s| s.contains("they go back when the mod is placed again")), "{a:?}");
    p.mods.eml[0].enabled = true;
    activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radius=42");
    assert!(!d.g.path.join("kiln/kept-mod-files").exists(), "only what went back left the kept folder");
}

#[test]
fn direct_mod_folders_and_archive_roots_keep_their_data() {
    let t = tmp("direct");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let direct = t.0.join("Direct Mod");
    eml_mod(&direct, ".", "Direct Mod");
    put(&direct, "data/values.json", b"[1,2]");
    let root_zip = t.0.join("Root mod.zip");
    zip_of(&direct, &root_zip);
    let r = kiln_manage::quick::add_with(&dirs, &g, &[direct, root_zip], false, &mut NoProgress).unwrap();
    assert_eq!((r.import.imported.len(), r.import.existing.len()), (1, 1), "{r:?}");
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.eml.len(), 1);
    let lib = library::list(&dirs, Some(ModKind::Eml)).unwrap();
    assert!(lib[0].versions[0].folder.join("data/values.json").is_file());
}

#[test]
fn a_manual_copy_under_another_name_is_the_actual_profile_path() {
    let t = tmp("manual-other-name");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    eml_mod(&g.path, "mods/My Auto Loot", "auto-loot-plus");
    let z = zip(&t, "alp-full", "AutoLootPlus");
    kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    assert!(!g.path.join("mods/auto-loot-plus").exists(), "do not make a duplicate");
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert!(f.mods.eml[0].path.ends_with("mods\\My Auto Loot"), "{f:?}");
}

#[test]
fn game_folder_cleanup_uses_native_receipts_without_adopting_player_settings() {
    for which in ["alp-full", "alp-lite"] {
        for edited in [false, true] {
            let d = drop_on_launcher(which, "Cleanup package");
            let copy = d.g.path.join("mods/auto-loot-plus");
            if edited { put(&copy, "config.txt", b"player setting"); }
            let report = profile::deactivate_report(&d.dirs, &d.g).unwrap();
            if edited {
                assert!(report.retained.iter().any(|r| r.path == copy && r.may_run), "{which}: {report:?}");
                assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"player setting");
                let again = kiln_manage::engine_mods::unplace(&d.dirs, &d.g.path).unwrap();
                assert!(again.retained.iter().any(|r| r.path == copy));
            } else {
                assert!(report.removed.contains(&copy), "{which}: {report:?}");
                assert!(!copy.exists());
            }
        }
    }
}

#[test]
fn native_game_settings_never_discard_earlier_stashed_values_or_unrestored_files() {
    for (which, kind, folder) in [("alp-full", ModKind::Eml, "auto-loot-plus"),
                                  ("alp-lite", ModKind::Native, "auto-loot-plus"),
                                  ("xhl-plugin", ModKind::Xhl, "XHL-Vein-Mining")] {
        let d = drop_on_launcher(which, "Stash package");
        let mut p = my_mods(&d);
        let id = p.mods.list(kind)[0].id.clone();
        let stash = d.g.path.join("kiln/state/placed-settings").join(kind.as_str()).join(&id);
        let stash = if kind == ModKind::Native { stash.join("auto-loot-plus") } else { stash };
        put(&stash, "config.txt", b"earlier player setting");
        put(&stash, "notes.md", b"player recovery notes");
        let copy = d.g.path.join("mods").join(folder);
        put(&copy, "config.txt", b"latest player setting");
        p.mods.list_mut(kind)[0].enabled = false;
        p = activate(&d, &p);
        assert!(!copy.exists());
        assert_eq!(std::fs::read(stash.join("config.txt")).unwrap(), b"latest player setting");
        assert_eq!(std::fs::read(stash.join("config.txt.kept-1")).unwrap(), b"earlier player setting");
        assert_eq!(std::fs::read(stash.join("notes.md")).unwrap(), b"player recovery notes");
        p.mods.list_mut(kind)[0].enabled = true;
        activate(&d, &p);
        assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"latest player setting");
        assert!(!stash.join("config.txt").exists(), "only the restored value leaves the stash");
        assert_eq!(std::fs::read(stash.join("config.txt.kept-1")).unwrap(), b"earlier player setting");
        assert_eq!(std::fs::read(stash.join("notes.md")).unwrap(), b"player recovery notes");
    }
}

#[test]
fn xhl_cleanup_requires_exact_receipts_and_retains_player_changes() {
    for changed in [None, Some("config.txt"), Some("runtime.json"), Some("XHL-Vein-Mining.dll"), Some("native-plugin.ini")] {
        let d = drop_on_launcher("xhl-plugin", "XHL cleanup");
        let copy = d.g.path.join("mods/XHL-Vein-Mining");
        assert_eq!(my_mods(&d).mods.xhl[0].id, "xhl-vein-mining");
        if let Some(file) = changed { put(&copy, file, b"player bytes"); }
        let report = profile::deactivate_report(&d.dirs, &d.g).unwrap();
        if let Some(file) = changed {
            let kept = report.retained.iter().find(|r| r.path == copy).expect("changed XHL folder retained");
            assert!(kept.may_run && !kept.reason.is_empty(), "{report:?}");
            assert_eq!(std::fs::read(copy.join(file)).unwrap(), b"player bytes");
            assert!(report.warning().unwrap().contains("XHL-Vein-Mining"));
            let again = kiln_manage::engine_mods::unplace(&d.dirs, &d.g.path).unwrap();
            assert!(again.retained.iter().any(|r| r.path == copy && r.may_run));
        } else {
            assert!(report.removed.contains(&copy), "{report:?}");
            assert!(!copy.exists());
        }
    }
}

#[test]
fn xhl_cleanup_never_adopts_markers_or_removes_nested_or_unflagged_copies() {
    for scenario in ["marker-only", "nested", "unflagged"] {
        let d = drop_on_launcher("xhl-plugin", "XHL ownership");
        let mut copy = d.g.path.join("mods/XHL-Vein-Mining");
        let file = d.g.path.join("kiln/state/library-placements.json");
        let mut receipts: serde_json::Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
        match scenario {
            "marker-only" => receipts = serde_json::json!([]),
            "nested" => {
                let nested = d.g.path.join("mods/nested/XHL-Vein-Mining");
                std::fs::create_dir_all(nested.parent().unwrap()).unwrap();
                std::fs::rename(&copy, &nested).unwrap();
                copy = nested;
                receipts[0]["path"] = serde_json::json!(copy);
            }
            _ => receipts[0]["game_folder"] = serde_json::json!(false),
        }
        std::fs::write(&file, serde_json::to_vec(&receipts).unwrap()).unwrap();
        let report = kiln_manage::engine_mods::unplace(&d.dirs, &d.g.path).unwrap();
        assert!(!report.removed.contains(&copy), "{scenario}: {report:?}");
        assert_eq!(std::fs::read(copy.join("XHL-Vein-Mining.dll")).unwrap(), xhl_plugin());
        if scenario != "marker-only" {
            assert!(report.retained.iter().any(|r| r.path == copy && r.may_run), "{scenario}: {report:?}");
        }
    }
}

#[test]
fn copy_mode_uses_the_native_mods_copy_too() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    runtime_in_game(&d.dirs, &d.g, Some(2), "a633659");
    let p = my_mods(&d);
    let rendered = profile::render(&d.dirs, &p, &d.g, PathMode::Copy).unwrap();
    assert_eq!(rendered.mods.eml[0].path.replace('\\', "/"), "../mods/auto-loot-plus");
    if let Some(out) = std::env::var_os("KILN_PROFILE_FIXTURE_OUT") {
        std::fs::write(out, serde_json::to_vec_pretty(&rendered).unwrap()).unwrap();
    }
}

fn assert_xhl_contract(dirs: &DataDirs, g: &GameInstall, native_count: usize) {
    let p = profile::get(dirs, "my-mods").unwrap();
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(p.mods.xhl.len(), 1);
    assert!(!p.dropins.contains(&ModKind::Xhl));
    let found = kiln_manage::found::scan(dirs, g, &p);
    assert!(!found.mods.iter().any(|m| m.kind == Some(ModKind::Xhl)), "receipt-owned copies are not manual drop-ins: {found:?}");
    assert_eq!(f.mods.xhl.len(), 1);
    assert!(f.mods.xhl[0].path.ends_with("mods\\XHL-Vein-Mining"));
    assert!(f.mods.eml.is_empty() && f.mods.plugin.is_empty() && f.mods.kiln.is_empty());
    assert_eq!(f.mods.native.len(), native_count);
    let preview = profile::resolve_preview(dirs, &p, kiln_manage::manifest::RunSide::Client).unwrap();
    assert_eq!(preview.native.len(), native_count);
    assert!(preview.native.iter().all(|n| !n.id.contains("vein")));
    let chain = kiln_manage::chain::read(&g.path).unwrap();
    assert!(chain.chain.iter().chain(&chain.profile).chain(&chain.late).all(|e| !e.path.contains("Vein")));
    let l = library::list(dirs, Some(ModKind::Xhl)).unwrap();
    let src = &l[0].versions[0].folder;
    for name in ["mod.json", "native.json", "src/mod.lua"] { assert!(!src.join(name).exists()); }
    for name in ["native-plugin.ini", "XHL-Vein-Mining.dll", "config.txt"] {
        assert_eq!(std::fs::read(src.join(name)).unwrap(), std::fs::read(g.path.join("mods/XHL-Vein-Mining").join(name)).unwrap());
    }
    assert_eq!(profile::list(dirs).unwrap()[0].counts.xhl, 1);
    // Copy mode names the game folder only for a runtime that declares it reads that form (none here)
    assert_eq!(profile::render(dirs, &p, g, PathMode::Copy).unwrap().mods.xhl[0].path, "profiles/my-mods/xhl/xhl-vein-mining");
    assert!(!ModKind::CORE.contains(&ModKind::Xhl));
    assert!(ModKind::Xhl.engine().is_none() && kiln_manage::engine_mods::plugin_of(ModKind::Xhl).is_none());
    // The native core's fixed ABI and validated engine arrays stay unchanged: XHL has no execution route there.
    let header = include_str!("../../../native/core/src/profile.h");
    assert!(!header.contains("\"xhl\""));
}

#[test]
fn pure_xhl_combined_and_separate_imports_only_execute_the_host() {
    for (combined, server) in [(false, false), (true, false), (true, true)] {
        let t = tmp("xhl-host");
        let dirs = DataDirs::at(t.0.join("data"));
        let mut g = game_with_z(&t.0);
        if server {
            g.kind = GameKind::Server;
            g.exe = "enshrouded_server.exe".into();
            put(&g.path, "enshrouded_server.exe", b"MZ");
        }
        let pkg = t.0.join("XHL bundle");
        layout(&pkg, "xhl-plugin");
        put(&pkg, "mods/XHL-Vein-Mining/data/table.bin", b"unchanged data\0\xff");
        if combined { layout(&pkg, "xhl-core"); }
        let archive = t.0.join("XHL bundle.zip");
        zip_of(&pkg, &archive);
        if server {
            // Quick-add is client-only. Dedicated profiles use the same Library importer and receipt placement.
            let r = library::import(&dirs, &[archive], &mut NoProgress).unwrap();
            assert!(r.skipped.is_empty());
            let mut p = profile::create(&dirs, "My Mods", None).unwrap();
            for r in r.imported {
                p.mods.list_mut(r.kind).push(profile::ProfileMod { id: r.id, version: r.version, hash: r.hash, enabled: true });
            }
            profile::save(&dirs, &p).unwrap();
            profile::activate(&dirs, &p.id, &g).unwrap();
        } else {
            kiln_manage::quick::add_with(&dirs, &g, &[archive], false, &mut NoProgress).unwrap();
        }
        assert_xhl_contract(&dirs, &g, usize::from(combined));
        let status = kiln_manage::engine_mods::status(&g.path).into_iter().find(|s| s.kind == ModKind::Xhl).unwrap();
        assert_eq!(status.prerequisite.unwrap().available, combined);
        assert!(status.state.is_none() && status.plugin.is_empty());
        if !combined {
            let core = t.0.join("XHL-Core");
            layout(&core, "xhl-core");
            kiln_manage::quick::add_with(&dirs, &g, &[core], false, &mut NoProgress).unwrap();
            assert_xhl_contract(&dirs, &g, 1);
            assert!(kiln_manage::engine_mods::xhl_host(&g.path).available);
            let mut p = profile::get(&dirs, "my-mods").unwrap();
            p.mods.native[0].enabled = false;
            profile::save(&dirs, &p).unwrap();
            profile::activate(&dirs, &p.id, &g).unwrap();
            assert!(!kiln_manage::engine_mods::xhl_host(&g.path).available);
            assert!(g.path.join("mods/XHL-Vein-Mining/XHL-Vein-Mining.dll").is_file());
        }
        assert_eq!(std::fs::read(g.path.join("mods/XHL-Vein-Mining/data/table.bin")).unwrap(), b"unchanged data\0\xff");
    }
}

#[test]
fn pure_xhl_updates_switches_and_removed_selections_preserve_player_settings() {
    let d = drop_on_launcher("xhl-plugin", "XHL plugin");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "config.txt", b"player setting");
    let update = d._t.0.join("update");
    layout(&update, "xhl-plugin");
    put(&update, "mods/XHL-Vein-Mining/config.txt", b"new default");
    put(&update, "mods/XHL-Vein-Mining/new-data.bin", b"new data");
    kiln_manage::quick::add_with(&d.dirs, &d.g, &[update], false, &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"player setting");
    assert_eq!(std::fs::read(copy.join("new-data.bin")).unwrap(), b"new data");
    let mut p = my_mods(&d);
    let selection = p.mods.xhl[0].clone();
    p.mods.xhl[0].enabled = false;
    p = profile::save(&d.dirs, &p).unwrap();
    assert!(profile::write_once(&d.dirs, &p.id, &d.g).is_err());
    profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(!copy.exists());
    p.mods.xhl[0].enabled = true;
    p = activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"player setting");
    p.mods.xhl.clear();
    p = activate(&d, &p);
    assert!(!copy.exists());
    p.mods.xhl.push(selection);
    activate(&d, &p);
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"player setting");
}

#[test]
fn pure_xhl_manual_conflicts_are_never_overwritten_and_edited_plugin_code_is_kept() {
    for changed in ["manual", "XHL-Vein-Mining.dll", "native-plugin.ini"] {
        let d = drop_on_launcher("xhl-plugin", "XHL plugin");
        let copy = d.g.path.join("mods/XHL-Vein-Mining");
        let mut p = my_mods(&d);
        if changed == "manual" {
            p.mods.xhl.clear(); p = activate(&d, &p);
            put(&copy, "native-plugin.ini", b"manual INI");
            let r = &d.report.imported[0];
            p.mods.xhl.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
            activate(&d, &p);
            assert_eq!(std::fs::read(copy.join("native-plugin.ini")).unwrap(), b"manual INI");
            assert!(!copy.join(".kiln-library.json").exists());
        } else {
            put(&copy, changed, b"player edited code");
            p.mods.xhl.clear(); activate(&d, &p);
            assert!(!copy.exists(), "{changed}");
            let kept = d.g.path.join(format!("kiln/kept-mod-files/xhl/xhl-vein-mining/{changed}.kept-1"));
            assert_eq!(std::fs::read(kept).unwrap(), b"player edited code", "{changed}");
        }
    }
}

#[test]
fn pure_xhl_direct_wrapped_and_archive_root_names_do_not_use_temporary_extraction_names() {
    for shape in ["direct", "wrapper", "archive-root"] {
        let t = tmp("xhl-layout");
        let dirs = DataDirs::at(t.0.join("data"));
        let g = game_with_z(&t.0);
        let outer = t.0.join("wrapper");
        let folder = outer.join("XHL-Vein-Mining");
        put(&folder, "native-plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining.dll\n");
        put(&folder, "XHL-Vein-Mining.dll", &xhl_plugin());
        put(&folder, "config.txt", b"x");
        let src = match shape {
            "direct" => folder,
            "wrapper" => { let z = t.0.join("wrapped.zip"); zip_of(&outer, &z); z },
            _ => { let z = t.0.join("XHL-Vein-Mining.zip"); zip_of(&folder, &z); z },
        };
        kiln_manage::quick::add_with(&dirs, &g, &[src], false, &mut NoProgress).unwrap();
        assert_xhl_contract(&dirs, &g, 0);
    }
}

#[test]
fn an_unrelated_chain_loader_never_satisfies_the_xhl_host_requirement() {
    let d = drop_on_launcher("alp-lite", "AutoLootPlus Lite");
    assert!(!kiln_manage::engine_mods::xhl_host(&d.g.path).available);
    put(&d.g.path, "dbghelp.dll", &eml_dbghelp());
    assert!(!kiln_manage::engine_mods::xhl_host(&d.g.path).available);
    put(&d.g.path, "dinput8.dll", &xhl_core());
    assert!(kiln_manage::engine_mods::xhl_host(&d.g.path).available);
    std::fs::remove_file(d.g.path.join("dinput8.dll")).unwrap();
    assert!(!kiln_manage::engine_mods::xhl_host(&d.g.path).available);
}

// ---- review of draft PR #22 (manage-import, data-safety notes) ----

/// The Library record of the only `kind` entry, as JSON.
fn only_record(dirs: &DataDirs, kind: ModKind) -> serde_json::Value {
    let lib = library::list(dirs, Some(kind)).unwrap();
    assert_eq!(lib.len(), 1, "{lib:?}");
    let rec = PathBuf::from(format!("{}.json", lib[0].versions[0].folder.display()));
    serde_json::from_slice(&std::fs::read(rec).unwrap()).unwrap()
}

fn drop_more(d: &Dropped, src: &Path) -> kiln_manage::quick::AddReport {
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[src.to_path_buf()], false, &mut NoProgress).unwrap();
    println!("=== {}\n{}", src.display(), summary(&r.import));
    r
}

/// manage-import F1: the package's own DLL runs once after an update of the package, after a browser's " (1)" copy of
/// it, and when a second XHL package bundles XHL-Core again (another build of it), while two different DLL mods that
/// share the proxy name (Auto Loot Plus and XHL-Core) both keep running.
#[test]
fn a_packages_dll_runs_once_after_updates_copies_and_a_second_package_with_the_same_host() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let t = tmp("alp-updates");
    let pkg = t.0.join("pkg");
    layout(&pkg, "alp-full");
    put(&pkg, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"auto-loot-plus.log\0dinput8-chain.ini\0[Chain]\0build 1.1.9"));
    put(&pkg, "mods/auto-loot-plus/src/mod.lua", b"-- 1.1.9\nreturn {}");
    for name in ["AutoLootPlus 1.1.9", "AutoLootPlus 1.1.9 (1)", "AutoLootPlus 1.1.9(2)"] {
        let z = t.0.join(format!("{name}.zip"));
        zip_of(&pkg, &z);
        drop_more(&d, &z);
        assert_eq!(d.natives().len(), 1, "{name}: {:?}", d.natives());
        assert_eq!(d.chained().len(), 1, "{name}: chain.ini [profile] {:?}", d.chained());
    }
    let f = profile::read_game_profile(&d.g.path).unwrap().unwrap();
    let native = f.mods.native.iter().find(|m| m.enabled).unwrap();
    let r = library::LibraryRef { kind: ModKind::Native, id: native.id.clone(), version: native.version.clone().unwrap(), hash: native.hash.clone().unwrap() };
    let folder = library::path_of(&d.dirs, &r).unwrap();
    assert!(std::fs::read(folder.join("dinput8.dll")).unwrap().windows(11).any(|w| w == b"build 1.1.9"), "the newest DLL runs");

    // two XHL packages, each with its own build of XHL-Core next to its EML part
    let d = drop_on_launcher("xhl-hybrid-core", "XHL-Auto-Loot 1.5.0");
    let other = d._t.0.join("XHL-Vein-Mining 2.0.0");
    put(&other, "dbghelp.dll", &eml_dbghelp());
    put(&other, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"XHL-Native-Plugin-Host.log\0dinput8-chain.ini\0native-plugin.ini\0core 1.1"));
    eml_mod(&other, "mods/XHL-Vein-Mining", "XHL-Vein-Mining");
    put(&other, "mods/XHL-Vein-Mining/XHL-Vein-Mining.dll", &xhl_plugin());
    put(&other, "mods/XHL-Vein-Mining/native-plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining.dll\n");
    let z = d._t.0.join("XHL-Vein-Mining 2.0.0.zip");
    zip_of(&other, &z);
    drop_more(&d, &z);
    assert_eq!(d.natives().len(), 1, "one XHL-Core: {:?}", d.natives());
    assert_eq!(d.chained().len(), 1, "{:?}", d.chained());
    assert_eq!(d.eml_paths().len(), 2, "{:?}", d.eml_paths());

    // Auto Loot Plus next to XHL-Core: two different mods, both run (Kiln chain-loads both dinput8.dll files)
    let alp = d._t.0.join("AutoLootPlus 1.1.8.zip");
    zip_of(&{ let p = d._t.0.join("alp"); layout(&p, "alp-full"); p }, &alp);
    drop_more(&d, &alp);
    assert_eq!(d.natives().len(), 2, "{:?}", d.natives());
    assert_eq!(d.chained().len(), 2, "{:?}", d.chained());
}

/// data-safety note: the game folder of a dropped EML mod folder is its name as Windows' mods folder would hold it,
/// not a browser's or an unpacker's copy suffix; and the same mod imported again under another name runs from one
/// game folder.
#[test]
fn a_copy_suffix_on_a_dropped_mod_folder_is_not_its_game_folder() {
    let t = tmp("suffix");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let first = t.0.join("drop1/XHL-Auto-Loot (1)");
    eml_mod(&first, ".", "XHL-Auto-Loot");
    put(&first, "XHL-Auto-Loot.dll", &xhl_plugin());
    put(&first, "native-plugin.ini", b"[Plugin]\nDll=XHL-Auto-Loot.dll\n");
    kiln_manage::quick::add_with(&dirs, &g, &[first], false, &mut NoProgress).unwrap();
    let rec = only_record(&dirs, ModKind::Eml);
    assert_eq!(rec["gameFolder"], "XHL-Auto-Loot", "{rec}");
    assert!(g.path.join("mods/XHL-Auto-Loot/native-plugin.ini").is_file(), "{:?}", tree(&g.path));
    // the same mod again under its own name, with a changed setting: one entry, one game folder
    let second = t.0.join("drop2/XHL-Auto-Loot");
    eml_mod(&second, ".", "XHL-Auto-Loot");
    put(&second, "XHL-Auto-Loot.dll", &xhl_plugin());
    put(&second, "native-plugin.ini", b"[Plugin]\nDll=XHL-Auto-Loot.dll\n");
    put(&second, "config.txt", b"changed");
    kiln_manage::quick::add_with(&dirs, &g, &[second], false, &mut NoProgress).unwrap();
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.eml.len(), 1, "{:?}", f.mods.eml);
    assert_eq!(game_mods_folders(&g), ["XHL-Auto-Loot"]);
}

/// The folders directly in `<game>/mods`.
fn game_mods_folders(g: &GameInstall) -> Vec<String> {
    let mut v: Vec<String> = std::fs::read_dir(g.path.join("mods")).into_iter().flatten().flatten()
        .filter(|e| e.path().is_dir()).map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    v.sort();
    v
}

/// manage-import F2: an EML mod dragged out of the game's own mods folder is not an "EML part of a package" because
/// the game folder holds Steam's steam_api64.dll (a proxy name) next to that mods folder.
#[test]
fn a_game_folders_own_steam_api_dll_is_not_a_packages_dll() {
    let t = tmp("steam-api");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    put(&g.path, "steam_api64.dll", &build_test_dll(&["SteamAPI_Init"], b"steam"));
    eml_mod(&g.path, "mods/Quick Stack", "quick-stack");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[g.path.join("mods/Quick Stack")], false, &mut NoProgress).unwrap();
    assert!(!summary(&r.import).contains("steam_api64.dll"), "{}", summary(&r.import));
    let rec = only_record(&dirs, ModKind::Eml);
    assert!(rec.get("gameFolder").is_none(), "{rec}");
    // the same with the whole mods folder dragged in
    let r = kiln_manage::quick::add_with(&dirs, &g, &[g.path.join("mods")], false, &mut NoProgress).unwrap();
    assert!(!summary(&r.import).contains("steam_api64.dll"), "{}", summary(&r.import));
    assert!(only_record(&dirs, ModKind::Eml).get("gameFolder").is_none());
}

/// manage-import F4: the package's dinput8-chain.ini is read the way Kiln's proxy reads one: "key = value" lines by
/// their value, lines that name no DLL ignored, file names matched without regard to case (Windows).
#[test]
fn a_packages_chain_file_is_read_like_the_proxy_reads_it() {
    let t = tmp("chain-dialect");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let pkg = t.0.join("Chain dialect");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    put(&pkg, "extra/other.dll", &build_test_dll(&["Other"], b"chain target"));
    put(&pkg, "extra/helper.dll", &build_test_dll(&["Helper"], b"chain helper"));
    put(&pkg, "dinput8-chain.ini", b"[Chain]\nDelay=5\n1 = extra/other.dll\nExtra\\Helper.DLL\n");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[pkg], false, &mut NoProgress).unwrap();
    assert!(r.import.skipped.is_empty(), "{:?}", r.import.skipped);
    let lib = library::list(&dirs, Some(ModKind::Native)).unwrap();
    let man = kiln_manage::manifest::read_native(&lib[0].versions[0].folder).unwrap();
    assert_eq!(man.dlls, ["dinput8.dll", "extra/other.dll", "extra/helper.dll"]);
    assert!(!summary(&r.import).contains("not chained"), "{}", summary(&r.import));
}

/// manage-import F7: an archive with a DirectInput8 proxy mod and a second proxy-named DLL at its root is named after
/// the archive, not after the temporary unpack folder, and dropping it again adds nothing.
#[test]
fn a_packages_proxy_mod_next_to_another_proxy_name_is_named_after_the_archive() {
    let t = tmp("two-proxies");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let pkg = t.0.join("pkg");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    put(&pkg, "version.dll", &build_test_dll(&["GetFileVersionInfoW"], b"plain"));
    put(&pkg, "settings.ini", b"x=1");
    let z = t.0.join("Two Proxies 1.0.zip");
    zip_of(&pkg, &z);
    let r = kiln_manage::quick::add_with(&dirs, &g, std::slice::from_ref(&z), false, &mut NoProgress).unwrap();
    println!("{}", summary(&r.import));
    let lib = library::list(&dirs, Some(ModKind::Native)).unwrap();
    assert!(lib.iter().all(|e| !e.id.contains("kiln-unpack") && !e.name.contains("kiln-unpack")), "{lib:?}");
    assert!(lib.iter().any(|e| e.name == "Two Proxies 1.0"), "{lib:?}");
    let before = profile::read_game_profile(&g.path).unwrap().unwrap().mods.native.len();
    kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().mods.native.len(), before);
}

/// manage-import F10: XHL-Core and Windows find native-plugin.ini whatever its case; on Linux the folder is still an
/// XHL companion that Kiln places and never loads.
#[test]
fn an_xhl_plugin_ini_in_another_case_is_still_an_xhl_companion() {
    let t = tmp("xhl-case");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let pkg = t.0.join("pkg");
    put(&pkg, "mods/XHL-Vein-Mining/XHL-Vein-Mining.dll", &xhl_plugin());
    put(&pkg, "mods/XHL-Vein-Mining/Native-Plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining.dll\n");
    put(&pkg, "mods/XHL-Vein-Mining/config.txt", b"x");
    let z = t.0.join("XHL-Vein-Mining.zip");
    zip_of(&pkg, &z);
    let r = kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    let found: Vec<String> = r.import.imported.iter().map(|x| format!("{}/{}", x.kind.as_str(), x.id)).collect();
    assert_eq!(found, ["xhl/xhl-vein-mining"], "{}", summary(&r.import));
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert!(f.mods.native.is_empty(), "Kiln must not load the plugin DLL: {:?}", f.mods.native);
    assert!(g.path.join("mods/XHL-Vein-Mining/Native-Plugin.ini").is_file());
}

/// A runtime bundle in the launcher's data folder, and the game's install receipt naming it (render reads only which
/// runtime the receipt names). `reader`: the profile.json reader revision its kiln-runtime.json declares (None: a
/// runtime from before the declaration, as dev.23).
fn runtime_in_game(dirs: &DataDirs, g: &GameInstall, reader: Option<u32>, git: &str) -> String {
    let s = g.path.parent().unwrap().join(format!("stage-{git}"));
    let mut m = serde_json::json!({ "format": 1, "kiln": "0.2.0-dev", "abi": 1, "api": "0.2.0",
        "components": { "core": { "sides": ["server", "client"], "default": true, "description": "core" } } });
    if let Some(r) = reader { m["profileReader"] = r.into(); }
    put(&s, "kiln-runtime.json", serde_json::to_string_pretty(&m).unwrap().as_bytes());
    put(&s, "core/kiln/kiln-core.dll", format!("core {git}").as_bytes());
    let opts = kiln_manage::bundle::CreateOptions { source_date_epoch: 1_794_000_000, git: git.into() };
    let zip = kiln_manage::bundle::create(&s, &g.path.parent().unwrap().join(format!("out-{git}")), &opts).unwrap();
    let b = kiln_manage::bundle::import(dirs, &zip).unwrap();
    // the core file the receipt lists, in the game, as an install leaves them
    let core = format!("core {git}");
    put(&g.path, "kiln/kiln-core.dll", core.as_bytes());
    put(&g.path, "kiln/.install.json", serde_json::to_string_pretty(&serde_json::json!({
        "format": 1, "installId": "c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b", "installed": "2026-11-11T00:00:00Z",
        "runtime": { "version": b.version, "components": ["core"] }, "side": "client",
        "files": [{ "path": "kiln/kiln-core.dll", "sha256": kiln_manage::hash::sha256_hex(core.as_bytes()), "component": "core" }],
    })).unwrap().as_bytes());
    b.version
}

/// launcher-schema F2, data-safety F4: Copy mode names an EML mod's game folder (`../mods/<folder>`) only for a runtime
/// whose core reads that form. Every core before it calls the whole profile invalid and loads no mods, so for those (and
/// when the launcher cannot tell which runtime the game has) the profile keeps the copy under kiln/profiles/.
#[test]
fn copy_mode_names_the_game_folder_only_for_a_runtime_that_reads_it() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let p = my_mods(&d);
    let path = || profile::render(&d.dirs, &p, &d.g, PathMode::Copy).unwrap().mods.eml[0].path.replace('\\', "/");
    assert_eq!(path(), "profiles/my-mods/eml/auto-loot-plus", "no receipt: the runtime is not known");
    runtime_in_game(&d.dirs, &d.g, None, "e3d6185");
    assert_eq!(path(), "profiles/my-mods/eml/auto-loot-plus", "a runtime from before the form");
    runtime_in_game(&d.dirs, &d.g, Some(2), "a633659");
    assert_eq!(path(), "../mods/auto-loot-plus");
    // any form out of kiln/, XHL companions included
    let x = drop_on_launcher("xhl-plugin", "XHL-Vein-Mining");
    let xp = my_mods(&x);
    let xhl = || profile::render(&x.dirs, &xp, &x.g, PathMode::Copy).unwrap().mods.xhl[0].path.replace('\\', "/");
    runtime_in_game(&x.dirs, &x.g, None, "e3d6185");
    assert_eq!(xhl(), "profiles/my-mods/xhl/xhl-vein-mining");
    runtime_in_game(&x.dirs, &x.g, Some(2), "a633659");
    assert_eq!(xhl(), "../mods/XHL-Vein-Mining");
}

/// The same after a rollback through the launcher: the active profile's file follows the runtime the game has now,
/// written again right after the runtime changed (quick::resume_active), so a start from Steam loads the mods too.
#[test]
fn a_runtime_rollback_rewrites_the_active_profile_for_the_older_core() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let mut g = d.g.clone();
    g.prefix = None;
    g.path_mode = PathMode::Copy;
    runtime_in_game(&d.dirs, &g, Some(2), "a633659");
    profile::activate(&d.dirs, "my-mods", &g).unwrap();
    let eml = || profile::read_game_profile(&g.path).unwrap().unwrap().mods.eml[0].path.replace('\\', "/");
    assert_eq!(eml(), "../mods/auto-loot-plus");
    runtime_in_game(&d.dirs, &g, None, "e3d6185"); // rolled back to dev.23
    let a = kiln_manage::quick::resume_active(&d.dirs, &g).unwrap().expect("the activation of the rewrite, for the install's result");
    assert_eq!(a.profile_id, "my-mods");
    assert_eq!(eml(), "profiles/my-mods/eml/auto-loot-plus");
    assert!(g.path.join("kiln/profiles/my-mods/eml/auto-loot-plus/mod.json").is_file(), "the copy the old core runs");
}

/// A dedicated server's active profile follows its runtime too: the rewrite after an install or rollback runs for every
/// install kind, not only for a client.
#[test]
fn a_servers_active_profile_follows_its_runtime_too() {
    let t = tmp("server-rollback");
    let dirs = DataDirs::at(t.0.join("data"));
    let mut g = game_with_z(&t.0);
    g.kind = GameKind::Server;
    g.exe = "enshrouded_server.exe".into();
    g.prefix = None;
    g.path_mode = PathMode::Copy;
    put(&g.path, "enshrouded_server.exe", b"MZ");
    let r = library::import(&dirs, &[zip(&t, "alp-full", "AutoLootPlus 1.1.8")], &mut NoProgress).unwrap();
    let mut p = profile::create(&dirs, "Server mods", None).unwrap();
    for r in r.imported {
        p.mods.list_mut(r.kind).push(profile::ProfileMod { id: r.id, version: r.version, hash: r.hash, enabled: true });
    }
    let p = profile::save(&dirs, &p).unwrap();
    runtime_in_game(&dirs, &g, Some(2), "a633659");
    profile::activate(&dirs, &p.id, &g).unwrap();
    let eml = || profile::read_game_profile(&g.path).unwrap().unwrap().mods.eml[0].path.replace('\\', "/");
    assert_eq!(eml(), "../mods/auto-loot-plus");
    runtime_in_game(&dirs, &g, None, "e3d6185"); // rolled back to dev.23
    let a = kiln_manage::quick::resume_active(&dirs, &g);
    assert!(a.as_ref().is_ok_and(|a| a.is_some()), "{a:?}");
    assert_eq!(eml(), "profiles/server-mods/eml/auto-loot-plus");
}

/// Reconciliation of an older profile places Greeneye before re-rendering it. The activation that writes the new
/// path must still report files restored by that first placement, even though a second placement has nothing to restore.
#[test]
fn refreshing_an_older_greeneye_profile_keeps_its_first_placement_notes() {
    for mode in [PathMode::Copy, PathMode::Z] {
        let t = tmp("greeneye-refresh-notes");
        let dirs = DataDirs::at(t.0.join("data"));
        let mut g = game_with_z(&t.0);
        g.path_mode = mode;
        if mode == PathMode::Copy { g.prefix = None; }
        runtime_in_game(&dirs, &g, Some(2), "a633659");
        let src = t.0.join("src/worstmap");
        put(&src, "mod.json", br#"{"id":"worstmap","name":"The Worst Map Mod","version":"1.0.0","dll":"map.dll","side":"client"}"#);
        put(&src, "map.dll", &build_test_dll(&["GreeneyeModStart"], b""));
        let imported = library::import(&dirs, &[src], &mut NoProgress).unwrap();
        let r = &imported.imported[0];
        let mut p = profile::create(&dirs, "Old Greeneye profile", None).unwrap();
        p.mods.greeneye.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
        let p = profile::save(&dirs, &p).unwrap();
        // An old profile naming the Library (Z) or the kiln/profiles fallback (Copy), before the game-folder copy exists.
        let old = profile::render(&dirs, &p, &g, mode).unwrap();
        put(&g.path, "kiln/profile.json", &serde_json::to_vec_pretty(&old).unwrap());
        put(&g.path, "kiln/kept-mod-files/greeneye/worstmap/settings.ini", b"the player's settings");
        let a = profile::refresh_active(&dirs, &g).unwrap().expect("the new game-folder path is written");
        let current = profile::read_game_profile(&g.path).unwrap().unwrap();
        assert_ne!(current.mods.greeneye[0].path, old.mods.greeneye[0].path, "{mode:?}");
        assert_eq!(std::fs::read(g.path.join("greeneye/worstmap/settings.ini")).unwrap(), b"the player's settings");
        assert!(a.kept_files.iter().any(|s| s.contains("put back") && s.contains("settings.ini")), "{mode:?}: {a:?}");
        assert!(profile::refresh_active(&dirs, &g).unwrap().is_none(), "the next refresh has nothing new to report");
        assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().generation, current.generation, "no rewrite loop");
    }
}

/// An older runtime unzipped by hand over a launcher install keeps the newer receipt: the profile form the receipt's
/// bundle reads is believed only while the core file in the game is the one the receipt lists.
#[test]
fn an_older_core_unzipped_over_an_install_gets_the_older_profile_form() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let p = my_mods(&d);
    let path = || profile::render(&d.dirs, &p, &d.g, PathMode::Copy).unwrap().mods.eml[0].path.replace('\\', "/");
    runtime_in_game(&d.dirs, &d.g, Some(2), "a633659");
    assert_eq!(path(), "../mods/auto-loot-plus");
    put(&d.g.path, "kiln/kiln-core.dll", b"core e3d6185, unzipped by hand");
    assert_eq!(path(), "profiles/my-mods/eml/auto-loot-plus");
}

/// manage-import F5, native-core-sf F4/F5, docs-contracts F3: every Copy-mode profile.json the launcher writes for an
/// EML game folder is one the native core reads. These go through the core's own parser (a host build of profile.cpp,
/// native/core/tests/test-profile.sh): Auto Loot Plus; an EML part in mods/Enshwick.Tweaks (the native rule reads the
/// part before the first dot as the name); a hand-installed copy of the mod in a folder the game cannot be pointed at
/// (a hidden ".auto-loot-plus"). KILN_PROFILE_FIXTURE_OUT=<folder> also keeps the files there.
#[test]
fn copy_mode_profiles_pass_the_native_cores_own_parser() {
    let copy_game = |t: &Tmp| { let mut g = game_with_z(&t.0); g.prefix = None; g.path_mode = PathMode::Copy; g };
    let mut files = Vec::new();
    let keep = std::env::var_os("KILN_PROFILE_FIXTURE_OUT").map(PathBuf::from);
    let mut write = |name: &str, f: &profile::ProfileFile, t: &Tmp| {
        let file = t.0.join(format!("{name}.json"));
        std::fs::write(&file, serde_json::to_vec_pretty(f).unwrap()).unwrap();
        if let Some(dir) = &keep { std::fs::create_dir_all(dir).unwrap(); std::fs::copy(&file, dir.join(format!("{name}.json"))).unwrap(); }
        files.push(file);
    };
    let eml = |f: &profile::ProfileFile| f.mods.eml.iter().map(|m| m.path.replace('\\', "/")).collect::<Vec<_>>();

    let t1 = tmp("native-alp");
    let (dirs, g) = (DataDirs::at(t1.0.join("data")), copy_game(&t1));
    runtime_in_game(&dirs, &g, Some(2), "a633659");
    kiln_manage::quick::add_with(&dirs, &g, &[zip(&t1, "alp-full", "AutoLootPlus 1.1.8")], false, &mut NoProgress).unwrap();
    // and a Greeneye mod, which Kiln places in <game>/greeneye/<id>/
    let ge = t1.0.join("src/worstmap");
    put(&ge, "mod.json", br#"{"id":"worstmap","name":"The Worst Map Mod","version":"1.0.0","dll":"map.dll","side":"client"}"#);
    put(&ge, "map.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    kiln_manage::quick::add_with(&dirs, &g, &[ge], false, &mut NoProgress).unwrap();
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(eml(&f), ["../mods/auto-loot-plus"]);
    assert_eq!(f.mods.greeneye.iter().map(|m| m.path.replace('\\', "/")).collect::<Vec<_>>(), ["../greeneye/worstmap"]);
    write("alp", &f, &t1);

    let t2 = tmp("native-enshwick-folder");
    let (dirs, g) = (DataDirs::at(t2.0.join("data")), copy_game(&t2));
    runtime_in_game(&dirs, &g, Some(2), "a633659");
    let pkg = t2.0.join("Enshwick Tweaks");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    eml_mod(&pkg, "mods/Enshwick.Tweaks", "enshwick-tweaks");
    kiln_manage::quick::add_with(&dirs, &g, &[pkg], false, &mut NoProgress).unwrap();
    write("enshwick-folder", &profile::read_game_profile(&g.path).unwrap().unwrap(), &t2);

    let t3 = tmp("native-hidden-copy");
    let (dirs, g) = (DataDirs::at(t3.0.join("data")), copy_game(&t3));
    runtime_in_game(&dirs, &g, Some(2), "a633659");
    eml_mod(&g.path, "mods/.auto-loot-plus", "auto-loot-plus");
    kiln_manage::quick::add_with(&dirs, &g, &[zip(&t3, "alp-full", "AutoLootPlus 1.1.8")], false, &mut NoProgress).unwrap();
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    // the player's own copy stays the only one in the mods folder (rr-placement R11), and Copy mode cannot name a
    // folder the core refuses: that entry runs Kiln's copy under kiln/profiles/
    assert_eq!(eml(&f), ["profiles/my-mods/eml/auto-loot-plus"]);
    assert!(g.path.join("mods/.auto-loot-plus/mod.json").is_file() && !g.path.join("mods/auto-loot-plus").exists(), "{:?}", tree(&g.path));
    write("hidden-copy", &f, &t3);

    let script = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/core/tests/test-profile.sh");
    let out = std::process::Command::new("bash").arg(&script).args(&files).env("TMPDIR", &t1.0).output()
        .expect("bash runs native/core/tests/test-profile.sh (a C++20 compiler, c++ or $CXX, builds the parser)");
    let text = format!("{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
    println!("{text}");
    assert!(out.status.success(), "the native parser refused a profile the launcher wrote:\n{text}");
    assert_eq!(text.matches("launcher profile ok").count(), files.len(), "{text}");
}

// ---- second review of the import fixes (rr-import, rr-placement) ----

/// A fresh fixture game and data folder.
fn fresh(tag: &str) -> (Tmp, DataDirs, GameInstall) {
    let t = tmp(tag);
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    (t, dirs, g)
}

fn add(dirs: &DataDirs, g: &GameInstall, src: &Path) -> kiln_manage::quick::AddReport {
    let r = kiln_manage::quick::add_with(dirs, g, &[src.to_path_buf()], false, &mut NoProgress).unwrap();
    println!("=== {}\n{}\nnotices: {:?}", src.display(), summary(&r.import), r.notices);
    r
}

/// The game profile's native entries: (id, enabled).
fn native_entries(g: &GameInstall) -> Vec<(String, bool)> {
    profile::read_game_profile(&g.path).unwrap().unwrap().mods.native.iter().map(|m| (m.id.clone(), m.enabled)).collect()
}

fn enabled_natives(g: &GameInstall) -> Vec<String> {
    native_entries(g).into_iter().filter(|(_, on)| *on).map(|(id, _)| id).collect()
}

/// A package `name`.zip: a DirectInput8 proxy DLL mod (`dll`) with a settings file, plus `extra` files.
fn proxy_package(t: &Tmp, name: &str, dll: &[u8], extra: &[(&str, &[u8])]) -> PathBuf {
    let d = t.0.join("pkgs").join(name);
    put(&d, "dinput8.dll", dll);
    put(&d, "settings.ini", b"on=1");
    for (rel, data) in extra { put(&d, rel, data); }
    let z = t.0.join(format!("{name}.zip"));
    zip_of(&d, &z);
    z
}

fn proxy_dll(tag: &str) -> Vec<u8> { build_test_dll(&["DirectInput8Create"], format!("a plain proxy mod, {tag}").as_bytes()) }

/// rr-import R3: two packages that have nothing in common but a word, or whose names are not in Latin letters, or that
/// both carry the same mods/<folder>, are two mods; an update of one still replaces it.
#[test]
fn unrelated_packages_never_silently_share_one_native_entry() {
    let (t, dirs, g) = fresh("r3");
    for (a, b) in [("自动拾取 1.0", "无限耐久 2.0"), ("Enshrouded 2x Stamina", "Enshrouded 60 FPS")] {
        add(&dirs, &g, &proxy_package(&t, a, &proxy_dll(a), &[]));
        add(&dirs, &g, &proxy_package(&t, b, &proxy_dll(b), &[]));
    }
    assert_eq!(enabled_natives(&g).len(), 4, "{:?}", native_entries(&g));
    // the update of one of them takes its place
    add(&dirs, &g, &proxy_package(&t, "自动拾取 1.1", &proxy_dll("自动拾取 1.1"), &[]));
    assert_eq!(enabled_natives(&g).len(), 4, "{:?}", native_entries(&g));
    // two packages that both carry mods/shared-lib are taken for one mod: the player is told which replaced which
    add(&dirs, &g, &proxy_package(&t, "Pack One", &proxy_dll("one"), &[("mods/shared-lib/config.txt", b"x")]));
    let r = add(&dirs, &g, &proxy_package(&t, "Pack Two", &proxy_dll("two"), &[("mods/shared-lib/config.txt", b"x")]));
    assert!(r.notices.iter().any(|n| n.contains("Pack Two") && n.contains("Pack One")), "{:?}", r.notices);
    // an update says nothing of the kind
    let r = add(&dirs, &g, &proxy_package(&t, "Pack Two 1.1", &proxy_dll("two 1.1"), &[("mods/shared-lib/config.txt", b"x")]));
    assert!(r.notices.is_empty(), "{:?}", r.notices);
}

/// Nexus names may end in an upload timestamp and an alphanumeric download token, then a browser copy suffix.
#[test]
fn nexus_download_tokens_do_not_create_a_second_proxy_when_a_mod_updates() {
    let (t, dirs, g) = fresh("nexus-download-token");
    for (index, names) in [
        ["60 FPS Boost-170-1-1-8-1762454321", "60 FPS Boost-170-1-1-9-1762540721-r4Nd0m (1)"],
        ["自动拾取-171-v1-0-1762454321-AbC123", "自动拾取-171-v1-1-1762540721-XyZ789 (2)"],
    ].into_iter().enumerate() {
        for name in names {
            add(&dirs, &g, &proxy_package(&t, name, &proxy_dll(name), &[]));
            assert_eq!(enabled_natives(&g).len(), index + 1,
                "a Nexus download suffix must not become part of the mod's identity: {name}: {:?}", native_entries(&g));
        }
    }
    assert!(enabled_natives(&g).iter().any(|id| id == "60-fps-boost"));
}

/// Ambiguous inferred ids in one drop are reduced before merge, but the losing package must still be reported.
#[test]
fn competing_packages_in_one_drop_report_which_selection_won() {
    let (t, dirs, g) = fresh("competing-packages");
    let a = proxy_package(&t, "Embervale Atlas 2", &proxy_dll("atlas two"), &[]);
    let b = proxy_package(&t, "Embervale Atlas 3", &proxy_dll("atlas three"), &[]);
    library::import(&dirs, &[a.clone()], &mut NoProgress).unwrap();
    for paths in [vec![a.clone(), b.clone()], vec![b, a]] {
        let r = kiln_manage::quick::add_with(&dirs, &g, &paths, false, &mut NoProgress).unwrap();
        assert_eq!(enabled_natives(&g).len(), 1);
        assert!(r.notices.iter().any(|n| n.contains("Embervale Atlas 2") && n.contains("Embervale Atlas 3")
            && n.contains("Library") && n.contains("selected")), "competing imports must not disappear silently: {:?}", r.notices);
    }
}

/// rr-import R4: a pure XHL companion dropped again as a browser's copy, as a newer zip or as a folder with a copy
/// suffix stays one companion in one game folder (XHL-Core would load every copy).
#[test]
fn a_pure_xhl_companion_dropped_again_under_another_name_is_one_companion() {
    let (t, dirs, g) = fresh("r4");
    let plugin = |dir: &Path, config: &[u8]| {
        put(dir, "native-plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining.dll\n");
        put(dir, "XHL-Vein-Mining.dll", &xhl_plugin());
        put(dir, "config.txt", config);
    };
    for (name, config) in [("XHL-Vein-Mining", b"x".as_slice()), ("XHL-Vein-Mining (1)", b"x"), ("XHL-Vein-Mining 2.1", b"2.1")] {
        let d = t.0.join("src").join(name);
        plugin(&d, config);
        let z = t.0.join(format!("{name}.zip"));
        zip_of(&d, &z);
        add(&dirs, &g, &z);
    }
    let folder = t.0.join("drop/XHL-Vein-Mining (2)");
    plugin(&folder, b"folder");
    add(&dirs, &g, &folder);
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.xhl.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["xhl-vein-mining"], "{:?}", f.mods.xhl);
    assert_eq!(game_mods_folders(&g), ["XHL-Vein-Mining"]);
}

/// rr-import R5: the same DLL added alone (or from the game folder) and in its package runs once; the package's copy,
/// with its files, is the one that stays on. An older copy of a package imported by dev.23 (a version in its id) goes
/// off when the new version comes. A mod with its author's own native.json is never switched off.
#[test]
fn one_dll_added_alone_and_in_its_package_runs_once() {
    let lite = |t: &Tmp| zip(t, "alp-lite", "AutoLootPlus Lite 1.1.8");
    let (t, dirs, g) = fresh("r5-lone-first");
    put(&t.0, "lone/dinput8.dll", &alp_dinput8());
    add(&dirs, &g, &t.0.join("lone/dinput8.dll"));
    let r = add(&dirs, &g, &lite(&t));
    assert_eq!(enabled_natives(&g), ["auto-loot-plus"], "{:?}", native_entries(&g));
    assert!(r.notices.iter().any(|n| n.contains("dinput8.dll")), "{:?}", r.notices);
    assert_eq!(native_entries(&g).len(), 2, "the lone copy stays in the profile, switched off");

    let (t, dirs, g) = fresh("r5-package-first");
    add(&dirs, &g, &lite(&t));
    put(&t.0, "lone/dinput8.dll", &alp_dinput8());
    let r = add(&dirs, &g, &t.0.join("lone/dinput8.dll"));
    assert_eq!(enabled_natives(&g), ["auto-loot-plus"], "the package keeps its files: {:?}", native_entries(&g));
    assert!(r.notices.iter().any(|n| n.contains("dinput8.dll")), "{:?}", r.notices);
    assert!(r.added.is_empty(), "a copy added switched off is not reported as running: {:?}", r.added);

    // dev.23 named a package's DLL after the whole package name, version included
    let (t, dirs, g) = fresh("r5-dev23");
    let old = t.0.join("dev23/embervale-atlas");
    put(&old, "dinput8.dll", &proxy_dll("1.0.0"));
    put(&old, "settings.ini", b"on=1");
    put(&old, "native.json", br#"{"format":1,"id":"embervale-atlas-1.0.0","name":"Embervale Atlas 1.0.0","version":"0.0.0",
        "description":"Generated by Kiln from dinput8.dll and the files next to it (a dinput8 proxy, chain-loaded in DllMain)",
        "side":"client","dlls":["dinput8.dll"],"phase":"dllmain"}"#);
    add(&dirs, &g, &old);
    assert_eq!(enabled_natives(&g), ["embervale-atlas-1.0.0"]);
    add(&dirs, &g, &proxy_package(&t, "Embervale Atlas 1.0.1", &proxy_dll("1.0.1"), &[]));
    assert_eq!(enabled_natives(&g), ["embervale-atlas"], "{:?}", native_entries(&g));

    // the author's own native.json: never switched off
    let (t, dirs, g) = fresh("r5-authored");
    let own = t.0.join("authored/my-proxy");
    put(&own, "dinput8.dll", &alp_dinput8());
    put(&own, "native.json", br#"{"format":1,"id":"my-proxy","name":"My proxy","version":"1.0.0","side":"client","dlls":["dinput8.dll"],"phase":"dllmain"}"#);
    add(&dirs, &g, &own);
    add(&dirs, &g, &lite(&t));
    let mut on = enabled_natives(&g);
    on.sort();
    assert_eq!(on, ["auto-loot-plus", "my-proxy"]);
}

/// A filename-inferred id is not permission to replace an author's explicit native.json, even when the entry is off.
#[test]
fn an_inferred_proxy_id_never_replaces_an_authored_native_with_the_same_id() {
    for enabled in [true, false] {
        let (t, dirs, g) = fresh("authored-id-collision");
        let own = t.0.join("authored/Embervale Atlas");
        put(&own, "dinput8.dll", &proxy_dll("authored"));
        put(&own, "native.json", br#"{"format":1,"id":"embervale-atlas","name":"Embervale Atlas","version":"1.0.0","side":"client","dlls":["dinput8.dll"],"phase":"dllmain"}"#);
        add(&dirs, &g, &own);
        let mut p = profile::get(&dirs, "my-mods").unwrap();
        p.mods.native[0].enabled = enabled;
        profile::save(&dirs, &p).unwrap();
        profile::activate(&dirs, &p.id, &g).unwrap();
        let before = profile::get(&dirs, "my-mods").unwrap().mods.native;
        let r = add(&dirs, &g, &proxy_package(&t, "Embervale Atlas 2.0", &proxy_dll("inferred"), &[]));
        assert_eq!(profile::get(&dirs, "my-mods").unwrap().mods.native, before,
            "an inferred id must preserve the authored selection and its enabled state");
        assert!(r.added.is_empty() && r.changes.is_empty(), "{r:?}");
        assert!(r.notices.iter().any(|n| n.contains("Embervale Atlas") && n.contains("native.json") && n.contains("Library")), "{r:?}");
    }
}

/// Failure to inspect a proxy is not evidence that its author supplied a manifest; generated non-proxies are not authored either.
#[test]
fn a_missing_or_generated_native_entry_does_not_block_its_inferred_replacement() {
    for case in ["missing-entry", "non-proxy", "missing-manifest", "invalid-manifest", "missing-dll"] {
        let (t, dirs, g) = fresh(case);
        let old = if case == "non-proxy" {
            let dll = t.0.join("old/embervale-atlas.dll");
            put(&t.0, "old/embervale-atlas.dll", &build_test_dll(&[], b"old non-proxy"));
            dll
        } else {
            proxy_package(&t, "Embervale Atlas 1.0", &proxy_dll("old"), &[])
        };
        let first = add(&dirs, &g, &old);
        let folder = library::path_of(&dirs, &first.import.imported[0]).unwrap();
        match case {
            "missing-entry" => std::fs::remove_dir_all(&folder).unwrap(),
            "missing-manifest" => std::fs::remove_file(folder.join("native.json")).unwrap(),
            "invalid-manifest" => put(&folder, "native.json", b"not JSON"),
            "missing-dll" => std::fs::remove_file(folder.join("dinput8.dll")).unwrap(),
            _ => {}
        }
        let r = add(&dirs, &g, &proxy_package(&t, "Embervale Atlas 2.0", &proxy_dll("new"), &[]));
        let selected = profile::get(&dirs, "my-mods").unwrap().mods.native;
        assert_eq!(selected[0].hash, r.import.imported[0].hash, "{case}: the incoming package must replace an entry not known to be authored");
        assert_eq!(r.changes.len(), 1, "{case}: {r:?}");
        assert!(!r.notices.iter().any(|n| n.contains("its author supplied native.json")), "{case}: {:?}", r.notices);
        assert_eq!(enabled_natives(&g), ["embervale-atlas"], "{case}");
    }
}

/// A VS_VERSION_INFO resource with the file version a.b.c, as a stand-in DLL carries it.
fn version_info(a: u16, b: u16, c: u16) -> Vec<u8> {
    let mut v = vec![0u8; 6];
    v.extend("VS_VERSION_INFO\0".encode_utf16().flat_map(|u| u.to_le_bytes()));
    while v.len() % 4 != 0 { v.push(0); }
    for x in [0xFEEF_04BDu32, 0x0001_0000, (u32::from(a) << 16) | u32::from(b), u32::from(c) << 16] { v.extend(x.to_le_bytes()); }
    v.extend([0u8; 36]);
    v
}

fn xhl_core_build(tag: &str, version: Option<(u16, u16, u16)>) -> Vec<u8> {
    let mut extra = format!("XHL-Native-Plugin-Host.log\0dinput8-chain.ini\0native-plugin.ini\0{tag}\0").into_bytes();
    if let Some((a, b, c)) = version { extra.extend(version_info(a, b, c)); }
    build_test_dll(&["DirectInput8Create"], &extra)
}

/// An XHL mod's archive that bundles an XHL-Core build.
fn xhl_package(t: &Tmp, name: &str, core: &[u8]) -> PathBuf {
    let d = t.0.join("xhl").join(name);
    put(&d, "dinput8.dll", core);
    put(&d, &format!("mods/{name}/native-plugin.ini"), format!("[Plugin]\nDll={name}.dll\n").as_bytes());
    put(&d, &format!("mods/{name}/{name}.dll"), &xhl_plugin());
    let z = t.0.join(format!("{name}.zip"));
    zip_of(&d, &z);
    z
}

fn core_alone(t: &Tmp, tag: &str, core: &[u8]) -> PathBuf {
    let d = t.0.join("core").join(tag).join("XHL-Core");
    put(&d, "dinput8.dll", core);
    put(&d, "README.txt", b"XHL-Core");
    d
}

/// rr-import R6: an XHL mod that bundles an older XHL-Core build does not replace the one the profile runs. With the
/// DLL's version resource Kiln keeps the newer build; without one it keeps the enabled build, and says another one is
/// in the Library. XHL-Core dropped on its own is the player's choice and replaces it.
#[test]
fn an_older_xhl_core_bundled_with_an_xhl_mod_never_replaces_the_one_you_have() {
    let core_entry = |dirs: &DataDirs, g: &GameInstall| {
        let f = profile::read_game_profile(&g.path).unwrap().unwrap();
        let m = f.mods.native.iter().find(|m| m.id == "xhl-core" && m.enabled).expect("an enabled xhl-core").clone();
        let r = library::LibraryRef { kind: ModKind::Native, id: m.id, version: m.version.unwrap(), hash: m.hash.unwrap() };
        (r.version.clone(), kiln_manage::hash::sha256_hex(&std::fs::read(library::path_of(dirs, &r).unwrap().join("dinput8.dll")).unwrap()))
    };
    let sha = |b: &[u8]| kiln_manage::hash::sha256_hex(b);
    let (t, dirs, g) = fresh("r6-versions");
    let new = xhl_core_build("1.3", Some((1, 3, 0)));
    add(&dirs, &g, &core_alone(&t, "1.3", &new));
    assert_eq!(core_entry(&dirs, &g), ("1.3.0".to_string(), sha(&new)));
    let r = add(&dirs, &g, &xhl_package(&t, "XHL-Old-Mod", &xhl_core_build("1.2", Some((1, 2, 0)))));
    assert_eq!(core_entry(&dirs, &g).0, "1.3.0");
    assert!(r.notices.iter().any(|n| n.contains("XHL-Core") && n.contains("1.2.0")), "{:?}", r.notices);
    add(&dirs, &g, &xhl_package(&t, "XHL-New-Mod", &xhl_core_build("1.4", Some((1, 4, 0)))));
    assert_eq!(core_entry(&dirs, &g).0, "1.4.0", "a newer bundled build is taken");

    let (t, dirs, g) = fresh("r6-no-versions");
    let a = xhl_core_build("build a", None);
    add(&dirs, &g, &core_alone(&t, "a", &a));
    let r = add(&dirs, &g, &xhl_package(&t, "XHL-Other-Mod", &xhl_core_build("build b", None)));
    assert_eq!(core_entry(&dirs, &g).1, sha(&a), "the enabled build stays");
    assert!(r.notices.iter().any(|n| n.contains("XHL-Core")), "{:?}", r.notices);
    let b = xhl_core_build("build b", None);
    add(&dirs, &g, &core_alone(&t, "b", &b));
    assert_eq!(core_entry(&dirs, &g).1, sha(&b), "XHL-Core dropped on its own replaces it");
}

/// XHL-Core keeps the same id as a lone DLL and a package; the same-id replacement must keep its chain dependencies.
#[test]
fn a_lone_xhl_core_dll_keeps_the_enabled_packages_chain_and_files() {
    let (t, dirs, g) = fresh("same-id-lone-core");
    let core = xhl_core_build("same build", Some((1, 3, 0)));
    let pkg = proxy_package(&t, "XHL-Core 1.3", &core, &[
        ("dinput8-chain.ini", b"[Chain]\nextra/helper.dll\n"),
        ("extra/helper.dll", &build_test_dll(&["Helper"], b"chain dependency")),
    ]);
    add(&dirs, &g, &pkg);
    let before = profile::get(&dirs, "my-mods").unwrap().mods.native;
    put(&t.0, "lone/dinput8.dll", &core);
    let r = add(&dirs, &g, &t.0.join("lone/dinput8.dll"));
    assert_eq!(profile::get(&dirs, "my-mods").unwrap().mods.native, before,
        "the lone DLL must not replace the package that carries its chain dependencies");
    assert!(r.changes.is_empty() && r.added.is_empty(), "{r:?}");
    assert!(r.notices.iter().any(|n| n.contains("XHL-Core") && n.contains("package")), "{r:?}");
    let chain = std::fs::read_to_string(g.path.join("kiln/chain.ini")).unwrap();
    assert!(chain.contains("extra\\helper.dll"), "{chain}");
    // A switched-off package is not a running alternative: adding the DLL still enables one copy.
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.native[0].enabled = false;
    profile::save(&dirs, &p).unwrap();
    add(&dirs, &g, &t.0.join("lone/dinput8.dll"));
    assert_eq!(enabled_natives(&g), ["xhl-core"]);
}

/// rr-import notes: native-plugin.ini in another case marks an XHL companion inside a native package too, so it is
/// placed for XHL-Core and not copied into the native mod that Kiln loads.
#[test]
fn a_bundles_xhl_companion_with_a_capitalised_ini_is_not_part_of_the_native_mod() {
    let (t, dirs, g) = fresh("ini-case-bundle");
    let z = proxy_package(&t, "Bundle", &alp_dinput8(), &[("XHL-Thing/Native-Plugin.ini", b"[Plugin]\nDll=XHL-Thing.dll\n"),
        ("XHL-Thing/XHL-Thing.dll", &xhl_plugin())]);
    let r = add(&dirs, &g, &z);
    assert!(r.import.imported.iter().any(|x| x.kind == ModKind::Xhl), "{}", summary(&r.import));
    let lib = library::list(&dirs, Some(ModKind::Native)).unwrap();
    assert!(!lib[0].versions[0].folder.join("XHL-Thing").exists());
}

/// rr-import notes: a mods/<folder> whose name Kiln cannot use in the game's mods folder is not placed under another
/// name, and the import does not claim the package's DLL reads it there.
#[test]
fn a_mods_folder_kiln_cannot_name_is_not_placed_under_another_name() {
    let (t, dirs, g) = fresh("enshwick-named");
    let pkg = t.0.join("Enshwick Tweaks");
    put(&pkg, "dinput8.dll", &alp_dinput8());
    eml_mod(&pkg, "mods/Enshwick.Tweaks", "enshwick-tweaks");
    let r = add(&dirs, &g, &pkg);
    assert!(only_record(&dirs, ModKind::Eml).get("gameFolder").is_none());
    assert!(!summary(&r.import).contains("reads it from the game's mods folder"), "{}", summary(&r.import));
    assert!(game_mods_folders(&g).is_empty(), "{:?}", tree(&g.path));
}

/// inbox 21: XHL-Vein-Mining's own settings are in its config.txt (radiusMeters, holdKeyVk). An edit there is the
/// player's setting, not code: switched off, the folder goes (XHL-Core loads every plugin folder in mods, whatever the
/// profile says) and the file waits in kiln/state/placed-settings; switched on, it comes back, and the result says so
/// (before, only switching off was said, so a value coming back after a re-add looked like Kiln's doing).
#[test]
fn an_xhl_plugins_edited_config_txt_waits_while_it_is_off_and_coming_back_is_named() {
    let d = drop_on_launcher("xhl-plugin", "XHL-Vein-Mining");
    let copy = d.g.path.join("mods/XHL-Vein-Mining");
    put(&copy, "config.txt", b"radiusMeters=12\n");
    let mut p = my_mods(&d);
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert!(!copy.exists(), "{a:?}");
    assert!(retained_of(&a).is_empty(), "{a:?}");
    let stash = d.g.path.join("kiln/state/placed-settings/xhl/xhl-vein-mining");
    assert_eq!(std::fs::read(stash.join("config.txt")).unwrap(), b"radiusMeters=12\n");
    assert!(a.kept_files.iter().any(|k| k.starts_with("xhl:xhl-vein-mining: kept runtime settings (config.txt)")), "{a:?}");
    let mut p = p;
    p.mods.xhl[0].enabled = true;
    let p = profile::save(&d.dirs, &p).unwrap();
    let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
    assert_eq!(std::fs::read(copy.join("config.txt")).unwrap(), b"radiusMeters=12\n");
    assert!(!stash.exists());
    assert!(a.kept_files.iter().any(|k| k.starts_with("xhl:xhl-vein-mining: put back") && k.contains("config.txt")
        && k.contains("placed-settings")), "{a:?}");
}

/// inbox 21: a copy Kiln has to keep while its mod is off (the player added code to it) says plainly who still runs it when it is an XHL-Core plugin folder: XHL-Core, which
/// loads every plugin folder in mods that has a native-plugin.ini.
#[test]
fn a_kept_xhl_plugin_folder_of_a_mod_that_is_off_names_xhl_core() {
    for (which, folder, file, bytes) in [
        ("xhl-plugin", "XHL-Vein-Mining", "XHL-Vein-Mining-dev.dll", &b"MZ the player's build"[..]),
        ("xhl-hybrid", "XHL-Auto-Loot", "src/mine.lua", &b"-- the player's code"[..]),
    ] {
        let d = drop_on_launcher(which, folder);
        let copy = d.g.path.join("mods").join(folder);
        put(&copy, file, bytes);
        let mut p = my_mods(&d);
        p.mods.xhl.iter_mut().chain(p.mods.eml.iter_mut()).for_each(|m| m.enabled = false);
        let p = profile::save(&d.dirs, &p).unwrap();
        let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
        assert_eq!(std::fs::read(copy.join(file)).unwrap(), bytes, "{which}: the player's file stays");
        let reason = reason_for(&a, &copy);
        assert!(reason.contains("It is off in the profile, but its own loader may still load it")
            && reason.contains("XHL-Core loads every plugin folder in mods that has a native-plugin.ini"), "{which}: {reason}");
    }
}

/// inbox 21: an XHL plugin the player installed by hand (no Kiln receipt: the player's own folder), then switched off in
/// Kiln. Kiln never removes a folder it did not place, and XHL-Core loads it from there whatever the profile says, so the
/// mod kept running without a word. The activation now says so plainly, as a safety note (raised even with the notes
/// about mod folders off).
#[test]
fn a_players_own_xhl_plugin_folder_of_a_mod_that_is_off_is_named_plainly() {
    let (t, dirs, g) = fresh("own-xhl-off");
    layout(&g.path, "xhl-plugin");
    let own = g.path.join("mods/XHL-Vein-Mining");
    let r = kiln_manage::quick::add_with(&dirs, &g, &[zip(&t, "xhl-plugin", "XHL-Vein-Mining"), zip(&t, "xhl-core", "XHL-Core")], false,
        &mut NoProgress).unwrap();
    assert!(r.applied, "{r:?}");
    assert!(kiln_manage::engine_mods::marker(&own).is_none(), "still the player's folder");
    assert!(kiln_manage::engine_mods::xhl_host(&g.path).available);
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&dirs, &p).unwrap();
    let a = profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(std::fs::read(own.join("XHL-Vein-Mining.dll")).unwrap(), xhl_plugin(), "Kiln never removes the player's folder");
    let note = a.safety_notes.iter().find(|n| n.starts_with("xhl:xhl-vein-mining:"))
        .unwrap_or_else(|| panic!("nothing says the switched-off mod still runs: {a:?}"));
    assert!(note.contains(&own.display().to_string()) && note.contains("XHL-Core") && note.contains("still runs"), "{note}");
    assert!(a.warnings.contains(note), "{a:?}");
    // on again: the folder serves the entry, as before
    let mut p = p;
    p.mods.xhl[0].enabled = true;
    let p = profile::save(&dirs, &p).unwrap();
    let a = profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!a.safety_notes.iter().any(|n| n.starts_with("xhl:xhl-vein-mining:")), "{a:?}");
}

/// inbox 21c (the owner's decision, 2026-11-15): XHL's plugins keep their settings in XHL-Core's native-plugin.ini
/// (XHL-Free-Climb's `[Climbing]`, XHL-Area-Harvest's `[Planting]`), and XHL-Core writes its `Enabled` there. An edit that
/// leaves its `[Plugin] Dll=` naming the DLL Kiln placed is the mod's settings, not code: the copy is kept as it is while
/// the mod is on, goes when it is switched off (the ini waits in the settings stash) and comes back with it. Before, such
/// an edit kept the folder of a switched-off mod, and XHL-Core went on loading it.
#[test]
fn an_xhl_plugins_edited_native_plugin_ini_is_its_settings() {
    for (which, folder, ini) in [
        ("xhl-2x", "XHL-Free-Climb", &b"[Plugin]\r\nEnabled=1\r\nDll=XHL-Free-Climb.dll\r\n\r\n[Climbing]\r\nHoldKeyVk=72\r\nHoldGamepadButton=R3\r\n"[..]),
        // an EML package that is an XHL-Core plugin too, its plugin switched off in XHL-Core's own way
        ("xhl-hybrid", "XHL-Auto-Loot", &b"[plugin]\ndll = xhl-auto-loot.dll\nEnabled=0\n"[..]),
    ] {
        let d = drop_on_launcher(which, folder);
        let copy = d.g.path.join("mods").join(folder);
        put(&copy, "native-plugin.ini", ini);
        let a = profile::activate(&d.dirs, "my-mods", &d.g).unwrap();
        assert!(a.retained.is_empty(), "{which}: on, the edited ini is the player's setting: {a:?}");
        assert_eq!(std::fs::read(copy.join("native-plugin.ini")).unwrap(), ini, "{which}");
        let mut p = my_mods(&d);
        p.mods.xhl.iter_mut().chain(p.mods.eml.iter_mut()).for_each(|m| m.enabled = false);
        let p = profile::save(&d.dirs, &p).unwrap();
        let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
        assert!(!copy.exists() && a.retained.is_empty(), "{which}: switched off, XHL-Core must not find the plugin: {a:?}");
        let stash = d.g.path.join("kiln/state/placed-settings").join(if which == "xhl-2x" { "xhl/xhl-free-climb" } else { "eml/xhl-auto-loot" });
        assert_eq!(std::fs::read(stash.join("native-plugin.ini")).unwrap(), ini, "{which}");
        assert!(a.kept_files.iter().any(|k| k.contains("kept runtime settings") && k.contains("native-plugin.ini")), "{which}: {a:?}");
        let mut p = p;
        p.mods.xhl.iter_mut().chain(p.mods.eml.iter_mut()).for_each(|m| m.enabled = true);
        let p = profile::save(&d.dirs, &p).unwrap();
        let a = profile::activate(&d.dirs, &p.id, &d.g).unwrap();
        assert_eq!(std::fs::read(copy.join("native-plugin.ini")).unwrap(), ini, "{which}: on again, the player's ini is back");
        assert!(a.kept_files.iter().any(|k| k.contains("put back") && k.contains("native-plugin.ini")), "{which}: {a:?}");
        assert!(!stash.exists(), "{which}");
    }
}

/// inbox 21c: the player's native-plugin.ini never goes into a version that no longer has the DLL it names (the author
/// renamed it): XHL-Core would find no plugin. That version starts with its own ini, and the player's waits where the
/// result says: in the settings stash when the mod was off, in kiln/kept-mod-files when the update replaced the copy.
#[test]
fn a_native_plugin_ini_is_held_back_from_a_version_without_its_dll() {
    let renamed = |d: &Dropped| {
        let update = d._t.0.join("update");
        layout(&update, "xhl-plugin");
        std::fs::remove_file(update.join("mods/XHL-Vein-Mining/XHL-Vein-Mining.dll")).unwrap();
        put(&update, "mods/XHL-Vein-Mining/XHL-Vein-Mining-2.dll", &xhl_plugin());
        put(&update, "mods/XHL-Vein-Mining/native-plugin.ini", b"[Plugin]\nDll=XHL-Vein-Mining-2.dll\n");
        update
    };
    let mine: &[u8] = b"[Plugin]\nDll=XHL-Vein-Mining.dll\nRadius=3\n";
    for off in [true, false] {
        let d = drop_on_launcher("xhl-plugin", "XHL-Vein-Mining");
        let copy = d.g.path.join("mods/XHL-Vein-Mining");
        put(&copy, "native-plugin.ini", mine);
        if off {
            let mut p = my_mods(&d);
            p.mods.xhl[0].enabled = false;
            activate(&d, &p);
            assert!(!copy.exists());
        }
        let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[renamed(&d)], false, &mut NoProgress).unwrap();
        // (the add may already have placed it, or left the entry off)
        let mut said: Vec<profile::Activation> = r.activation.into_iter().collect();
        let mut p = my_mods(&d);
        assert_eq!(p.mods.xhl.len(), 1, "{p:?}");
        if !p.mods.xhl[0].enabled {
            p.mods.xhl[0].enabled = true;
            let p = profile::save(&d.dirs, &p).unwrap();
            said.push(profile::activate(&d.dirs, &p.id, &d.g).unwrap());
        }
        let a = said.last().cloned().expect("an activation");
        assert!(copy.join("XHL-Vein-Mining-2.dll").is_file(), "off {off}: the new version is placed: {said:?}");
        assert_eq!(std::fs::read(copy.join("native-plugin.ini")).unwrap(), b"[Plugin]\nDll=XHL-Vein-Mining-2.dll\n", "off {off}: its own ini");
        let waits = if off { "kiln/state/placed-settings/xhl/xhl-vein-mining" } else { "kiln/kept-mod-files/xhl/xhl-vein-mining" };
        assert_eq!(std::fs::read(d.g.path.join(waits).join("native-plugin.ini")).unwrap(), mine, "off {off}");
        assert!(said.iter().flat_map(|a| &a.warnings).any(|w| w.contains("names XHL-Vein-Mining.dll") && w.contains(waits)), "off {off}: {said:?}");
        assert!(a.retained.is_empty(), "off {off}: {a:?}");
    }
}

/// Codex review 3: a native-plugin.ini held back from a version that does not have the DLL it names never reaches the
/// new copy, also when that version ships no ini at all (an EML package that is no XHL-Core plugin any more, its DLL
/// renamed). It waits in kiln/kept-mod-files, as the warning says.
#[test]
fn a_held_back_plugin_ini_stays_out_of_a_version_that_ships_none() {
    let d = drop_on_launcher("xhl-hybrid", "XHL-Auto-Loot");
    let copy = d.g.path.join("mods/XHL-Auto-Loot");
    let mine: &[u8] = b"[Plugin]\nDll=XHL-Auto-Loot.dll\nRadius=3\n";
    put(&copy, "native-plugin.ini", mine);
    let update = d._t.0.join("update");
    put(&update, "dbghelp.dll", &eml_dbghelp());
    put(&update, "mods/XHL-Auto-Loot/mod.json", br#"{"id":"XHL-Auto-Loot","name":"XHL-Auto-Loot","version":"2.0.0","capabilities":["patch"]}"#);
    put(&update, "mods/XHL-Auto-Loot/src/mod.lua", b"-- 2.0.0\nreturn {}");
    put(&update, "mods/XHL-Auto-Loot/XHL-Auto-Loot-2.dll", &xhl_plugin());
    put(&update, "mods/XHL-Auto-Loot/config.txt", b"x");
    let r = kiln_manage::quick::add_with(&d.dirs, &d.g, &[update], false, &mut NoProgress).unwrap();
    let a = r.activation.expect("applied");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 2.0.0\nreturn {}", "the new version is placed: {a:?}");
    assert!(!copy.join("native-plugin.ini").exists(), "the player's ini names a DLL this version does not have: {a:?}");
    assert_eq!(std::fs::read(d.g.path.join("kiln/kept-mod-files/eml/xhl-auto-loot/native-plugin.ini")).unwrap(), mine);
    assert!(a.warnings.iter().any(|w| w.contains("names XHL-Auto-Loot.dll") && w.contains("kiln/kept-mod-files/eml/xhl-auto-loot")), "{a:?}");
    // the kept-files sentence gives the real reason (a DLL this version lacks), not "ships its own file"
    assert!(!a.kept_files.iter().any(|s| s.contains("native-plugin.ini") && s.contains("ships its own file")), "{a:?}");
}

/// Codex review 4: Play with an unchanged profile only reconciles the mod folders (profile::refresh_active). The safety
/// note about the player's own XHL plugin folder of a mod that is off comes back from that too, also when nothing else
/// changed: here the player put the plugin back into mods by hand after switching it off.
#[test]
fn play_with_an_unchanged_profile_names_the_players_own_xhl_folder_of_a_mod_that_is_off() {
    let (t, dirs, g) = fresh("own-xhl-play");
    kiln_manage::quick::add_with(&dirs, &g, &[zip(&t, "xhl-plugin", "XHL-Vein-Mining"), zip(&t, "xhl-core", "XHL-Core")], false,
        &mut NoProgress).unwrap();
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.xhl[0].enabled = false;
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let own = g.path.join("mods/XHL-Vein-Mining");
    assert!(!own.exists());
    layout(&g.path, "xhl-plugin");
    let a = profile::refresh_active(&dirs, &g).unwrap().expect("the reconcile reports the folder that still runs");
    let note = a.safety_notes.iter().find(|n| n.starts_with("xhl:xhl-vein-mining:")).unwrap_or_else(|| panic!("{a:?}"));
    assert!(note.contains(&own.display().to_string()) && a.warnings.contains(note), "{a:?}");
}

/// XHL ships Kiln builds of his mods (Nexus "(Kiln)" files) under the ids of his XHL-Core plugins. A profile with both
/// switched on runs the mod twice where the game has XHL-Core: Kiln loads the Kiln build, and XHL-Core loads the plugin
/// Kiln placed in the game's mods folder. The activation says so, and only then.
#[test]
fn a_kiln_build_beside_its_xhl_core_plugin_is_named_when_both_run() {
    const TWICE: &str = "so the mod runs twice";
    let (t, dirs, g) = fresh("xhl-twin");
    let pkg = t.0.join("XHL-Auto-Loot 2.1.0");
    layout(&pkg, "xhl-hybrid-core");
    add(&dirs, &g, &pkg);
    let build = t.0.join("XHL-Auto-Loot (Kiln)").join("xhl-auto-loot");
    put(&build, "kiln.mod.json", br#"{ "id": "xhl-auto-loot", "name": "XHL-Auto-Loot", "version": "0.1.0", "apiVersion": "0.2.7",
        "side": "both", "entryAssembly": "XhlAutoLoot.dll" }"#);
    put(&build, "XhlAutoLoot.dll", b"managed");
    let r = add(&dirs, &g, build.parent().unwrap());
    let a = r.activation.expect("the drop activates the profile");
    let twice: Vec<&String> = a.warnings.iter().filter(|w| w.contains(TWICE)).collect();
    assert_eq!(twice.len(), 1, "{:?}", a.warnings);
    assert!(twice[0].contains("kiln:xhl-auto-loot") && twice[0].contains("eml:xhl-auto-loot") && twice[0].contains("XHL-Core"), "{}", twice[0]);
    // the XHL-Core plugin off: one of them runs
    let mut p = my_mods_of(&dirs);
    p.mods.eml.iter_mut().for_each(|m| m.enabled = false);
    let mut p = profile::save(&dirs, &p).unwrap();
    let a = profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!a.warnings.iter().any(|w| w.contains(TWICE)), "{:?}", a.warnings);
    // both on, but no XHL-Core in the game: Kiln's build runs alone
    p.mods.eml.iter_mut().for_each(|m| m.enabled = true);
    p.mods.native.iter_mut().for_each(|m| m.enabled = false);
    profile::save(&dirs, &p).unwrap();
    let a = profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!a.warnings.iter().any(|w| w.contains(TWICE)), "{:?}", a.warnings);
}

/// A player added five mods in one go and got the Kiln and the ShroudForge build of each, all switched on. Where
/// ShroudForge runs, each works twice: the activation names them, and switches nothing off.
#[test]
fn a_kiln_mod_beside_the_shroudforge_mod_of_the_same_id_is_named_when_both_run() {
    const TWICE: &str = "so the mod runs twice";
    let (t, dirs, g) = fresh("sf-twin");
    let sf = t.0.join("sf").join("flameborn-stats");
    put(&sf, "mod.json", br#"{"id":"flameborn-stats","name":"Flameborn Stats","version":"0.1.1","capabilities":["runtime"]}"#);
    put(&sf, "extended.mod.json", br#"{"schemaVersion":1,"launcher":"SF","enabled":false,"targets":["client"]}"#);
    put(&sf, "src/mod.lua", b"return {}");
    add(&dirs, &g, &sf);
    let build = t.0.join("kiln-build").join("flameborn-stats");
    put(&build, "kiln.mod.json", br#"{ "id": "flameborn-stats", "name": "Flameborn Stats", "version": "0.1.4", "apiVersion": "0.2.7",
        "side": "both", "entryAssembly": "FlamebornStats.dll" }"#);
    put(&build, "FlamebornStats.dll", b"managed");
    add(&dirs, &g, &build);
    let p = my_mods_of(&dirs);
    assert!(p.mods.kiln.iter().all(|m| m.enabled) && p.mods.shroudforge.iter().all(|m| m.enabled), "{:?}", p.mods);
    assert_eq!((p.mods.kiln.len(), p.mods.shroudforge.len()), (1, 1), "{:?}", p.mods);
    let twice = |p: &profile::Profile| -> Vec<String> {
        profile::save(&dirs, p).unwrap();
        profile::activate(&dirs, &p.id, &g).unwrap().warnings.into_iter().filter(|w| w.contains(TWICE)).collect()
    };
    // no ShroudForge in the game: Kiln's mod runs alone
    assert_eq!(twice(&my_mods_of(&dirs)), Vec::<String>::new());
    // Kiln's ShroudForge plugin and runtime in the game folder: both run
    put(&g.path, "kiln/plugins/kiln-shroudforge.dll", b"x");
    put(&g.path, "kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
    let named = twice(&my_mods_of(&dirs));
    assert_eq!(named, ["kiln:flameborn-stats and shroudforge:flameborn-stats are both on in this profile: Kiln runs the Kiln \
        mod and ShroudForge runs the ShroudForge mod, so the mod runs twice. Switch the ShroudForge one off in the profile."]);
    assert!(my_mods_of(&dirs).mods.shroudforge[0].enabled, "nothing is switched off by itself");
    // one of them off: nothing to say
    let mut p = my_mods_of(&dirs);
    p.mods.shroudforge[0].enabled = false;
    assert_eq!(twice(&p), Vec::<String>::new());
}

/// The Live settings file (0.2.0-dev.32.3) of a game-folder EML mod: Kiln's copy in `mods/<folder>/` is the live file,
/// and the DLL's own value there is listed against the package's default.
#[test]
fn the_live_config_of_a_game_folder_copy_is_kilns_copy() {
    let d = drop_on_launcher("alp-full", "AutoLootPlus 1.1.8");
    let copy = d.g.path.join("mods/auto-loot-plus");
    std::fs::write(copy.join("config.txt"), b"radius=42").unwrap();
    let c = kiln_manage::engine_mods::live_configs(&d.dirs, &my_mods(&d), ModKind::Eml, "auto-loot-plus", Some(&d.g.path)).unwrap();
    assert_eq!(c.len(), 1, "{c:?}");
    assert_eq!((c[0].owner, c[0].live.as_str()), (kiln_manage::engine_mods::ConfigOwner::Kiln, copy.join("config.txt").to_str().unwrap()));
    assert_eq!(c[0].changed_keys.iter().map(|k| (k.key.as_str(), k.live.as_deref(), k.default.as_deref())).collect::<Vec<_>>(),
        [("radius", Some("42"), Some("15"))]);
}

/// A folder the player installed by hand wins over a copy of Kiln's (Kiln places none beside it): it is the live file,
/// marked as theirs, and Kiln writes the package's file there only once the player confirmed it.
#[test]
fn the_live_config_of_a_hand_installed_folder_is_theirs_and_a_reset_needs_their_yes() {
    let t = tmp("own-config");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    eml_mod(&g.path, "mods/auto-loot-plus", "auto-loot-plus");
    put(&g.path, "mods/auto-loot-plus/config.txt", b"radius=3\n");
    let z = zip(&t, "alp-full", "AutoLootPlus 1.1.8");
    kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    let p = profile::get(&dirs, "my-mods").unwrap();
    let own = g.path.join("mods/auto-loot-plus/config.txt");
    let c = kiln_manage::engine_mods::live_configs(&dirs, &p, ModKind::Eml, "auto-loot-plus", Some(&g.path)).unwrap().remove(0);
    assert_eq!((c.owner, c.live.as_str(), c.differs), (kiln_manage::engine_mods::ConfigOwner::Own, own.to_str().unwrap(), true), "{c:?}");
    assert_eq!(c.changed_keys[0].live.as_deref(), Some("3"));
    let ask = kiln_manage::engine_mods::config_default(&dirs, &p, ModKind::Eml, "auto-loot-plus", &g.path, "config.txt", false, &|| Ok(false)).unwrap_err();
    assert_eq!(ask.code, kiln_manage::ErrorCode::Conflict, "{ask:?}");
    assert!(ask.message.contains("installed by hand"), "{ask:?}");
    assert_eq!(std::fs::read(&own).unwrap(), b"radius=3\n", "never silently");
    let done = kiln_manage::engine_mods::config_default(&dirs, &p, ModKind::Eml, "auto-loot-plus", &g.path, "config.txt", true, &|| Ok(false)).unwrap();
    assert_eq!(std::fs::read(&own).unwrap(), b"radius=15");
    assert_eq!(std::fs::read(g.path.join("kiln/kept-mod-files/eml/auto-loot-plus").join(done.kept.unwrap())).unwrap(), b"radius=3\n");
    assert!(kiln_manage::engine_mods::marker(&g.path.join("mods/auto-loot-plus")).is_none(), "still their folder");
}

/// A plain EML mod kiln-eml runs from the Library: its Library file is the live one, shown read-only (the Library entry
/// stays as imported, so there is nothing to reset).
#[test]
fn a_plain_eml_mod_shows_its_library_file_as_live_and_read_only() {
    let d = drop_on_launcher("mod-at-root", "mod-at-root");
    let p = my_mods(&d);
    let c = kiln_manage::engine_mods::live_configs(&d.dirs, &p, ModKind::Eml, "quick-stack-range", Some(&d.g.path)).unwrap();
    assert_eq!(c.len(), 1, "{c:?}");
    assert_eq!((c[0].file.as_str(), c[0].owner, c[0].differs, c[0].keyed), ("config.ini", kiln_manage::engine_mods::ConfigOwner::Library, false, true));
    assert!(c[0].live.contains("/data/library/eml/") && c[0].library.as_deref() == Some(c[0].live.as_str()), "{c:?}");
    let err = kiln_manage::engine_mods::config_default(&d.dirs, &p, ModKind::Eml, "quick-stack-range", &d.g.path, "config.ini", true, &|| Ok(false)).unwrap_err();
    assert_eq!(err.code, kiln_manage::ErrorCode::Refused, "{err:?}");
    // a mod without a config file has no card; neither has a kind without config files
    assert!(kiln_manage::engine_mods::live_configs(&d.dirs, &p, ModKind::Set, "quick-stack-range", Some(&d.g.path)).unwrap().is_empty());
}

/// In Copy mode kiln-eml reads the game's copy of a plain EML mod (`kiln/profiles/<profile>/eml/...`), not the Library
/// entry: that copy is the live file. Activation keeps a copy whose only change is its settings file (the player's), so
/// it is Kiln's copy like a game-folder one: its values can differ from the package's and stay, and "Use the package's
/// default" and the undo work there; the next activation keeps either.
#[test]
fn in_copy_mode_a_plain_eml_mods_live_file_is_the_games_copy() {
    let t = tmp("copy-config");
    let dirs = DataDirs::at(t.0.join("data"));
    let mut g = game_with_z(&t.0);
    // (the mode follows the install: no Z: drive in the prefix means Copy, game::path_mode_for)
    g.prefix = None;
    g.path_mode = PathMode::Copy;
    let z = zip(&t, "mod-at-root", "mod-at-root");
    kiln_manage::quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    let p = profile::get(&dirs, "my-mods").unwrap();
    let c = kiln_manage::engine_mods::live_configs(&dirs, &p, ModKind::Eml, "quick-stack-range", Some(&g.path)).unwrap();
    assert_eq!(c.len(), 1, "{c:?}");
    let copies = g.path.join("kiln/profiles/my-mods/eml");
    assert!(Path::new(&c[0].live).starts_with(&copies) && Path::new(&c[0].live).is_file(), "{c:?}");
    assert!(c[0].library.as_deref().is_some_and(|l| l.contains("/data/library/eml/")), "{c:?}");
    assert_eq!((c[0].owner, c[0].differs), (kiln_manage::engine_mods::ConfigOwner::Kiln, false));

    // the player's value in the copy stays through an activation, and differs from the package's
    let live = PathBuf::from(&c[0].live);
    let package = std::fs::read(c[0].library.as_deref().unwrap()).unwrap();
    std::fs::write(&live, b"range=99\n").unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(std::fs::read(&live).unwrap(), b"range=99\n", "activation keeps the player's settings file");
    let c = kiln_manage::engine_mods::live_configs(&dirs, &p, ModKind::Eml, "quick-stack-range", Some(&g.path)).unwrap().remove(0);
    assert!(c.differs && c.keyed, "{c:?}");
    // "Use the package's default" there, kept first; the next activation keeps the package's file
    let done = kiln_manage::engine_mods::config_default(&dirs, &p, ModKind::Eml, "quick-stack-range", &g.path, "config.ini", false, &|| Ok(false)).unwrap();
    assert!(done.changed, "{done:?}");
    assert_eq!(std::fs::read(&live).unwrap(), package);
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(std::fs::read(&live).unwrap(), package);
    // the undo puts the player's value back, and it stays through the next activation too
    kiln_manage::engine_mods::config_restore(&dirs, &p, ModKind::Eml, "quick-stack-range", &g.path, "config.ini", done.kept.as_deref().unwrap(), &|| Ok(false)).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert_eq!(std::fs::read(&live).unwrap(), b"range=99\n");
}


/// Actual launcher output, plus hand-installed sources alongside it. The core keeps conflicting sources for the
/// managed host to resolve (the folder wins); it must never admit a Crucible .kilnpack as a managed package.
#[test]
fn package_profiles_pass_the_native_cores_own_parser() {
    let keep = std::env::var_os("KILN_PACKAGE_PROFILE_FIXTURE_OUT").map(PathBuf::from);
    let mut fixtures = Vec::new();
    let mut roots = Vec::new(); // every real game/Library path must survive the native parser invocation
    for case in ["copy", "z", "dropin", "folder-conflict", "modpack"] {
        let t = if let Some(root) = &keep {
            let root = root.join(format!("package-{case}-{}", std::process::id()));
            std::fs::create_dir_all(&root).unwrap();
            Tmp(root.canonicalize().unwrap())
        } else { tmp(&format!("native-package-{case}")) };
        let dirs = DataDirs::at(t.0.join("data"));
        let mut g = game_with_z(&t.0);
        if case != "z" { g.path_mode = PathMode::Copy; g.prefix = None; }
        runtime_in_game(&dirs, &g, Some(2), "a633659");
        let source = t.0.join("src");
        put(&source, "kiln.mod.json", br#"{"id":"pack-test","name":"Package","version":"1.0.0","apiVersion":"0.2"}"#);
        let package = t.0.join("pack-test.kiln");
        zip_of(&source, &package);
        let dropin = g.path.join("kiln/mods/pack-test.kiln");
        let selected = matches!(case, "copy" | "z");
        let entries = if selected {
            kiln_manage::quick::add_with(&dirs, &g, std::slice::from_ref(&package), false, &mut NoProgress).unwrap();
            let f = profile::read_game_profile(&g.path).unwrap().unwrap();
            let p = profile::get(&dirs, &f.id).unwrap();
            let pm = &p.mods.kiln[0];
            let r = library::LibraryRef { kind:ModKind::Kiln, id:pm.id.clone(), version:pm.version.clone(), hash:pm.hash.clone() };
            let stored = library::path_of(&dirs, &r).unwrap().join("pack-test.kiln");
            let rel = format!("profiles/{}/kiln/pack-test.kiln", f.id);
            let copy = g.path.join("kiln").join(&rel);
            assert_eq!(copy.exists(), case == "copy");
            assert!(!dropin.exists());
            assert_eq!(f.mods.kiln[0].hash.as_deref(), Some(kiln_manage::mod_package::logical_hash(&package).unwrap().as_str()));
            let path = if case == "z" { kiln_manage::winpath::unix_to_z(&stored).unwrap() } else { rel };
            vec![serde_json::json!({"id":"pack-test", "path":path})]
        } else {
            // The renderer sets the drop-in mask. It never writes hand-installed sources into the selection list.
            let p = kiln_manage::found::with_dropin(&profile::create(&dirs, "Dropins", None).unwrap(), ModKind::Kiln);
            profile::save(&dirs, &p).unwrap();
            if case == "modpack" {
                let built = kiln_manage::modpack::pack::build(&dirs, &kiln_manage::modpack::pack::BuildRequest {
                    profile:p.id.clone(), version:"1.0.0".into(), ..Default::default()
                }, &t.0.join("pack-out"), &mut NoProgress).unwrap();
                put(&g.path, "kiln/mods/not-a-mod.kilnpack", &std::fs::read(built.file).unwrap());
            } else {
                put(&g.path, "kiln/mods/pack-test.kiln", &std::fs::read(&package).unwrap());
                if case == "folder-conflict" {
                    put(&g.path, "kiln/mods/dev/kiln.mod.json", &std::fs::read(source.join("kiln.mod.json")).unwrap());
                    let scan = kiln_manage::found::scan(&dirs, &g, &p);
                    assert!(scan.mods.iter().any(|m| m.path == "kiln/mods/dev" && m.state == kiln_manage::found::FoundState::Loads));
                    assert!(scan.mods.iter().any(|m| m.path == "kiln/mods/pack-test.kiln" && m.reason == "package-folder-conflict"));
                }
            }
            profile::activate(&dirs, &p.id, &g).unwrap();
            assert!(profile::read_game_profile(&g.path).unwrap().unwrap().mods.kiln.is_empty(), "manual drop-ins are not profile selections: {case}");
            vec![]
        };
        // Give the native parser exactly the file activation wrote, not a mutated or reserialized ProfileFile.
        let file = t.0.join(format!("package-{case}.json"));
        std::fs::copy(g.path.join(kiln_manage::paths::game::PROFILE), &file).unwrap();
        std::fs::write(file.with_extension("expected.json"), serde_json::to_vec_pretty(&serde_json::json!({
            "kilnRoot":g.path.join("kiln"), "entries":entries, "missing":[], "dropins": if selected { 15 } else { 1 },
            "hasPackages": case != "modpack"
        })).unwrap()).unwrap();
        fixtures.push(file);
        roots.push(t);
    }
    let script = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/core/tests/test-profile.sh");
    let out = std::process::Command::new("bash").arg(script).args(&fixtures).env("TMPDIR", &roots[0].0).output().unwrap();
    let text = format!("{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
    println!("{text}");
    assert!(out.status.success(), "native package contract failed:\n{text}");
    assert_eq!(text.matches("launcher package contract ok").count(), fixtures.len(), "native parser must assert entries and missing, not just profile validity:\n{text}");
    if keep.is_some() { for root in roots { std::mem::forget(root); } } // requested, reusable contract artifacts
}

#[test]
fn z_mode_distinguishes_a_missing_entry_from_an_unidentified_wrapper() {
    let t = tmp("z-package-record");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_with_z(&t.0);
    let source = t.0.join("src");
    put(&source, "kiln.mod.json", br#"{"id":"pack-test","name":"Package","version":"1.0.0","apiVersion":"0.2"}"#);
    let package = t.0.join("pack-test.kiln");
    zip_of(&source, &package);
    let r = library::import(&dirs, &[package], &mut NoProgress).unwrap().imported.remove(0);
    let mut p = profile::create(&dirs, "Package", None).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id:r.id.clone(), version:r.version.clone(), hash:r.hash.clone(), enabled:true });
    let folder = library::path_of(&dirs, &r).unwrap();
    std::fs::remove_file(kiln_manage::util::with_suffix(&folder, ".json")).unwrap();
    assert!(profile::render(&dirs, &p, &g, PathMode::Z).is_err(), "do not run an unidentified metadata folder");
    std::fs::remove_dir_all(&folder).unwrap();
    let file = profile::render(&dirs, &p, &g, PathMode::Z).unwrap();
    assert_eq!(file.mods.kiln[0].path, kiln_manage::winpath::unix_to_z(&folder).unwrap());
}
